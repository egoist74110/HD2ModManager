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
		path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) ||
		path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

	public static ISourceAssetArchive Open(string path) =>
		path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase)
			? GmaArchive.Open(path)
			: VpkArchive.Open(path);
}
