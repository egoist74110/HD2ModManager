using System.Text;
using static HD2SourceModel.Tests.GmaArchiveTests;
using static HD2SourceModel.Tests.SourceFormatFixtures;

namespace HD2SourceModel.Tests;

public sealed class GmodCharacterTests
{
	[Fact]
	public void SameCharacterInGmaAndVpkHasTheSameGeometryRigAndMaterials()
	{
		var mdl = BuildMdl("player/body", 48, [new BoneSpec("ValveBiped.Bip01_Pelvis", -1)],
			[new BodyPartSpec("body", [new ModelSpec("body", 3, 0, [new MeshSpec(0, 3, 0)])])], ["cloth"]);
		var vvd = BuildVvd([.. Enumerable.Range(0, 3).Select(i =>
			new VertexSpec([1, 0, 0], [0, 0, 0], new Vec3(i, 0, 0), new Vec3(0, 1, 0), 0, 1))]);
		var vtx = BuildVtx(7, 33, [BodyPart(SingleMesh(Group([0, 1, 2], [0, 1, 2])))]);
		const string lua = """
			-- player_manager.AddValidModel("npc", "models/npc/body.mdl")
			// player_manager.AddValidModel("fake", "models/comment/body.mdl")
			/* player_manager.AddValidModel("fake", "models/comment/body.mdl") */
			--[=[ player_manager.AddValidModel("hand", "models/arms/body.mdl") ]=]
			local example = [[ player_manager.AddValidModel("npc", "models/npc/body.mdl") ]]
			player_manager.AddValidModel('Example',
				'models/PLAYER/body.mdl')
			""";
		var gma = BuildGma(new("models/npc/body.mdl", mdl), new("models/player/body.mdl", mdl),
			new("models/player/body.vvd", vvd), new("models/player/body.dx90.vtx", vtx),
			new("lua/autorun/player.lua", Encoding.UTF8.GetBytes(lua)));
		var vpk = BuildVpk(1, 18, [new("mdl", "models/player", "body", [], mdl),
			new("vvd", "models/player", "body", [], vvd), new("vtx", "models/player", "body.dx90", [], vtx)]);
		var vpkPath = WriteTempFile(".vpk", vpk);
		try
		{
			using var reference = SourceAssetArchive.Open(vpkPath);
			var expected = SourceCharacter.Read(reference, SourceModelLocator.Resolve(reference, null));
			WithFile(gma, path =>
			{
				using var archive = SourceAssetArchive.Open(path);
				var files = SourceModelLocator.Resolve(archive, null);
				Assert.Equal("models/player/body.mdl", files.Mdl.Path);
				var actual = SourceCharacter.Read(archive, files);
				Assert.Equal(expected.Geometry.Vertices.ToArray(), actual.Geometry.Vertices.ToArray());
				Assert.Equal(expected.Geometry.Triangles.ToArray(), actual.Geometry.Triangles.ToArray());
				Assert.Equal(expected.Model.Bones.Select(b => b.Name), actual.Model.Bones.Select(b => b.Name));
				Assert.Equal(expected.Model.MaterialPaths.ToArray(), actual.Model.MaterialPaths.ToArray());
			});
		}
		finally { File.Delete(vpkPath); }
	}

	[Theory]
	[InlineData("player_manager.AddValidModel('Example', chosenAtRuntime)")]
	[InlineData("-- player_manager.AddValidModel('Example', 'models/player/body.mdl')")]
	[InlineData("player_manager.AddValidModel('Example', 'models/missing/body.mdl')")]
	public void UnresolvedRegistrationDoesNotFallBackToAnUnrelatedModel(string lua)
	{
		WithFile(BuildGma(new("lua/autorun/player.lua", Encoding.UTF8.GetBytes(lua)),
			new("models/npc/body.mdl", [])), path =>
		{
			using var archive = SourceAssetArchive.Open(path);
			Assert.Throws<InvalidDataException>(() => SourceModelLocator.FindModel(archive, null));
		});
	}

	[Fact]
	public void MultipleRegistrationsRequireExplicitSelectionAndSidecarsFromThatModel()
	{
		var script = "player_manager.AddValidModel('A','models/a/body.mdl')\n" +
			"player_manager.AddValidModel('B','models/b/body.mdl')";
		WithFile(BuildGma(new("lua/autorun/models.lua", Encoding.UTF8.GetBytes(script)),
			new("models/a/body.mdl", []), new("models/b/body.mdl", []),
			new("models/b/body.dx90.vtx", [])), path =>
		{
			using var archive = SourceAssetArchive.Open(path);
			Assert.Throws<InvalidDataException>(() => SourceModelLocator.FindModel(archive, null));
			Assert.Equal("models/a/body.mdl", SourceModelLocator.FindModel(archive, "models/a/body.mdl").Path);
			Assert.Throws<InvalidDataException>(() => SourceModelLocator.Resolve(archive, "models/a/body.mdl"));
		});
	}
}
