using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class SourceArmFitTests
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void SourceVerticesMeetAtThePosedShoulderElbowAndWrist(bool hasStanding)
	{
		var start = new Vec3(.12, 0, 1.41);
		var elbow = new Vec3(.33, 0, 1.38);
		var wrist = new Vec3(.52, 0, 1.35);
		var nativeElbow = new Vec3(.41, -.03, 1.25);
		var nativeWrist = new Vec3(.59, .07, 1.15);
		var head = new Vec3(0, 0, 1.7);
		Vec3[] sourceOrigins = [head, start, start, elbow, wrist];
		string[] names = ["Head1", "R_Clavicle", "R_UpperArm", "R_Forearm", "R_Hand"];
		var source = TestRig.SourceModel(names.Select((n, i) => TestRig.SourceBone(i, n,
			sourceOrigins[i].X, sourceOrigins[i].Y, sourceOrigins[i].Z) with { ParentIndex = i - 1 }).ToArray());
		var shoulderPose = new Mat4(0, -1, 0, .2, 1, 0, 0, -.2, 0, 0, 1, 0, 0, 0, 0, 1);
		var rig = new Hd2Rig([TestRig.Hd2Bone(0, "head", z: head.Z), TestRig.Hd2Bone(1, "r_clavicle"),
			TestRig.Hd2Bone(2, "r_shoulder", .2, 0, 1.4),
			TestRig.Hd2Bone(3, "r_elbow", nativeElbow.X, nativeElbow.Y, nativeElbow.Z),
			TestRig.Hd2Bone(4, "r_hand", nativeWrist.X, nativeWrist.Y, nativeWrist.Z)])
		{
			StandingPose = hasStanding ? new Dictionary<uint, Mat4> { [Hd2NameHash.Of("r_shoulder")] = shoulderPose,
				[Hd2NameHash.Of("r_clavicle")] = Mat4.Identity } : null,
		};
		static SourceVertex Vertex(Vec3 p, int bone) => new(p, new(0, 1, 0), 0, 0, new(bone, 1), default, default);
		var geometry = new SourceGeometry([Vertex(start, 1), Vertex(start, 2), Vertex(elbow, 2), Vertex(elbow, 3),
			Vertex(wrist, 3), Vertex(wrist, 4), Vertex((start + elbow) / 2, 2)], [], []);
		var options = new RetargetOptions
		{
			Scale = 1 / RetargetConstants.InchesToMetres, Alignment = RetargetAlignment.Identity, HeadOffset = 0,
			LegTilt = 0, LegSplay = 0, UpperScale = 1, HeadScale = 1, GroundLift = .02,
			HandReorient = HandReorientMode.Off, FingerPose = false, LegRefit = LegRefitMode.Off,
		};
		var points = SourceRetargetPipeline.Run(new("", "", "", source, geometry, rig), rig, BodyPoseProfile.Parse("{}"), options).Output;
		void Near(Vec3 expected, Vec3 actual) => Assert.InRange(Vec3.Distance(expected, actual), 0, 1e-7);
		Near(start + options.MeshShift + new Vec3(0, 0, options.GroundLift), points[0]);
		Near(points[0], hasStanding ? shoulderPose.TransformPoint(points[1]) : points[1]);
		Near(nativeElbow, points[2]);
		Near(points[2], points[3]);
		Near(nativeWrist, points[4]);
		Near(points[4], points[5]);
		Near((points[1] + nativeElbow) / 2, points[6]);
	}
}
