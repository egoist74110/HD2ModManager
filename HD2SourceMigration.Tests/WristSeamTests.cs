using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class WristSeamTests
{
	private const int Around = 12, Forearm = 0, Hand = 1, FirstFinger = 2;

	private static SourceModelDocument Model(double scale)
	{
		var bones = new List<SourceBone> { TestRig.SourceBone(0, "L_Forearm", -scale), TestRig.SourceBone(1, "L_Hand") };
		for (int f = 0; f < 5; f++) bones.Add(TestRig.SourceBone(FirstFinger + f, $"L_Finger{f}", .4 * scale));
		return TestRig.SourceModel(bones);
	}

	/// <summary>一段沿 X 轴的管子，每圈 <paramref name="around"/> 个点，两端开口。</summary>
	private static void Tube(List<SourceVertex> vertices, List<SourceTriangle> triangles, double scale, double[] rings, double radius,
		double shift, bool isHand, int around = Around, bool reversed = false)
	{
		int start = vertices.Count;
		foreach (var x in rings)
			for (int i = 0; i < around; i++)
			{
				double angle = (reversed ? -1 : 1) * Math.Tau * i / around;
				var normal = new Vec3(0, Math.Cos(angle), Math.Sin(angle));
				int bone = !isHand || x < 0 ? Forearm : x < .4 ? Hand : FirstFinger + i % 5;
				vertices.Add(new(new Vec3(x, normal.Y * radius + shift, normal.Z * radius) * scale, normal, 0, 0,
					new(bone, 1), default, default));
			}
		for (int r = 0; r + 1 < rings.Length; r++)
			for (int i = 0; i < around; i++)
			{
				int a = start + r * around + i, b = start + r * around + (i + 1) % around;
				triangles.Add(new(a, b, a + around, isHand ? 1 : 0));
				triangles.Add(new(b, b + around, a + around, isHand ? 1 : 0));
			}
	}

	private static readonly double[] ArmRings = [-.9, -.7, -.5, -.3, -.2, -.1], HandRings = [-.1, 0, .1, .2, .3, .4, .5];

	private static SourceGeometry Limb(double scale, double shift, double handRadius = .09, int handAround = Around, bool reversed = false,
		int handLayers = 1)
	{
		var vertices = new List<SourceVertex>();
		var triangles = new List<SourceTriangle>();
		Tube(vertices, triangles, scale, ArmRings, .075, 0, false);
		for (int layer = 0; layer < handLayers; layer++)
			Tube(vertices, triangles, scale, HandRings, handRadius + .01 * layer, shift, true, handAround, reversed);
		return new(vertices, triangles, []);
	}

	[Theory]
	[InlineData(1, false)]
	[InlineData(10, true)]
	[InlineData(.25, false)]
	public void JoinsMisplacedWristAndLeavesFingersAndElbowAlone(double scale, bool reversed)
	{
		var before = Limb(scale, .06, reversed: reversed);
		var after = WristSeam.Apply(Model(scale), before, out int joined);
		Assert.Equal(1, joined);
		Assert.Same(before.Triangles, after.Triangles);
		int armEnd = (ArmRings.Length - 1) * Around, handStart = ArmRings.Length * Around;
		var arm = Enumerable.Range(armEnd, Around).Select(i => after.Vertices[i]).ToHashSet();
		var hand = Enumerable.Range(handStart, Around).Select(i => after.Vertices[i]).ToArray();
		Assert.Equal(Around, hand.Select(v => v.Position).Distinct().Count());
		foreach (var v in hand)
		{
			var twin = Assert.Single(arm, a => a.Position == v.Position);
			Assert.Equal((twin.Normal, twin.Weight0, twin.Weight1, twin.Weight2), (v.Normal, v.Weight0, v.Weight1, v.Weight2));
			Assert.Equal(1, v.Normal.Length, 5);
		}
		for (int i = 0; i < before.Vertices.Count; i++)
		{
			var x = before.Vertices[i].Position.X / scale;
			if (x >= .4 || x <= -.7) Assert.Equal(before.Vertices[i], after.Vertices[i]);
			Assert.InRange(Vec3.Distance(before.Vertices[i].Position, after.Vertices[i].Position), 0, .07 * scale);
		}
		// 接好后没有开口，再次处理不会继续移动。
		Assert.Same(after, WristSeam.Apply(Model(scale), after, out joined));
		Assert.Equal(0, joined);
	}

	[Fact]
	public void KeepsConcentricCuff() => Unchanged(Limb(1, .005, handRadius: .1));

	[Fact]
	public void KeepsRingsWithDifferentVertexCounts() => Unchanged(Limb(1, .06, handAround: 15));

	[Fact]
	public void KeepsDistantOrVeryDifferentRings()
	{
		Unchanged(Limb(1, .2));
		Unchanged(Limb(1, .06, handRadius: .15));
	}

	[Fact]
	public void KeepsAmbiguousGloveLayers() => Unchanged(Limb(1, .06, handLayers: 2));

	[Fact]
	public void KeepsModelWithoutHandBones()
	{
		var geometry = Limb(1, .06);
		Assert.Same(geometry, WristSeam.Apply(TestRig.SourceModel([TestRig.SourceBone(0, "L_Forearm", -1)]), geometry, out int joined));
		Assert.Equal(0, joined);
	}

	private static void Unchanged(SourceGeometry geometry)
	{
		Assert.Same(geometry, WristSeam.Apply(Model(1), geometry, out int joined));
		Assert.Equal(0, joined);
	}
}
