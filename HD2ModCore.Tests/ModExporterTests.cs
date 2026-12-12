using System.IO.Compression;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Tests;

// 作用：验证导出会生成 zip 并包含 manifest.json，且 zip 名称为根节点名。
// Purpose: Verifies export produces a zip containing manifest.json and zip name equals the root node name.
public sealed class ModExporterTests
{
	[Fact]
	public void IasRecommendationUsesResourceSetsAndPreservesExistingColor()
	{
		ModExporter.Appearance Item(string key, string? group = null) =>
			new(new(key, key) { ParentKey = group ?? "root", GroupTitle = group, Notes = key == "base" ? "MUST SELECT" : null }, []);
		var items = ModExporter.ClassifyAppearances([Item("base"), Item("other"), Item("a","color"), Item("b","color"),
			Item("x","details"), Item("y","details")], new()
		{
			["base"] = [new(0xe0a48d0be9a7453f, 1)], ["other"] = [new(42, 2)],
			["a"] = [new(0xcd4238c6a0c69e32, 3)], ["b"] = [new(0xcd4238c6a0c69e32, 3)],
			["x"] = [new(0xcd4238c6a0c69e32, 4)], ["y"] = [new(0xcd4238c6a0c69e32, 5)]
		});
		Assert.Equal(["base", "b", "x", "y"], ModExporter.Recommend(items, ["other", "b", "x", "y"]));
		Assert.False(ModExporter.ValidAppearance(items, ["base", "other"]));
		Assert.False(ModExporter.ValidAppearance(items, ["base", "a", "b"]));
		Assert.False(ModExporter.ValidAppearance(items, ["a"]));
	}

	[Fact]
	public async Task IasAppearanceKeepsIncludesTogetherAndRenumbersSidecars()
	{
		var root = Directory.CreateTempSubdirectory("ias-appearance-").FullName;
		try
		{
			var paths = new StoragePaths(Path.Combine(root, "app"));
			var source = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
			const string patch = "9ba626afa44a3aa3.patch_0";
			foreach (var name in new[] { "base", "fabric", "black", "white" })
			{
				var dir = Directory.CreateDirectory(Path.Combine(source, name)).FullName;
				foreach (var suffix in new[] { "", ".gpu_resources", ".stream" })
					File.WriteAllText(Path.Combine(dir, patch + suffix), name);
			}
			var id = Guid.NewGuid();
			File.WriteAllText(Path.Combine(source, "manifest.json"), $$"""
				{"Version":1,"Guid":"{{id}}","Name":"Fixture","Options":[
				  {"Name":"Main","Description":"MUST SELECT","Include":["base","fabric"]},
				  {"Name":"Color","Include":[],"SubOptions":[
				    {"Name":"Black","Include":["black"]},{"Name":"White","Include":["white"]}]}
				]}
				""");
			var importer = new ModLibraryImporter(paths, new ObjectTreeImporter(new PatchFileNameParser()),
				new ArchiveObjectTreeImporter(new ObjectTreeImporter(new PatchFileNameParser())), new JsonModLibraryStore(paths));
			var snapshot = (await importer.ImportFolderAsync(source)).Snapshot;
			var exporter = new ModExporter(paths);
			var items = exporter.GetAppearances(snapshot.Nodes[new(id)], snapshot)!;
			Assert.Equal(["Main", "Black", "White"], items.Select(item => item.Option.Name));
			Assert.Equal("MUST SELECT", items[0].Option.Notes);
			Assert.Equal("Color", items[1].Option.GroupTitle);
			var states = new OptionActivationStore(Path.Combine(root, "states.json")).CreateSnapshot();
			Assert.Equal([items[0].Option.Key, items[1].Option.Key],
				ModExporter.InitialAppearance(items, snapshot.Nodes[new(id)], snapshot, states, default));
			Assert.True(ModExporter.ValidAppearance(items, [items[1].Option.Key]));
			Assert.True(ModExporter.ValidAppearance(items, [.. items.Select(item => item.Option.Key)]));
			Assert.False(ModExporter.ValidAppearance(items, ["stale"]));
			var archive = await exporter.ExportAppearanceAsync(items, [items[0].Option.Key, items[2].Option.Key], root, default);
			using var zip = ZipFile.OpenRead(archive);
			Assert.Equal(9, zip.Entries.Count);
			foreach (var (index, expected) in new[] { "base", "fabric", "white" }.Select((value, index) => (index, value)))
				foreach (var suffix in new[] { "", ".gpu_resources", ".stream" })
				{
					using var reader = new StreamReader(zip.GetEntry($"9ba626afa44a3aa3.patch_{index}{suffix}")!.Open());
					Assert.Equal(expected, reader.ReadToEnd());
				}
		}
		finally { HD2ModCore.Ias.IasFileTree.Delete(root); }
	}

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
