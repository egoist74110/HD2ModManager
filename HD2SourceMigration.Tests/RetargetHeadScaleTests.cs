using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class RetargetHeadScaleTests
{
	[Fact]
	public void MixedHeadAndNeckInfluencesProduceAContinuousScale()
	{
		var source = TestRig.SourceModel([TestRig.SourceBone(0, "Neck1", z: 1.4),
			TestRig.SourceBone(1, "Head1", z: 1.6) with { ParentIndex = 0 }]);
		var rig = new Hd2Rig([TestRig.Hd2Bone(0, "neck", z: 1.4), TestRig.Hd2Bone(1, "head", z: 1.6)]);
		float[] fractions = [0, .49f, .51f, 1];
		var points = fractions.Select(fraction => new SourceVertex(new(.2, -.15, 1), new(0, 1, 0),
			0, 0, new(0, 1 - fraction), new(1, fraction), default)).ToArray();
		var options = new RetargetOptions
		{
			Alignment = RetargetAlignment.Identity, Scale = 1 / RetargetConstants.InchesToMetres,
			HeadOffset = 0, LegTilt = 0, LegSplay = 0, UpperScale = 1, HeadScale = 1.2,
			HandReorient = HandReorientMode.Off, FingerPose = false, LegRefit = LegRefitMode.Off
		};
		var output = SourceRetargetPipeline.Run(new("", "", "", source, new(points, [], []), rig),
			rig, BodyPoseProfile.Parse("{}"), options).Output;
		var headOffset = output[3] - output[0];
		Assert.True(headOffset.Length > .01);
		for (int i = 1; i <= 2; i++)
			Assert.InRange(Vec3.Distance(output[0] + headOffset * fractions[i], output[i]), 0, 1e-6);
	}
}
