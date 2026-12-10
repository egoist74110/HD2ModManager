using System.IO.Compression;
using HD2ModCore.Infrastructure;
using HD2SourceModel;

namespace HD2ModCore.Ias;

public enum IasInputKind { IasPackage, PatchMod, L4d2Vpk, Unsupported, Archive, SourceModel }

public static class IasPackageDetector
{
	public const string MissingMainHint = "这是 IAS 配套包（hd2irpack），需要和同一个 Mod 的主包一起拖进来。";
	public const string MissingCompanionHint = "缺少 IAS 配套包（.hd2irpack.zip），请和主包一起拖进来。";

	private static readonly SevenZipArchiveExtractor Extractor = new();
	private static readonly Application.IPatchFileNameParser PatchParser = CoreServices.CreatePatchFileNameParser();

	// 拖动期间只检查入口，目录和压缩包留到放下后识别。
	public static bool MayAccept(string path)
	{
		try { return Directory.Exists(path) || File.Exists(path) && (IsVpk(path) || PmxSourcePackage.IsLooseModel(path) || IsSourceModel(path) || IsArchive(path, out _)); }
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
	}

	// 只读外层目录。遇到无法从目录判断的嵌套包，返回 Archive。
	public static IasInputKind Classify(string path)
	{
		try
		{
			if (Directory.Exists(path)) return ClassifyNames(Directory.EnumerateFiles(path, "*", SafeEnumeration));
			if (!File.Exists(path)) return IasInputKind.Unsupported;
			// PMX / VRChat 源模型本身就是 zip，必须先于“压缩包”判断。
			if (PmxSourcePackage.IsLooseModel(path) || IsSourceModel(path)) return IasInputKind.SourceModel;
			if (IsArchive(path, out _))
				return ClassifyNames(Extractor.ListAsync(path).GetAwaiter().GetResult());
			if (IsVpk(path)) return IasInputKind.L4d2Vpk;
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
		return IasInputKind.Unsupported;
	}

	// 普通导入先读目录区，常见的普通 Patch/VPK 压缩包无需为 IAS 再解压一次。
	internal static async Task<bool> MayContainCompanionAsync(string path, CancellationToken token)
	{
		if (Directory.Exists(path))
			return Directory.EnumerateFiles(path, "*", SafeEnumeration).Any(IsCandidate);
		if (!File.Exists(path) || IsVpk(path) || !IsArchive(path, out var isZip)) return false;
		if (isZip)
		{
			using var zip = ZipFile.OpenRead(path);
			return zip.Entries.Any(entry => IsCandidate(entry.FullName));
		}
		var entries = await Extractor.ListAsync(path, token).ConfigureAwait(false);
		return entries.Any(IsCandidate);

		bool IsCandidate(string entry)
		{
			token.ThrowIfCancellationRequested();
			return IsMarker(entry) || Path.GetExtension(entry).ToLowerInvariant() is ".zip" or ".rar" or ".7z";
		}
	}

	internal static EnumerationOptions SafeEnumeration => new()
	{
		RecurseSubdirectories = true,
		AttributesToSkip = FileAttributes.ReparsePoint,
		IgnoreInaccessible = false
	};

	internal static bool IsMarker(string path) =>
		Path.GetFileName(path).Equals("mod_group.json", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// 角色源模型文件：.gma、.glb、.fbx、.vrm、.unitypackage、.pmx.zip，以及含 PMX / VRChat 模型的 zip。
	/// 求生 VPK 不算（它有自己的主体分组流程）。
	/// </summary>
	public static bool IsSourceModel(string path)
	{
		try { return !IsVpk(path) && File.Exists(path) && HD2SourceModel.SourceAssetArchive.IsSupportedPath(path); }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException) { return false; }
	}

	/// <summary>源文件的格式名：求生 VPK / GMod / PMX / GLB / FBX / VRM / Unity 包 / VRChat。</summary>
	public static string DescribeSourceFormat(string path)
	{
		var name = path.ToLowerInvariant();
		if (name.EndsWith(".vpk", StringComparison.Ordinal)) return "求生 VPK";
		if (name.EndsWith(".gma", StringComparison.Ordinal)) return "GMod";
		if (name.EndsWith(".pmx.zip", StringComparison.Ordinal)) return "PMX";
		if (name.EndsWith(".glb", StringComparison.Ordinal)) return "GLB";
		if (name.EndsWith(".fbx", StringComparison.Ordinal)) return "FBX";
		if (name.EndsWith(".vrm", StringComparison.Ordinal)) return "VRM";
		if (name.EndsWith(".unitypackage", StringComparison.Ordinal)) return "Unity 包";
		if (name.EndsWith(".zip", StringComparison.Ordinal) && File.Exists(path))
		{
			try
			{
				using var zip = ZipFile.OpenRead(path);
				return zip.Entries.Any(entry => entry.FullName.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase)) ? "PMX" : "VRChat";
			}
			catch (Exception error) when (error is IOException or InvalidDataException) { }
		}
		return "源模型";
	}

