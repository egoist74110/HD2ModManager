using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HD2ModCore.Domain;
using HD2SourceModel;

namespace HD2ModCore.Infrastructure;

/// <summary>
/// <c>.hd2modmanager-provenance.json</c> 与 <c>CREDITS.txt</c> 的底层安全读写工具。
/// <para>
/// 库内 Mod 文件默认带有 <see cref="FileAttributes.ReadOnly"/> 属性；写入时统一采用
/// 「写临时文件 → 清理旧目标只读属性 → 原子覆盖 → 按目录原保护状态恢复只读」，避免触发 <see cref="UnauthorizedAccessException"/>。
/// </para>
/// </summary>
public static class ModProvenanceFile
{
	public const string FileName = ".hd2modmanager-provenance.json";
	public const string CreditsFileName = "CREDITS.txt";
	private const long MaxBytes = 8 * 1024 * 1024;

	private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

	internal static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
	{
		WriteIndented = true,
		PropertyNameCaseInsensitive = true,
		AllowTrailingCommas = true,
		ReadCommentHandling = JsonCommentHandling.Skip,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
	};

	public static string GetPath(string modDirectory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
		return Path.Combine(modDirectory, FileName);
	}

	public static ModProvenanceDocument? TryRead(string modDirectory)
	{
		if (string.IsNullOrWhiteSpace(modDirectory))
			return null;
		return TryReadFile(GetPath(modDirectory));
	}

	public static ModProvenanceDocument? TryReadFile(string filePath)
	{
		if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
			return null;

		try
		{
			var info = new FileInfo(filePath);
			if (info.Length is <= 0 or > MaxBytes)
				return null;

			var json = File.ReadAllText(filePath, Encoding.UTF8);
			return TryParse(json);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}
	}

	public static ModProvenanceDocument? TryParse(string? json)
	{
		if (string.IsNullOrWhiteSpace(json))
			return null;

		try
		{
			var parsed = JsonSerializer.Deserialize<ModProvenanceDocument>(json, SerializerOptions);
			if (parsed is null)
				return null;
			return SanitizeDocument(parsed);
		}
		catch (JsonException)
		{
			return null;
		}
	}

	public static string Serialize(ModProvenanceDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);
		var sanitized = SanitizeDocument(document);
		return JsonSerializer.Serialize(sanitized, SerializerOptions) + Environment.NewLine;
	}

	public static string? TryWrite(string modDirectory, ModProvenanceDocument document)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
		ArgumentNullException.ThrowIfNull(document);

		if (!Directory.Exists(modDirectory))
			return $"目标目录不存在：{modDirectory}";

		var targetPath = GetPath(modDirectory);
		var tempPath = Path.Combine(modDirectory, $".hd2modmanager-provenance.{Guid.NewGuid():N}.tmp");
		var restoreReadOnly = ShouldKeepReadOnly(modDirectory, targetPath);

		try
		{
			var json = Serialize(document);
			File.WriteAllText(tempPath, json, Utf8NoBom);
			VpkPayloadSwap.ClearReadOnly(targetPath);
			File.Move(tempPath, targetPath, overwrite: true);
			if (restoreReadOnly)
				VpkPayloadSwap.MarkReadOnly(targetPath);
			return null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return exception.Message;
		}
		finally
		{
			if (File.Exists(tempPath))
			{
				try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
			}
		}
	}

	public static string? TryWriteCredits(string outputDirectory, string? creditsText)
	{
		if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrWhiteSpace(creditsText))
			return null;
		if (!Directory.Exists(outputDirectory))
			return $"输出目录不存在：{outputDirectory}";

		var targetPath = Path.Combine(outputDirectory, CreditsFileName);
		var tempPath = Path.Combine(outputDirectory, $".credits.{Guid.NewGuid():N}.tmp");
		var restoreReadOnly = VpkPayloadSwap.ClearReadOnlyForWrite(targetPath);

		try
		{
			File.WriteAllText(tempPath, creditsText, Utf8NoBom);
			File.Move(tempPath, targetPath, overwrite: true);
			if (restoreReadOnly)
				VpkPayloadSwap.MarkReadOnly(targetPath);
			return null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return exception.Message;
		}
		finally
		{
			if (File.Exists(tempPath))
			{
				try { File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
			}
		}
	}

	private static bool ShouldKeepReadOnly(string modDirectory, string targetPath)
	{
		try
		{
			if (File.Exists(targetPath) && (File.GetAttributes(targetPath) & FileAttributes.ReadOnly) != 0)
				return true;

			foreach (var file in Directory.EnumerateFiles(modDirectory, "*", SearchOption.TopDirectoryOnly))
			{
				if (string.Equals(file, targetPath, StringComparison.OrdinalIgnoreCase))
					continue;
				if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
					return true;
				break;
			}
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }

		return false;
	}

	private static ModProvenanceDocument SanitizeDocument(ModProvenanceDocument document)
	{
		var schema = string.IsNullOrWhiteSpace(document.Schema) ? ModProvenanceSchema.Current : document.Schema.Trim();
		var sources = (document.Sources ?? Array.Empty<ProvenanceSourceRecord>())
			.Where(source => source is not null && !string.IsNullOrWhiteSpace(source.SourceId))
			.Select(SanitizeSource)
			.ToArray();
		var steps = (document.Steps ?? Array.Empty<ProvenanceStepRecord>())
			.Where(step => step is not null && !string.IsNullOrWhiteSpace(step.Operation))
			.Select((step, idx) => step with
			{
				StepIndex = idx + 1,
				ToolName = string.IsNullOrWhiteSpace(step.ToolName) ? ModProvenanceService.DefaultToolName : step.ToolName.Trim(),
				Contributor = ModProvenanceService.NormalizeNickname(step.Contributor),
				ActiveSourceIds = (step.ActiveSourceIds ?? Array.Empty<string>())
					.Where(id => !string.IsNullOrWhiteSpace(id))
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.ToArray(),
				RunCount = Math.Max(1, step.RunCount),
			})
			.ToArray();

		return new ModProvenanceDocument(
			schema,
			document.UpdatedUtc == default ? DateTimeOffset.UtcNow : document.UpdatedUtc,
			sources,
			steps);
	}

	private static ProvenanceSourceRecord SanitizeSource(ProvenanceSourceRecord source)
	{
		var safeUrl = VpkAddonMetadataReader.SanitizeHttpUrl(source.SourceUrl);
		var participation = string.Equals(source.Participation, ModProvenanceParticipation.Historical, StringComparison.OrdinalIgnoreCase)
			? ModProvenanceParticipation.Historical
			: ModProvenanceParticipation.Active;
		// 若已有确认的 WorkshopId，则不保留候选未验证字段，避免双重显示。
		var candidateId = !string.IsNullOrWhiteSpace(source.WorkshopId) ? null : NullIfWhiteSpace(source.CandidateWorkshopId);
		return source with
		{
			SourceId = source.SourceId.Trim(),
			Participation = participation,
			DeactivatedUtc = participation == ModProvenanceParticipation.Historical ? source.DeactivatedUtc : null,
			DeactivatedReason = participation == ModProvenanceParticipation.Historical ? NullIfWhiteSpace(source.DeactivatedReason) : null,
			SourceGame = NullIfWhiteSpace(source.SourceGame) ?? ModProvenanceGame.Unknown,
			SourceKind = NullIfWhiteSpace(source.SourceKind) ?? ModProvenanceSourceKind.Unknown,
			Role = NullIfWhiteSpace(source.Role) ?? ModProvenanceRole.Mixed,
			OriginalFileName = NullIfWhiteSpace(source.OriginalFileName) is { } fileName ? Path.GetFileName(fileName) : null,
			Sha256 = NullIfWhiteSpace(source.Sha256)?.ToLowerInvariant(),
			OriginalTitle = NullIfWhiteSpace(source.OriginalTitle),
			TitleEvidence = NullIfWhiteSpace(source.TitleEvidence) ?? ModProvenanceEvidence.Unknown,
			OriginalAuthor = NullIfWhiteSpace(source.OriginalAuthor),
			AuthorRole = NullIfWhiteSpace(source.AuthorRole) ?? ModProvenanceAuthorRole.Unknown,
			AuthorSteamId = NullIfWhiteSpace(source.AuthorSteamId),
			AuthorEvidence = NullIfWhiteSpace(source.AuthorEvidence) ?? ModProvenanceEvidence.Unknown,
			OriginalVersion = NullIfWhiteSpace(source.OriginalVersion),
			Platform = NullIfWhiteSpace(source.Platform),
			WorkshopId = NullIfWhiteSpace(source.WorkshopId),
			WorkshopEvidence = NullIfWhiteSpace(source.WorkshopEvidence) ?? ModProvenanceEvidence.Unknown,
			CandidateWorkshopId = candidateId,
			SourceUrl = safeUrl,
			UrlEvidence = safeUrl is null ? ModProvenanceEvidence.Unknown : (NullIfWhiteSpace(source.UrlEvidence) ?? ModProvenanceEvidence.Unknown),
			LicenseNotes = NullIfWhiteSpace(source.LicenseNotes),
			FirstSeenUtc = source.FirstSeenUtc == default ? DateTimeOffset.UtcNow : source.FirstSeenUtc,
		};
	}

	private static string? NullIfWhiteSpace(string? text)
		=> string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>
