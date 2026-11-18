using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2SourceModel;
using Xunit;

namespace HD2ModCli.Tests;

[Collection("cli-console")]
public sealed class ModProvenanceCliTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "hd2-cli-provenance-" + Guid.NewGuid().ToString("N"));

	public void Dispose()
	{
		if (Directory.Exists(_root))
		{
			foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
				File.SetAttributes(file, FileAttributes.Normal);
			Directory.Delete(_root, recursive: true);
		}
	}

	[Fact]
	public async Task CliModShow_And_ModExportApply_BackfillProvenanceInMemory_WithoutTriggeringInputDrift()
	{
		var managerRoot = Path.Combine(_root, "manager");
		var libraryRoot = Path.Combine(_root, "library");
		var modDir = Path.Combine(libraryRoot, "l4d2-port-mod");
		Directory.CreateDirectory(managerRoot);
		Directory.CreateDirectory(Path.Combine(modDir, "sectional"));

		await File.WriteAllTextAsync(
			Path.Combine(managerRoot, "settings.json"),
			JsonSerializer.Serialize(new { ModLibraryFolder = libraryRoot, ConverterNickname = "CLI测试转换者" }));

		// 写入一个带 addoninfo.txt 的来源 .vpk，但刻意不在磁盘上预创建 .hd2modmanager-provenance.json
		WriteMinimalVpk(
			Path.Combine(modDir, "zoey_port.vpk"),
			"\"AddonInfo\" { addonTitle \"Zoey Tactical Gear\" addonAuthor \"ValveCommunityAuthor\" addonURL0 \"https://steamcommunity.com/sharedfiles/filedetails/?id=3123456789\" }");
		await File.WriteAllTextAsync(Path.Combine(modDir, "sectional", "9ba626afa44a3aa3.patch_0"), "sectional-patch");

		var nodeId = ModNodeId.New();
		var node = new ModNode(
			nodeId,
			"l4d2-port-mod",
			new ModNodeMetadata("战术佐伊移植版", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
			[new PatchGroupKey("9ba626afa44a3aa3", 0)],
			[]);
		var snapshot = new LibrarySnapshot(
			1,
			DateTimeOffset.UtcNow,
			new Dictionary<ModNodeId, ModNode> { [nodeId] = node },
			Array.Empty<Profile>());
		await new JsonModLibraryStore(new StoragePaths(managerRoot, libraryRoot), allowLegacyMigration: false).SaveAsync(snapshot);

		var selector = nodeId.Value.ToString("D");

		// 1. mod show --json 只读查询：返回内存补全的 provenance 投影，且不改动磁盘
		var show = await CliTestConsole.RunCapturedAsync(
			"mod", "show", selector,
			"--manager-root", managerRoot,
			"--library", libraryRoot,
			"--json");
		Assert.Equal(0, show.ExitCode);
		using (var showJson = show.ParseJson())
		{
			var prov = showJson.RootElement.GetProperty("mod").GetProperty("provenance");
			Assert.Equal(JsonValueKind.Object, prov.ValueKind);
			Assert.False(prov.GetProperty("persistedOnDisk").GetBoolean());
			Assert.Equal(1, prov.GetProperty("activeSourceCount").GetInt32());
			var src = Assert.Single(prov.GetProperty("activeSources").EnumerateArray());
			Assert.Equal("Zoey Tactical Gear", src.GetProperty("originalTitle").GetString());
			Assert.Equal("ValveCommunityAuthor", src.GetProperty("originalAuthor").GetString());
			Assert.Equal("3123456789", src.GetProperty("workshopId").GetString());
		}

		Assert.False(File.Exists(ModProvenanceFile.GetPath(modDir)));

		// 2. mod export plan -> validate -> apply：通过严格的导出前后源目录指纹核验（InputFingerprint 零漂移）
		var planPath = Path.Combine(_root, "export-plan.json");
		var exportOut = Path.Combine(_root, "exports");

		var planned = await CliTestConsole.RunCapturedAsync(
			"mod", "export", "plan", selector,
			"--manager-root", managerRoot,
			"--library", libraryRoot,
			"--output", planPath,
			"--json");
		Assert.Equal(0, planned.ExitCode);

		var applied = await CliTestConsole.RunCapturedAsync(
			"mod", "export", "apply",
			"--plan", planPath,
			"--manager-root", managerRoot,
			"--library", libraryRoot,
			"--output", exportOut,
			"--confirm", "--json");
		Assert.True(applied.ExitCode == 0, $"stdout={applied.StandardOutput}; stderr={applied.StandardError}");

		string zipPath;
		using (var applyJson = applied.ParseJson())
		{
			zipPath = applyJson.RootElement.GetProperty("execution").GetProperty("zipPath").GetString()!;
		}

		using var zip = ZipFile.OpenRead(zipPath);
		Assert.NotNull(zip.GetEntry(ModProvenanceFile.CreditsFileName));
		Assert.NotNull(zip.GetEntry(ModProvenanceFile.FileName));
		Assert.False(File.Exists(ModProvenanceFile.GetPath(modDir)));
	}

	private static void WriteMinimalVpk(string path, string addonInfoText)
	{
		var payload = Encoding.UTF8.GetBytes(addonInfoText);
		var tree = new List<byte>();
		tree.AddRange(Encoding.ASCII.GetBytes("txt")); tree.Add(0);
		tree.AddRange(Encoding.ASCII.GetBytes(" ")); tree.Add(0);
		tree.AddRange(Encoding.ASCII.GetBytes("addoninfo")); tree.Add(0);
		var header = new byte[18];
		BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), 0x7FFF);
		BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)payload.Length);
		BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(16), 0xFFFF);
		tree.AddRange(header);
		tree.Add(0);
		tree.Add(0);
		tree.Add(0);

		var bytes = new byte[12 + tree.Count + payload.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), VpkArchive.Magic);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)tree.Count);
		tree.CopyTo(bytes, 12);
		payload.CopyTo(bytes, 12 + tree.Count);
		File.WriteAllBytes(path, bytes);
	}
}
