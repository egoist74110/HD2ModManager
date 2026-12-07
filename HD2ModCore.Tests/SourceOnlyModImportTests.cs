using HD2ModAdaptation.Analysis;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Tests;

/// <summary>
/// 只含普通潜兵来源包的目录也可以先入库，再重构建。
/// <para>
/// 导入先建一个只含来源包的条目，再跑一次标准重构建：
/// 转换与编译都由重构建产出，导入阶段不该要求 <c>sectional/</c> 或 patch 已经存在。
/// 以前导入器在第一步就判"没有可导入内容"，这条链路根本走不到重构建。
/// </para>
/// </summary>
public sealed class SourceOnlyModImportTests
{
	[Theory]
	[InlineData("Lunalice_Bill.vpk", true)]
	[InlineData("player_001.GMA", false)]
	[InlineData("player_001.GLB", false)]
	public async Task ImportFolderAsync_AcceptsSourceOnlyFolder(string fileName, bool isVpk)
	{
		var root = Path.Combine(Path.GetTempPath(), "hd2coretests", Guid.NewGuid().ToString("N"));
		var appRoot = Path.Combine(root, "app");
		var source = Path.Combine(root, "source");
		Directory.CreateDirectory(source);
		Directory.CreateDirectory(appRoot);
		try
		{
			// 内容不重要：导入器只把来源当作权威事实搬进 mod 根。
			byte[] content = [0x01, 0x02, 0x03];
			File.WriteAllBytes(Path.Combine(source, fileName), content);
			var paths = new StoragePaths(appRoot);
			var importer = new ModLibraryImporter(
				paths,
				new ObjectTreeImporter(new PatchFileNameParser()),
				new ArchiveObjectTreeImporter(new ObjectTreeImporter(new PatchFileNameParser())),
				new JsonModLibraryStore(paths));

			var result = await importer.ImportFolderAsync(source);

			var node = Assert.Single(result.Snapshot.Nodes.Values);
			Assert.Empty(node.PatchGroups);
			var modDirectory = Path.Combine(paths.ModsDirectory, node.RelativePath);
			Assert.Equal(content, File.ReadAllBytes(Path.Combine(modDirectory, fileName)));

			Assert.Equal(
				ModStorageKind.Vpk2Patch,
				new ModStorageKindResolver(new PatchFileNameParser()).Resolve(modDirectory));
			Assert.Equal(1, VpkRebuildService.FindSourcePackageCount(modDirectory));
			if (isVpk)
				Assert.Equal(fileName, Path.GetFileName(Assert.Single(VpkRebuildService.FindSourceVpkPaths(modDirectory))));
			else
				Assert.Empty(VpkRebuildService.FindSourceVpkPaths(modDirectory));
		}
		finally
		{
			try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
		}
	}

	[Fact]
	public void EnumerateSourcePackages_SeparatesVpkVolumesAndKeepsNumberedGma()
	{
		var root = Path.Combine(Path.GetTempPath(), "hd2coretests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			string[] files = ["pack_dir.vpk", "pack_000.vpk", "other_000.vpk", "player_001.gma"];
			foreach (var file in files)
				File.WriteAllText(Path.Combine(root, file), string.Empty);

			Assert.Equal(
				new[] { "pack_dir.vpk", "player_001.gma" },
				SourcePackageFiles.Enumerate(root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
			Assert.Equal(
				new[] { "pack_000.vpk", "pack_dir.vpk" },
				SourcePackageFiles.EnumeratePayload(Path.Combine(root, "pack_dir.vpk"))
					.Select(Path.GetFileName).Order(StringComparer.Ordinal));
			Assert.Equal(
				"player_001.gma",
				Path.GetFileName(Assert.Single(SourcePackageFiles.EnumeratePayload(Path.Combine(root, "player_001.gma")))));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}
}
