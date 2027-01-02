using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class LegHelperBindingTests
{
	[Theory]
	[InlineData("L", 1, .42, .51)]
	[InlineData("R", -1, .63, .89)]
	[InlineData("L", -1, .23, .79)]
	public void OnlyWeightedHelpersOnTheSameSegmentAreProtected(string side, int sign, double length, double fraction)
	{
		var hip = new Vec3(.12 * sign, 0, 1.4);
		var knee = hip + new Vec3(0, .05, -length);
		var ankle = knee + new Vec3(0, -.04, -length);
		var thighHelper = hip + (knee - hip) * .76;
		var shinHelper = knee + (ankle - knee) * fraction;
		var offset = new Vec3(length * .4, 0, 0);
		var prefix = side + "_";
		(string Name, Vec3 At, int Parent)[] bones =
		[
			(prefix + "Thigh", hip, -1), (prefix + "Calf", knee, 0), (prefix + "Foot", ankle, 1),
			("twist", thighHelper, 0), ("deform", shinHelper, 5), ("empty", shinHelper, 1),
			("holster", thighHelper + offset, 0), ("pendant", thighHelper, 0),
			("unweighted", thighHelper, 0), ("sole", ankle + new Vec3(0, 0, -.1), 1),
		];
		var source = TestRig.SourceModel(bones.Select((b, i) =>
			(i < 3 ? TestRig.SourceBone(i, b.Name, b.At.X, b.At.Y, b.At.Z)
				: TestRig.UnnamedSourceBone(i) with { Name = b.Name, WorldBind = TestRig.TranslationAt(b.At.X, b.At.Y, b.At.Z) })
			with { ParentIndex = b.Parent }).ToArray());
		Hd2RigBone Bone(int i, string name, int parent, Vec3 at) =>
			new(i, side.ToLowerInvariant() + "_" + name, parent, TestRig.TranslationAt(at.X, at.Y, at.Z));
		var rig = new Hd2Rig([new Hd2RigBone(0, "head", -1, TestRig.TranslationAt(0, 0, 1.7)),
			Bone(1, "thigh", -1, hip), Bone(2, "knee", 1, knee), Bone(3, "foot", 2, ankle)]);
		SourceVertex Vertex(int i, Vec3 at) => new(at, new(0, 1, 0), 0, 0, new(i, 1), default, default);
		var geometry = new SourceGeometry([Vertex(3, thighHelper), Vertex(4, shinHelper), Vertex(6, thighHelper + offset),
			Vertex(7, thighHelper + offset), Vertex(9, bones[9].At)], [], []);
		var options = new RetargetOptions
		{
			Skeleton = RetargetSkeleton.Snap,
			Scale = 1 / RetargetConstants.InchesToMetres, Alignment = RetargetAlignment.Identity, HeadOffset = 0,
			LegTilt = 0, LegSplay = 0, UpperScale = 1, HeadScale = 1, GroundLift = 0,
			HandReorient = HandReorientMode.Off, FingerPose = false, LegRefit = LegRefitMode.Off,
		};
		var inputs = new RetargetInputs("", "", "", source, geometry, rig);
		var resolved = SourceRetargetPipeline.Run(inputs, rig, BodyPoseProfile.Parse("{}"), options).Resolved;
		Assert.Equal(1, resolved[0]);
		Assert.Equal(2, resolved[1]);
		Assert.Equal(1, resolved[3]);
		Assert.Equal(2, resolved[4]);
		Assert.Equal(2, resolved[5]);
		Assert.Equal(2, resolved[6]);
		Assert.Equal(2, resolved[7]);
		Assert.Equal(2, resolved[8]);
		Assert.Equal(3, resolved[9]);
		Assert.Equal(3, resolved[2]);

		// Opting into nearest joint explicitly must still reproduce the old failure.
		var distance = SourceRetargetPipeline.Run(inputs, rig, BodyPoseProfile.Parse("{}"),
			options with { Fallback = RetargetFallback.Distance }).Resolved;
		Assert.Equal(2, distance[3]);
		Assert.Equal(3, distance[4]);
		Assert.Equal(3, distance[5]);
	}
}
