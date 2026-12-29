using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxClothStripsTests
{
	[Fact]
	public void ColumnsOfDifferentLengthGetTheSameNumberOfLinks()
	{
		var result = PmxClothStrips.Apply(Sheet([22, 17, 11]), default);
		foreach (int column in Enumerable.Range(0, 3))
			Assert.Equal(PmxClothStrips.Segments, Chain(result, column).Count);
		// Every remaining link hangs from the one above it and keeps a usable joint.
		foreach (var bone in result.Model.Bones.Where(b => b.PmxMotion is not null))
		{
			Assert.NotNull(bone.PmxMotion!.ClothTip);
			Assert.True(bone.WorldOrigin.Z > bone.PmxMotion.ClothTip!.Value.Z);
		}
		Assert.All(result.Model.PmxPhysics!.Joints, j =>
		{
			Assert.True(result.Model.PmxPhysics.Bodies[j.A].Bone >= 0);
			Assert.True(result.Model.PmxPhysics.Bodies[j.B].Bone >= 0);
		});
	}

	[Fact]
	public void WeightsStayCompleteAndOnlyUseKeptBones()
	{
		var input = Sheet([22]);
		var result = PmxClothStrips.Apply(input, default);
		var kept = Chain(result, 0).Append(0).ToHashSet();
		for (int i = 0; i < input.Geometry.Vertices.Count; i++)
		{
			var weights = result.Geometry.Vertices[i].Influences().ToArray();
			Assert.Equal(1, weights.Sum(w => w.Weight), 4);
			Assert.All(weights, w => Assert.Contains(w.BoneIndex, kept));
			Assert.Equal(input.Geometry.Vertices[i].Position, result.Geometry.Vertices[i].Position);
		}
		// Neighbouring rows change gradually. A jump here folds the cloth.
		double Share(int row) => result.Geometry.Vertices[row].Influences().Where(w => w.BoneIndex == Chain(result, 0)[1]).Sum(w => w.Weight);
		for (int row = 1; row < 22; row++)
			Assert.InRange(Math.Abs(Share(row) - Share(row - 1)), 0, .35);
	}

	[Fact]
	public void StripEndsWhereItsVerticesEnd()
	{
		var input = Sheet([22]);
		var vertices = input.Geometry.Vertices.ToList();
		var last = vertices[21];
		vertices.Add(last with { Position = last.Position - new Vec3(0, 0, 9) });
		var result = PmxClothStrips.Apply(input with { Geometry = input.Geometry with { Vertices = vertices } }, default);
		var end = result.Model.Bones[Chain(result, 0)[^1]].PmxMotion!.ClothTip!.Value;
		Assert.Equal(vertices[^1].Position.Z, end.Z, 3);
	}

	[Fact]
	public void ConnectedSkinJoinsColumnsAndASlitDoesNot()
	{
		var input = Sheet([22, 22, 22]);
		// Skin spans the first two columns. The third one hangs free.
		var triangles = Enumerable.Range(0, 21).Select(row => new SourceTriangle(row, row + 1, 22 + row, 0)).ToArray();
		var result = PmxClothStrips.Apply(input with { Geometry = input.Geometry with { Triangles = triangles } }, default);
		var expected = Chain(result, 0).Zip(Chain(result, 1)).ToArray();
		Assert.Equal(expected, result.Model.PmxPhysics!.ClothSeams.Select(seam => (seam.A, seam.B)));
	}

	[Theory]
	[InlineData(1, 0)] // The wide side is level.
	[InlineData(0, 1)] // The wide side is upright, so the edge ends up below the bones.
	public void SlantDecidesHowFarTheEdgeHangsBelow(double across, double up)
	{
		var input = Sheet([22]);
		// Lean the strip so it has a side to fall to, then widen it by 5.
		var lean = input.Model.Bones.Select(b => b.Index == 0 ? b
			: b with { WorldBind = TestRig.TranslationAt(0, b.WorldOrigin.Z - 60, b.WorldOrigin.Z) }).ToArray();
		var vertices = lean.Skip(1).SelectMany(b => new[] { -5, 5 }.Select(side => new SourceVertex
		{
			// Upright means square to the link, inside the plane it falls in.
			Position = b.WorldOrigin + new Vec3((float)(side * across), (float)(side * up * -Math.Sqrt(.5)), (float)(side * up * Math.Sqrt(.5))),
			Weight0 = new(b.Index, 1),
		})).ToArray();
		var result = PmxClothStrips.Apply(input with
		{
			Model = input.Model with { Bones = lean }, Geometry = input.Geometry with { Vertices = vertices },
		}, default);
		Assert.All(Chain(result, 0), i => Assert.Equal(5 * up, result.Model.Bones[i].PmxMotion!.ClothDrop, 3));
	}

	[Theory]
	[InlineData(22, .3, true)] // The author allowed this chain to bend.
	[InlineData(5, 0, true)] // Short ornaments are already coarse.
	[InlineData(22, 0, false)] // Does not hang.
	public void OtherChainsAreLeftAlone(int links, double range, bool hangs)
	{
		var input = Sheet([links], range, hangs);
		Assert.Same(input, PmxClothStrips.Apply(input, default));
	}

	private static List<int> Chain(RetargetInputs inputs, int column)
	{
		var bones = inputs.Model.Bones;
		var chain = new List<int>();
		for (int next = bones.First(b => b.Name == $"c{column}_0").Index; next >= 0;
			next = bones.FirstOrDefault(b => b.ParentIndex == next && b.PmxMotion is not null)?.Index ?? -1)
			chain.Add(next);
		return chain;
	}

	private static RetargetInputs Sheet(int[] columns, double range = 0, bool hangs = true)
	{
		var bones = new List<SourceBone> { TestRig.SourceBone(0, "hips", z: 60) };
		var bodies = new List<PmxRigidBody> { new(0, 0, 0, 0, 0, default, default, default, 0) };
		var joints = new List<PmxRigidJoint>();
		var vertices = new List<SourceVertex>();
		var index = new Dictionary<(int, int), int>();
		var limit = new Vec3((float)range, (float)range, (float)range);
		for (int c = 0; c < columns.Length; c++)
			for (int row = 0; row < columns[c]; row++)
			{
				int bone = bones.Count, body = bodies.Count;
				int parent = row == 0 ? 0 : bone - 1;
				var at = hangs ? new Vec3(c * 4, 0, 60 - 2 * row) : new Vec3(c * 4, 2 * row, 60);
				bones.Add(TestRig.SourceBone(bone, $"c{c}_{row}", at.X, at.Y, at.Z) with
				{
					Name = $"c{c}_{row}",
					ParentIndex = parent,
					PmxMotion = new PmxJointMotion(1, default, default(Vec3) - limit, limit, default, 0,
						new SourceJiggleBone(0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)) { RigidBodyIndex = body },
				});
				bodies.Add(new(bone, 1, 0, 0, 0, default, at, default, 0));
				joints.Add(new(0, row == 0 ? 0 : body - 1, body, default, default(Vec3) - limit, limit, default));
				index[(c, row)] = body;
				if (c > 0 && index.TryGetValue((c - 1, row), out int side))
					joints.Add(new(0, side, body, default, default, default, default));
				vertices.Add(new SourceVertex { Position = at, Weight0 = new(bone, 1) });
			}
		return new("", "", "", TestRig.SourceModel(bones) with { PmxPhysics = new(bodies, joints) },
			new(vertices, [], []), Hd2Rig.Empty);
	}
}
