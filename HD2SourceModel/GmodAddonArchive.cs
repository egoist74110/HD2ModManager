namespace HD2SourceModel;

/// <summary>Read an unpacked GMod add-on with paths relative to its own root.</summary>
internal sealed class GmodAddonArchive : ISourceAssetArchive
{
	private const string Autorun = "lua/autorun/";
	private static readonly EnumerationOptions Files = new() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
	private readonly Dictionary<string, ISourceAssetEntry> entries = new(StringComparer.OrdinalIgnoreCase);

	private sealed record Entry(string Path, string Extension, string Directory, string FileName,
		long TotalLength, string DiskPath) : ISourceAssetEntry;

	public GmodAddonArchive(string root)
	{
		if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
			throw new InvalidDataException($"GMod 插件目录不能是链接：{root}");
		foreach (var file in Directory.EnumerateFiles(root, "*", Files))
		{
			var path = Path.GetRelativePath(root, file).Replace('\\', '/');
			var extension = Path.GetExtension(path).ToLowerInvariant();
			if (!IsAutorunScript(path) &&
				!(path.StartsWith("models/", StringComparison.OrdinalIgnoreCase) && extension is ".mdl" or ".vvd" or ".vtx" or ".phy") &&
				!(path.StartsWith("materials/", StringComparison.OrdinalIgnoreCase) && extension is ".vmt" or ".vtf")) continue;
			var entry = new Entry(path, extension[1..], path[..path.LastIndexOf('/')],
				Path.GetFileNameWithoutExtension(path), new FileInfo(file).Length, file);
			if (!entries.TryAdd(path, entry)) throw new InvalidDataException($"GMod 插件内路径重复：{path}");
		}
	}

	internal static bool IsAutorunScript(string path) => path.StartsWith(Autorun, StringComparison.OrdinalIgnoreCase) &&
		path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase);

	internal static string? GetRoot(string relativePath)
	{
		var path = relativePath.Replace('\\', '/');
		if (!path.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) return null;
		var offset = ("/" + path).IndexOf("/" + Autorun, StringComparison.OrdinalIgnoreCase);
		return offset < 0 ? null : path[..offset].TrimEnd('/');
	}

	public IReadOnlyCollection<ISourceAssetEntry> Entries => entries.Values;
	public ISourceAssetEntry? Find(string path) => entries.GetValueOrDefault(path.Replace('\\', '/').TrimStart('/'));
	public IEnumerable<ISourceAssetEntry> WithExtension(string extension) => Entries.Where(entry =>
		entry.Extension.Equals(extension.TrimStart('.'), StringComparison.OrdinalIgnoreCase));

	public bool TryRead(ISourceAssetEntry entry, out byte[] data)
	{
		data = [];
		if (entry is not Entry file || !ReferenceEquals(Find(file.Path), file) || file.TotalLength > Array.MaxLength ||
			!File.Exists(file.DiskPath) || (File.GetAttributes(file.DiskPath) & FileAttributes.ReparsePoint) != 0) return false;
		using var stream = File.OpenRead(file.DiskPath);
		if (stream.Length != file.TotalLength) return false;
		data = new byte[(int)file.TotalLength];
		stream.ReadExactly(data);
		return true;
	}

	public byte[] Read(ISourceAssetEntry entry) => TryRead(entry, out var data)
		? data : throw new InvalidDataException($"无法读取 GMod 插件资产：{entry.Path}");

	public void Dispose() { }
}
