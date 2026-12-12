using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxSkirtBudgetTests
{
	[Fact]
	public void 缩减整圈裙骨时保留纵向与网格并合并同层权重()
	{
		var source = MakeSkirt();
		var analysis = PmxSkirtAnalysis.Analyze(source.Model, source.Geometry);
		var plan = Assert.Single(PmxSkirtBudget.Recognize(source.Model, analysis));
		var fitted = plan.Apply(source, 9);
		Assert.Equal(21, plan.SourceColumns);
		Assert.Same(source.Geometry.Triangles, fitted.Geometry.Triangles);
		Assert.Same(source.Geometry.Parts, fitted.Geometry.Parts);
		Assert.Equal(source.Geometry.Vertices[0].Position, fitted.Geometry.Vertices[0].Position);
		Assert.Equal(source.Geometry.Vertices[0].Normal, fitted.Geometry.Vertices[0].Normal);
		Assert.Equal(source.Geometry.Vertices[0].U, fitted.Geometry.Vertices[0].U);
		Assert.Equal(source.Geometry.Vertices[0].V, fitted.Geometry.Vertices[0].V);
		var influence = Assert.Single(fitted.Geometry.Vertices[0].Influences());
		Assert.Equal(1, influence.BoneIndex);
		Assert.Equal(1f, influence.Weight);
		Assert.Equal(source.Geometry.Vertices[1], fitted.Geometry.Vertices[1]);
		Assert.Equal(18, fitted.Model.PmxPhysics!.Bodies.Count(body => body.Mode != 0 && body.Bone >= 0));
		Assert.Contains(fitted.Model.PmxPhysics.Joints, j => j.A == 1 && j.B == 3);
		Assert.DoesNotContain(fitted.Model.PmxPhysics.Joints, j => j.A == 2 || j.B == 2);
		Assert.Equal(source.Model.Bones[22], fitted.Model.Bones[22]);
		var wider = plan.Apply(source, 13);
		Assert.Equal(26, wider.Model.PmxPhysics!.Bodies.Count(body => body.Mode != 0 && body.Bone >= 0));
	}

	[Fact]
	public void 裙骨上挂有其他骨时保留原骨架()
	{
		var source = MakeSkirt();
		var bones = source.Model.Bones;
		var withAccessory = source.Model with
		{
			Bones = [.. bones, bones[0] with { Index = bones.Count, OriginalName = "Accessory", ParentIndex = 2 }]
		};
		var analysis = PmxSkirtAnalysis.Analyze(withAccessory, source.Geometry);
		Assert.Single(analysis.Layers);
		Assert.Empty(PmxSkirtBudget.Recognize(withAccessory, analysis));
	}

	[Fact]
	public void 双层裙的阻尼标记和减骨布局不随裙骨改名而改变()
	{
		var source = MakeSkirt(layerCount: 2);
		var baseline = PmxSkirtAnalysis.Analyze(source.Model, source.Geometry);
		Assert.Equal(2, baseline.Layers.Count);
		Assert.Equal(126, baseline.BoneIndices.Count);
		var renamed = source.Model with
		{
			Bones = source.Model.Bones.Select(bone => baseline.BoneIndices.Contains(bone.Index)
				? bone with { Name = $"n{bone.Index}", OriginalName = $"n{bone.Index}" } : bone).ToArray(),
		};
		var result = PmxSkirtAnalysis.Analyze(renamed, source.Geometry);

		Assert.Equal(baseline.BoneIndices.Order(), result.BoneIndices.Order());
		Assert.Equal(baseline.Layers.SelectMany(layer => layer).SelectMany(column => column),
			result.Layers.SelectMany(layer => layer).SelectMany(column => column));
		var plans = PmxSkirtBudget.Recognize(renamed, result);
		Assert.Equal(new[] { 21, 21 }, plans.Select(plan => plan.SourceColumns));
	}

	[Fact]
	public void 闭口裙只少一道横向关节时不会改判开口裙()
	{
		var source = MakeSkirt();
		var physics = source.Model.PmxPhysics!;
		var open = source.Model with { PmxPhysics = physics with
		{
			Joints = physics.Joints.Where(joint => joint.A != 21 || joint.B != 1).ToArray(),
		} };
		Assert.Empty(PmxSkirtAnalysis.Analyze(open, source.Geometry).BoneIndices);
	}

	[Fact]
	public void 裙骨名字无法补足缺失的腰胯蒙皮证据()
	{
		var source = MakeSkirt();
		var upper = source.Geometry with
		{
			Vertices = source.Geometry.Vertices.Select(v => v with { Position = v.Position + new Vec3(0, 0, 6) }).ToArray(),
		};
		Assert.Empty(PmxSkirtAnalysis.Analyze(source.Model, upper).BoneIndices);
	}

	[Fact]
	public void 开口裙按蒙皮和关节应用阻尼并保留原减骨规则()
	{
		var source = MakeSkirt(open: true);
		var baseline = PmxSkirtAnalysis.Analyze(source.Model, source.Geometry);
		Assert.Equal(63, baseline.BoneIndices.Count);
		Assert.Empty(PmxSkirtBudget.Recognize(source.Model, baseline));

		var physics = source.Model.PmxPhysics!;
		var renamed = source.Model with
		{
			Bones = source.Model.Bones.Select(bone => baseline.BoneIndices.Contains(bone.Index)
				? bone with { Name = "cloth", OriginalName = "布料" } : bone).ToArray(),
			PmxPhysics = new(physics.Bodies.Reverse().ToArray(),
				physics.Joints.Reverse().Select(joint => joint with
				{
					A = physics.Bodies.Count - 1 - joint.A,
					B = physics.Bodies.Count - 1 - joint.B,
				}).ToArray()),
		};
		var result = PmxSkirtAnalysis.Analyze(renamed, source.Geometry);
		Assert.Equal(baseline.BoneIndices.Order(), result.BoneIndices.Order());
		Assert.Empty(PmxSkirtBudget.Recognize(renamed, result));
	}

	[Fact]
	public void 开襟外套在网格接缝处分开顶点后也不会算作裙摆()
	{
		var source = MakeSkirt(open: true);
		var vertices = source.Geometry.Vertices;
		var seamLeft = vertices[2] with { U = .7f };
		var seamRight = vertices[3] with { U = .8f };
		var coatTop = vertices[1] with { Position = new(0, 0, 2) };
		var coat = source.Geometry with
		{
			Vertices = [.. vertices, seamLeft, seamRight, coatTop],
			Triangles = [.. source.Geometry.Triangles, new(4, 5, 6, 1)],
		};
		Assert.Empty(PmxSkirtAnalysis.Analyze(source.Model, coat).BoneIndices);
	}

	private static RetargetInputs MakeSkirt(int layerCount = 1, bool open = false)
	{
		var bones = new List<SourceBone> { new(0, "ValveBiped.Bip01_Pelvis", -1, Mat4.Identity, Mat4.Identity, null) };
		var bodies = new List<PmxRigidBody> { new(0, 0, 0, 0, 1, Vec3.Zero, Vec3.Zero, Vec3.Zero, 0) };
		var joints = new List<PmxRigidJoint>();
		var cloth = new SourceVertex(Vec3.Zero, new(0, 0, 1), .1f, .2f, new(2, .3f), new(1, .7f), default);
		var anchor = cloth with { Weight0 = new(0, 1f), Weight1 = default };
		var vertices = new List<SourceVertex> { cloth, anchor };
		const int columns = 21;
		for (int layer = 0; layer < layerCount; layer++)
		{
			int firstBone = bones.Count;
			int firstBody = bodies.Count;
			double radius = 1 + .4 * layer;
			for (int row = 0; row < 3; row++)
			{
				for (int col = 0; col < columns; col++)
				{
					int index = firstBone + row * columns + col;
					double angle = col * Math.Tau / columns;
					var position = new Vec3(radius * Math.Cos(angle), radius * Math.Sin(angle), -row);
					var name = $"{(layer == 0 ? "Skirt" : "OutSkirt")}_{row}_{col}";
					int parent = row == 0 ? 0 : index - columns;
					AddBone(name, parent, position);
					if (row == 2)
						continue;
					int body = firstBody + row * columns + col;
					bodies.Add(new(index, 1, 0, 0, 1, Vec3.Zero, position, Vec3.Zero, .5f));
					joints.Add(new(0, row == 0 ? 0 : body - columns, body, Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.Zero));
					int adjacent = col + 1 < columns ? body + 1 : body + 1 - columns;
					if (!open || col + 1 < columns)
						joints.Add(new(0, body, adjacent, Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.Zero));
				}
			}
			vertices.Add(cloth with { Position = new(radius, 0, -1), Weight0 = new(firstBone + columns, 1), Weight1 = default });
			vertices.Add(cloth with { Position = new(-radius, 0, -1), Weight0 = new(firstBone + columns + 10, 1), Weight1 = default });
		}
		int left = bones.Count;
		AddBone("ValveBiped.Bip01_L_Thigh", 0, new(.5, 0, 0));
		AddBone("ValveBiped.Bip01_L_Calf", left, new(.5, 0, -2));
		int right = bones.Count;
		AddBone("ValveBiped.Bip01_R_Thigh", 0, new(-.5, 0, 0));
		AddBone("ValveBiped.Bip01_R_Calf", right, new(-.5, 0, -2));
		var model = new SourceModelDocument(0, "skirt", 0, bones, [], [], []) { PmxPhysics = new(bodies, joints) };
		return new("", "", "", model, new(vertices, [new(0, 2, 3, 0)], []), Hd2Rig.Empty);

		void AddBone(string name, int parent, Vec3 position)
		{
			var world = new Mat4(1, 0, 0, position.X, 0, 1, 0, position.Y, 0, 0, 1, position.Z, 0, 0, 0, 1);
			bones.Add(new(bones.Count, name, parent, world.Inverse(), world, null) { OriginalName = name });
		}
	}
}
