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
		var plan = Assert.IsType<PmxSkirtBudget>(PmxSkirtBudget.Recognize(source.Model));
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
		Assert.Null(PmxSkirtBudget.Recognize(withAccessory));
	}

	private static RetargetInputs MakeSkirt()
	{
		var bones = new List<SourceBone> { new(0, "ValveBiped.Bip01_Pelvis", -1, Mat4.Identity, Mat4.Identity, null) };
		var bodies = new List<PmxRigidBody> { new(0, 0, 0, 0, 1, Vec3.Zero, Vec3.Zero, Vec3.Zero, 0) };
		var joints = new List<PmxRigidJoint>();
		const int columns = 21;
		for (int row = 0; row < 3; row++)
		{
			for (int col = 0; col < columns; col++)
			{
				int index = 1 + row * columns + col;
				double angle = col * Math.Tau / columns;
				var position = new Vec3(Math.Cos(angle), Math.Sin(angle), -row);
				var world = new Mat4(1, 0, 0, position.X, 0, 1, 0, position.Y, 0, 0, 1, position.Z, 0, 0, 0, 1);
				var name = $"Skirt_{row}_{col}";
				int parent = row == 0 ? 0 : index - columns;
				bones.Add(new(index, name, parent, world.Inverse(), world, null) { OriginalName = name });
				if (row == 2)
					continue;
				bodies.Add(new(index, 1, 0, 0, 1, Vec3.Zero, position, Vec3.Zero, .5f));
				joints.Add(new(0, parent, index, Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.Zero));
				int adjacent = col + 1 < columns ? index + 1 : index + 1 - columns;
				joints.Add(new(0, index, adjacent, Vec3.Zero, Vec3.Zero, Vec3.Zero, Vec3.Zero));
			}
		}
		var model = new SourceModelDocument(0, "skirt", 0, bones, [], [], []) { PmxPhysics = new(bodies, joints) };
		var cloth = new SourceVertex(Vec3.Zero, new(0, 0, 1), .1f, .2f, new(2, .3f), new(1, .7f), default);
		var anchor = cloth with { Weight0 = new(0, 1f), Weight1 = default };
		return new("", "", "", model, new([cloth, anchor], [new(0, 1, 0, 2)], []), Hd2Rig.Empty);
	}
}
