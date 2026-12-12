using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxShoulderSegmentationTests
{
	[Theory]
	[InlineData(true, false)]
	[InlineData(false, false)]
	[InlineData(true, true)]
	[InlineData(false, true)]
	public void SleeveFollowsArm_WhileConnectedBackKeepsClavicle(bool left, bool reorder)
	{
		var side = left ? "l" : "r";
		var arm = left ? BodyRegion.LeftArm : BodyRegion.RightArm;
		var resolver = new BodyRegionResolver(new Hd2Rig([
			new Hd2RigBone(0, "chest", -1, Mat4.Identity),
			new Hd2RigBone(1, $"{side}_clavicle", 0, Mat4.Identity),
			new Hd2RigBone(2, $"{side}_shoulder", 1, Mat4.Identity),
		]));
		int Source(int bone) => reorder ? 2 - bone : bone;
		var resolved = Enumerable.Range(0, 3).ToDictionary(Source, bone => bone);
		SourceVertex Vertex(int x, int y, int bone, float weight = 1) =>
			new(new Vec3(x, y, 0), new Vec3(0, 0, 1), 0, 0, new(Source(bone), weight),
				new(Source(1), 1 - weight), default);
		SourceVertex[] vertices =
		[
			// Joined jacket. The material seam duplicates two vertices.
			Vertex(0, 0, 0), Vertex(1, 0, 1), Vertex(1, 1, 1),
			Vertex(1, 0, 1), Vertex(1, 1, 1), Vertex(2, 1, 2), Vertex(2, 0, 2),
			// Separate sleeve touches the jacket at a single point. Its lip is chest-dominant.
			Vertex(1, 1, 0, .8f), Vertex(1, 2, 0, .7f), Vertex(2, 2, 2),
			// Back panel has no arm anchor, even where the shoulder narrowly wins.
			Vertex(3, 0, 0), Vertex(4, 0, 2, .51f), Vertex(4, 1, 1),
		];
		SourceTriangle[] triangles = [new(0, 1, 2, 0), new(3, 4, 5, 1), new(5, 6, 3, 1),
			new(7, 8, 9, 2), new(10, 11, 12, 3)];
		if (reorder)
			Array.Reverse(triangles);
		var name = reorder ? "001" : "Jacket";
		var geometry = new SourceGeometry(vertices, triangles,
			[new SourceGeometryPart(name, name, 0, vertices.Length, 0, triangles.Length)]);
		var bones = resolver.Bones.Select(b => new SourceBone(Source(b.Index), reorder ? "001" : b.Name,
			b.ParentIndex < 0 ? -1 : Source(b.ParentIndex), Mat4.Identity, Mat4.Identity, null))
			.OrderBy(b => b.Index).ToArray();
		var model = new SourceModelDocument(0, name, 0, bones, [], [name, name, name, name], []);
		var original = vertices.ToArray();
		var regions = SourceSegmentation.ResolveVertexRegions(geometry, resolver, resolved);
		PmxShoulderSegmentation.Refine(geometry, resolver, resolved, regions);
		var split = SourceSegmentation.Split(model, geometry, regions);
		var assignment = split.Groups.SelectMany(g => g.TriangleIndices.Select(t => (triangles[t].A, g.Region)))
			.ToDictionary(pair => pair.A, pair => pair.Region);
		Assert.Equal(5, assignment.Count);
		Assert.Equal(BodyRegion.Chest, assignment[0]);
		Assert.Equal(BodyRegion.Chest, assignment[3]);
		Assert.Equal(arm, assignment[5]);
		Assert.Equal(arm, assignment[7]);
		Assert.Equal(BodyRegion.Chest, assignment[10]);
		Assert.Equal(arm, regions[5]);
		Assert.Equal(arm, regions[6]);
		Assert.Equal(original, vertices);
	}
}
