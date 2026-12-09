using System.IO.Compression;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Tests;

// 作用：验证导出会生成 zip 并包含 manifest.json，且 zip 名称为根节点名。
// Purpose: Verifies export produces a zip containing manifest.json and zip name equals the root node name.
public sealed class ModExporterTests
{
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task Export_WritesManifestWithTheExpectedFieldNames(bool forIas)
	{
		var root = Path.Combine(Path.GetTempPath(), "hd2coretests", Guid.NewGuid().ToString("N"));
		var appRoot = Path.Combine(root, "app");
		var dest = Path.Combine(root, "out");
		Directory.CreateDirectory(appRoot);
		Directory.CreateDirectory(dest);

		try
		{
			var paths = new StoragePaths(appRoot);
			Directory.CreateDirectory(paths.ModsDirectory);

			var importId = "import1";
			var storedDir = Path.Combine(paths.ModsDirectory, importId);
			Directory.CreateDirectory(storedDir);
			File.WriteAllText(Path.Combine(storedDir, "9ba626afa44a3aa3.patch_0"), "");

			var rootId = ModNodeId.New();
			var node = new ModNode(
				Id: rootId,
				RelativePath: importId,
				Metadata: new ModNodeMetadata("MyRoot", "n", DateTimeOffset.UtcNow, null),
				PatchGroups: Array.Empty<PatchGroupKey>(),
				Children: Array.Empty<ModNodeId>());

			var colorGroup = AddOption("Colors", rootId);
			var blue = AddOption("Blue", colorGroup.Id);
			var snapshot = new LibrarySnapshot(1, DateTimeOffset.UtcNow,
				new Dictionary<ModNodeId, ModNode> { [rootId] = node, [colorGroup.Id] = colorGroup, [blue.Id] = blue }, []);
			var exporter = new ModExporter(paths);

			var zipPath = forIas ? await exporter.ExportForIasAsync(rootId, snapshot, dest, default)
				: await exporter.ExportToZipAsync(rootId, snapshot, dest);
			Assert.True(File.Exists(zipPath));
			Assert.EndsWith("MyRoot.zip", zipPath, StringComparison.OrdinalIgnoreCase);

			using var zip = ZipFile.OpenRead(zipPath);
			Assert.NotNull(zip.GetEntry("manifest.json"));

			var entry = zip.GetEntry("manifest.json")!;
			using var s = entry.Open();
			using var sr = new StreamReader(s);
			var json = await sr.ReadToEndAsync();

			using var doc = JsonDocument.Parse(json);
			var exportedNode = doc.RootElement.GetProperty(forIas ? "Nodes" : "nodes")[0];
			var guid = forIas ? "Guid" : "guid";
			Assert.Equal(rootId.Value.ToString("D"), exportedNode.GetProperty(guid).GetString());
			Assert.True(doc.RootElement.TryGetProperty(forIas ? "RootName" : "rootName", out var rn));
			Assert.Equal("MyRoot", rn.GetString());
			Assert.Equal(rootId.Value.ToString("D"), doc.RootElement.GetProperty(guid).GetString());
			var exportedColor = doc.RootElement.GetProperty(forIas ? "Options" : "options")[0]
				.GetProperty(forIas ? "SubOptions" : "subOptions")[0];
			Assert.Equal("Blue", exportedColor.GetProperty(forIas ? "Name" : "name").GetString());
			Assert.Equal($"options/{blue.Id.Value:N}", exportedColor.GetProperty(forIas ? "Include" : "include")[0].GetString());
			Assert.DoesNotContain("tags", json, StringComparison.OrdinalIgnoreCase);

			ModNode AddOption(string name, ModNodeId parent)
			{
				Directory.CreateDirectory(Path.Combine(paths.ModsDirectory, name));
				return new(ModNodeId.New(), name,
					new(name, null, DateTimeOffset.UtcNow, null, ModNodeKind.Option, [parent.Value.ToString("N")]), [], []);
			}
		}
		finally
		{
			try { Directory.Delete(root, recursive: true); } catch { }
		}
	}
}
