using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public class SourceStrandRefinementTests
{
	private static RetargetInputs Sample(double spacing = 1, bool sharedBase = false, bool missing = false)
	{
		var spring = new SourceJiggleBone(0x31, 30, 200, 50, 7, 50, 7, 0, 0, .61f,
			0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
		var bones = new List<SourceBone>();
		var vertices = new List<SourceVertex>();
		void Bone(int parent, Vec3 p, string? name, bool dynamic = false)
		{
			var bind = RetargetMath.Trans(p);
			bones.Add(new(bones.Count, name, parent, bind.Inverse(), bind, dynamic ? spring : null, "unit"));
		}
		Bone(-1, Vec3.Zero, "ValveBiped.Bip01_Pelvis");
		Bone(0, new(0, 0, 1), "ValveBiped.Bip01_Head1");
		foreach (int side in new[] { -1, 1 })
		{
			for (int i = 0; i < 4; i++)
			{
				int id = bones.Count;
				var point = new Vec3(side * .3, 0, 1 - i * spacing);
				Bone(i == 0 ? 1 : id - 1, point, side < 0 ? null : "coil" + i, i > 0);
				if (missing && i == 2) continue;
				for (int j = 0; j < 20; j++)
					vertices.Add(new(point - new Vec3(0, 0, j * spacing / 20), default, 0, 0,
						new(id, .8f), new(1, .2f), default));
			}
		}
		if (sharedBase) Bone(2, default, "other");
		vertices.Add(new(new(0, 0, 1), default, 0, 0, new(2, .5f), new(6, .5f), default));
		return new("", "", "", new(0, "", 0, bones, [], [], []), new(vertices, [], []), Hd2Rig.Empty);
	}

	[Fact]
	public void SparseStrandsRecoverSevenWeightedBonesAndPreserveBoundary()
	{
		var input = Sample();
		var refined = new HashSet<int>();
		var result = SourceStrandRefinement.Apply(input, refined, default);
		Assert.Equal(14, refined.Count);
		Assert.Equal(16, result.Model.Bones.Count);
		Assert.Null(input.Model.Bones[2].Jiggle);
		Assert.Equal(input.Geometry.Vertices[^1], result.Geometry.Vertices[^1]);
		foreach (var (v, old) in result.Geometry.Vertices.Zip(input.Geometry.Vertices).SkipLast(1))
		{
			Assert.Equal(old.Position, v.Position);
			Assert.Equal(1f, v.Influences().Sum(w => w.Weight), 5);
			Assert.Equal(.2f, v.Influences().Single(w => w.BoneIndex == 1).Weight);
			foreach (var w in v.Influences().Where(w => w.BoneIndex != 1))
				Assert.Equal(old.Position.X, result.Model.Bones[w.BoneIndex].WorldBind.Origin.X);
		}
		var used = result.Geometry.Vertices.SelectMany(v => v.Influences()).Select(w => w.BoneIndex).ToHashSet();
		Assert.True(refined.IsSubsetOf(used));
		Assert.Same(result, SourceStrandRefinement.Apply(result, [], default));
	}

	[Fact]
	public void IsolatedAttachmentSplitsOnlyAnchorAndRejectsSharedIsland()
	{
		var sample = Sample(.3);
		var bones = sample.Model.Bones.ToArray();
		bones[3] = bones[3] with { ParentIndex = 1 };
		var vertices = sample.Geometry.Vertices.Take(80).ToArray();
		for (int i = 0; i < 20; i++)
			vertices[i] = vertices[i] with { Weight0 = new(1, 1), Weight1 = default };
		var triangles = Enumerable.Range(0, 78).Select(i => new SourceTriangle(i, i+1, i+2, 0)).ToArray();
		var input = sample with { Model = sample.Model with { Bones = bones }, Geometry = new(vertices, triangles, []) };
		var result = SourceStrandRefinement.Apply(input, [], default);
		Assert.Equal(bones.Length+1, result.Model.Bones.Count);
		Assert.Equal(bones.Length, result.Model.Bones[3].ParentIndex);
		Assert.Equal(1, result.Model.Bones[^1].ParentIndex);
		foreach (var (old, current) in vertices.Zip(result.Geometry.Vertices))
		{
			Assert.Equal(1f, current.Influences().Sum(w => w.Weight), 5);
			Assert.Equal(old.Influences().Where(w => w.BoneIndex != 1),
				current.Influences().Where(w => w.BoneIndex != 1 && w.BoneIndex != bones.Length));
		}
		Assert.Same(result, SourceStrandRefinement.Apply(result, [], default));
		vertices[0] = vertices[0] with { Weight0 = new(7, 1) };
		Assert.Same(input, SourceStrandRefinement.Apply(input, [], default));
	}

	[Fact]
	public void LockedAxisAndCancellationNeverPublishPartialSkin()
	{
		var input = Sample();
		var bones = input.Model.Bones.Select(b => b.Jiggle is { } p
			? b with { Jiggle = p with { Flags = p.Flags | SourceJiggleBone.PitchConstrained } } : b).ToArray();
		var locked = input with { Model = input.Model with { Bones = bones } };
		Assert.Same(locked, SourceStrandRefinement.Apply(locked, [], default));
		var refined = new HashSet<int>();
		Assert.Throws<OperationCanceledException>(() => SourceStrandRefinement.Apply(input, refined, new CancellationToken(true)));
		Assert.Empty(refined);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void TerminalSkinRequiresARegularSlenderStripRegardlessOfNaming(bool wide)
	{
		var sample = Sample(.4);
		var bones = sample.Model.Bones.Take(6).ToArray();
		bones[2] = bones[2] with { Jiggle = bones[3].Jiggle, Name = wide ? "hair" : null };
		var vertices = sample.Geometry.Vertices.Take(80).ToArray();
		for (int i = 0; i < vertices.Length; i++)
		{
			var p = vertices[i].Position;
			var side = (i % 2 == 0 ? 1 : -1) * (wide ? .65 : .02);
			var tail = i >= 60 ? .16 : 0;
			vertices[i] = vertices[i] with { Position = p + new Vec3(side, 0, -tail) };
		}
		var triangles = Enumerable.Range(0, 78).Select(i => new SourceTriangle(i, i+1, i+2, 0)).ToArray();
		var input = sample with { Model = sample.Model with { Bones = bones }, Geometry = new(vertices, triangles, []) };
		HashSet<int> slender = [], refined = [];
		var result = SourceStrandRefinement.Apply(input, refined, default, slender);
		if (wide)
		{
			Assert.Same(input, result);
			Assert.Empty(slender);
			Assert.Empty(refined);
			return;
		}
		Assert.Equal([2], slender);
		Assert.Equal(8, refined.Count);
		Assert.Equal(10, result.Model.Bones.Count);
		Assert.Equal(5, result.Model.Bones[^1].ParentIndex);
		Assert.Contains(result.Geometry.Vertices, v => v.Influences().Any(w => w.BoneIndex == 9 && w.Weight > .4f));
		foreach (var (v, old) in result.Geometry.Vertices.Zip(vertices))
		{
			Assert.Equal(old.Position, v.Position);
			Assert.Equal(.2f, v.Influences().Single(w => w.BoneIndex == 1).Weight);
			Assert.Equal(1f, v.Influences().Sum(w => w.Weight), 5);
		}
		Assert.Same(result, SourceStrandRefinement.Apply(result, [], default));
		// Two comparable spans cannot prove regular simplification, even
		// with the same terminal clump.
		bones[2] = bones[2] with { Jiggle = null };
		bones[3] = bones[3] with { ParentIndex = 1 };
		Assert.Same(input, SourceStrandRefinement.Apply(input, [], default));
	}

	[Fact]
	public void ShortOrUnsupportedStrandsKeepOriginalData()
	{
		foreach (var input in new[] { Sample(.4), Sample(missing: true) })
			Assert.Same(input, SourceStrandRefinement.Apply(input, [], default));
		var shared = SourceStrandRefinement.Apply(Sample(sharedBase: true), [], default);
		Assert.Null(shared.Model.Bones[2].Jiggle);
		Assert.NotNull(shared.Model.Bones[6].Jiggle);
	}
}
