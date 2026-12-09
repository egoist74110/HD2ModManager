using System.IO.Compression;
using System.Text.Json;
using Xunit;
using static IasLegacyRoleCompatibility;

namespace HD2ModCore.Tests;

public sealed class IasLegacyRoleCompatibilityTests : IDisposable
{
	private const string Worker200 = "09FAC486139D24B81B2916EBD3A33A073F4A4785EDD4D0D68B8654B3EF2C5752";
	private const string Worker202 = "77181BC27AEEEF05B301ADB85FA8ECE3D8FAFF36DDEE32ED96F0D534B1BFF126";
	private const string Wendy = "f24765287b544ae3bac28f3c302251f1";
	private const string Milfy = "deca3070d87752dc9f291677f680b2c7";
	private const string ConvertAnchor = "if __name__=='__main__':\n";
	private const string LayersAnchor = "if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):";
	private readonly string _root = Directory.CreateTempSubdirectory("ias-anchors-").FullName;
	private string WorkerPath => Path.Combine(_root, "Assets", "Patch", "Worker.zip");

	[Theory]
	[InlineData(Worker200, Adaptation.AiriLegacy, Adaptation.Milfy)]
	[InlineData(Worker202, Adaptation.AiriColorChoice, Adaptation.None)]
	[InlineData("unknown", Adaptation.AiriColorChoice, Adaptation.None)]
	public void SelectsProfileFromCompanionAndKnownHashes(string hash, object airi, object milfy)
	{
		Assert.Equal(airi, FindAdaptation(AiriGroup, hash));
		Assert.Equal(milfy, FindAdaptation(Milfy, hash));
		Assert.Equal(Adaptation.Wendy, FindAdaptation(Wendy, hash));
		Assert.Equal(Adaptation.None, FindAdaptation("another role", hash));
	}

	[Theory]
	[InlineData(AiriGroup, "convert.py", ConvertAnchor, "configure_airi")]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, "is_wendy_patch_override")]
	public void UnknownWorkerWithUniqueAnchorStagesOnlyRequiredScript(string group, string file, string anchor, string hook)
	{
		const string menu = "        base=self.oldnodes+len(self.newnodes)\r\n" +
			"        assert not self.used.intersection(names) and len(names)==len(set(names))\r\n" +
			"        self.used.update(names);self.newnodes.extend(names)\r\n";
		WriteZip(WorkerPath, (file, anchor.ReplaceLineEndings("\r\n")), ("converter/native_menu_host.py", menu));
		var original = File.ReadAllBytes(WorkerPath);
		var staged = Assert.IsType<StagedWorker>(Stage(_root, Companion(group), _root, message => Assert.Fail(message)));
		Assert.Equal(group == AiriGroup ? Adaptation.AiriColorChoice : Adaptation.Wendy, staged.Role);
		using var worker = ZipFile.OpenRead(Path.Combine(staged.Directory, "Assets", "Patch", "Worker.zip"));
		using var script = new StreamReader(worker.GetEntry(file)!.Open());
		using var menuScript = new StreamReader(worker.GetEntry("converter/native_menu_host.py")!.Open());
		Assert.Contains(hook, script.ReadToEnd());
		Assert.Equal(menu, menuScript.ReadToEnd());
		Assert.NotNull(worker.GetEntry("hd2mm_legacy_roles.py"));
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	[Theory]
	[InlineData(AiriGroup, "convert.py", ConvertAnchor, 0)]
	[InlineData(AiriGroup, "convert.py", ConvertAnchor, 2)]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, 0)]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, 2)]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, -1)]
	public void MissingOrDuplicateAnchorLeavesTheOfficialConverterUntouched(string group, string file, string anchor, int count)
	{
		if (count < 0) WriteZip(WorkerPath, ("other.py", anchor));
		else WriteZip(WorkerPath, (file, string.Concat(Enumerable.Repeat(anchor + "\n", count))));
		var original = File.ReadAllBytes(WorkerPath);
		var warnings = new List<string>();
		Assert.Null(Stage(_root, Companion(group), _root, warnings.Add));
		var warning = Assert.Single(warnings);
		Assert.Contains(file, warning);
		Assert.Contains(anchor.Trim(), warning);
		Assert.Contains(count < 0 ? "文件匹配 0 次" : count == 0 ? "缺失" : "重复", warning);
		Assert.False(Directory.Exists(Path.Combine(_root, "legacy-role")));
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	[Fact]
	public void MissingWorkerReturnsDiagnosticWithoutStaging()
	{
		var warnings = new List<string>();
		Assert.Null(Stage(_root, Companion(AiriGroup), _root, warnings.Add));
		Assert.Contains("Assets/Patch/Worker.zip", Assert.Single(warnings));
		Assert.False(Directory.Exists(Path.Combine(_root, "legacy-role")));
	}

	private string Companion(string group)
	{
		var path = Path.Combine(_root, "companion.zip");
		WriteZip(path, ("mod_group.json", JsonSerializer.Serialize(new { id = group })));
		return path;
	}

	private static void WriteZip(string path, params (string Name, string Contents)[] entries)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
		foreach (var (name, contents) in entries)
		{
			using var writer = new StreamWriter(zip.CreateEntry(name).Open());
			writer.Write(contents);
		}
	}

	public void Dispose() => Directory.Delete(_root, recursive: true);
}
