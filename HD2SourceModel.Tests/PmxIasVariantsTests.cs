using System.Numerics;

namespace HD2SourceModel.Tests;

public sealed class PmxIasVariantsTests
{
	private static PmxModel Fixture()
	{
		SourceVertex Vertex(int index) => new(new(index % 2, index / 2 % 2, index / 4), new(0, 0, 1), 0, 0,
			new(index < 4 ? 0 : 1, 1), default, default);
		SourceTriangle[] triangles = [.. Enumerable.Repeat(new SourceTriangle(0, 1, 2, 0), 150),
			new(4, 5, 6, 1), new(4, 7, 5, 1), new(4, 6, 7, 1), new(5, 7, 6, 1)];
		var geometry = new SourceGeometry(Enumerable.Range(0, 8).Select(Vertex).ToArray(), triangles,
			[new("PMX", "base", 0, 8, 0, triangles.Length)]);
		return new("base", [new(0, "root", -1, default, default, null) { IsPmxHumanoid = true },
			new(1, "unknown", 0, default, default, null)], geometry, ["body.png", "a.png"],
			[new("Body", Vector4.One, 0, false, 450), new("001", Vector4.One, 1, false, 12)], 0, false);
	}

	[Fact]
	public void UnnamedRigidClosedPartNeedsItsOwnJointAndNoSharedSeam()
	{
		var model = Fixture();
		var inferred = Assert.Single(PmxAssetArchive.InferAccessories(model).VisibilityOptions);
		Assert.Equal([1], inferred.Materials);
		Assert.True(inferred.DefaultEnabled);
		var vertices = model.Geometry.Vertices.ToArray();
		vertices[4] = vertices[4] with { Position = vertices[0].Position };
		Assert.Empty(PmxAssetArchive.InferAccessories(model with { Geometry = model.Geometry with { Vertices = vertices } }).VisibilityOptions);
		model.Bones[1] = model.Bones[1] with { IsPmxHumanoid = true };
		Assert.Empty(PmxAssetArchive.InferAccessories(model).VisibilityOptions);
	}

	[Theory]
	[InlineData("Face")]
	[InlineData("眼球")]
	[InlineData("肌肤")]
	[InlineData("高光")]
	public void ProtectedSurfacesNeverBecomeAccessory(string name)
	{
		var model = Fixture();
		model.Materials[1] = model.Materials[1] with { Name = name };
		Assert.Empty(PmxAssetArchive.InferAccessories(model).VisibilityOptions);
	}

	[Fact]
	public void ExistingSwitchWinsAndCoincidentHiddenStyleReplacesBase()
	{
		var model = Fixture();
		var authored = new SourceVisibilityOption("原开关", [1], null, true);
		Assert.Same(authored, Assert.Single(PmxAssetArchive.InferAccessories(model with { VisibilityOptions = [authored] }).VisibilityOptions));
		var triangles = model.Geometry.Triangles;
		var hidden = model.Materials[1] with { Name = "002", Texture = 2, Diffuse = new(1, 1, 1, 0) };
		model = model with { Materials = [.. model.Materials, hidden], Textures = [.. model.Textures, "b.png"],
			Geometry = model.Geometry with { Triangles = [.. triangles, .. triangles.TakeLast(4).Select(t => t with { MaterialIndex = 2 })] } };
		var choices = PmxAssetArchive.InferAccessories(model).VisibilityOptions;
		Assert.Equal(2, choices.Count);
		Assert.NotNull(choices[0].ExclusiveGroup);
		Assert.Equal(choices[0].ExclusiveGroup, choices[1].ExclusiveGroup);
		Assert.True(choices[0].DefaultEnabled);
		Assert.False(choices[1].DefaultEnabled);
	}

	[Fact]
	public void SiblingsReuseBaseAndRemapOnlyChangedPart()
	{
		var model = Fixture();
		var other = Fixture();
		other.Textures[1] = "blue.png";
		var merged = Assert.IsType<PmxModel>(PmxAssetArchive.CombineVariants(model, "A", [("B", other)]));
		Assert.Equal(12, merged.Geometry.Vertices.Count);
		Assert.Equal(158, merged.Geometry.Triangles.Count);
		Assert.Equal("blue.png", merged.Textures[merged.Materials[2].Texture]);
		Assert.Equal([1], merged.VisibilityOptions[0].Materials);
		Assert.Equal([2], merged.VisibilityOptions[1].Materials);
		other.Bones[1] = other.Bones[1] with { ParentIndex = -1 };
		Assert.Null(PmxAssetArchive.CombineVariants(model, "A", [("B", other)]));
		Assert.Null(PmxAssetArchive.CombineVariants(model, "A", [("B", Fixture())]));
	}
}
