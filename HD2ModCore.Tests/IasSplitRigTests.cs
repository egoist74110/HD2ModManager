using System.IO.Compression;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Ias;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasSplitRigTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory("split-input-").FullName;

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public async Task PairByProjectArchiveAndUnit(bool reverse, bool broken)
	{
		var project = Guid.NewGuid().ToString("N");
		var archive = Guid.NewGuid().ToString("N")[..16];
		var id = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
		var source = Path.Combine(_root, archive + ".patch_0");
		var header = new byte[72];
		BitConverter.GetBytes(4026531857u).CopyTo(header, 0);
		File.WriteAllBytes(source, header);
		var main = Path.Combine(_root, "unrelated-name");
		await new PatchArchiveWriter().WriteAsync(source, main, [],
			[new(new(PatchUnitMeshReader.UnitTypeId, id), new byte[128], [], [])]);
		var rig = Path.Combine(_root, "other.zip");
		using (var zip = ZipFile.Open(rig, ZipArchiveMode.Create))
		{
			zip.CreateEntry($"HD2IndependentRig/{project}.{archive}.rigbin");
			using var writer = new StreamWriter(zip.CreateEntry("HD2IndependentRig/routing.isolation.ini").Open());
			writer.WriteLine($"archive=0x{archive}");
			writer.WriteLine($"unit=0x1,0x{id:x16}");
			if (broken) writer.WriteLine($"free_route=p,o,0x1,0x{id:x16},0x{id+1:x16}");
		}
		using var workspace = new IasDropWorkspace();
		var inputs = new List<IasInputContents> { await workspace.InspectAsync(main, default), await workspace.InspectAsync(rig, default) };
		if (reverse) inputs.Reverse();
		if (broken)
		{
			Assert.Throws<InvalidDataException>(() => workspace.CombineRigMembers(inputs, default));
			return;
		}
		Assert.True(workspace.CombineRigMembers(inputs, default));
		var companion = Assert.Single(inputs.SelectMany(i => i.Companions));
		using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(companion, "mod_group.json")));
		Assert.Equal(project, json.RootElement.GetProperty("members")[0].GetProperty("project").GetString());
		Assert.Equal("unrelated-name", json.RootElement.GetProperty("name").GetString());
		Assert.False(workspace.CombineRigMembers(inputs, default));
	}

	[Fact]
	public async Task ExistingGroupedCompanionKeepsItsOwnManifest()
	{
		var path = Path.Combine(_root, "mod_group.json");
		File.WriteAllText(path, "{}");
		using var workspace = new IasDropWorkspace();
		var input = await workspace.InspectAsync(_root, default);
		Assert.False(workspace.CombineRigMembers([input], default));
		Assert.Equal(_root, Assert.Single(input.Companions));
	}

	public void Dispose() => TestDirectory.Delete(_root);
}
