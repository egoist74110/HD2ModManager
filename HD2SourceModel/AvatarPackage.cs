using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace HD2SourceModel;

/// <summary>Read only model and material data. Archive paths never become host filesystem paths.</summary>
internal sealed class AvatarPackage
{
	private const int MaxAsset = 256 << 20;
	private const long MaxPackage = 768L << 20;
	private const int MaxPathBytes = 4096;
	private sealed record Asset(Func<byte[]> Read, Func<Stream>? OpenContainer);
	private readonly Dictionary<string, Asset> files = new(StringComparer.OrdinalIgnoreCase);
	internal static bool IsModel(string path) => Path.GetExtension(path).ToLowerInvariant() is ".fbx" or ".vrm";
	internal static bool IsContainer(string path) => path.EndsWith(".unitypackage", StringComparison.OrdinalIgnoreCase);
	private static bool Candidate(string path) => IsModel(path) || IsContainer(path);
	// Unity assets reference each other by GUID, never by path.
	private readonly Dictionary<string, string> guids = new(StringComparer.OrdinalIgnoreCase);
	internal IEnumerable<string> Paths => files.Keys;
	internal string? PathOfGuid(string guid) => guids.GetValueOrDefault(guid);
	internal byte[] Read(string path) => files[path].Read();
	internal string? GuidOfPath(string path) =>
		guids.FirstOrDefault(pair => pair.Value.Equals(path, StringComparison.OrdinalIgnoreCase)).Key;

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

	internal static AvatarAssetArchive Open(string path, string? modelStem = null) =>
		Visit(path, (package, unity) => package.Import(modelStem, unity));

	/// <summary>Character models the user can pick from. Props are not listed.</summary>
	internal static IReadOnlyList<string> ListModels(string path) =>
		Visit(path, (package, unity) => package.Models(unity));

