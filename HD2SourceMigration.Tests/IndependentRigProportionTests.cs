using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IndependentRigProportionTests
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ClothBelowTheFeetKeepsHeightAndFootContact(bool footSkin)
	{
		var plain = Run(cloth: 0, footSkin);
		var trailing = Run(cloth: -20, footSkin);
		Assert.Equal(0, plain[0].Z, 6);
		if (footSkin)
		{
			Assert.Equal(0, trailing[0].Z, 6);
			Assert.Equal(plain[1].Z, trailing[1].Z, 6);
		}
		else Assert.True(trailing[0].Z > .1); // Without foot skin only the mesh minimum is left.
	}

	// Vertex 0 is the left sole, 1 the head, 2 the end of the cloth.
	private static Vec3[] Run(double cloth, bool footSkin)
	{
		(string Name, string Hd2, Vec3 At, int Parent)[] joints =
		[
			("Head1", "head", new(0, 0, 66), -1),
			("L_Thigh", "l_thigh", new(4, 0, 36), -1), ("L_Calf", "l_knee", new(4, 0, 19), 1), ("L_Foot", "l_foot", new(4, 0, 3), 2),
			("R_Thigh", "r_thigh", new(-4, 0, 36), -1), ("R_Calf", "r_knee", new(-4, 0, 19), 4), ("R_Foot", "r_foot", new(-4, 0, 3), 5),
		];
		var source = TestRig.SourceModel(joints.Select((j, i) =>
			TestRig.SourceBone(i, j.Name, j.At.X, j.At.Y, j.At.Z) with { ParentIndex = j.Parent }).ToArray());
		var rig = new Hd2Rig(joints.Select((j, i) => TestRig.Hd2Bone(i, j.Hd2, j.At.X * .0254, 0, j.At.Z * .0254)).ToArray());
		static SourceVertex Vertex(Vec3 p, int bone) => new(p, new(0, 1, 0), 0, 0, new(bone, 1), default, default);
		var geometry = new SourceGeometry([Vertex(new(4, 0, 0), footSkin ? 3 : 2), Vertex(new(0, 0, 66), 0),
			Vertex(new(0, 8, cloth), 1), Vertex(new(-4, 0, 0), footSkin ? 6 : 5)], [], []);
		var options = new RetargetOptions
		{
			Skeleton = RetargetSkeleton.Snap, Alignment = RetargetAlignment.Identity, HeadOffset = 0, LegTilt = 0, LegSplay = 0,
			UpperScale = 1, HeadScale = 1, GroundLift = 0, MeshShift = Vec3.Zero, ArmScratch = false, ArmFit = 0,
			HandReorient = HandReorientMode.Off, FingerPose = false, LegRefit = LegRefitMode.Off,
		};
		return new Retargeter(source, geometry, rig, BodyPoseProfile.Parse("{}"), options).Run().Output.ToArray();
	}

	private static readonly Vec3 NativeUpper = new(-.866, .049, -.498), NativeFore = new(-.641, .675, -.364);

	[Fact]
	public void ElbowFollowsTheModelWhileReachAndBendStayNative()
	{
		// An A-pose arm with its elbow behind the shoulder-wrist line.
		var (upper, fore) = CustomProportionRetarget.ArmDirections(new(-.813, -.044, -.58), new(-.82, .021, -.572), NativeUpper, NativeFore);
		Vec3 a = NativeUpper.Normalized(), b = NativeFore.Normalized();
		Assert.Equal(Vec3.Dot(a, b), Vec3.Dot(upper, fore), 3);
		var reach = (a + b).Normalized();
		Assert.InRange(Vec3.Dot(reach, (upper + fore).Normalized()), .99999, 1.00001);
		Assert.True(Math.Abs(upper.X) < Math.Abs(a.X)); // Less flare above the elbow,
		Assert.True(Math.Abs(fore.X) > Math.Abs(b.X)); // carried on below it.
	}

	[Theory]
	[InlineData(3, 8)]
	[InlineData(-3, 8)] // Bent the other way: only the amount counts.
	[InlineData(0, 6.5)]
	[InlineData(25, 13)] // Never past the native wrist.
	public void WristBendsTheNativeWayHalfwayBetweenModelAndNative(double bend, double expected)
	{
		static Mat3 Rot(Vec3 axis, double degrees) => RetargetMath.RotAxisAngle(axis, degrees * Math.PI / 180);
		Vec3 x = new(1, 0, 0), y = new(0, 1, 0), z = new(0, 0, 1);
		var arm = Rot(z, 5); // The fitted forearm is not quite the native one.
		var native = Rot(y, 13); // The forearm runs along X, the palm width along Y.
		var model = arm * Rot(x, 60) * Rot(y, bend);
		var palm = CustomProportionRetarget.PalmRotation(native, model, x, arm.Transform(x)) * model;
		var wanted = arm * Rot(y, expected);
		foreach (var axis in new[] { x, y, z })
			Assert.InRange(Vec3.Distance(wanted.Transform(axis), palm.Transform(axis)), 0, 1e-6);
	}

	[Theory]
	[InlineData(0)] // Straight.
	[InlineData(.2)] // Elbow in front of the line.
	public void UnreliableElbowKeepsTheNativeArm(double forward)
	{
		var (upper, fore) = CustomProportionRetarget.ArmDirections(new(-.8, forward, -.6), new(-.8, -forward, -.6), NativeUpper, NativeFore);
		Assert.InRange(Vec3.Distance(upper, NativeUpper.Normalized()), 0, 1e-9);
		Assert.InRange(Vec3.Distance(fore, NativeFore.Normalized()), 0, 1e-9);
	}
}
