using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IndependentRigProportionTests
{
	[Fact]
	public void AmbiguousOrIncompletePatchRigPreservesOriginal()
	{
		foreach (var avatar in new[] { UnitTransformInfo.Empty, UnitTransformInfo.Empty with { NameHashes = [1, 1] } })
		{
			var warnings = new List<string>();
			var result = PatchExtractor.FitOrdinaryBody(avatar, UnitBoneNames.Empty, new HashSet<ulong>(), new(), [], warnings, default);
			Assert.Same(avatar, result);
			Assert.Contains("保留原绑定", Assert.Single(warnings));
		}
	}

	[Theory]
	[InlineData(-1)]
	[InlineData(1)]
	public void RelaxedLegKeepsLengthAndAvoidsCrossing(double sign)
	{
		var hip = new Vec3(.095 * sign, 0, 1);
		var opposite = new Vec3(-hip.X, 0, 1);
		var foot = new Vec3(.163 * sign, -.06, .09);
		var angle = IasStance.LegAngle(hip, opposite, foot);
		var after = hip + RetargetMath.RotAxisAngle(new Vec3(0, 1, 0), angle).Transform(foot - hip);
		Assert.Equal(hip.X, after.X, 7);
		Assert.Equal(foot.Y, after.Y, 7);
		Assert.Equal((foot - hip).Length, (after - hip).Length, 7);
		Assert.Equal(0, IasStance.LegAngle(hip, opposite, after), 7);
		Assert.Equal(0, IasStance.LegAngle(hip, opposite, hip));
		Assert.True(Math.Abs(IasStance.LegAngle(hip, opposite, new Vec3(sign, 0, 0))) <= 8 * Math.PI / 180);
	}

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

	[Theory]
	[InlineData(.20, .58)]
	[InlineData(.32, .54)]
	[InlineData(.12, .42)]
	public void ArmsAndPalmsMirrorAndKeepLength(double span, double reach)
	{
		var left = IasStance.Arm("l", span, reach);
		var right = IasStance.Arm("r", span, reach);
		static void Mirror(Vec3 a, Vec3 b)
		{
			Assert.Equal(1, a.Length, 6);
			Assert.Equal(-a.X, b.X, 6);
			Assert.Equal(a.Y, b.Y, 6);
			Assert.Equal(a.Z, b.Z, 6);
		}
		Mirror(left.Upper, right.Upper);
		Mirror(left.Fore, right.Fore);
		Assert.InRange(left.Upper.Z, -.60, -.52);
		Assert.True(left.Upper.Y < 0 && left.Fore.Y > 0);
		var l = IasStance.Palm("l", left.Fore);
		var r = IasStance.Palm("r", right.Fore);
		foreach (var finger in new[]{"thumb","index","middle","ring","pinky"})
			for (int i = 0; i < 3; i++)
				Mirror(IasStance.Finger(l,"l",finger,i), IasStance.Finger(r,"r",finger,i));
	}

	[Fact]
	public void ShoulderCorrectionOnlyNarrowsWideFramesAndIsBounded()
	{
		Vec3 left = new(-.1, 0, 1);
		Assert.Equal(left, IasStance.Shoulder(left, new(.1,0,1), .56));
		Assert.Equal(left, IasStance.Shoulder(left, left, 0));
		Assert.Equal(-.086, IasStance.Shoulder(left, new(.4,0,1), .56).X, 6);
	}
}
