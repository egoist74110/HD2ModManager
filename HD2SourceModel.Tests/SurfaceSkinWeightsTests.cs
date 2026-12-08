using HD2SourceModel;
using Xunit;
using SurfaceBone = HD2SourceModel.SurfaceSkinWeights.SurfaceBone;

namespace HD2SourceModel.Tests;

public sealed class SurfaceSkinWeightsTests
{
	[Fact]
	public void Appendages_FollowTheirSurfaceRootsAcrossASeam()
	{
		Vec3[] points =
		[
			new(0, 0, .53), new(.025, .035, .54), new(0, .045, .57),
			new(0, .015, .90), new(.025, .035, .91), new(0, .040, .87),
			new(0, .015, .90), new(.025, .035, .91),
			new(.035, .16, .84), new(.19, .16, .76),
			new(.04, .16, .48), new(.07, .16, .32),
			new(.16, .02, .76), new(.22, .02, .76), new(.32, .02, .76),
			new(.06, .01, .22), new(.08, .01, .18), new(.06, .02, .14),
			new(.36, .03, .68), new(.37, .03, .68), new(.36, .04, .67),
		];
		SourceTriangle[] triangles =
		[
			new(0, 1, 2, 0), new(2, 3, 4, 0), new(3, 4, 5, 0),
			new(6, 7, 8, 0), new(7, 8, 9, 0),
			new(1, 2, 10, 0), new(1, 10, 11, 0),
			new(2, 12, 13, 0), new(12, 13, 14, 0),
			new(0, 15, 16, 0), new(15, 16, 17, 0), new(18, 19, 20, 0),
		];
		SurfaceBone[] bones =
		[
			new("Pelvis", new(0, 0, .51), new(0, 0, .62)),
			new("Head1", new(0, 0, .86), new(0, 0, .96)),
			new("L_Forearm", new(.12, 0, .76), new(.24, 0, .76)),
			new("L_Hand", new(.24, 0, .76), new(.35, 0, .76)),
			new("L_Calf", new(.07, 0, .28), new(.07, 0, .10)),
		];
		int[] guesses = [0, 0, 0, 1, 1, 1, 1, 1, 2, 2, 4, 4, 2, 2, 3, 4, 4, 4, 2, 2, 2];
		var skinned = points.Select((point, i) => Vertex(point, guesses[i])).ToArray();
		var separateCloth = skinned[18..];

		SurfaceSkinWeights.Apply(points, triangles, skinned, bones);

		Assert.Equal(1, skinned[9].Weight0.BoneIndex);
		Assert.Equal(0, skinned[11].Weight0.BoneIndex);
		Assert.Equal(2, skinned[13].Weight0.BoneIndex);
		Assert.Equal(3, skinned[14].Weight0.BoneIndex);
		Assert.Equal(4, skinned[17].Weight0.BoneIndex);
		Assert.Equal(skinned[3].Influences(), skinned[6].Influences());
		Assert.Equal(separateCloth, skinned[18..]);
		Assert.All(skinned, vertex => Assert.InRange(vertex.Influences().Sum(weight => weight.Weight), .9999f, 1.0001f));
	}

	[Fact]
	public void DenserDetachedCloth_DoesNotDisplaceTheBodySurface()
	{
		var points = new List<Vec3> { new(0, .02, .57), new(.02, .02, .58), new(0, .02, .90), new(.02, .02, .91) };
		var triangles = new List<SourceTriangle> { new(0, 1, 2, 0), new(1, 2, 3, 0) };
		for (var i = 0; i < 12; i++)
		{
			points.Add(new(.14 + .008 * i, .018, .76 + .006 * (i % 2)));
			if (i >= 2) triangles.Add(new(i + 2, i + 3, i + 4, 0));
		}
		var skinned = points.Select((point, i) => i < 2 ? Vertex(point, 0)
			: i < 4 ? Vertex(point, 1) : Vertex(point, 2) with { Weight0 = new(2, .7f), Weight1 = new(0, .3f) }).ToArray();
		var cloth = skinned[4..];
		SurfaceBone[] bones =
		[
			new("Pelvis", new(0, 0, .51), new(0, 0, .62)),
			new("Head1", new(0, 0, .86), new(0, 0, .96)),
			new("L_Forearm", new(.12, 0, .76), new(.24, 0, .76)),
		];

		SurfaceSkinWeights.Apply(points.ToArray(), triangles, skinned, bones);

		Assert.Equal(cloth, skinned[4..]);
	}

	[Fact]
	public void SurfaceWithNoReliableSeeds_KeepsSpatialWeights()
	{
		Vec3[] points = [new(0, .3, .3), new(.1, .3, .3), new(.1, .4, .3)];
		var skinned = points.Select(point => Vertex(point, 0)).ToArray();
		var before = skinned.ToArray();

		SurfaceSkinWeights.Apply(points, [new(0, 1, 2, 0)], skinned,
			[new("Pelvis", new(0, 0, .51), new(0, 0, .62))]);

		Assert.Equal(before, skinned);
	}

	private static SourceVertex Vertex(Vec3 point, int bone)
		=> new(point, new(0, 0, 1), 0, 0, new(bone, 1), default, default);
}
