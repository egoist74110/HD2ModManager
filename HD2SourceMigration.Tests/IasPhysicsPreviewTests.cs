using System.Text;
using System.Numerics;
using HD2SourceMigration.AutoPhysics;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasConversion;

namespace HD2SourceMigration.Tests;

public sealed class IasPhysicsPreviewTests
{
	[Fact]
	public void WalkKeepsTheUnsimulatedInputOfEveryLayerSeparateFromBothReplays()
	{
		var mesh = IasFitModel.Create("part", [new([new(0,0,0), new(1,0,0), new(0,1,0)], [0,1,2])
			{ SkinData = new(null!, [[(0,1f)], [(0,1f)], [(0,1f)]]) }]);
		IasPreviewPart part = new(new("", null!, []));
		IasPhysicsClip Clip(float x) => new(mesh, [HD2SourceModel.Mat4.Identity],
			new([new(), new() { [0] = [x,0,0,0,0,0,1] }], 1d/30, 1, 1, 0, new(0,0,0,0,0,0)));
		var hair = new IasPhysicsScene.Layer(part, mesh, Clip(2), Clip(3), null, null, Walk: Clip(1));
		var body = new IasPhysicsScene.Layer(part, mesh, Clip(4), null, null, null, Walk: Clip(4));
		var scene = new IasPhysicsScene([hair, body]) { Motion = 3 };
		Assert.True(scene.HasWalkReference);
		Assert.True(scene.HasComparison);
		Assert.Equal(1, scene.WalkFrame(1, default).Meshes[0].Points[0].X);
		Assert.Equal(2, scene.Frame(1, default, false).Meshes[0].Points[0].X);
		Assert.Equal(3, scene.Frame(1, default, true).Meshes[0].Points[0].X);
		Assert.Equal(4, scene.WalkFrame(1, default).Meshes[1].Points[0].X);
		Assert.Equal(4, scene.Frame(1, default, true).Meshes[1].Points[0].X);
		Assert.Throws<OperationCanceledException>(() => scene.WalkFrame(1, new(true)));
		Assert.False(new IasPhysicsScene([hair]) { Motion = 1 }.HasWalkReference);
		var missing = new IasPhysicsScene([hair, body with { Walk = null }]) { Motion = 3 };
		Assert.False(missing.HasWalkReference);
		Assert.Throws<InvalidOperationException>(() => missing.WalkFrame(1, default));
	}

	[Fact]
	public async Task FailedMirrorCanBeViewedButCannotBeWrittenEvenDirectly()
	{
		var mesh = IasFitModel.Create("part",[new([new(0,0,0),new(1,0,0),new(0,1,0)],[0,1,2])
			{ SkinData = new(null!,[[],[],[]]) }]);
		IasPreviewPart part = new(new("",null!,[]));
		var clip = new IasPhysicsClip(mesh,[],new([new()],1d/30,1,1,0,new(0,0,0,0,0,0)));
		var scene = new IasPhysicsScene([new(part,mesh,clip,clip,"return {}","")])
			{ IsOutfit = true, Actions = 4, PreviewOnlyReason = "只读" };
		Assert.True(scene.HasComparison);
		Assert.False(scene.Improved);
		Assert.False(scene.CanApply);
		Assert.Single(scene.Frame(0,default).Meshes);
		await Assert.ThrowsAsync<InvalidOperationException>(() => scene.WritePatchesAsync("unused",default));
		await Assert.ThrowsAsync<InvalidOperationException>(() => scene.VerifyArchiveAsync("unused",default));
	}

	[Theory]
	[InlineData("unit")]
	[InlineData("[\"unit\"]")]
	public void MatchesDefinitionToUnitAcrossFilesWithoutSource(string key)
	{
		var dir = Directory.CreateTempSubdirectory();
		try
		{
			var mesh = Write(dir, 42, PatchUnitMeshReader.UnitTypeId, "");
			var data = Write(dir, 99, LuaAssetKeys.LuaTypeId,
				"return {" + key + "=\"000000000000002a\",definition={[\"chains\"]={}}}");
			var part = Assert.Single(IasStandardConverter.PreviewParts([mesh, data], default));
			Assert.Equal("000000000000002a", part.Id);
			Assert.Throws<InvalidDataException>(() => IasStandardConverter.PreviewParts([mesh], default));
			Assert.Throws<InvalidDataException>(() => IasStandardConverter.PreviewParts([data], default));
			Assert.Throws<InvalidDataException>(() => IasStandardConverter.PreviewParts([mesh, mesh, data], default));
			Assert.Throws<OperationCanceledException>(() => IasStandardConverter.PreviewParts([data], new(true)));
			File.WriteAllBytes(data, new byte[3]);
			Assert.Throws<EndOfStreamException>(() => IasStandardConverter.PreviewParts([data], default));
		}
		finally { dir.Delete(true); }
	}

	[Theory]
	[InlineData(0, true)]
	[InlineData(1, false)]
	[InlineData(3, false)]
	public void ReusesOnlyIsolatedSkinWithUnweightedTip(int outside, bool expected)
	{
		var bones = Enumerable.Range(0, 4).Select(i => new AnalysisBone(i, $"b{i}", i-1, Vector3.UnitY * (i * 0.05f), (uint)i)).ToArray();
		var vertices = new[] { 1, 2, outside }.Select(i => new AnalysisVertex(Vector3.Zero, Vector3.UnitZ, [new(i, 1)])).ToArray();
		var mesh = new AnalysisMesh(0, "a", "default", vertices, []);
		var part = new PartCandidate("test", PartCategory.LongHair, PartConfidence.High, "", 0, "b0",
			[new(0, "a", 2, [0, 1]) { FreeVertexIndices = [0, 1] }], null);
		var chain = PatchAutoPhysics.ExistingAccessory(new("test", bones, [mesh]), part,
			new HashSet<string> { "b1", "b2", "b3" }, out var rig);
		Assert.True(rig);
		Assert.Equal(expected, chain?.ExistingSkin ?? false);
		if (expected) Assert.Equal(new[] { "b1", "b2", "b3" }, chain!.Bones);
	}

	private static string Write(DirectoryInfo dir, ulong id, ulong type, string text)
	{
		var path = Path.Combine(dir.FullName, $"{id:x16}.patch_0");
		using var file = File.Create(path);
		using var w = new BinaryWriter(file);
		w.Write(4026531857u);
		w.Write(1);
		w.Write(1);
		file.Position = 72;
		w.Write(0UL);
		w.Write(type);
		w.Write(1UL);
		w.Write(0x0000004000000010UL);
		w.Write(id);
		w.Write(type);
		w.Write(184UL);
		file.Position = 160;
		var bytes = Encoding.UTF8.GetBytes(text);
		w.Write(bytes.Length + 8);
		file.Position = 184;
		w.Write(0UL);
		w.Write(bytes);
		return path;
	}
}
