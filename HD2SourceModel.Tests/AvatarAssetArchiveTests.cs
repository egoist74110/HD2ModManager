using System.IO.Compression;

namespace HD2SourceModel.Tests;

public sealed class AvatarAssetArchiveTests
{
	[Fact]
	public void CentreSkirtChainFollowsTheSideThatAlreadyDrivesThePanel()
	{
		var thigh = new AvatarAssetArchive.Panel(1, 2, System.Numerics.Vector3.UnitX, -System.Numerics.Vector3.UnitX);
		var panels = new Dictionary<int, AvatarAssetArchive.Panel>
		{
			[8] = thigh,
			[9] = thigh with { AnchorSide = -1 },
		};
		var result = AvatarAssetArchive.ResolvePanelWeights([new(8, .9f), new(9, .1f)],
			System.Numerics.Vector3.UnitX, panels);
		Assert.Contains(new SourceVertexWeight(2, .9f), result);
		Assert.Contains(new SourceVertexWeight(9, .1f), result);
		Assert.DoesNotContain(result, w => w.BoneIndex == 1);
	}
	[Fact]
	public void ZippedVrmUsesAuthoredJointRolesAndInverseBind()
	{
		using var buffer = new MemoryStream();
		using var writer = new BinaryWriter(buffer);
		foreach (float p in new float[] { 0,0,0, 1,0,0, 0,1,0 }) writer.Write(p);
		writer.Write(new byte[12]);
		for (int i = 0; i < 3; i++) foreach (float w in new float[] { 1,0,0,0 }) writer.Write(w);
		foreach (float m in new float[] { 1,0,0,0, 0,1,0,0, 0,0,1,0, -1,0,0,1 }) writer.Write(m);
		var bytes = GlbAssetArchiveTests.BuildGlb(new
		{
			asset = new { version = "2.0" }, scene = 0, scenes = new[] { new { nodes = new[] { 0,1 } } },
			nodes = new object[] { new { name = "skin", mesh = 0, skin = 0 }, new { name = "arbitrary", translation = new[] { 2,0,0 } } },
			extensions = new { VRM = new { humanoid = new { humanBones = new[] { new { bone = "hips", node = 1 } } } } },
			skins = new[] { new { joints = new[] { 1 }, inverseBindMatrices = 3 } },
			meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0, JOINTS_0 = 1, WEIGHTS_0 = 2 } } } } },
			buffers = new[] { new { byteLength = buffer.Length } },
			bufferViews = new[] { (0,36), (36,12), (48,48), (96,64) }.Select(p => new { buffer = 0, byteOffset = p.Item1, byteLength = p.Item2 }),
			accessors = new[] { (0,5126,3,"VEC3"),(1,5121,3,"VEC4"),(2,5126,3,"VEC4"),(3,5126,1,"MAT4") }
				.Select(a => new { bufferView = a.Item1, componentType = a.Item2, count = a.Item3, type = a.Item4 })
		}, buffer.ToArray());
		string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".zip");
		try
		{
			using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
			using (var stream = zip.CreateEntry("avatar/avatar.vrm").Open()) stream.Write(bytes);
			Assert.True(SourceAssetArchive.IsSupportedPath(path));
			using var archive = SourceAssetArchive.Open(path);
			var (character, modelPath, _, _) = SourceAssetArchive.ReadCharacter(archive, path);
			Assert.Equal("avatar/avatar.vrm", modelPath);
			var pelvis = Assert.Single(character.Model.Bones, b => b.Name == "ValveBiped.Bip01_Pelvis");
			Assert.Equal("arbitrary", pelvis.OriginalName);
			Assert.Equal(2 / 0.0254, pelvis.WorldOrigin.X, 4);
			Assert.Equal(1 / 0.0254, character.Geometry.Vertices.Min(v => v.Position.X), 4);
			Assert.All(character.Geometry.Vertices, v => Assert.Equal(new SourceVertexWeight(pelvis.Index, 1), Assert.Single(v.Influences())));
		}
		finally { File.Delete(path); }
	}
}
