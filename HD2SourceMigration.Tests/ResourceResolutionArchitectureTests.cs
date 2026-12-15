using System.Text.RegularExpressions;

namespace HD2SourceMigration.Tests;

public sealed class ResourceResolutionArchitectureTests
{
	[Fact]
	public void ResourceConsumersMustUseSharedResolution()
	{
		var root = new DirectoryInfo(AppContext.BaseDirectory);
		while (root != null && !File.Exists(Path.Combine(root.FullName, "WpfApp1.sln"))) root = root.Parent;
		Assert.NotNull(root);
		string[] folders = ["HD2SourceMigration", "HD2ModAdaptation/PatchReconstruction",
			"HD2ModCore/Ias", "HD2ModManager", "HD2ModCli"];
		var violations = new List<string>();
		var files = folders.SelectMany(folder => Directory.EnumerateFiles(Path.Combine(root.FullName, folder), "*.cs", SearchOption.AllDirectories))
			.Append(Path.Combine(root.FullName, "HD2ModCore.Tests", "IasPublishedPackage.cs"))
			.Append(Path.Combine(root.FullName, "HD2ModCore.Tests", "IasSectionalMaterialTests.cs"))
			.Append(Path.Combine(root.FullName, "HD2ModCore", "Infrastructure", "CurrentGameMaterialFallbackResolver.cs"));
		foreach (var path in files)
		{
			var file = Path.GetRelativePath(root.FullName, path).Replace(Path.DirectorySeparatorChar, '/');
			if (file.Contains("/obj/") || file.Contains("/bin/")) continue;
			var code = File.ReadAllText(path);
			if (file is "HD2SourceMigration/IasConversion/IasSplitMaterialMigration.cs" or
				"HD2SourceMigration/IasConversion/IasStandardConverter.cs" or
				"HD2SourceMigration/IasPackaging/BodyRetarget/IasBodyRetargetService.cs" or
				"HD2SourceMigration/IasPackaging/PatchExtractor.Textures.cs" or
				"HD2SourceMigration/VpkConversion/VpkPatchAssembler.cs")
				if (!code.Contains("IasMaterialResolver.ResolveAsync", StringComparison.Ordinal))
					violations.Add($"{file} 不得移除公共材质解析入口");
			if (Regex.IsMatch(code, @"new\s+VpkPatchAssembler\s*\(\s*\)"))
				violations.Add($"{file} 必须向 VpkPatchAssembler 传入游戏资源上下文");
			if (file is not ("HD2ModAdaptation/PatchReconstruction/GameAssetLookup.cs" or
				"HD2ModAdaptation/PatchReconstruction/GameDataPackageResolver.cs" or
				"HD2ModAdaptation/PatchReconstruction/IGameDataPackageResolver.cs" or
				"HD2SourceMigration/IasPackaging/IasPackagingService.cs") &&
				Regex.IsMatch(code, @"\bGetPackageNamesAsync\s*\("))
				violations.Add($"{file} 必须使用 GameAssetLookup");
			if (file is not ("HD2SourceMigration/IasConversion/IasMaterialResolver.cs" or
				"HD2SourceMigration/IasConversion/IasMaterialDefaults.cs") &&
				Regex.IsMatch(code, @"\bMigrateMissing\s*\(|new\s+IasMaterialDefaults\s*\("))
				violations.Add($"{file} 必须使用 IasMaterialResolver");
		}
		Assert.Empty(violations);
	}
}
