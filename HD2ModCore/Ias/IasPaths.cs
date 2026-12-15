namespace HD2ModCore.Ias;

internal static class IasPaths
{
	// 官方发行包的组件职责与目录协议。版本由签名清单决定。
	internal static readonly string[] RuntimeFiles =
	[
		"ExternalRuntime/ArmorBase.zip",
		"ExternalRuntime/ArmorAssets.zip",
		"ExternalRuntime/Generator.zip",
		"ExternalRuntime/bundle.json"
	];

	internal static readonly string[] GraphicsComponents = ["ReShade", "DLSSFrameGeneration", "DLSSNeuralRendering"];
	internal static string RuntimeArchive(string name) => $"ExternalRuntime/{name}.zip";
	internal static string Expanded(IasInstalled installed, string name) =>
		Path.Combine(installed.ComponentsDirectory, "expanded", name);
	internal static readonly string[] GraphicsArchives = GraphicsComponents.Select(RuntimeArchive).ToArray();

	internal static bool IsRetainedFile(string path) =>
		path.StartsWith("app/", StringComparison.Ordinal) || RuntimeFiles.Contains(path, StringComparer.Ordinal) ||
		GraphicsArchives.Contains(path, StringComparer.Ordinal);

	internal static bool IsVersion(string? version) =>
		version is { Length: <= 64 } && Version.TryParse(version, out _) &&
		version.All(character => char.IsAsciiDigit(character) || character == '.');

	internal static bool IsSha256(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

	internal static bool IsRelativePath(string path) => IasArchivePath.IsRelativePath(path);

	internal static void RejectLink(string path)
	{
		try
		{
			if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
				throw new IOException($"IAS 路径不能指向链接：{path}");
		}
		catch (FileNotFoundException) { }
		catch (DirectoryNotFoundException) { }
	}
}
