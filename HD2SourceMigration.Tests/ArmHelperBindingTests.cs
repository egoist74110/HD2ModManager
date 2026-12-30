using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class ArmHelperBindingTests
{
	/// <summary>原点靠近下一个关节的扭转、辅助骨仍属于自己所在的那段手臂；偏离轴线的挂件不受影响。</summary>
	[Theory]
	[InlineData("l", "L_", 1)]
	[InlineData("r", "R_", -1)]
	public void HelpersAlongAnArmSegmentFollowThatSegment(string side, string prefix, int sign)
	{
		var shoulder = new Vec3(.12 * sign, 0, 1.41);
		var elbow = new Vec3(.34 * sign, 0, 1.33);
		var wrist = new Vec3(.52 * sign, 0, 1.25);
		(string Name, Vec3 At, int Parent)[] bones =
		[
			(prefix + "Clavicle", new(.04 * sign, 0, 1.42), -1),
			(prefix + "UpperArm", shoulder, 0),
			(prefix + "Forearm", elbow, 1),
			(prefix + "Hand", wrist, 2),
			("upper_support", shoulder + (elbow - shoulder) * .8, 1),
			("lower_support", elbow + (wrist - elbow) * .8, 2),
			("charm", elbow + new Vec3(0, .12, 0), 1),
		];
		var source = TestRig.SourceModel(bones.Select((b, i) => (b.Name.Contains('_') && b.Name.StartsWith(prefix)
			? TestRig.SourceBone(i, b.Name, b.At.X, b.At.Y, b.At.Z)
			: TestRig.UnnamedSourceBone(i) with
			{
				Name = b.Name, WorldBind = TestRig.TranslationAt(b.At.X, b.At.Y, b.At.Z),
			}) with { ParentIndex = b.Parent }).ToArray());
		static Hd2RigBone Bone(int index, string name, int parent, Vec3 at) => new(index, name, parent, TestRig.TranslationAt(at.X, at.Y, at.Z));
		var rig = new Hd2Rig([Bone(0, "head", -1, new(0, 0, 1.7)), Bone(1, side + "_clavicle", -1, new(.04 * sign, 0, 1.42)),
			Bone(2, side + "_shoulder", 1, shoulder), Bone(3, side + "_elbow", 2, elbow), Bone(4, side + "_hand", 3, wrist)]);
		var geometry = new SourceGeometry([new SourceVertex(shoulder, new(0, 1, 0), 0, 0, new(1, 1), default, default)], [], []);
		var options = new RetargetOptions
		{
			Scale = 1 / RetargetConstants.InchesToMetres, Alignment = RetargetAlignment.Identity, HeadOffset = 0,
			LegTilt = 0, LegSplay = 0, UpperScale = 1, HeadScale = 1, GroundLift = 0,
			HandReorient = HandReorientMode.Off, FingerPose = false, LegRefit = LegRefitMode.Off,
		};

		var resolved = SourceRetargetPipeline.Run(new("", "", "", source, geometry, rig), rig, BodyPoseProfile.Parse("{}"), options).Resolved;

		Assert.Equal(2, resolved[4]);
		Assert.Equal(3, resolved[5]);
		Assert.Equal(3, resolved[6]);
	}
}
