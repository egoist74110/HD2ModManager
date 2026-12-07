using HD2SourceModel;

namespace HD2ModCore.Infrastructure;

/// <summary>普通潜兵转换的原包文件，以及 VPK 目录卷依赖的数据分卷。</summary>
public static class SourcePackageFiles
{
	public static bool IsVpk(string path)
		=> path.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase);

	public static IEnumerable<string> Enumerate(
		string directory, SearchOption searchOption = SearchOption.TopDirectoryOnly, bool includeVolumes = false)
		=> Directory.EnumerateFiles(directory, "*", searchOption)
			.Where(path => SourceAssetArchive.IsSupportedPath(path) && (includeVolumes || !IsVolume(path)));

	public static IEnumerable<string> EnumeratePayload(string path)
	{
		yield return path;

		if (!IsVpk(path) || IsVolume(path))
			yield break;

		var stem = Path.GetFileNameWithoutExtension(path);
		if (stem.EndsWith("_dir", StringComparison.OrdinalIgnoreCase))
			stem = stem[..^4];
		var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
		foreach (var volume in Directory.EnumerateFiles(directory))
		{
			if (IsVolume(volume) &&
				Path.GetFileNameWithoutExtension(volume)[..^4].Equals(stem, StringComparison.OrdinalIgnoreCase))
				yield return volume;
		}
	}

	private static bool IsVolume(string path)
	{
		var stem = Path.GetFileNameWithoutExtension(path);
		return IsVpk(path) && stem.Length > 4
			&& stem[^4] == '_' && stem[^3..].All(char.IsAsciiDigit);
	}
}