	/// <summary>源模型的默认显示名：文件名去掉扩展名；.pmx.zip 一并去掉 .pmx。</summary>
	public static string SourceDisplayName(string path)
	{
		var stem = Path.GetFileNameWithoutExtension(path);
		return path.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase) && stem.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase)
			? stem[..^4] : stem;
	}

	public static bool IsVpk(string path) => path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

	public static bool IsNamedMain(string path)
	{
		var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
		return name.Equals("main", StringComparison.OrdinalIgnoreCase) ||
			Path.GetFileNameWithoutExtension(name).EndsWith("IAS_MainMod", StringComparison.OrdinalIgnoreCase);
	}

	// main 是通用目录名，只能在已有配套包时作为配对线索。
	internal static bool HasExplicitMainName(string path)
	{
		var stem = Path.GetFileNameWithoutExtension(Path.TrimEndingDirectorySeparator(path));
		return stem.Equals("IAS_MainMod", StringComparison.OrdinalIgnoreCase) ||
			stem.EndsWith("_IAS_MainMod", StringComparison.OrdinalIgnoreCase);
	}

	internal static bool IsArchive(string path, out bool isZip)
	{
		using var stream = File.OpenRead(path);
		Span<byte> header = stackalloc byte[8];
		var length = stream.ReadAtLeast(header, header.Length, false);
		var bytes = header[..length];
		isZip = bytes.StartsWith("PK\u0003\u0004"u8) || bytes.StartsWith("PK\u0005\u0006"u8) ||
			bytes.StartsWith("PK\u0007\u0008"u8);
		ReadOnlySpan<byte> sevenZip = [0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c];
		return isZip || bytes.StartsWith("Rar!\u001a\u0007"u8) || bytes.StartsWith(sevenZip);
	}

	public static bool IsPatch(string path) => PatchParser.TryParse(Path.GetFileName(path), out _);

	internal static bool IsPatchPayload(string path) => IsPatch(path) &&
		!path.EndsWith(".gpu_resources", StringComparison.OrdinalIgnoreCase) &&
		!path.EndsWith(".stream", StringComparison.OrdinalIgnoreCase);

	// 只看文件名：目录或压缩包里的 .gma / .glb / .fbx / .vrm / .unitypackage / .pmx.zip。
	private static bool HasSourceModelExtension(string entry) =>
		PmxSourcePackage.IsLooseModel(entry) || entry.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase) ||
		Path.GetExtension(entry).ToLowerInvariant() is ".gma" or ".glb" or ".fbx" or ".vrm" or ".unitypackage";

	private static IasInputKind ClassifyNames(IEnumerable<string> entries)
	{
		var kind = IasInputKind.Unsupported;
		var hasGmodScript = false;
		var hasSourceMdl = false;
		foreach (var entry in entries)
		{
			if (IsMarker(entry) || entry.EndsWith(".hd2irpack.zip", StringComparison.OrdinalIgnoreCase) ||
				Path.GetFileName(entry).Contains("_IAS_Companion.", StringComparison.OrdinalIgnoreCase))
				return IasInputKind.IasPackage;
			if (IsPatchPayload(entry)) kind = IasInputKind.PatchMod;
			else if (kind != IasInputKind.PatchMod && IsVpk(entry)) kind = IasInputKind.L4d2Vpk;
			else if (kind is IasInputKind.Unsupported or IasInputKind.Archive && HasSourceModelExtension(entry)) kind = IasInputKind.SourceModel;
			else if (kind == IasInputKind.Unsupported &&
				Path.GetExtension(entry).ToLowerInvariant() is ".zip" or ".rar" or ".7z") kind = IasInputKind.Archive;
			hasGmodScript |= SourceAssetArchive.GetLooseGmodRoot(entry) is not null;
			hasSourceMdl |= entry.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase);
		}
		// 文件清单只能标记待检查的包，真正认定要读 Lua 注册并检查同路径配套文件。
		return kind == IasInputKind.Unsupported && hasGmodScript && hasSourceMdl ? IasInputKind.Archive : kind;
	}
}
