using System.IO.Compression;
using HD2ModCore.Ias;
using HD2SourceModel;

namespace HD2ModCore.Infrastructure;

/// <summary>Discovers PMX models and supplies a ZIP for the existing PMX reader.</summary>
public sealed class PmxSourcePackage : IDisposable
{
	private readonly string? _workspace;
	public string ZipPath { get; }
	public IReadOnlyList<string> Models { get; }

	private PmxSourcePackage(string zipPath, IReadOnlyList<string> models, string? workspace = null)
		=> (ZipPath, Models, _workspace) = (zipPath, models, workspace);

	public static bool IsLooseModel(string path) => PmxAssetArchive.IsModel(path.Replace('\\', '/'));

	internal static string[] FindLooseModels(IEnumerable<string> names)
	{
		var entries = names.ToArray();
		if (entries.Any(entry => IasPackageDetector.IsPatchPayload(entry) || IasPackageDetector.IsMarker(entry)
			|| SourceAssetArchive.HasSourceExtension(entry) || IsArchiveName(entry))) return [];
		return entries.Where(IsLooseModel).Order(StringComparer.OrdinalIgnoreCase).ToArray();
	}

	private static bool IsArchiveName(string path) =>
		Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".rar" or ".7z";

	public static async Task<PmxSourcePackage?> TryOpenAsync(string path, CancellationToken token = default)
	{
		path = Path.GetFullPath(path);
		if (Directory.Exists(path))
		{
			var files = Directory.EnumerateFiles(path, "*", IasPackageDetector.SafeEnumeration).ToArray();
			var models = FindLooseModels(files.Select(file => Path.GetRelativePath(path, file)));
			return models.Length == 0 ? null : await FromDirectoryAsync(path, path, files, models, token).ConfigureAwait(false);
		}
		if (!File.Exists(path)) return null;
		if (IsLooseModel(path))
		{
			var root = Path.GetDirectoryName(path)!;
			return await FromDirectoryAsync(path, root, Directory.EnumerateFiles(root, "*", IasPackageDetector.SafeEnumeration),
				[Path.GetFileName(path)], token).ConfigureAwait(false);
		}
		if (!IsArchiveName(path)) return null;
		var zipModels = SourceAssetArchive.ListPmxModels(path);
		if (zipModels.Count != 0) return new(path, zipModels);
		if (!IasPackageDetector.IsArchive(path, out var isZip) || isZip && Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
			return null;

		var entries = await new SevenZipArchiveExtractor().ListAsync(path, token).ConfigureAwait(false);
		if (FindLooseModels(entries).Length == 0) return null;
		var workspace = Directory.CreateTempSubdirectory("hd2-pmx-").FullName;
		try
		{
			var root = Path.Combine(workspace, "src");
			await IasDropWorkspace.ExtractValidatedAsync(path, root, isZip, token, entries).ConfigureAwait(false);
			var files = Directory.EnumerateFiles(root, "*", IasPackageDetector.SafeEnumeration).ToArray();
			var models = FindLooseModels(files.Select(file => Path.GetRelativePath(root, file)));
			if (models.Length == 0) throw new InvalidDataException("压缩包解开后找不到可用的 PMX 模型。");
			var zip = Path.Combine(workspace, ZipName(path));
			await WriteZipAsync(root, files, models, zip, token).ConfigureAwait(false);
			return new(zip, Normalize(models), workspace);
		}
		catch
		{
			CleanUp(workspace);
			throw;
		}
	}

	private static async Task<PmxSourcePackage> FromDirectoryAsync(string input, string root, IEnumerable<string> files,
		IReadOnlyList<string> models, CancellationToken token)
	{
		IasPaths.RejectLink(root);
		var workspace = Directory.CreateTempSubdirectory("hd2-pmx-").FullName;
		try
		{
			var zip = Path.Combine(workspace, ZipName(input));
			await WriteZipAsync(root, files, models, zip, token).ConfigureAwait(false);
			return new(zip, Normalize(models), workspace);
		}
		catch
		{
			CleanUp(workspace);
			throw;
		}
	}

	internal static async Task WriteZipAsync(string root, IEnumerable<string> files, IReadOnlyList<string> models,
		string destination, CancellationToken token)
	{
		var selected = Normalize(models).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var textureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var model in selected)
		{
			token.ThrowIfCancellationRequested();
			if (!IasPaths.IsRelativePath(model)) throw new InvalidDataException($"无效的 PMX 包内路径：{model}");
			var source = Path.Combine(root, model);
			IasPaths.RejectLink(source);
			try
			{
				foreach (var reference in PmxAssetArchive.ReadTextureReferences(source, token))
					textureNames.Add(Path.GetFileName(reference.Replace('\\', '/')).TrimEnd());
			}
			catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
			{
				// Keep the candidate so the selected model's normal reader reports its parse error.
			}
		}
		var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		using var archive = ZipFile.Open(destination, ZipArchiveMode.Create);
		foreach (var file in files)
		{
			token.ThrowIfCancellationRequested();
			var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
			if (relative.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase) || !selected.Contains(relative) &&
				(IsLooseModel(relative) || !textureNames.Contains(Path.GetFileName(relative).TrimEnd()))) continue;
			if (!IasPaths.IsRelativePath(relative) || !copied.Add(relative))
				throw new InvalidDataException($"PMX 包中有无效或重复的路径：{relative}");
			IasPaths.RejectLink(file);
			var entry = archive.CreateEntry(relative, CompressionLevel.NoCompression);
			using var output = entry.Open();
			using var input = File.OpenRead(file);
			await input.CopyToAsync(output, token).ConfigureAwait(false);
		}
		if (!selected.IsSubsetOf(copied)) throw new InvalidDataException("找不到选定的 PMX 模型文件。");
	}

	private static string[] Normalize(IEnumerable<string> paths) => paths.Select(path => path.Replace('\\', '/')).ToArray();
	internal static string ZipName(string input) => (Directory.Exists(input)
		? Path.GetFileName(Path.TrimEndingDirectorySeparator(input)) : Path.GetFileNameWithoutExtension(input)) + ".zip";

	public void Dispose()
	{
		if (_workspace is not null) CleanUp(_workspace);
	}

	private static void CleanUp(string path)
	{
		try { IasDropWorkspace.DeleteWithoutFollowingLinks(path); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			System.Diagnostics.Trace.TraceWarning($"无法清理 PMX 暂存目录：{path}，{error.Message}");
		}
	}
}
