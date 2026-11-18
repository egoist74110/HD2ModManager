using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace HD2SourceModel;

/// <summary>
/// Workshop ID 或来源链接在离线提取阶段的证据等级（按可信度递增）。
/// </summary>
public enum VpkWorkshopEvidenceKind
{
	Unknown = 0,
	UnverifiedFilenameCandidate = 1,
	WorkshopPath = 2,
	FileDeclared = 3,
}

/// <summary>
/// 从单个 L4D2 / Source <c>.vpk</c> 提取的离线原始作品元数据。
/// <para>
/// 此类型位于零依赖的 <c>HD2SourceModel</c> 层，只描述 Source 归档文件自身的事实与路径线索，
/// 不包含任何 HD2 侧概念。
/// </para>
/// </summary>
public sealed record VpkAddonMetadata(
	string? AddonTitle,
	string? RawAddonTitle,
	string? AddonAuthor,
	string? AddonAuthorSteamId,
	string? AddonVersion,
	string? AddonUrl,
	string? AddonDescription,
	string? WorkshopId,
	VpkWorkshopEvidenceKind WorkshopEvidence,
	string? CandidateWorkshopId,
	string? SourceUrl,
	VpkWorkshopEvidenceKind UrlEvidence)
{
	public static VpkAddonMetadata Empty { get; } = new(
		null,
		null,
		null,
		null,
		null,
		null,
		null,
		null,
		VpkWorkshopEvidenceKind.Unknown,
		null,
		null,
		VpkWorkshopEvidenceKind.Unknown);
}

/// <summary>
/// 读取 VPK 内部 <c>addoninfo.txt</c> 及外部路径线索，离线提取原始作品信息。
/// </summary>
public static class VpkAddonMetadataReader
{
	private const int MaxDescriptionLength = 2000;

	private static readonly Encoding FallbackTextEncoding = CreateFallbackEncoding();

	private static readonly HashSet<string> AuthorPlaceholders = new(StringComparer.OrdinalIgnoreCase)
	{
		"valve",
		"author",
		"authorname",
		"author name",
		"your name",
		"yourname",
		"unknown",
		"none",
		"null",
		"n/a",
		"na",
		"tbd",
		"-",
		"...",
		"me",
		"anonymous",
	};

	private static readonly HashSet<string> TitlePlaceholders = new(StringComparer.OrdinalIgnoreCase)
	{
		"untitled",
		"addon",
		"my addon",
		"template",
		"addon title",
		"addontitle",
		"none",
		"unknown",
	};

	private static readonly HashSet<string> VersionPlaceholders = new(StringComparer.OrdinalIgnoreCase)
	{
		"0",
		"0.0",
		"none",
		"unknown",
		"n/a",
		"na",
		"-",
	};

	private static readonly HashSet<string> SteamIdPlaceholders = new(StringComparer.OrdinalIgnoreCase)
	{
		"0",
		"none",
		"unknown",
		"n/a",
		"na",
		"-",
		"76561197960265728",
	};

	private static readonly HashSet<string> TemplateUrlHosts = new(StringComparer.OrdinalIgnoreCase)
	{
		"example.com",
		"www.example.com",
		"localhost",
		"valvesoftware.com",
		"www.valvesoftware.com",
		"developer.valvesoftware.com",
	};

