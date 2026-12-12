using System.Numerics;

namespace HD2SourceModel.Tests;

public sealed class PmxHighlightLayersTests
{
	[Theory]
	[InlineData("Hair", "Hair+")]
	[InlineData("surface_10", "surface_34")]
	[InlineData("repeated", "repeated")]
	public void BakesCoincidentHighlightBySurface(string baseName, string layerName)
	{
		var (model, images) = Sample();
		model.Materials[0] = model.Materials[0] with { Name = baseName };
		model.Materials[1] = model.Materials[1] with { Name = layerName };
		var geometry = PmxAssetArchive.BakeHighlightLayers(model, images, out var baked);

		Assert.Equal(1, Assert.Single(baked));
		Assert.Equal(0, Assert.Single(geometry.Triangles).MaterialIndex);
		Assert.Equal(1, Assert.Single(geometry.Parts).TriangleCount);
		Assert.Equal(new byte[] { 100, 70, 60, 255 }, images[0].Pixels);
	}

	[Theory]
	[InlineData("reordered", true)]
	[InlineData("reversedWinding", false)]
	[InlineData("wrongMultiplicity", false)]
	[InlineData("switchBase", false)]
	[InlineData("switchOverlay", false)]
	[InlineData("differentUv", false)]
	public void MatchesOrientedFacesOnceRegardlessOfOrder(string variant, bool merge)
	{
		var (model, images) = Sample();
		var vertices = model.Geometry.Vertices.ToArray();
		if (variant == "differentUv") vertices[4] = vertices[4] with { U = .25f };
		SourceTriangle[] faces =
		[
			new(0, 1, 2, 0), new(0, 1, 2, 0), new(0, 2, 1, 0),
			new(5, 4, 3, 1), new(4, 5, 3, 1), new(5, 3, 4, 1),
		];
		if (variant == "reversedWinding") faces[3] = new(5, 3, 4, 1);
		if (variant == "wrongMultiplicity") faces[4] = faces[3];
		model = model with
		{
			Materials = model.Materials.Select(m => m with { Name = "X", IndexCount = 9 }).ToArray(),
			Geometry = model.Geometry with { Vertices = vertices, Triangles = faces,
				Parts = [model.Geometry.Parts.Single() with { TriangleCount = 6 }] },
		};
		if (variant is "switchBase" or "switchOverlay")
			model = model with { VisibilityOptions = [new("switch", [variant == "switchBase" ? 0 : 1], null, true)] };

		var result = PmxAssetArchive.BakeHighlightLayers(model, images, out var baked);
		Assert.Equal(merge ? faces[..3] : faces, result.Triangles);
		Assert.Equal(merge, baked.Contains(1));
		Assert.Equal(merge ? 100 : 60, images[0].Pixels[0]);
	}

	[Fact]
	public void ReassignsNearCoincidentFacesWhenOnlyOneBaseFitsTheLastLayerFace()
	{
		var (model, images) = Sample();
		var vertices = model.Geometry.Vertices.Take(3).ToArray();
		var shifted = vertices.Select(v => v with { Position = v.Position + new Vec3(0, 0, .012) });
		var middle = vertices.Select(v => v with { Position = v.Position + new Vec3(0, 0, .006) });
		model = model with
		{
			Materials = model.Materials.Select(m => m with { IndexCount = 6 }).ToArray(),
			Geometry = model.Geometry with
			{
				Vertices = [.. vertices, .. shifted, .. middle],
				Triangles = [new(0, 1, 2, 0), new(3, 4, 5, 0), new(6, 7, 8, 1), new(0, 1, 2, 1)],
				Parts = [model.Geometry.Parts.Single() with { VertexCount = 9, TriangleCount = 4 }],
			},
		};

		PmxAssetArchive.BakeHighlightLayers(model, images, out var baked);
		Assert.Equal(1, Assert.Single(baked));
	}

	[Theory]
	[InlineData("uv")]
	[InlineData("position")]
	[InlineData("normal")]
	[InlineData("weights")]
	[InlineData("visibility")]
	[InlineData("sharedTexture")]
	[InlineData("sameTexture")]
	[InlineData("alpha")]
	[InlineData("aspect")]
	[InlineData("twoBases")]
	[InlineData("twoLayers")]
	public void PreservesSeparateOrAmbiguousLayersEvenWithPlusSuffix(string difference)
	{
		var (model, images) = Sample();
		var vertices = model.Geometry.Vertices.ToArray();
		var triangles = model.Geometry.Triangles.ToList();
		var materials = model.Materials.ToList();
		switch (difference)
		{
			case "uv":
				vertices[4] = vertices[4] with { U = .25f };
				break;
			case "position":
				vertices[4] = vertices[4] with { Position = new(1, 0, .02) };
				break;
			case "normal":
				vertices[4] = vertices[4] with { Normal = new(0, 0, -1) };
				break;
			case "weights":
				vertices[4] = vertices[4] with { Weight0 = new(1, 1) };
				break;
			case "visibility":
				model = model with { VisibilityOptions = [new("switch overlay", [1], null, true)] };
				break;
			case "sharedTexture":
				materials.Add(new("Elsewhere", Vector4.One, 0, false, 3));
				triangles.Add(new(0, 2, 1, 2));
				break;
			case "sameTexture":
				materials[1] = materials[1] with { Texture = 0 };
				break;
			case "alpha":
				images[0].Pixels[3] = 254;
				break;
			case "aspect":
				images[1] = new(2, 1, [220, 130, 90, 128, 220, 130, 90, 128]);
				break;
			case "twoBases":
				materials.Insert(1, new("OtherBase", Vector4.One, 2, false, 3));
				triangles.Insert(1, new(0, 1, 2, 1));
				triangles[2] = triangles[2] with { MaterialIndex = 2 };
				break;
			case "twoLayers":
				materials.Add(materials[1] with { Name = "AnotherLayer", Texture = 2 });
				triangles.Add(new(3, 4, 5, 2));
				break;
		}
		var input = model.Geometry with { Vertices = vertices, Triangles = triangles };
		model = model with { Geometry = input, Materials = materials.ToArray() };
		var unchanged = (byte[])images[0].Pixels.Clone();

		Assert.Same(input, PmxAssetArchive.BakeHighlightLayers(model, images, out var baked));
		Assert.Empty(baked);
		Assert.Equal(unchanged, images[0].Pixels);
	}

	private static (PmxModel, Dictionary<int, SourceRgbaImage>) Sample()
	{
		var surface = new SourceVertex(default, new(0, 0, 1), 0, 0, new(0, 1), default, default);
		SourceVertex[] vertices = [surface, surface with { Position = new(1, 0, 0), U = 1 },
			surface with { Position = new(0, 1, 0), V = 1 }];
		var geometry = new SourceGeometry(
			[.. vertices, .. vertices.Select(v => v with { Position = v.Position + new Vec3(0, 0, .005) })],
			[new(0, 1, 2, 0), new(3, 4, 5, 1)], [new("PMX", "fixture", 0, 6, 0, 2)]);
		var model = new PmxModel("fixture", [], geometry, ["base.png", "layer.png"],
			[new("Hair", Vector4.One, 0, false, 3), new("Hair+", new(1, 1, 1, .5f), 1, false, 3)], 0, false);
		return (model, new() { [0] = new(1, 1, [60, 50, 50, 255]), [1] = new(1, 1, [220, 130, 90, 128]) });
	}
}