/// 待提取的 VPK 源文件描述（支持携带解压摊平前的原始路径以保留 Workshop 目录线索）。
/// </summary>
public sealed record VpkProvenanceInput(
	string VpkPath,
	string Role = ModProvenanceRole.Mixed,
	string? OriginalContextPath = null);

/// <summary>
/// 多节点导出时单个选项节点的溯源条目。
/// </summary>
public sealed record ExportNodeProvenanceSummary(
	string DisplayPath,
	ModProvenanceDocument Document);

/// <summary>
/// Mod 来源信息自动追踪核心服务：提取、惰性补全、多来源非破坏性合并、有效来源动态对账、转换记录折叠及 <c>CREDITS.txt</c> 格式化。
/// <para>
/// 设计铁律：严禁读取 <see cref="Environment.UserName"/> 或本机用户目录路径；导出与只读查询路径严禁回写修改库内磁盘文件。
/// </para>
/// </summary>
public static class ModProvenanceService
{
	public const string DefaultToolName = "HD2ModManager";
	public const int MaxContributorNicknameLength = 64;

	private static string? _contributorNickname;
	private static string _toolVersion = ResolveDefaultToolVersion();

	/// <summary>
	/// 可选的转换者自定义昵称（由设置页或 CLI 配置同步；默认 <c>null</c> 表示只记录工具自动转换）。
	/// </summary>
	public static string? ContributorNickname
	{
		get => _contributorNickname;
		set => _contributorNickname = NormalizeNickname(value);
	}

	/// <summary>当前运行的工具版本号。</summary>
	public static string ToolVersion
	{
		get => _toolVersion;
		set => _toolVersion = string.IsNullOrWhiteSpace(value) ? ResolveDefaultToolVersion() : value.Trim();
	}

