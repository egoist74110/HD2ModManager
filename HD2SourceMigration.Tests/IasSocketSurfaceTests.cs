using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public class IasSocketSurfaceTests
{
	[Fact]
	public void TorsoSamplingIgnoresHiddenSurfacesLimbsAndDuplicateSeams()
	{
		static RetargetedVertex Vertex(float x, string name) =>
			new(new(x, 0, 1), new(0, 1, 0), 0, 0, [new(Hd2NameHash.Of(name), 1)]);
		var mesh = new RetargetedMesh(
			[Vertex(.101f, "chest"), Vertex(.102f, "spine1"), Vertex(.21f, "r_hand"),
			 Vertex(.31f, "chest"), Vertex(-.1f, "hips")],
			[new(0, [(0, 1, 2), (0, 2, 4)]), new(1, [(0, 3, 4)], DefaultDisabled: true)]);
		var points = VpkExtractor.SampleTorso(mesh);
		Assert.Equal(2, points.Count);
		Assert.Contains(points, point => point[0] == -.1f);
		Assert.Contains(points, point => point[0] is >= .1f and < .11f);
	}
}
