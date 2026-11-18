using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>
/// 转发 <see cref="HD2SourceModel.VpkAddonMetadataReader"/>，供 <c>HD2SourceMigration</c> 规划器与测试统一调用。
/// </summary>
public static class VpkAddonMetadataReader
{
	public static VpkAddonMetadata TryReadFromFile(string vpkPath, string? originalContextPath = null)
		=> HD2SourceModel.VpkAddonMetadataReader.TryReadFromFile(vpkPath, originalContextPath);

	public static VpkAddonMetadata Read(VpkArchive archive, string? vpkPath = null, string? originalContextPath = null)
		=> HD2SourceModel.VpkAddonMetadataReader.Read(archive, vpkPath, originalContextPath);

	public static VpkAddonMetadata ParseAddonInfoBytes(
		ReadOnlySpan<byte> addonInfoBytes,
		string? vpkPath = null,
		string? originalContextPath = null)
		=> HD2SourceModel.VpkAddonMetadataReader.ParseAddonInfoBytes(addonInfoBytes, vpkPath, originalContextPath);

	public static string? SanitizeHttpUrl(string? rawUrl)
		=> HD2SourceModel.VpkAddonMetadataReader.SanitizeHttpUrl(rawUrl);
}
