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
	public static bool IsSupportedPath(string path) =>
		IsGlbPath(path) || path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) ||
		path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

	public static bool IsGlbPath(string path) => path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase);

	public static ISourceAssetArchive Open(string path)
	{
		if (IsGlbPath(path)) return GlbAssetArchive.Open(path);
		return path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) ? GmaArchive.Open(path) : VpkArchive.Open(path);
	}

	public static bool HasModel(ISourceAssetArchive archive)
		=> archive is GlbAssetArchive || archive.WithExtension("mdl").Any();

	/// <summary>读取同一套重定向输入，并保留来源的真实模型路径。</summary>
	public static (SourceCharacter Character, string ModelPath, string VertexPath, string IndexPath) ReadCharacter(
		ISourceAssetArchive archive, string archivePath, string? modelStem = null)
	{
		if (archive is GlbAssetArchive glb)
		{
			var stem = Path.GetFileNameWithoutExtension(archivePath);
			if (!string.IsNullOrWhiteSpace(modelStem)
				&& !stem.Contains(Path.GetFileNameWithoutExtension(modelStem), StringComparison.OrdinalIgnoreCase))
				throw new InvalidDataException($"GLB 只有一个活动场景，模型「{modelStem}」与文件名「{stem}」不匹配。");
			return (glb.Character, archivePath, string.Empty, string.Empty);
		}

		var files = SourceModelLocator.Resolve(archive, modelStem);
		return (SourceCharacter.Read(archive, files), files.Mdl.Path, files.Vvd.Path, files.Vtx.Path);
	}
}
