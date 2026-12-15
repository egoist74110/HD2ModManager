using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HD2ModCore.Ias;

internal sealed record IasBootstrapLayout(string Prefix,
	IReadOnlyDictionary<string, ZipArchiveEntry> Native, IReadOnlyDictionary<string, ZipArchiveEntry> Mdl)
{
	internal static bool IsPatch(string name) => Regex.IsMatch(name, @"\.patch_[0-9]+\z", RegexOptions.IgnoreCase);

	internal IReadOnlyDictionary<string, ZipArchiveEntry> Select(bool useMdl)
	{
		if (!useMdl) return Native;
		if (!Mdl.Keys.Any(IsPatch)) throw new InvalidDataException("IAS 引导包缺少 MDL 变体。");
		var merged = new Dictionary<string, ZipArchiveEntry>(Native, StringComparer.OrdinalIgnoreCase);
		foreach (var (name, entry) in Mdl) merged[name] = entry;
		return merged;
	}

	internal static IasBootstrapLayout Read(ZipArchive archive)
	{
		var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in archive.Entries)
		{
			var name = entry.FullName.EndsWith('/') ? entry.FullName[..^1] : entry.FullName;
			if (!IasArchivePath.IsRelativePath(name) || !entries.TryAdd(name, entry) ||
				((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
				throw new InvalidDataException($"IAS 引导包路径不安全或重复：{entry.FullName}");
		}

		var prefix = ReadPrefix(entries.GetValueOrDefault("manifest.json"));
		if (entries.TryGetValue("MDL/manifest.json", out var variant) &&
			!string.Equals(prefix, ReadPrefix(variant), StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("IAS 引导包的 MDL 默认目录不匹配。");
		var native = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
		var mdl = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
		foreach (var (path, entry) in entries)
		{
			if (entry.FullName.EndsWith('/')) continue;
			var isMdl = path.StartsWith("MDL/", StringComparison.OrdinalIgnoreCase);
			var relative = isMdl ? path[4..] : path;
			if (relative.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)) continue;
			if (isMdl && !entries.ContainsKey(relative))
				throw new InvalidDataException($"IAS 引导包中的 MDL 资源没有基础版本：{path}");
			if (!relative.Equals(prefix + entry.Name, StringComparison.OrdinalIgnoreCase) ||
				entry.Name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"IAS 引导包包含默认目录之外的资源：{path}");
			(isMdl ? mdl : native).Add(entry.Name, entry);
		}
		if (!native.Keys.Any(IsPatch) || mdl.Keys.Any(name => !native.ContainsKey(name)))
			throw new InvalidDataException("IAS 引导包缺少基础补丁。");
		return new(prefix, native, mdl);
	}

	private static string ReadPrefix(ZipArchiveEntry? manifest)
	{
		if (manifest is null) return "";
		if (manifest.Length > 1024 * 1024) throw new InvalidDataException("IAS 引导包清单过大。");
		try
		{
			using var stream = manifest.Open();
			using var doc = JsonDocument.Parse(stream);
			var root = doc.RootElement;
			if (root.ValueKind == JsonValueKind.Object)
			{
				if (!root.TryGetProperty("Options", out var options)) return "";
				if (options.ValueKind == JsonValueKind.Array)
				{
					if (options.GetArrayLength() == 0) return "";
					if (options.GetArrayLength() == 1 && options[0].ValueKind == JsonValueKind.Object &&
						options[0].TryGetProperty("Default", out var enabled) && enabled.ValueKind == JsonValueKind.True &&
						options[0].TryGetProperty("Include", out var include) && include.ValueKind == JsonValueKind.Array &&
						include.GetArrayLength() == 1 && include[0].ValueKind == JsonValueKind.String &&
						include[0].GetString() is { } folder && !folder.Contains('/') && IasArchivePath.IsRelativePath(folder) &&
						!folder.Equals("MDL", StringComparison.OrdinalIgnoreCase)) return folder + "/";
				}
			}
			throw new InvalidDataException("IAS 引导包缺少唯一的默认目录。");
		}
		catch (JsonException e) { throw new InvalidDataException("IAS 引导包清单无效。", e); }
	}
}

internal static class IasArchivePath
{
	internal static bool IsRelativePath(string path)
	{
		foreach (var component in path.Split('/'))
		{
			if (component.Length == 0 || component.EndsWith('.') || component.EndsWith(' ') ||
				component.Any(character => character < ' ' || "<>:\"\\|?*".Contains(character)))
				return false;
			// Windows 会把带扩展名的设备名也解释为设备。
			var name = component.Split('.')[0].TrimEnd().ToUpperInvariant();
			if (name is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
				(name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) ||
					name.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".Contains(name[3])))
				return false;
		}
		return true;
	}
}
