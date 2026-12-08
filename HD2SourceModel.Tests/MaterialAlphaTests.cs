namespace HD2SourceModel.Tests;

public sealed class MaterialAlphaTests
{
	[Theory]
	[InlineData(999, 1, 0, MaterialAlphaMode.Opaque)]
	[InlineData(998, 2, 0, MaterialAlphaMode.Cutout)]
	[InlineData(900, 81, 19, MaterialAlphaMode.Cutout)]
	[InlineData(900, 80, 20, MaterialAlphaMode.Translucent)]
	[InlineData(0, 1000, 0, MaterialAlphaMode.Cutout)]
	[InlineData(0, 0, 1000, MaterialAlphaMode.Translucent)]
	public void ClassifiesCoveredTexelsAtThresholds(int opaque, int transparent, int intermediate, MaterialAlphaMode mode)
	{
		var rgba = new byte[4000];
		for (int i = 0; i < 1000; i++)
			rgba[i * 4 + 3] = i < opaque ? (byte)250 : i < opaque + transparent ? (byte)5 : (byte)249;
		SourceVertex[] vertices = [Vertex(0, 0), Vertex(1, 0), Vertex(1, 1), Vertex(0, 1)];
		var alpha = MaterialAlpha.Measure(rgba, 1000, 1, vertices, [new(0, 1, 2, 0), new(0, 2, 3, 0)]);
		Assert.Equal(new MaterialAlpha(opaque, transparent, intermediate), alpha);
		Assert.Equal(mode, alpha.Mode);
	}

	[Fact]
	public void IgnoresAtlasPaddingAndCountsOverlappingTrianglesOnce()
	{
		var rgba = new byte[4 * 5 * 5];
		foreach (var index in new[] { 0, 1, 2, 5, 6, 10 }) rgba[4 * index + 3] = 255;
		SourceVertex[] vertices = [Vertex(0, 1), Vertex(.5f, 1), Vertex(0, .5f)];
		var alpha = MaterialAlpha.Measure(rgba, 5, 5, vertices, [new(0, 1, 2, 0), new(0, 2, 1, 0)]);
		Assert.Equal(new MaterialAlpha(6, 0, 0), alpha);
		var sourceVertices = vertices.Select(vertex => vertex with { V = 1 - vertex.V }).ToArray();
		Assert.Equal(alpha, MaterialAlpha.Measure(rgba, 5, 5, sourceVertices, [new(0, 1, 2, 0)], topOriginV: true));
	}

	[Fact]
	public void WrapsTrianglesAcrossTileBoundariesWithoutFillingTheirBoundingBox()
	{
		var rgba = new byte[4 * 5 * 5];
		foreach (var index in new[] { 0, 1, 3, 4, 5, 8, 9, 13 }) rgba[4 * index + 3] = 255;
		SourceVertex[] vertices = [Vertex(.75f, 1), Vertex(1.25f, 1), Vertex(.75f, .5f)];
		var alpha = MaterialAlpha.Measure(rgba, 5, 5, vertices, [new(0, 1, 2, 0)]);
		Assert.Equal(new MaterialAlpha(8, 0, 0), alpha);
	}

	private static SourceVertex Vertex(float u, float v) => new(default, default, u, v, default, default, default);
}