	private static T Visit<T>(string path, Func<AvatarPackage, bool, T> read)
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
				}, IsContainer(entry.FullName) ? entry.Open : null);
			}
			return read(package, false);
		}
		if (IsContainer(path)) return read(ReadUnity(() => File.OpenRead(path)), true);
		var loose = new AvatarPackage();
		loose.Add(Path.GetFileName(path), () =>
		{
			using var input = File.OpenRead(path);
			return ReadBytes(input, input.Length);
		});
		return read(loose, false);
	}

	private string[] Models(bool unity)
	{
		var models = Paths.Where(p => IsModel(p) || unity && SourceAssetArchive.IsGlbPath(p)).ToArray();
		// Some avatar packages contain both the authoring project and a self-contained VRM export.
		var vrms = models.Where(p => p.EndsWith(".vrm", StringComparison.OrdinalIgnoreCase)).ToArray();
		var candidates = vrms.Length > 0 ? vrms : models.Length > 0 ? models : Paths.Where(IsContainer).ToArray();
		if (candidates.Length == 1 && files[candidates[0]].OpenContainer is { } open) return ReadUnity(open).Models(unity: true);
		if (candidates.Length < 2) return candidates;
		// Avatar packages also ship furniture and held items as FBX. Keep them only if nothing looks like a character.
		var characters = candidates.Where(IsCharacter).ToArray();
		return (characters.Length > 0 ? characters : candidates).Order(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private bool IsCharacter(string path) => !path.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase) && !IsContainer(path)
		|| !IsContainer(path) && AvatarAssetArchive.LooksLikeCharacter(path, Read(path), this);

	private AvatarAssetArchive Import(string? modelStem, bool unity)
	{
		// A zip holding one Unity package: choose among the models inside it.
		if (!unity && !Paths.Any(IsModel) && Paths.Where(IsContainer).ToArray() is [var only] && files[only].OpenContainer is { } open)
			return ReadUnity(open).Import(modelStem, unity: true);
		var candidates = Models(unity);
		var chosen = candidates.Length > 1 && !string.IsNullOrWhiteSpace(modelStem)
			? candidates.Where(p => p.Equals(modelStem, StringComparison.OrdinalIgnoreCase) ||
				Path.GetFileNameWithoutExtension(p).Equals(modelStem, StringComparison.OrdinalIgnoreCase)).ToArray()
			: candidates;
		if (chosen.Length != 1)
			throw new InvalidDataException($"VRChat 包需包含一个可选定的人形模型，找到 {chosen.Length} 个：{string.Join("、", candidates)}");
		return AvatarAssetArchive.Import(chosen[0], Read(chosen[0]), this);
	}

	private void Add(string name, Func<byte[]> read, Func<Stream>? openContainer = null)
	{
		name = name.Replace('\\', '/');
		if (!files.TryAdd(name, new(read, openContainer))) throw new InvalidDataException($"VRChat 包内路径重复：{name}");
	}

	private static byte[] ReadBytes(Stream input, long length)
	{
		if (length is < 0 or > MaxAsset) throw new InvalidDataException("VRChat 单项资源超过 256 MiB。");
		var bytes = new byte[(int)length];
		input.ReadExactly(bytes);
		return bytes;
	}

	private static bool IsUnityResource(string path) => IsModel(path) || SourceAssetArchive.IsGlbPath(path) ||
		Path.GetExtension(path).ToLowerInvariant() is
			".meta" or ".mat" or ".prefab" or ".png" or ".jpg" or ".jpeg" or ".jpe" or ".tga" or ".bmp" or ".gif" or ".tif" or ".tiff" or
			".webp" or ".ico" or ".wbmp" or ".dds" or ".avif" or ".heic" or ".heif";

	internal static AvatarPackage ReadUnity(Func<Stream> open)
	{
		var paths = new Dictionary<string, string>(StringComparer.Ordinal);
		int count = 0;
		// Unity can put asset before pathname. The first pass indexes names without copying asset streams.
		using (var gzip = new GZipStream(open(), CompressionMode.Decompress))
		using (var tar = new TarReader(gzip))
		{
			while (tar.GetNextEntry() is { } entry)
			{
				if (++count > 65536) throw new InvalidDataException("Unity 包条目过多。");
				if (entry.DataStream is not { } stream || UnityKey(entry.Name) is not { Kind: "pathname" } key) continue;
				if (!paths.TryAdd(key.Guid, ReadUnityPath(stream)))
					throw new InvalidDataException($"Unity 包 GUID 条目重复：{entry.Name}");
			}
		}

		using var assets = new GZipStream(open(), CompressionMode.Decompress);
		using var payloads = new TarReader(assets);
		var package = new AvatarPackage();
		long total = 0;
		while (payloads.GetNextEntry() is { } entry)
		{
			if (entry.DataStream is not { } stream || UnityKey(entry.Name) is not { } key ||
				key.Kind == "pathname" || !paths.TryGetValue(key.Guid, out var path) || !IsUnityResource(path)) continue;
			if (entry.Length > MaxPackage - total)
				throw new InvalidDataException("Unity 包超过解包预算。");
			total += entry.Length;
			var bytesForEntry = ReadBytes(stream, entry.Length);
			package.Add(key.Kind == "asset.meta" ? path + ".meta" : path, () => bytesForEntry);
			if (key.Kind == "asset") package.guids[key.Guid] = path.Replace('\\', '/');
		}
		return package;
	}

	private static (string Guid, string Kind)? UnityKey(string name) =>
		name.TrimStart('.', '/').Split('/') is [var guid, var kind] &&
		kind is "pathname" or "asset" or "asset.meta" && Guid.TryParseExact(guid, "N", out _) ? (guid, kind) : null;

	private static string ReadUnityPath(Stream stream)
	{
		Span<byte> line = stackalloc byte[MaxPathBytes];
		int length = 0;
		int value;
		while ((value = stream.ReadByte()) is not (-1 or '\r' or '\n' or '\0'))
		{
			if (length == line.Length) throw new InvalidDataException("Unity 包 pathname 首行过长。");
			line[length++] = (byte)value;
		}
		var path = line[..length];
		if (path.StartsWith(Encoding.UTF8.Preamble)) path = path[Encoding.UTF8.Preamble.Length..];
		return Encoding.UTF8.GetString(path);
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
