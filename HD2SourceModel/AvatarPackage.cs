using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace HD2SourceModel;

/// <summary>Read only model and material data. Archive paths never become host filesystem paths.</summary>
internal sealed class AvatarPackage
{
	private const int MaxAsset = 256 << 20;
	private const long MaxPackage = 768L << 20;
	private readonly Dictionary<string, Func<byte[]>> files = new(StringComparer.OrdinalIgnoreCase);
	internal static bool IsModel(string path) => Path.GetExtension(path).ToLowerInvariant() is ".fbx" or ".vrm";
	internal static bool IsContainer(string path) => path.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase);
	private static bool Candidate(string path) => IsModel(path) || IsContainer(path);
	internal IEnumerable<string> Paths => files.Keys;
	internal byte[] Read(string path) => files[path]();

	internal static bool Contains(string path)
	{
		if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !File.Exists(path)) return false;
		try
		{
			using var zip = ZipFile.OpenRead(path);
			return zip.Entries.Any(e => Candidate(e.FullName) && !e.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal)) &&
				!zip.Entries.Any(e => e.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase) ||
					Path.GetExtension(e.Name).ToLowerInvariant() is ".pmx" or ".vpk" or ".gma");
		}
		catch (InvalidDataException) { return false; }
	}

	internal static AvatarAssetArchive Open(string path)
	{
		if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
		{
			using var zip = ZipFile.OpenRead(path);
			var package = new AvatarPackage();
			foreach (var entry in zip.Entries)
			{
				if (entry.Name.Length == 0 || entry.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal)) continue;
				package.Add(entry.FullName, () =>
				{
					using var stream = entry.Open();
					return ReadBytes(stream, entry.Length);
				});
			}
			return package.Import();
		}
		using var input = File.OpenRead(path);
		var bytes = ReadBytes(input, input.Length);
		return IsContainer(path) ? ReadUnity(bytes).Import() :
			AvatarAssetArchive.Import(Path.GetFileName(path), bytes, new AvatarPackage());
	}

	private AvatarAssetArchive Import()
	{
		var models = Paths.Where(IsModel).ToArray();
		// Some avatar packages contain both the authoring project and a self-contained VRM export.
		var vrms = models.Where(p => p.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase)).ToArray();
		var candidates = vrms.Length > 0 ? vrms : models.Length > 0 ? models : Paths.Where(IsContainer).ToArray();
		if (candidates.Length != 1)
			throw new InvalidDataException($"VRChat 包需包含一个可选定的人形模型，找到 {candidates.Length} 个：{string.Join("、", candidates)}");
		var model = candidates[0];
		return IsContainer(model) ? ReadUnity(Read(model)).Import() : AvatarAssetArchive.Import(model, Read(model), this);
	}

	private void Add(string name, Func<byte[]> read)
	{
		name = name.Replace('\\', '/');
		if (!files.TryAdd(name, read)) throw new InvalidDataException($"VRChat 包内路径重复：{name}");
	}

	private static byte[] ReadBytes(Stream input, long length)
	{
		if (length is < 0 or > MaxAsset) throw new InvalidDataException("VRChat 单项资源超过 256 MiB。");
		var bytes = new byte[(int)length];
		input.ReadExactly(bytes);
		return bytes;
	}

	private static AvatarPackage ReadUnity(byte[] bytes)
	{
		using var memory = new MemoryStream(bytes, writable: false);
		using var gzip = new GZipStream(memory, CompressionMode.Decompress);
		using var tar = new TarReader(gzip);
		var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
		long total = 0;
		int count = 0;
		while (tar.GetNextEntry() is { } entry)
		{
			if (++count > 65536 || entry.Length > MaxPackage - total)
				throw new InvalidDataException("Unity 包超过解包预算。");
			total += entry.Length;
			var key = entry.Name.TrimStart('.', '/');
			if (entry.DataStream is null || key.Split('/') is not [var guid, "pathname" or "asset" or "asset.meta"] ||
				!Guid.TryParseExact(guid, "N", out _)) continue;
			if (!entries.TryAdd(key, ReadBytes(entry.DataStream, entry.Length))) throw new InvalidDataException($"Unity 包 GUID 条目重复：{key}");
		}
		var package = new AvatarPackage();
		foreach (var (key, value) in entries.Where(p => p.Key.EndsWith("/pathname", StringComparison.Ordinal)))
		{
			string path = Encoding.UTF8.GetString(value).TrimEnd('\0', '\r', '\n');
			string prefix = key[..^"pathname".Length];
			if (entries.TryGetValue(prefix + "asset", out var asset)) package.Add(path, () => asset);
			if (entries.TryGetValue(prefix + "asset.meta", out var meta)) package.Add(path + ".meta", () => meta);
		}
		return package;
	}

	internal string? ResolveTexture(string reference, string model)
	{
		var requested = reference.Replace('\\', '/').Split('/');
		// Prefer the longest matching authored suffix, then the nearest file to the selected model.
		var directory = model.Split('/')[..^1];
		var matches = Paths.Where(p => Path.GetFileName(p).Equals(requested[^1], StringComparison.OrdinalIgnoreCase))
			.Select(p =>
			{
				var parts = p.Split('/');
				int suffix = parts.Reverse().Zip(requested.Reverse()).TakeWhile(x => x.First.Equals(x.Second, StringComparison.OrdinalIgnoreCase)).Count();
				int common = directory.Zip(parts).TakeWhile(x => x.First.Equals(x.Second, StringComparison.OrdinalIgnoreCase)).Count();
				return (Path: p, Suffix: suffix, Distance: directory.Length + parts.Length - 2 * common);
			}).OrderByDescending(x => x.Suffix).ThenBy(x => x.Distance).ToArray();
		if (matches.Length == 0) return null;
		if (matches.Length > 1 && matches[0].Suffix == matches[1].Suffix && matches[0].Distance == matches[1].Distance)
			throw new InvalidDataException($"VRChat 底色贴图有多个同等匹配：{reference}");
		return matches[0].Path;
	}
}
