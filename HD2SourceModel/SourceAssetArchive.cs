namespace HD2SourceModel;

/// <summary>Source 模型与材质读取所需的封包条目；偏移、分卷和压缩方式由来源处理。</summary>
public interface ISourceAssetEntry
{
	string Path { get; }
	string Extension { get; }
	string Directory { get; }
	string FileName { get; }
	long TotalLength { get; }
}

public interface ISourceAssetArchive : IDisposable
{
	IReadOnlyCollection<ISourceAssetEntry> Entries { get; }
	ISourceAssetEntry? Find(string path);
	IEnumerable<ISourceAssetEntry> WithExtension(string extension);
	bool TryRead(ISourceAssetEntry entry, out byte[] data);
	byte[] Read(ISourceAssetEntry entry);
}

public static class SourceAssetArchive
{
	public static string DescribeSourceFormat(string path)
	{
		var name = path.ToLowerInvariant();
		if (name.EndsWith(".vpk", StringComparison.Ordinal)) return "求生 VPK";
		if (name.EndsWith(".gma", StringComparison.Ordinal)) return "GMod";
		if (name.EndsWith(".pmx.zip", StringComparison.Ordinal)) return "PMX";
		if (IsBlendPath(path)) return "Blender";
		if (name.EndsWith(".glb", StringComparison.Ordinal)) return "GLB";
		if (name.EndsWith(".fbx", StringComparison.Ordinal)) return "FBX";
		if (name.EndsWith(".vrm", StringComparison.Ordinal)) return "VRM";
		if (name.EndsWith(".unitypackage", StringComparison.Ordinal)) return "Unity 包";
		if (name.EndsWith(".zip", StringComparison.Ordinal) && File.Exists(path))
		{
			try
			{
				using var zip = System.IO.Compression.ZipFile.OpenRead(path);
				return zip.Entries.Any(entry => entry.FullName.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase)) ? "PMX" : "VRChat";
			}
			catch (Exception error) when (error is IOException or InvalidDataException) { }
		}
		return "源模型";
	}

	/// <summary>Find the add-on root indicated by a relative autorun script path.</summary>
	public static string? GetLooseGmodRoot(string relativePath) => GmodAddonArchive.GetRoot(relativePath);

	/// <summary>List registered player models with all three model files present.</summary>
	public static IReadOnlyList<GmodModelChoice> GetGmodPlayerModels(string path)
	{
		using ISourceAssetArchive archive = Directory.Exists(path) ? new GmodAddonArchive(path) : GmaArchive.Open(path);
		return GmodPlayerModel.Available(archive);
	}

	public static bool IsSupportedPath(string path) =>
		HasSourceExtension(path) || PmxAssetArchive.ContainsModel(path) || AvatarPackage.Contains(path);

	public static bool HasSourceExtension(string path) =>
		IsBlendPath(path) || IsGlbPath(path) || AvatarPackage.IsModel(path) || AvatarPackage.IsContainer(path) || path.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase) ||
		path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) ||
		path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

	public static bool IsBlendPath(string path) => path.EndsWith(".blend", StringComparison.OrdinalIgnoreCase);

	public static bool IsGlbPath(string path) => path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase);

	public static bool IsEmbeddedCharacterPath(string path) => IsBlendPath(path) || IsGlbPath(path) ||
		AvatarPackage.IsModel(path) || AvatarPackage.IsContainer(path) || path.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase) ||
		PmxAssetArchive.ContainsModel(path) || AvatarPackage.Contains(path);

	public static EmbeddedCharacterArchive OpenEmbeddedCharacter(string path, string? modelStem = null, bool iasVariants = false,
		CancellationToken cancellationToken = default, IProgress<string>? progress = null) =>
		IsBlendPath(path) ? BlenderProject.Open(path, cancellationToken, progress) : IsGlbPath(path) ? GlbAssetArchive.Open(path) : AvatarPackage.IsModel(path) || AvatarPackage.IsContainer(path) || AvatarPackage.Contains(path)
			? AvatarPackage.Open(path, modelStem) : PmxAssetArchive.Open(path, modelStem, iasVariants);

	public static IReadOnlyList<string> ListPmxModels(string path) =>
		AvatarPackage.Contains(path) ? [] : PmxAssetArchive.ListModels(path);

	/// <summary>Character models inside a Unity package or VRChat ZIP; empty for other sources.</summary>
	public static IReadOnlyList<string> ListAvatarModels(string path) =>
		AvatarPackage.IsContainer(path) || AvatarPackage.Contains(path) ? AvatarPackage.ListModels(path) : [];

	public static ISourceAssetArchive Open(string path)
	{
		if (Directory.Exists(path)) return new GmodAddonArchive(path);
		if (IsEmbeddedCharacterPath(path)) return OpenEmbeddedCharacter(path);
		return path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) ? GmaArchive.Open(path) : VpkArchive.Open(path);
	}

	public static bool HasModel(ISourceAssetArchive archive)
		=> archive is EmbeddedCharacterArchive || archive.WithExtension("mdl").Any();

	/// <summary>读取同一套重定向输入，并保留来源的真实模型路径。</summary>
	public static (SourceCharacter Character, string ModelPath, string VertexPath, string IndexPath) ReadCharacter(
		ISourceAssetArchive archive, string archivePath, string? modelStem = null)
	{
		if (archive is EmbeddedCharacterArchive embedded)
		{
			var modelPath = embedded switch { PmxAssetArchive pmx => pmx.ModelPath, AvatarAssetArchive avatar => avatar.ModelPath, _ => archivePath };
			var stem = Path.GetFileNameWithoutExtension(modelPath);
			if (!string.IsNullOrWhiteSpace(modelStem)
				&& !stem.Contains(Path.GetFileNameWithoutExtension(modelStem), StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"来源包只有一个角色，模型「{modelStem}」与文件名「{stem}」不匹配。");
			return (embedded.Character, modelPath, string.Empty, string.Empty);
		}

		var files = SourceModelLocator.Resolve(archive, modelStem);
		return (SourceCharacter.Read(archive, files), files.Mdl.Path, files.Vvd.Path, files.Vtx.Path);
	}
}
