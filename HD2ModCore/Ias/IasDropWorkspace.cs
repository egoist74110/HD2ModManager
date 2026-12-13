using System.IO.Compression;
using HD2ModCore.Infrastructure;
using HD2SourceModel;

namespace HD2ModCore.Ias;

public sealed record IasInputContents(
	string OriginalPath, IReadOnlyList<string> Main, IReadOnlyList<string> Companions,
	IReadOnlyList<string> Vpks, bool HasNamedMain)
{
	public bool HasExplicitMain { get; init; }
	internal IReadOnlyList<string> RigDirectories { get; init; } = [];
	internal IReadOnlyDictionary<string, string> PatchOrigins { get; init; } = new Dictionary<string, string>();

	/// <summary>角色源文件或已解包的 GMod 插件根目录；不含 .vpk。</summary>
	public IReadOnlyList<string> Sources { get; init; } = [];
}

// 解压与识别共用一个短暂存目录。调用方在添加或取消后统一清理。
public sealed class IasDropWorkspace : IDisposable
{
	private const string Prefix = "h2i-";
	private const int MaxArchiveDepth = 3;
	private readonly string _root;
	private int _nextArchive;

	private static bool IsRedundantPatchZip(string path, CancellationToken token)
	{
		if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
		try
		{
			using var zip = ZipFile.OpenRead(path);
			if (!zip.Entries.Any(e => IasPackageDetector.IsPatchPayload(e.FullName))) return false;
			foreach (var entry in zip.Entries)
			{
				token.ThrowIfCancellationRequested();
				if (entry.FullName != entry.Name || !IasPackageDetector.IsPatch(entry.Name)) return false;
				var file = new FileInfo(Path.Combine(Path.GetDirectoryName(path)!, entry.Name));
				if (!file.Exists && entry.Length == 0 && !IasPackageDetector.IsPatchPayload(entry.Name)) continue;
				if (!file.Exists || file.Length != entry.Length || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
				using var original = file.OpenRead();
				using var compressed = entry.Open();
				var buffer = new byte[65536];
				var compare = new byte[buffer.Length];
				while (original.Read(buffer) is > 0 and var count)
				{
					token.ThrowIfCancellationRequested();
					compressed.ReadExactly(compare, 0, count);
					if (!buffer.AsSpan(0, count).SequenceEqual(compare.AsSpan(0, count))) return false;
				}
				if (compressed.ReadByte() != -1) return false;
			}
			return true;
		}
		catch (InvalidDataException) { return false; }
		catch (IOException) { return false; }
	}

	public IasDropWorkspace()
	{
		IasProcessWorker.CheckTempPathLength(Path.Combine(Path.GetTempPath(), Prefix));
		_root = Directory.CreateTempSubdirectory(Prefix).FullName;
		try { IasProcessWorker.CheckTempPathLength(_root); }
		catch
		{
			Dispose();
			throw;
		}
	}

	internal string CreateStandardStage(string main, string companion)
	{
		var stage = Path.Combine(_root, $"s{++_nextArchive:x}");
		var source = Path.Combine(stage, "in");
		IasFileTree.Copy(main, Path.Combine(source, "main"));
		IasFileTree.Copy(companion, Path.Combine(source, "companion"));
		return stage;
	}

	public bool CombineRigMembers(List<IasInputContents> inputs, CancellationToken token)
	{
		if (!inputs.Any(i => i.RigDirectories.Count > 0)) return false;
		IasSplitRig.Combine(inputs, Path.Combine(_root, $"members{++_nextArchive:x}"), token);
		return true;
	}

	public async Task<IasInputContents> InspectAsync(string input, CancellationToken token)
	{
		var main = new List<string>();
		var companions = new List<string>();
		var rigs = new List<string>();
		var patchOrigins = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var vpks = new List<string>();
		var sources = new List<string>();
		var namedMain = false;
		var explicitMain = false;
		await ScanAsync(Path.GetFullPath(input), 0).ConfigureAwait(false);
		return new(input, main, companions, vpks, namedMain)
			{ HasExplicitMain = explicitMain, Sources = sources, RigDirectories = rigs, PatchOrigins = patchOrigins };

		async Task ScanAsync(string path, int depth)
		{
			token.ThrowIfCancellationRequested();
			IasPaths.RejectLink(path);
			if (Directory.Exists(path))
			{
				await ScanDirectoryAsync(path, depth, path).ConfigureAwait(false);
				return;
			}
			if (!File.Exists(path)) throw new FileNotFoundException("找不到 IAS 导入文件。", path);
			if (depth == 0 && PmxSourcePackage.IsLooseModel(path))
			{
				var root = Path.GetDirectoryName(path)!;
				await AddPmxAsync(root, Directory.EnumerateFiles(root, "*", IasPackageDetector.SafeEnumeration),
					[Path.GetFileName(path)], path).ConfigureAwait(false);
				return;
			}
			// PMX / VRChat 源模型本身是 zip：先认出来，不能当普通压缩包解开。
			if (IasPackageDetector.IsSourceModel(path))
			{
				sources.Add(path);
				return;
			}
			if (IasPackageDetector.IsArchive(path, out var isZip))
			{
				if (depth == MaxArchiveDepth) throw new InvalidDataException("IAS 包嵌套层数过多。");
				var destination = Path.Combine(_root, (++_nextArchive).ToString("x"));
				await ExtractValidatedAsync(path, destination, isZip, token).ConfigureAwait(false);
				await ScanDirectoryAsync(destination, depth + 1, path).ConfigureAwait(false);
			}
			else if (IasPackageDetector.IsVpk(path))
				vpks.Add(path);
		}

		async Task ScanDirectoryAsync(string directory, int depth, string originalName)
		{
			token.ThrowIfCancellationRequested();
			var files = Directory.EnumerateFiles(directory, "*", IasPackageDetector.SafeEnumeration).ToArray();
			var markers = files.Where(IasPackageDetector.IsMarker).ToArray();
			if (markers.Length == 0)
			{
				foreach (var folder in files.Where(f => f.EndsWith(".isolation.ini", StringComparison.OrdinalIgnoreCase))
					.Select(f => Path.GetDirectoryName(f)!).Distinct(StringComparer.OrdinalIgnoreCase))
					if (Path.GetFileName(folder).Equals("HD2IndependentRig", StringComparison.OrdinalIgnoreCase))
						rigs.Add(folder);
				if (files.Any(IasPackageDetector.IsPatchPayload))
				{
					// An author manifest owns its option directories, including any
					// nested source archives left beside the compiled patches.
					var roots = files.Where(f => Path.GetFileName(f).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
						.Select(f => Path.GetDirectoryName(f)!)
						.Where(root => StandardModManifest.TryLoad(root)?.Options.Any(o => o?.SubOptions?.Count > 1) == true)
						.ToArray();
					var wrapped = roots.Length == 1 && files.Where(IasPackageDetector.IsPatchPayload)
						.All(f => f.StartsWith(roots[0] + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
					main.Add(wrapped ? roots[0] : directory);
					patchOrigins[main[^1]] = originalName;
					namedMain |= IasPackageDetector.IsNamedMain(originalName);
					explicitMain |= IasPackageDetector.HasExplicitMainName(originalName);
					if (wrapped || files.Count(IasPackageDetector.IsPatchPayload) > 1)
					{
						var patchDirs = files.Where(IasPackageDetector.IsPatchPayload).Select(Path.GetDirectoryName)
							.ToHashSet(StringComparer.OrdinalIgnoreCase);
						files = files.Where(f => !patchDirs.Contains(Path.GetDirectoryName(f)) ||
							!IsRedundantPatchZip(f, token)).ToArray();
					}
				}
				var models = PmxSourcePackage.FindLooseModels(files.Select(file => Path.GetRelativePath(directory, file)));
				if (models.Length != 0)
				{
					await AddPmxAsync(directory, files, models, originalName).ConfigureAwait(false);
					return;
				}
				foreach (var file in files.Where(file => !IasPackageDetector.IsPatch(file)))
					await ScanAsync(file, depth).ConfigureAwait(false);
				var addonRoots = files.Select(file => SourceAssetArchive.GetLooseGmodRoot(Path.GetRelativePath(directory, file)))
					.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);
				foreach (var relative in addonRoots)
				{
					token.ThrowIfCancellationRequested();
					var addon = relative.Length == 0 ? directory : Path.Combine(directory, relative);
					if (SourceAssetArchive.GetGmodPlayerModels(addon).Count != 0) sources.Add(addon);
				}
				return;
			}

			var directlyInside = markers.Any(file => string.Equals(Path.GetDirectoryName(file), directory, StringComparison.OrdinalIgnoreCase));
			if (directlyInside)
			{
				if (files.Any(IasPackageDetector.IsPatchPayload))
					throw new InvalidDataException("请将 IAS 主包与配套包放在独立目录或 ZIP 内。");
				companions.Add(directory);
				return;
			}

			// 有配套目录时按同级目录拆分，避免把配套资产当作主包载荷。
			foreach (var child in Directory.EnumerateFileSystemEntries(directory))
			{
				token.ThrowIfCancellationRequested();
				if (IasPackageDetector.IsPatchPayload(child) && File.Exists(child))
					throw new InvalidDataException("请将 IAS 主包与配套包放在独立目录或 ZIP 内。");
				await ScanAsync(child, depth).ConfigureAwait(false);
			}
		}

		async Task AddPmxAsync(string directory, IEnumerable<string> files, IReadOnlyList<string> models, string originalName)
		{
			var stage = Path.Combine(_root, $"pmx{++_nextArchive:x}");
			Directory.CreateDirectory(stage);
			var zip = Path.Combine(stage, PmxSourcePackage.ZipName(originalName));
			await PmxSourcePackage.WriteZipAsync(directory, files, models, zip, token).ConfigureAwait(false);
			sources.Add(zip);
		}
	}

	internal static async Task ExtractValidatedAsync(string path, string destination, bool isZip,
		CancellationToken token, IReadOnlyList<string>? entries = null)
	{
		var extractor = new SevenZipArchiveExtractor();
		var useGbk = false;
		if (isZip) useGbk = ValidateZip(path, token);
		else
		{
			entries ??= await extractor.ListAsync(path, token).ConfigureAwait(false);
			var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var entry in entries)
			{
				token.ThrowIfCancellationRequested();
				ValidateEntryName(entry, seen);
			}
		}
		await extractor.ExtractAsync(path, destination, token, useGbk: useGbk).ConfigureAwait(false);
		RejectExtractedLinks(destination, token);
	}

	private static bool ValidateZip(string path, CancellationToken token)
	{
		// 保留 IAS 原有 ZIP 的路径、链接和大小校验，实际解压统一交给 7-Zip。
		// 未标 UTF-8 的中文 ZIP 可能把多个不同名字解成同一个含替换符的路径。
		using var original = ZipFile.OpenRead(path);
		var useGbk = original.Entries.Any(entry => entry.FullName.Contains('\uFFFD') && IasPackageDetector.IsVpk(entry.FullName));
		using var legacy = useGbk ? ZipFile.Open(path, ZipArchiveMode.Read,
			System.Text.CodePagesEncodingProvider.Instance.GetEncoding(936)
				?? throw new InvalidDataException("无法读取 GBK 压缩包。")) : null;
		var archive = legacy ?? original;
		var remaining = 16L * 1024 * 1024 * 1024;
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in archive.Entries)
		{
			token.ThrowIfCancellationRequested();
			ValidateEntryName(entry.FullName, seen);
			if (((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000 ||
				(entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
				throw new InvalidDataException($"IAS ZIP 中存在链接：{entry.FullName}");
			remaining -= entry.Length;
			if (remaining < 0) throw new InvalidDataException("IAS ZIP 解压大小超出限制。");
		}
		return useGbk;
	}

	private static void ValidateEntryName(string entry, HashSet<string> seen)
	{
		var relative = entry.Replace('\\', '/').TrimEnd('/');
		if (!IasPaths.IsRelativePath(relative) || !seen.Add(relative))
			throw new InvalidDataException($"IAS 压缩包中存在不安全或重复的条目：{entry}");
	}

	private static void RejectExtractedLinks(string path, CancellationToken token)
	{
		token.ThrowIfCancellationRequested();
		IasPaths.RejectLink(path);
		if (Directory.Exists(path))
			foreach (var child in Directory.EnumerateFileSystemEntries(path))
				RejectExtractedLinks(child, token);
	}

	public void Dispose()
	{
		try { DeleteWithoutFollowingLinks(_root); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			System.Diagnostics.Trace.TraceWarning($"无法清理 IAS 压缩包暂存：{_root}，{error.Message}");
		}
	}

	internal static void DeleteWithoutFollowingLinks(string path)
	{
		var attributes = File.GetAttributes(path);
		var link = attributes.HasFlag(FileAttributes.ReparsePoint);
		if (attributes.HasFlag(FileAttributes.Directory))
		{
			if (!link)
				foreach (var child in Directory.EnumerateFileSystemEntries(path))
					DeleteWithoutFollowingLinks(child);
			Directory.Delete(path);
		}
		else
		{
			if (!link) File.SetAttributes(path, FileAttributes.Normal);
			File.Delete(path);
		}
	}
}