	/// <summary>
	/// 若传入的是文件或 <c>sectional/</c>、<c>vpk2patch/</c>、<c>Overwrite/</c> 子目录路径，向上归一到所属 Mod 节点根目录。
	/// </summary>
	public static string ResolveOwningModDirectory(string pathOrDirectory)
	{
		if (string.IsNullOrWhiteSpace(pathOrDirectory))
			return string.Empty;

		var current = File.Exists(pathOrDirectory)
			? (Path.GetDirectoryName(Path.GetFullPath(pathOrDirectory)) ?? pathOrDirectory)
			: Path.GetFullPath(pathOrDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

		var leaf = Path.GetFileName(current);
		if (string.Equals(leaf, ModNodePayloadLayout.VpkPatchDirectoryName, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(leaf, ModNodePayloadLayout.LegacyVpkPatchDirectoryName, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(leaf, ModNodePayloadLayout.OverwriteDirectoryName, StringComparison.OrdinalIgnoreCase))
		{
			var parent = Directory.GetParent(current)?.FullName;
			if (!string.IsNullOrWhiteSpace(parent))
				return parent;
		}

		return current;
	}

	public static string? SanitizeHttpUrl(string? rawUrl)
		=> VpkAddonMetadataReader.SanitizeHttpUrl(rawUrl);

	public static string? NormalizeNickname(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
			return null;

		var builder = new StringBuilder(Math.Min(raw.Length, MaxContributorNicknameLength));
		foreach (var ch in raw.Trim())
		{
			if (char.IsControl(ch))
				continue;
			builder.Append(ch);
			if (builder.Length >= MaxContributorNicknameLength)
				break;
		}

		var cleaned = builder.ToString().Trim();
		return cleaned.Length == 0 ? null : cleaned;
	}

	/// <summary>
	/// 从一批 L4D2 <c>.vpk</c> 文件提取离线来源记录。
	/// </summary>
	public static async ValueTask<IReadOnlyList<ProvenanceSourceRecord>> ExtractFromVpkFilesAsync(
		IEnumerable<VpkProvenanceInput> inputs,
		DateTimeOffset? seenUtc = null,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(inputs);
		var now = seenUtc ?? DateTimeOffset.UtcNow;
		var extracted = new List<ProvenanceSourceRecord>();

		foreach (var input in inputs)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (string.IsNullOrWhiteSpace(input.VpkPath) || !File.Exists(input.VpkPath))
				continue;

			var record = await ExtractSingleVpkAsync(input.VpkPath, input.Role, input.OriginalContextPath, now, cancellationToken)
				.ConfigureAwait(false);
			if (record is not null)
				extracted.Add(record);
		}

		return MergeSources(Array.Empty<ProvenanceSourceRecord>(), extracted);
	}

	public static async ValueTask<ProvenanceSourceRecord?> ExtractSingleVpkAsync(
		string vpkPath,
		string role = ModProvenanceRole.Mixed,
		string? originalContextPath = null,
		DateTimeOffset? seenUtc = null,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(vpkPath) || !File.Exists(vpkPath))
			return null;

		var now = seenUtc ?? DateTimeOffset.UtcNow;
		string sha256;
		long byteLength;
		try
		{
			var info = new FileInfo(vpkPath);
			byteLength = info.Length;
			await using var stream = new FileStream(vpkPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
			var hashBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
			sha256 = Convert.ToHexString(hashBytes).ToLowerInvariant();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return null;
		}

		var metadata = VpkAddonMetadataReader.TryReadFromFile(vpkPath, originalContextPath);
		var fileName = Path.GetFileName(!string.IsNullOrWhiteSpace(originalContextPath) ? originalContextPath : vpkPath);
		if (string.IsNullOrWhiteSpace(fileName))
			fileName = Path.GetFileName(vpkPath);

		var workshopEvidence = MapEvidence(metadata.WorkshopEvidence);
		var urlEvidence = MapEvidence(metadata.UrlEvidence);
		var hasWorkshop = !string.IsNullOrWhiteSpace(metadata.WorkshopId);

		return new ProvenanceSourceRecord(
			SourceId: "sha256:" + sha256,
			Participation: ModProvenanceParticipation.Active,
			DeactivatedUtc: null,
			DeactivatedReason: null,
			SourceGame: ModProvenanceGame.L4d2,
			SourceKind: ModProvenanceSourceKind.L4d2Vpk,
			Role: string.IsNullOrWhiteSpace(role) ? ModProvenanceRole.Mixed : role,
			OriginalFileName: fileName,
			ByteLength: byteLength,
			Sha256: sha256,
			OriginalTitle: metadata.AddonTitle,
			TitleEvidence: metadata.AddonTitle is not null ? ModProvenanceEvidence.FileDeclared : ModProvenanceEvidence.Unknown,
			OriginalAuthor: metadata.AddonAuthor,
			AuthorRole: metadata.AddonAuthor is not null ? ModProvenanceAuthorRole.AuthorDeclared : ModProvenanceAuthorRole.Unknown,
			AuthorSteamId: metadata.AddonAuthorSteamId,
			AuthorEvidence: metadata.AddonAuthor is not null ? ModProvenanceEvidence.FileDeclared : ModProvenanceEvidence.Unknown,
			OriginalVersion: metadata.AddonVersion,
			Platform: hasWorkshop ? "steam_workshop" : null,
			WorkshopId: metadata.WorkshopId,
			WorkshopEvidence: workshopEvidence,
			CandidateWorkshopId: hasWorkshop ? null : metadata.CandidateWorkshopId,
			SourceUrl: metadata.SourceUrl,
			UrlEvidence: urlEvidence,
			LicenseNotes: metadata.AddonDescription,
			FirstSeenUtc: now);
	}

	/// <summary>
	/// 只读读取或内存惰性补全（<b>绝不写磁盘</b>，供双导出器与 CLI 查询安全调用）。
	/// </summary>
	public static async ValueTask<(ModProvenanceDocument? Document, bool FromDisk)> ReadOrBackfillInMemoryAsync(
		string modDirectory,
		string? modsRootDirectory = null,
		CancellationToken cancellationToken = default)
	{
		if (string.IsNullOrWhiteSpace(modDirectory) || !Directory.Exists(modDirectory))
			return (null, false);

		var existing = ModProvenanceFile.TryRead(modDirectory);
		if (existing is not null)
			return (existing, true);

		// 1. 历史 VPK Mod：根目录上存在 *.vpk 原件。
		var vpkFiles = EnumerateTopLevelVpks(modDirectory);
		var report = VpkConversionReport.TryRead(modDirectory);
		if (vpkFiles.Count > 0)
		{
			var inputs = vpkFiles
				.Select(path => new VpkProvenanceInput(path, InferVpkRoleFromReport(path, report)))
				.ToList();

			// 旧库未归拢家族：若本目录是模型且同命名空间兄弟目录提供了材质，一并纳入当前有效来源。
			if (!string.IsNullOrWhiteSpace(modsRootDirectory)
				&& Directory.Exists(modsRootDirectory)
				&& report?.IdNamespace is { Length: > 0 } idNamespace)
			{
				foreach (var siblingVpk in FindContributingSiblingVpks(modsRootDirectory, modDirectory, idNamespace, report))
					inputs.Add(new VpkProvenanceInput(siblingVpk, ModProvenanceRole.Material));
			}

			var sources = await ExtractFromVpkFilesAsync(inputs, cancellationToken: cancellationToken).ConfigureAwait(false);
			var steps = new List<ProvenanceStepRecord>();
			if (report is not null || ModNodePayloadLayout.TryGetExistingVpkPatchDirectory(modDirectory) is not null)
			{
				var timestamp = TryGetReportTimestampUtc(modDirectory) ?? DateTimeOffset.UtcNow;
				steps.Add(new ProvenanceStepRecord(
					StepIndex: 1,
					Operation: ModProvenanceOperation.L4d2VpkImport,
					ToolName: DefaultToolName,
					ToolVersion: null,
					Contributor: null,
					Summary: $"从 {sources.Count} 个 L4D2 VPK 来源转换（按历史文件自动恢复记录）",
					ActiveSourceIds: sources.Select(source => source.SourceId).ToArray(),
					FirstExecutedUtc: timestamp,
					LastExecutedUtc: timestamp,
					RunCount: 1));
			}

			var doc = new ModProvenanceDocument(ModProvenanceSchema.Current, DateTimeOffset.UtcNow, sources, steps);
			return (doc, false);
		}

		// 2. 只有 vpk2patch.json 但根上已无 .vpk 原件的历史转换产物：从报告文件名恢复最低限度线索。
		if (report is not null && (report.Patches.Count > 0 || report.Queue.Count > 0))
		{
			var timestamp = TryGetReportTimestampUtc(modDirectory) ?? DateTimeOffset.UtcNow;
			var names = report.Patches
				.Select(patch => patch.Name)
				.Concat(report.Queue.Select(Path.GetFileName))
				.Where(name => !string.IsNullOrWhiteSpace(name))
				.Select(name => Path.GetFileName(name!))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToArray();

			var sources = new List<ProvenanceSourceRecord>();
			foreach (var fileName in names)
			{
				var meta = VpkAddonMetadataReader.ParseAddonInfoBytes(ReadOnlySpan<byte>.Empty, fileName);
				var role = InferVpkRoleFromReport(fileName, report);
				sources.Add(new ProvenanceSourceRecord(
					SourceId: $"vpkname:{fileName.ToLowerInvariant()}",
					Participation: ModProvenanceParticipation.Active,
					SourceGame: ModProvenanceGame.L4d2,
					SourceKind: ModProvenanceSourceKind.L4d2Vpk,
					Role: role,
					OriginalFileName: fileName,
					WorkshopId: meta.WorkshopId,
					WorkshopEvidence: MapEvidence(meta.WorkshopEvidence),
					CandidateWorkshopId: meta.CandidateWorkshopId,
					SourceUrl: meta.SourceUrl,
					UrlEvidence: MapEvidence(meta.UrlEvidence),
					FirstSeenUtc: timestamp));
			}

			var steps = new[]
			{
				new ProvenanceStepRecord(
					StepIndex: 1,
					Operation: ModProvenanceOperation.L4d2VpkImport,
					ToolName: DefaultToolName,
					ToolVersion: null,
					Contributor: null,
					Summary: "从历史 vpk2patch.json 转换报告恢复来源记录",
					ActiveSourceIds: sources.Select(source => source.SourceId).ToArray(),
					FirstExecutedUtc: timestamp,
					LastExecutedUtc: timestamp,
					RunCount: 1),
			};
			return (new ModProvenanceDocument(ModProvenanceSchema.Current, DateTimeOffset.UtcNow, sources, steps), false);
		}

		// 3. 历史 Sectional 拆件模组（含 sectional-source.json）。
		var sectionalSource = await SectionalSourceFile.TryReadAsync(modDirectory, cancellationToken).ConfigureAwait(false);
		if (sectionalSource is not null)
		{
			var mergedSources = new List<ProvenanceSourceRecord>();
			if (!string.IsNullOrWhiteSpace(modsRootDirectory) && Directory.Exists(modsRootDirectory))
			{
				foreach (var entry in sectionalSource.Sources)
				{
					if (string.IsNullOrWhiteSpace(entry.RelativePath))
						continue;
					var candidateDir = Path.IsPathRooted(entry.RelativePath)
						? entry.RelativePath
						: Path.Combine(modsRootDirectory, entry.RelativePath);
					if (!Directory.Exists(candidateDir) || PathsEqual(candidateDir, modDirectory))
						continue;
					var (parentDoc, _) = await ReadOrBackfillInMemoryAsync(candidateDir, modsRootDirectory, cancellationToken).ConfigureAwait(false);
					if (parentDoc is not null)
						mergedSources = MergeSources(mergedSources, parentDoc.ActiveSources).ToList();
				}
			}

			var steps = new[]
			{
				new ProvenanceStepRecord(
					StepIndex: 1,
					Operation: ModProvenanceOperation.LegacyToSectional,
					ToolName: DefaultToolName,
					ToolVersion: null,
					Contributor: null,
					Summary: $"从 {sectionalSource.Sources.Count} 个来源条目转换为 Sectional 分件模组",
					ActiveSourceIds: mergedSources.Select(source => source.SourceId).ToArray(),
					FirstExecutedUtc: sectionalSource.GeneratedUtc,
					LastExecutedUtc: sectionalSource.GeneratedUtc,
					RunCount: 1),
			};
			return (new ModProvenanceDocument(ModProvenanceSchema.Current, DateTimeOffset.UtcNow, mergedSources, steps), false);
		}

		return (null, false);
	}

	/// <summary>
	/// 读取节点的溯源信息；若为可补全的历史存量转换 Mod 且磁盘尚无溯源文件，则原子落盘保存。
	/// （仅在详情页按需查看或写流程前调用，不在启动或导出时调用。）
	/// </summary>
	public static async ValueTask<ModProvenanceDocument?> EnsurePersistedAsync(
		string modDirectory,
		string? modsRootDirectory = null,
		CancellationToken cancellationToken = default)
	{
		var (document, fromDisk) = await ReadOrBackfillInMemoryAsync(modDirectory, modsRootDirectory, cancellationToken).ConfigureAwait(false);
		if (document is not null && !fromDisk)
			ModProvenanceFile.TryWrite(modDirectory, document);
		return document;
	}

	/// <summary>
	/// 非破坏性合并两组来源记录：同源去重、未知空值绝不覆盖已知值、高证据等级优先于低证据等级。
	/// </summary>
	public static IReadOnlyList<ProvenanceSourceRecord> MergeSources(
		IEnumerable<ProvenanceSourceRecord> existing,
		IEnumerable<ProvenanceSourceRecord> incoming,
		bool preferIncomingSameWeight = false)
	{
		ArgumentNullException.ThrowIfNull(existing);
		ArgumentNullException.ThrowIfNull(incoming);

		var list = existing.Select(item => item).ToList();
		foreach (var candidate in incoming)
		{
			if (candidate is null || string.IsNullOrWhiteSpace(candidate.SourceId))
				continue;

			var matchIndex = FindMatchingSourceIndex(list, candidate);
			if (matchIndex < 0)
			{
				list.Add(candidate);
				continue;
			}

			list[matchIndex] = MergeSingleSource(list[matchIndex], candidate, preferIncomingSameWeight);
		}

		return list;
	}

	/// <summary>
	/// 非破坏性合并两份完整溯源文档（用于同源更新、多 Include 导入及就地替换守卫）。
	/// </summary>
	public static ModProvenanceDocument MergeDocuments(
		ModProvenanceDocument? existing,
		ModProvenanceDocument? incoming,
		bool preferIncomingSameWeight = false)
	{
		if (existing is null && incoming is null)
			return ModProvenanceDocument.Empty;
		if (existing is null)
			return incoming!;
		if (incoming is null)
			return existing;

		var mergedSources = MergeSources(existing.Sources, incoming.Sources, preferIncomingSameWeight);
		var steps = new List<ProvenanceStepRecord>(existing.Steps);
		foreach (var step in incoming.Steps)
		{
			var duplicate = steps.Any(prev =>
				string.Equals(prev.Operation, step.Operation, StringComparison.OrdinalIgnoreCase)
				&& prev.FirstExecutedUtc == step.FirstExecutedUtc
				&& string.Equals(prev.Summary, step.Summary, StringComparison.Ordinal));
			if (!duplicate)
			{
				steps.Add(step with { StepIndex = steps.Count + 1 });
			}
		}

		return new ModProvenanceDocument(
			ModProvenanceSchema.Current,
			DateTimeOffset.UtcNow,
			mergedSources,
			steps);
	}

	/// <summary>
	/// 对账当前有效来源与历史来源：命中当前有效集合的标为 <c>active</c>；满足降级谓词且不在当前集合中的标为 <c>historical</c>。
	/// </summary>
	public static IReadOnlyList<ProvenanceSourceRecord> ReconcileActiveSources(
		IReadOnlyList<ProvenanceSourceRecord> existingSources,
		IReadOnlyList<ProvenanceSourceRecord> currentActiveSources,
		Func<ProvenanceSourceRecord, bool> shouldDeactivateWhenMissing,
		string deactivatedReason,
		DateTimeOffset? nowUtc = null)
	{
		ArgumentNullException.ThrowIfNull(existingSources);
		ArgumentNullException.ThrowIfNull(currentActiveSources);
		ArgumentNullException.ThrowIfNull(shouldDeactivateWhenMissing);

		var now = nowUtc ?? DateTimeOffset.UtcNow;
		var activeNormalized = currentActiveSources
			.Select(source => source with
			{
				Participation = ModProvenanceParticipation.Active,
				DeactivatedUtc = null,
				DeactivatedReason = null,
			})
			.ToArray();

		var merged = MergeSources(existingSources, activeNormalized, preferIncomingSameWeight: true).ToList();
		for (var i = 0; i < merged.Count; i++)
		{
			var item = merged[i];
			var isCurrentlyActive = FindMatchingSourceIndex(activeNormalized, item) >= 0;
			if (isCurrentlyActive)
			{
				merged[i] = item with
				{
					Participation = ModProvenanceParticipation.Active,
					DeactivatedUtc = null,
					DeactivatedReason = null,
				};
			}
			else if (shouldDeactivateWhenMissing(item) && item.IsActive)
			{
				merged[i] = item with
				{
					Participation = ModProvenanceParticipation.Historical,
					DeactivatedUtc = item.DeactivatedUtc ?? now,
					DeactivatedReason = string.IsNullOrWhiteSpace(item.DeactivatedReason) ? deactivatedReason : item.DeactivatedReason,
				};
			}
		}

		return merged;
	}

	/// <summary>
	/// 记录一步转换/派生历史，或按规则折叠连续的同源重构建。
	/// </summary>
	public static IReadOnlyList<ProvenanceStepRecord> AppendOrFoldStep(
		IReadOnlyList<ProvenanceStepRecord> existingSteps,
		string operation,
		string? summary,
		IReadOnlyList<string> activeSourceIds,
		DateTimeOffset? executedUtc = null,
		bool isInitialAutoBuildAfterImport = false)
	{
		ArgumentNullException.ThrowIfNull(existingSteps);
		ArgumentException.ThrowIfNullOrWhiteSpace(operation);

		var now = executedUtc ?? DateTimeOffset.UtcNow;
		var normalizedActiveIds = activeSourceIds
			.Where(id => !string.IsNullOrWhiteSpace(id))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
			.ToArray();
		var contributor = NormalizeNickname(ContributorNickname);
		var steps = new List<ProvenanceStepRecord>(existingSteps);

		if (steps.Count > 0)
		{
			var last = steps[^1];
			var sameSources = SameSourceIdSet(last.ActiveSourceIds, normalizedActiveIds);

			// 刚完成首次导入或拆件装配后的紧随自动首轮构建：就地刷新首条记录的时间与版本，不额外叠出一条重构建噪声。
			if (isInitialAutoBuildAfterImport
				&& sameSources
				&& string.Equals(operation, ModProvenanceOperation.VpkRebuild, StringComparison.OrdinalIgnoreCase)
				&& string.Equals(last.Operation, ModProvenanceOperation.L4d2VpkImport, StringComparison.OrdinalIgnoreCase)
				&& last.RunCount == 1)
			{
				steps[^1] = last with
				{
					ToolVersion = ToolVersion,
					Contributor = contributor ?? last.Contributor,
					LastExecutedUtc = now,
				};
				return steps;
			}

			// 连续重复执行重构建（且当前有效来源集合未发生增删变化）：就地累加计数。
			if (ModProvenanceOperation.IsRepeatableRebuild(operation)
				&& string.Equals(last.Operation, operation, StringComparison.OrdinalIgnoreCase)
				&& sameSources)
			{
				steps[^1] = last with
				{
					ToolVersion = ToolVersion,
					Contributor = contributor ?? last.Contributor,
					Summary = string.IsNullOrWhiteSpace(summary) ? last.Summary : summary,
					LastExecutedUtc = now,
					RunCount = Math.Max(1, last.RunCount) + 1,
				};
				return steps;
			}
		}

		steps.Add(new ProvenanceStepRecord(
			StepIndex: steps.Count + 1,
			Operation: operation,
			ToolName: DefaultToolName,
			ToolVersion: ToolVersion,
			Contributor: contributor,
			Summary: summary,
			ActiveSourceIds: normalizedActiveIds,
			FirstExecutedUtc: now,
			LastExecutedUtc: now,
			RunCount: 1));
		return steps;
	}

	/// <summary>
	/// 从单个或多个上游目录继承有效来源记录，追加一步派生步骤，并写入目标目录（可选同步写出 <c>CREDITS.txt</c>）。
	/// 若所有上游均无任何来源且非跨游戏源，也会忠实记录本次管理器转换步骤（除非要求仅在已有上游溯源时写出）。
	/// </summary>
	public static async ValueTask<ModProvenanceDocument?> InheritAndWriteDerivedAsync(
		IReadOnlyList<string> parentDirectories,
		string outputDirectory,
		string operation,
		string summary,
		string? outputDisplayName = null,
		string? modsRootDirectory = null,
		bool writeCreditsFile = false,
		bool onlyWriteWhenParentsHaveProvenance = false,
		CancellationToken cancellationToken = default)
	{
		ArgumentNullException.ThrowIfNull(parentDirectories);
		ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
		ArgumentException.ThrowIfNullOrWhiteSpace(operation);

		var activeSources = new List<ProvenanceSourceRecord>();
		var inheritedSteps = new List<ProvenanceStepRecord>();
		var anyParentProvenance = false;

		foreach (var parentDir in parentDirectories.Where(dir => !string.IsNullOrWhiteSpace(dir)).Distinct(StringComparer.OrdinalIgnoreCase))
		{
			if (!Directory.Exists(parentDir))
				continue;
			var (parentDoc, _) = await ReadOrBackfillInMemoryAsync(parentDir, modsRootDirectory, cancellationToken).ConfigureAwait(false);
			if (parentDoc is null || !parentDoc.HasExportableAttribution)
				continue;

			anyParentProvenance = true;
			var inheritedActive = parentDoc.ActiveSources
				.Select(MarkInheritedIfNeeded)
				.ToArray();
			activeSources = MergeSources(activeSources, inheritedActive).ToList();

			if (parentDirectories.Count == 1 && inheritedSteps.Count == 0)
			{
				inheritedSteps.AddRange(parentDoc.Steps);
			}
		}

		if (onlyWriteWhenParentsHaveProvenance && !anyParentProvenance)
			return null;

		var existingOutput = ModProvenanceFile.TryRead(outputDirectory);
		var baseSources = existingOutput is not null
			? MergeSources(existingOutput.ActiveSources, activeSources)
			: activeSources;
		var baseSteps = existingOutput is not null && existingOutput.Steps.Count > 0
			? existingOutput.Steps
			: inheritedSteps;

		var now = DateTimeOffset.UtcNow;
		var updatedSteps = AppendOrFoldStep(
			baseSteps,
			operation,
			summary,
			baseSources.Where(source => source.IsActive).Select(source => source.SourceId).ToArray(),
			now);
		var document = new ModProvenanceDocument(
			ModProvenanceSchema.Current,
			now,
			baseSources,
			updatedSteps);

		ModProvenanceFile.TryWrite(outputDirectory, document);
		if (writeCreditsFile && document.HasExportableAttribution)
		{
			var displayName = string.IsNullOrWhiteSpace(outputDisplayName)
				? Path.GetFileName(outputDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
				: outputDisplayName!;
			var credits = FormatCreditsText(displayName, document);
			ModProvenanceFile.TryWriteCredits(outputDirectory, credits);
		}

		return document;
	}

	/// <summary>
	/// 生成人类可读的 <c>CREDITS.txt</c> 文本；当整棵导出树既无任何 <c>active</c> 来源也无任何转换记录时返回 <c>null</c>。
	/// </summary>
	public static string? FormatCreditsText(
		string rootDisplayName,
		ModProvenanceDocument? rootDocument,
		IReadOnlyList<ExportNodeProvenanceSummary>? optionSummaries = null,
		DateTimeOffset? exportedUtc = null)
	{
		var optionsWithContent = (optionSummaries ?? Array.Empty<ExportNodeProvenanceSummary>())
			.Where(item => item.Document.HasExportableAttribution)
			.ToArray();
		var rootHasContent = rootDocument?.HasExportableAttribution == true;
		if (!rootHasContent && optionsWithContent.Length == 0)
			return null;

		var now = (exportedUtc ?? DateTimeOffset.UtcNow).ToUniversalTime();
		var builder = new StringBuilder(1024);
		builder.AppendLine("========================================================================");
		builder.AppendLine("Mod 来源与转换署名说明 (Generated by HD2ModManager)");
		builder.AppendLine("========================================================================");
		builder.AppendLine($"当前导出名称：{(string.IsNullOrWhiteSpace(rootDisplayName) ? "未命名 Mod" : rootDisplayName.Trim())}");
		builder.AppendLine($"导出时间 (UTC)：{now:yyyy-MM-dd HH:mm:ss}");
		builder.AppendLine();

		var rootActiveSources = rootDocument?.ActiveSources ?? Array.Empty<ProvenanceSourceRecord>();
		builder.AppendLine("[原始作品来源（当前产物实际包含）]");
		if (rootActiveSources.Count == 0)
		{
			builder.AppendLine("（主体未检测到可识别的外部原始来源信息，或仅经过本地补丁处理）");
		}
		else
		{
			AppendSourceList(builder, rootActiveSources);
		}

		var rootSourceIdSet = rootActiveSources
			.Select(source => source.SourceId)
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		// 子选项独立来源分段展示（若子选项的有效来源完全包含在主体来源中，则不重复刷屏）。
		var distinctOptionBlocks = optionsWithContent
			.Where(opt => opt.Document.ActiveSources.Any(source => !rootSourceIdSet.Contains(source.SourceId)))
			.ToArray();
		if (distinctOptionBlocks.Length > 0)
		{
			builder.AppendLine();
			builder.AppendLine("[子选项包含的额外原始来源]");
			foreach (var opt in distinctOptionBlocks)
			{
				builder.AppendLine($"* 选项：{opt.DisplayPath}");
				var extraSources = opt.Document.ActiveSources
					.Where(source => !rootSourceIdSet.Contains(source.SourceId))
					.ToArray();
				AppendSourceList(builder, extraSources, indent: "  ");
			}
		}

		var steps = rootDocument?.Steps ?? Array.Empty<ProvenanceStepRecord>();
		if (steps.Count == 0 && optionsWithContent.Length > 0)
			steps = optionsWithContent[0].Document.Steps;

		if (steps.Count > 0)
		{
			builder.AppendLine();
			builder.AppendLine("[转换与派生记录]");
			for (var i = 0; i < steps.Count; i++)
			{
				var step = steps[i];
				var date = step.LastExecutedUtc.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
				var title = !string.IsNullOrWhiteSpace(step.Summary)
					? step.Summary!
					: ModProvenanceOperation.DisplayName(step.Operation);
				var toolPart = string.IsNullOrWhiteSpace(step.ToolVersion)
					? step.ToolName
					: $"{step.ToolName} {step.ToolVersion}";
				var actorPart = string.IsNullOrWhiteSpace(step.Contributor)
					? $"{toolPart} 自动转换"
					: $"{toolPart}，操作者：{step.Contributor}";
				var countSuffix = step.RunCount > 1 ? $"，连续执行 ×{step.RunCount}" : string.Empty;
				builder.AppendLine($"{i + 1}. [{date}] {title}（{actorPart}{countSuffix}）");
			}
		}

		builder.AppendLine();
		builder.AppendLine("[权利与分享提示]");
		builder.AppendLine("本文件由 HD2ModManager 自动生成，用于保留原始创作者署名与转换来源链。");
		builder.AppendLine("模型转换、骨骼重定向、材质适配与重打包不会改变原始作品的权利归属。");
		builder.AppendLine("自动附带本署名说明不代表原作者已授权公开再分发；分享前请确认并遵守原作者的授权条款。");
		builder.AppendLine("========================================================================");
		return builder.ToString();
	}

	private static void AppendSourceList(StringBuilder builder, IReadOnlyList<ProvenanceSourceRecord> sources, string indent = "")
	{
		for (var i = 0; i < sources.Count; i++)
		{
			var source = sources[i];
			var roleTag = ModProvenanceRole.DisplayName(source.Role);
			builder.AppendLine($"{indent}{i + 1}. {source.DisplayTitle} [{roleTag}]");
			builder.AppendLine($"{indent}   - 来源游戏：{ModProvenanceGame.DisplayName(source.SourceGame)}");

			if (!string.IsNullOrWhiteSpace(source.OriginalAuthor))
			{
				var evidence = ModProvenanceEvidence.DescribeShort(source.AuthorEvidence);
				var suffix = string.IsNullOrWhiteSpace(evidence) ? string.Empty : $"（来源：{evidence}）";
				builder.AppendLine($"{indent}   - 原作者 / 发布者：{source.OriginalAuthor}{suffix}");
			}
			else
			{
				builder.AppendLine($"{indent}   - 原作者 / 发布者：未知");
			}

			if (!string.IsNullOrWhiteSpace(source.SourceUrl))
			{
				var evidence = ModProvenanceEvidence.DescribeShort(source.UrlEvidence);
				var suffix = string.IsNullOrWhiteSpace(evidence) ? string.Empty : $"（来源：{evidence}）";
				builder.AppendLine($"{indent}   - 原始作品链接：{source.SourceUrl}{suffix}");
			}
			else if (!string.IsNullOrWhiteSpace(source.CandidateWorkshopId))
			{
				builder.AppendLine($"{indent}   - 原始作品链接：未知（文件名含未验证候选 ID：{source.CandidateWorkshopId}，未经核实）");
			}
			else
			{
				builder.AppendLine($"{indent}   - 原始作品链接：未知");
			}

			if (!string.IsNullOrWhiteSpace(source.OriginalVersion))
				builder.AppendLine($"{indent}   - 原始版本：{source.OriginalVersion}");

			if (!string.IsNullOrWhiteSpace(source.OriginalFileName) || !string.IsNullOrWhiteSpace(source.Sha256))
			{
				var filePart = string.IsNullOrWhiteSpace(source.OriginalFileName) ? "未知文件名" : source.OriginalFileName;
				var hashPart = !string.IsNullOrWhiteSpace(source.Sha256) && source.Sha256.Length >= 12
					? $" (SHA-256 前 12 位: {source.Sha256[..12]})"
					: string.Empty;
				builder.AppendLine($"{indent}   - 原始文件：{filePart}{hashPart}");
			}

			if (!string.IsNullOrWhiteSpace(source.LicenseNotes))
			{
				var excerpt = CollapseExcerpt(source.LicenseNotes!, 240);
				if (!string.IsNullOrWhiteSpace(excerpt))
					builder.AppendLine($"{indent}   - 原作说明摘录：{excerpt}");
			}
		}
	}

	private static string CollapseExcerpt(string text, int maxLength)
	{
		var singleLine = string.Join(" / ", text
			.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
		if (singleLine.Length <= maxLength)
			return singleLine;
		return singleLine[..maxLength].TrimEnd() + "…";
	}

	private static ProvenanceSourceRecord MarkInheritedIfNeeded(ProvenanceSourceRecord source)
		=> source with
		{
			Participation = ModProvenanceParticipation.Active,
			DeactivatedUtc = null,
			DeactivatedReason = null,
		};

	private static int FindMatchingSourceIndex(IReadOnlyList<ProvenanceSourceRecord> list, ProvenanceSourceRecord candidate)
	{
		for (var i = 0; i < list.Count; i++)
		{
			if (AreSameSource(list[i], candidate))
				return i;
		}

		return -1;
	}

	public static bool AreSameSource(ProvenanceSourceRecord left, ProvenanceSourceRecord right)
	{
		if (!string.IsNullOrWhiteSpace(left.Sha256) && !string.IsNullOrWhiteSpace(right.Sha256))
			return string.Equals(left.Sha256, right.Sha256, StringComparison.OrdinalIgnoreCase);

		if (string.Equals(left.SourceId, right.SourceId, StringComparison.OrdinalIgnoreCase))
			return true;

		if (!string.IsNullOrWhiteSpace(left.OriginalFileName)
			&& !string.IsNullOrWhiteSpace(right.OriginalFileName)
			&& string.Equals(left.SourceKind, right.SourceKind, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(left.OriginalFileName, right.OriginalFileName, StringComparison.OrdinalIgnoreCase))
		{
			if (left.ByteLength is null || right.ByteLength is null || left.ByteLength == right.ByteLength)
				return true;
		}

		return false;
	}

	private static ProvenanceSourceRecord MergeSingleSource(
		ProvenanceSourceRecord existing,
		ProvenanceSourceRecord incoming,
		bool preferIncomingSameWeight)
	{
		var (title, titleEv) = PickBetterField(existing.OriginalTitle, existing.TitleEvidence, incoming.OriginalTitle, incoming.TitleEvidence, preferIncomingSameWeight);
		var (author, authorEv) = PickBetterField(existing.OriginalAuthor, existing.AuthorEvidence, incoming.OriginalAuthor, incoming.AuthorEvidence, preferIncomingSameWeight);
		var authorRole = string.Equals(author, incoming.OriginalAuthor, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(incoming.AuthorRole) && incoming.AuthorRole != ModProvenanceAuthorRole.Unknown
			? incoming.AuthorRole
			: (!string.IsNullOrWhiteSpace(existing.AuthorRole) && existing.AuthorRole != ModProvenanceAuthorRole.Unknown ? existing.AuthorRole : incoming.AuthorRole);
		var (workshopId, workshopEv) = PickBetterField(existing.WorkshopId, existing.WorkshopEvidence, incoming.WorkshopId, incoming.WorkshopEvidence, preferIncomingSameWeight);
		var (sourceUrl, urlEv) = PickBetterField(existing.SourceUrl, existing.UrlEvidence, incoming.SourceUrl, incoming.UrlEvidence, preferIncomingSameWeight);

		var candidateWorkshopId = !string.IsNullOrWhiteSpace(workshopId)
			? null
			: FirstNonEmpty(existing.CandidateWorkshopId, incoming.CandidateWorkshopId);
		if (string.IsNullOrWhiteSpace(workshopId) && !string.IsNullOrWhiteSpace(candidateWorkshopId))
			workshopEv = ModProvenanceEvidence.UnverifiedFilenameCandidate;

		var sha256 = FirstNonEmpty(incoming.Sha256, existing.Sha256);
		var sourceId = !string.IsNullOrWhiteSpace(sha256)
			? "sha256:" + sha256.ToLowerInvariant()
			: FirstNonEmpty(existing.SourceId, incoming.SourceId)!;

		var role = PickRole(existing.Role, incoming.Role);
		var firstSeen = existing.FirstSeenUtc == default
			? incoming.FirstSeenUtc
			: (incoming.FirstSeenUtc != default && incoming.FirstSeenUtc < existing.FirstSeenUtc ? incoming.FirstSeenUtc : existing.FirstSeenUtc);

		var participation = incoming.IsActive ? ModProvenanceParticipation.Active : existing.Participation;

		return new ProvenanceSourceRecord(
			SourceId: sourceId,
			Participation: participation,
			DeactivatedUtc: participation == ModProvenanceParticipation.Active ? null : existing.DeactivatedUtc,
			DeactivatedReason: participation == ModProvenanceParticipation.Active ? null : existing.DeactivatedReason,
			SourceGame: existing.SourceGame != ModProvenanceGame.Unknown ? existing.SourceGame : incoming.SourceGame,
			SourceKind: existing.SourceKind != ModProvenanceSourceKind.Unknown ? existing.SourceKind : incoming.SourceKind,
			Role: role,
			OriginalFileName: FirstNonEmpty(existing.OriginalFileName, incoming.OriginalFileName),
			ByteLength: incoming.ByteLength ?? existing.ByteLength,
			Sha256: sha256,
			OriginalTitle: title,
			TitleEvidence: titleEv,
			OriginalAuthor: author,
			AuthorRole: authorRole,
			AuthorSteamId: FirstNonEmpty(existing.AuthorSteamId, incoming.AuthorSteamId),
			AuthorEvidence: authorEv,
			OriginalVersion: FirstNonEmpty(incoming.OriginalVersion, existing.OriginalVersion),
			Platform: !string.IsNullOrWhiteSpace(workshopId) ? "steam_workshop" : FirstNonEmpty(existing.Platform, incoming.Platform),
			WorkshopId: workshopId,
			WorkshopEvidence: workshopEv,
			CandidateWorkshopId: candidateWorkshopId,
			SourceUrl: sourceUrl,
			UrlEvidence: urlEv,
			LicenseNotes: PickLongerOrExisting(existing.LicenseNotes, incoming.LicenseNotes),
			FirstSeenUtc: firstSeen == default ? DateTimeOffset.UtcNow : firstSeen);
	}

	private static (string? Value, string Evidence) PickBetterField(
		string? existingValue,
		string? existingEvidence,
		string? incomingValue,
		string? incomingEvidence,
		bool preferIncomingSameWeight)
	{
		var hasExisting = !string.IsNullOrWhiteSpace(existingValue);
		var hasIncoming = !string.IsNullOrWhiteSpace(incomingValue);
		if (!hasExisting && !hasIncoming)
			return (null, ModProvenanceEvidence.Unknown);
		if (!hasIncoming)
			return (existingValue!.Trim(), existingEvidence ?? ModProvenanceEvidence.Unknown);
		if (!hasExisting)
			return (incomingValue!.Trim(), incomingEvidence ?? ModProvenanceEvidence.Unknown);

		var existingWeight = ModProvenanceEvidence.WeightOf(existingEvidence);
		var incomingWeight = ModProvenanceEvidence.WeightOf(incomingEvidence);
		if (incomingWeight > existingWeight || (incomingWeight == existingWeight && preferIncomingSameWeight))
			return (incomingValue!.Trim(), incomingEvidence ?? ModProvenanceEvidence.Unknown);

		return (existingValue!.Trim(), existingEvidence ?? ModProvenanceEvidence.Unknown);
	}

	private static string PickRole(string? existingRole, string? incomingRole)
	{
		if (string.IsNullOrWhiteSpace(incomingRole) || incomingRole == ModProvenanceRole.Mixed)
			return string.IsNullOrWhiteSpace(existingRole) ? ModProvenanceRole.Mixed : existingRole;
		if (string.IsNullOrWhiteSpace(existingRole) || existingRole == ModProvenanceRole.Mixed)
			return incomingRole;
		return incomingRole;
	}

	private static string? PickLongerOrExisting(string? existing, string? incoming)
	{
		if (string.IsNullOrWhiteSpace(incoming))
			return string.IsNullOrWhiteSpace(existing) ? null : existing.Trim();
		if (string.IsNullOrWhiteSpace(existing))
			return incoming.Trim();
		return incoming.Trim().Length > existing.Trim().Length ? incoming.Trim() : existing.Trim();
	}

	private static string? FirstNonEmpty(string? first, string? second)
		=> !string.IsNullOrWhiteSpace(first) ? first.Trim() : (!string.IsNullOrWhiteSpace(second) ? second.Trim() : null);

	private static bool SameSourceIdSet(IReadOnlyList<string> left, IReadOnlyList<string> right)
	{
		if (left.Count != right.Count)
			return false;
		var set = new HashSet<string>(left, StringComparer.OrdinalIgnoreCase);
		return right.All(set.Contains);
	}

	private static string MapEvidence(VpkWorkshopEvidenceKind kind)
		=> kind switch
		{
			VpkWorkshopEvidenceKind.FileDeclared => ModProvenanceEvidence.FileDeclared,
			VpkWorkshopEvidenceKind.WorkshopPath => ModProvenanceEvidence.WorkshopPath,
			VpkWorkshopEvidenceKind.UnverifiedFilenameCandidate => ModProvenanceEvidence.UnverifiedFilenameCandidate,
			_ => ModProvenanceEvidence.Unknown,
		};

	internal static string InferVpkRoleFromReport(string vpkPathOrName, VpkConversionReport? report)
	{
		var fileName = Path.GetFileName(vpkPathOrName);
		var patch = report?.FindPatch(fileName);
		if (patch is not null)
		{
			if (patch.UnitCount > 0 || string.Equals(patch.Kind, "model", StringComparison.OrdinalIgnoreCase))
				return ModProvenanceRole.Model;
			if (patch.MaterialCount > 0 || string.Equals(patch.Kind, "material", StringComparison.OrdinalIgnoreCase))
				return ModProvenanceRole.Material;
		}

		// 若存在于根上但未出现在转换报告 patches[] 中，大概率是组件开关包。
		if (report is not null && report.Patches.Count > 0)
			return ModProvenanceRole.ComponentSwitch;

		return ModProvenanceRole.Mixed;
	}

	internal static IReadOnlyList<string> FindContributingSiblingVpks(
		string modsRootDirectory,
		string ownDirectory,
		string idNamespace,
		VpkConversionReport? freshOrCurrentReport)
	{
		if (string.IsNullOrWhiteSpace(modsRootDirectory) || !Directory.Exists(modsRootDirectory))
			return Array.Empty<string>();

		var siblings = new List<string>();
		foreach (var directory in Directory.EnumerateDirectories(modsRootDirectory))
		{
			if (PathsEqual(directory, ownDirectory))
				continue;
			var siblingReport = VpkConversionReport.TryRead(directory);
			if (siblingReport is null || !string.Equals(siblingReport.IdNamespace, idNamespace, StringComparison.Ordinal))
				continue;
			foreach (var vpk in EnumerateTopLevelVpks(directory))
			{
				var patch = freshOrCurrentReport?.FindPatch(Path.GetFileName(vpk))
					?? siblingReport.FindPatch(Path.GetFileName(vpk));
				if (patch is null || patch.MaterialCount > 0 || patch.TextureCount > 0)
					siblings.Add(vpk);
			}
		}

		return siblings;
	}

	internal static IReadOnlyList<string> EnumerateTopLevelVpks(string directory)
	{
		if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
			return Array.Empty<string>();

		try
		{
			return Directory.EnumerateFiles(directory, "*.vpk", SearchOption.TopDirectoryOnly)
				.Where(path => !IsVpkVolume(path))
				.OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
				.ToArray();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return Array.Empty<string>();
		}
	}

	private static bool IsVpkVolume(string path)
	{
		var stem = Path.GetFileNameWithoutExtension(path);
		return stem.Length > 4
			&& stem[^4] == '_'
			&& stem[^3..].All(char.IsAsciiDigit);
	}

	private static DateTimeOffset? TryGetReportTimestampUtc(string modDirectory)
	{
		try
		{
			var reportPath = VpkConversionReport.GetPath(modDirectory);
			if (File.Exists(reportPath))
				return new DateTimeOffset(File.GetLastWriteTimeUtc(reportPath), TimeSpan.Zero);
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }

		return null;
	}

	private static bool PathsEqual(string left, string right)
	{
		try
		{
			var a = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			var b = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
		}
		catch (Exception)
		{
			return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
		}
	}

	private static string ResolveDefaultToolVersion()
	{
		var raw = Assembly.GetEntryAssembly()
			?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
			?.InformationalVersion
			?? typeof(ModProvenanceService).Assembly.GetName().Version?.ToString();
		if (string.IsNullOrWhiteSpace(raw))
			return "1.5.19";

		var plus = raw.IndexOf('+');
		return plus > 0 ? raw[..plus] : raw;
	}
}