	private static readonly Regex WorkshopUrlPattern = new(
		@"https?://(?:www\.)?steamcommunity\.com/(?:sharedfiles|workshop)/filedetails/\?(?:[^#\s""'<>]*?&)?id=(?<id>[1-9][0-9]{2,24})\b",
		RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	private static readonly Regex SteamWorkshopContentPathPattern = new(
		@"(?:^|/)steamapps/workshop/content/550/(?<id>[1-9][0-9]*)(?:/|$)",
		RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	private static readonly Regex AddonsWorkshopFilePattern = new(
		@"(?:^|/)addons/workshop/(?<id>[1-9][0-9]*)\.vpk$",
		RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	private static Encoding CreateFallbackEncoding()
	{
		try
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			return Encoding.GetEncoding(936);
		}
		catch (Exception)
		{
			return Encoding.Latin1;
		}
	}

	/// <summary>
	/// 打开磁盘上的 <c>.vpk</c> 并提取元数据；若文件损坏或无法读取则静默返回只含路径线索的结果，不抛异常阻断业务。
	/// </summary>
	public static VpkAddonMetadata TryReadFromFile(string vpkPath, string? originalContextPath = null)
	{
		if (string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))
			return ApplyPathEvidence(VpkAddonMetadata.Empty, vpkPath, originalContextPath);

		try
		{
			using var archive = VpkArchive.Open(vpkPath);
			return Read(archive, vpkPath, originalContextPath);
		}
		catch (Exception exception) when (exception is IOException
			or InvalidDataException
			or UnauthorizedAccessException
			or ArgumentException
			or NotSupportedException)
		{
			return ApplyPathEvidence(VpkAddonMetadata.Empty, vpkPath, originalContextPath);
		}
	}

	/// <summary>
	/// 从已打开的 <see cref="VpkArchive"/> 读取 <c>addoninfo.txt</c> 并结合路径线索提取元数据。
	/// </summary>
	public static VpkAddonMetadata Read(VpkArchive archive, string? vpkPath = null, string? originalContextPath = null)
	{
		ArgumentNullException.ThrowIfNull(archive);

		var baseMeta = ReadAddonInfo(archive);
		return ApplyPathEvidence(baseMeta, vpkPath, originalContextPath);
	}

	/// <summary>
	/// 直接解析一段 <c>addoninfo.txt</c> 原始字节并结合路径线索生成元数据（供单元测试与内存流直接调用）。
	/// </summary>
	public static VpkAddonMetadata ParseAddonInfoBytes(
		ReadOnlySpan<byte> addonInfoBytes,
		string? vpkPath = null,
		string? originalContextPath = null)
	{
		var text = DecodeText(addonInfoBytes);
		var parsed = ParseAddonInfoText(text);
		return ApplyPathEvidence(parsed, vpkPath, originalContextPath);
	}

	/// <summary>
	/// 校验外部链接是否安全且非 SDK 模板默认链接（仅允许 <c>http</c> 与 <c>https</c> 绝对 URI）。
	/// </summary>
	public static string? SanitizeHttpUrl(string? rawUrl)
	{
		if (string.IsNullOrWhiteSpace(rawUrl))
			return null;

		var trimmed = CleanSingleLine(rawUrl);
		if (trimmed is null)
			return null;

		if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
			return null;
		if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
			&& !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
			return null;
		if (string.IsNullOrWhiteSpace(uri.Host) || uri.IsLoopback)
			return null;
		if (TemplateUrlHosts.Contains(uri.Host))
			return null;
		if ((string.Equals(uri.Host, "store.steampowered.com", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(uri.Host, "steampowered.com", StringComparison.OrdinalIgnoreCase))
			&& (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/"))
		{
			return null;
		}

		return uri.AbsoluteUri;
	}

	private static VpkAddonMetadata ReadAddonInfo(VpkArchive archive)
	{
		var entry = archive.Entries
			.Where(candidate =>
				candidate.Extension.Equals("txt", StringComparison.OrdinalIgnoreCase)
				&& candidate.FileName.Equals("addoninfo", StringComparison.OrdinalIgnoreCase))
			.OrderBy(candidate => string.IsNullOrEmpty(candidate.Directory) ? 0 : 1)
			.FirstOrDefault();

		if (entry is null)
			return VpkAddonMetadata.Empty;

		try
		{
			var bytes = archive.Read(entry);
			return ParseAddonInfoText(DecodeText(bytes));
		}
		catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException)
		{
			return VpkAddonMetadata.Empty;
		}
	}

	private static string DecodeText(ReadOnlySpan<byte> bytes)
	{
		if (bytes.Length == 0)
			return string.Empty;

		// 剥离 UTF-8 BOM（EF BB BF）。
		if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
			bytes = bytes[3..];

		var text = Encoding.UTF8.GetString(bytes);
		if (text.Contains('\uFFFD', StringComparison.Ordinal))
			text = FallbackTextEncoding.GetString(bytes);
		return text;
	}

	private static VpkAddonMetadata ParseAddonInfoText(string text)
	{
		if (string.IsNullOrWhiteSpace(text))
			return VpkAddonMetadata.Empty;

		var pairs = ParseKeyValues(text);
		pairs.TryGetValue("addontitle", out var rawTitle);
		pairs.TryGetValue("addonauthor", out var rawAuthor);
		pairs.TryGetValue("addonauthorsteamid", out var rawSteamId);
		pairs.TryGetValue("addonversion", out var rawVersion);
		if (!pairs.TryGetValue("addonurl0", out var rawUrl) || string.IsNullOrWhiteSpace(rawUrl))
			pairs.TryGetValue("addonurl", out rawUrl);
		if (!pairs.TryGetValue("addondescription", out var rawDescription) || string.IsNullOrWhiteSpace(rawDescription))
			pairs.TryGetValue("addontagline", out rawDescription);

		var cleanedRawTitle = CleanSingleLine(rawTitle);
		var filteredTitle = FilterPlaceholder(cleanedRawTitle, TitlePlaceholders);
		var filteredAuthor = FilterPlaceholder(CleanSingleLine(rawAuthor), AuthorPlaceholders);
		var filteredSteamId = FilterPlaceholder(CleanSingleLine(rawSteamId), SteamIdPlaceholders);
		var filteredVersion = FilterPlaceholder(CleanSingleLine(rawVersion), VersionPlaceholders);
		var validatedUrl = SanitizeHttpUrl(rawUrl);
		var cleanedDescription = CleanMultiLineDescription(rawDescription);

		// 优先级 1：文件内自声明的 Steam Workshop URL（来自 addonURL0 或 addonDescription）。
		string? workshopId = null;
		var workshopEvidence = VpkWorkshopEvidenceKind.Unknown;
		string? sourceUrl = validatedUrl;
		var urlEvidence = validatedUrl is not null ? VpkWorkshopEvidenceKind.FileDeclared : VpkWorkshopEvidenceKind.Unknown;

		if (validatedUrl is not null)
		{
			var urlMatch = WorkshopUrlPattern.Match(validatedUrl);
			if (urlMatch.Success)
			{
				workshopId = urlMatch.Groups["id"].Value;
				workshopEvidence = VpkWorkshopEvidenceKind.FileDeclared;
			}
		}

		if (workshopId is null && !string.IsNullOrWhiteSpace(cleanedDescription))
		{
			var descMatch = WorkshopUrlPattern.Match(cleanedDescription);
			if (descMatch.Success)
			{
				workshopId = descMatch.Groups["id"].Value;
				workshopEvidence = VpkWorkshopEvidenceKind.FileDeclared;
				if (sourceUrl is null)
				{
					sourceUrl = $"https://steamcommunity.com/sharedfiles/filedetails/?id={workshopId}";
					urlEvidence = VpkWorkshopEvidenceKind.FileDeclared;
				}
			}
		}

		return new VpkAddonMetadata(
			AddonTitle: filteredTitle,
			RawAddonTitle: cleanedRawTitle,
			AddonAuthor: filteredAuthor,
			AddonAuthorSteamId: filteredSteamId,
			AddonVersion: filteredVersion,
			AddonUrl: validatedUrl,
			AddonDescription: cleanedDescription,
			WorkshopId: workshopId,
			WorkshopEvidence: workshopEvidence,
			CandidateWorkshopId: null,
			SourceUrl: sourceUrl,
			UrlEvidence: urlEvidence);
	}

	private static VpkAddonMetadata ApplyPathEvidence(
		VpkAddonMetadata metadata,
		string? vpkPath,
		string? originalContextPath)
	{
		var workshopId = metadata.WorkshopId;
		var workshopEvidence = metadata.WorkshopEvidence;
		var sourceUrl = metadata.SourceUrl;
		var urlEvidence = metadata.UrlEvidence;
		string? candidateWorkshopId = null;

		// 优先级 2：标准 Steam Workshop 目录结构（550/<id>/... 或 addons/workshop/<id>.vpk）。
		if (workshopId is null)
		{
			var pathId = TryExtractWorkshopIdFromPath(originalContextPath)
				?? TryExtractWorkshopIdFromPath(vpkPath);
			if (pathId is not null)
			{
				workshopId = pathId;
				workshopEvidence = VpkWorkshopEvidenceKind.WorkshopPath;
				if (sourceUrl is null)
				{
					sourceUrl = $"https://steamcommunity.com/sharedfiles/filedetails/?id={pathId}";
					urlEvidence = VpkWorkshopEvidenceKind.WorkshopPath;
				}
			}
		}

		// 优先级 3：孤立数字文件名 —— 仅记为未验证的候选 ID，绝不写入 WorkshopId 或 SourceUrl。
		if (workshopId is null)
		{
			candidateWorkshopId = TryExtractCandidateWorkshopIdFromFileName(originalContextPath)
				?? TryExtractCandidateWorkshopIdFromFileName(vpkPath);
			if (candidateWorkshopId is not null && workshopEvidence == VpkWorkshopEvidenceKind.Unknown)
				workshopEvidence = VpkWorkshopEvidenceKind.UnverifiedFilenameCandidate;
		}

		return metadata with
		{
			WorkshopId = workshopId,
			WorkshopEvidence = workshopEvidence,
			CandidateWorkshopId = candidateWorkshopId,
			SourceUrl = sourceUrl,
			UrlEvidence = urlEvidence,
		};
	}

	private static string? TryExtractWorkshopIdFromPath(string? rawPath)
	{
		if (string.IsNullOrWhiteSpace(rawPath))
			return null;

		var normalized = rawPath.Trim().Replace('\\', '/');
		var contentMatch = SteamWorkshopContentPathPattern.Match(normalized);
		if (contentMatch.Success)
			return contentMatch.Groups["id"].Value;

		var addonsMatch = AddonsWorkshopFilePattern.Match(normalized);
		if (addonsMatch.Success)
			return addonsMatch.Groups["id"].Value;

		return null;
	}

	private static string? TryExtractCandidateWorkshopIdFromFileName(string? rawPath)
	{
		if (string.IsNullOrWhiteSpace(rawPath))
			return null;

		var fileName = Path.GetFileName(rawPath.Trim());
		if (!fileName.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase))
			return null;

		var stem = fileName[..^4].Trim();
		// 不把 9～10 位当硬性条件，但排除前导 0 编号、过短局部序号（< 6 位）以及合法的 8 位日历日期（如 20261118.vpk）。
		if (stem.Length < 6 || stem[0] == '0')
			return null;
		foreach (var ch in stem)
		{
			if (!char.IsAsciiDigit(ch))
				return null;
		}

		if (stem.Length == 8 && IsPlausibleCalendarDate(stem))
			return null;

		return stem;
	}

	private static bool IsPlausibleCalendarDate(string eightDigits)
	{
		if (!int.TryParse(eightDigits.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year))
			return false;
		if (year is < 1998 or > 2099)
			return false;
		return DateOnly.TryParseExact(
			eightDigits,
			"yyyyMMdd",
			CultureInfo.InvariantCulture,
			DateTimeStyles.None,
			out _);
	}

	private static Dictionary<string, string> ParseKeyValues(string text)
	{
		var tokens = TokenizeKeyValues(text);
		var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		// Valve addoninfo.txt 的顶层通常是 "AddonInfo" { key "value" ... }，但也存在不带花括号直接平铺的变体。
		var index = 0;
		while (index < tokens.Count)
		{
			var token = tokens[index];
			if (token is "{" or "}")
			{
				index++;
				continue;
			}

			if (index + 1 < tokens.Count && tokens[index + 1] == "{")
			{
				// 节名（如 "AddonInfo"）后紧跟 '{'，进入节内部读取键值。
				index += 2;
				continue;
			}

			if (index + 1 < tokens.Count && tokens[index + 1] is not ("{" or "}"))
			{
				var key = token.Trim();
				var value = tokens[index + 1];
				if (key.Length > 0 && !result.ContainsKey(key))
					result[key] = value;
				index += 2;
				continue;
			}

			index++;
		}

		return result;
	}

	private static List<string> TokenizeKeyValues(string text)
	{
		var tokens = new List<string>();
		var length = text.Length;
		var i = 0;
		while (i < length)
		{
			var ch = text[i];
			if (char.IsWhiteSpace(ch))
			{
				i++;
				continue;
			}

			// 单行注释 //
			if (ch == '/' && i + 1 < length && text[i + 1] == '/')
			{
				i += 2;
				while (i < length && text[i] is not ('\n' or '\r'))
					i++;
				continue;
			}

			if (ch is '{' or '}')
			{
				tokens.Add(ch.ToString());
				i++;
				continue;
			}

			if (ch == '"')
			{
				i++;
				var builder = new StringBuilder();
				while (i < length)
				{
					var current = text[i];
					if (current == '\\' && i + 1 < length && text[i + 1] == '"')
					{
						builder.Append('"');
						i += 2;
						continue;
					}

					if (current == '"')
					{
						i++;
						break;
					}

					builder.Append(current);
					i++;
				}

				tokens.Add(builder.ToString());
				continue;
			}

			var start = i;
			while (i < length && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '"'))
			{
				if (text[i] == '/' && i + 1 < length && text[i + 1] == '/')
					break;
				i++;
			}

			if (i > start)
				tokens.Add(text[start..i]);
		}

		return tokens;
	}

	private static string? CleanSingleLine(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return null;

		var builder = new StringBuilder(value.Length);
		foreach (var ch in value)
		{
			if (ch is '\r' or '\n' or '\t')
				builder.Append(' ');
			else if (!char.IsControl(ch))
				builder.Append(ch);
		}

		var collapsed = Regex.Replace(builder.ToString().Trim(), @"\s{2,}", " ");
		return collapsed.Length == 0 ? null : collapsed;
	}

	private static string? CleanMultiLineDescription(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
			return null;

		var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
		var builder = new StringBuilder(Math.Min(normalized.Length, MaxDescriptionLength + 32));
		foreach (var ch in normalized)
		{
			if (ch is '\n' or '\t' || !char.IsControl(ch))
				builder.Append(ch);
		}

		var cleaned = builder.ToString().Trim();
		if (cleaned.Length == 0)
			return null;
		if (AuthorPlaceholders.Contains(cleaned) || TitlePlaceholders.Contains(cleaned))
			return null;
		if (cleaned.Length > MaxDescriptionLength)
			cleaned = cleaned[..MaxDescriptionLength].TrimEnd() + "…";
		return cleaned;
	}

	private static string? FilterPlaceholder(string? value, HashSet<string> placeholders)
	{
		if (string.IsNullOrWhiteSpace(value))
			return null;
		var trimmed = value.Trim();
		return placeholders.Contains(trimmed) ? null : trimmed;
	}
}
