using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class StaticHumanoidBindingTests
{
	[Theory]
	[InlineData(0)]
	[InlineData(.24)]
	public void StandingHumanoidKeepsGeometryAndGetsNormalizedSideSpecificWeights(double armDrop)
	{
		var mesh = Humanoid(armDrop);
		var character = StaticHumanoidBinder.Bind("human", mesh, ["cloth"]);
		var bones = character.Model.Bones;
		Assert.Equal(22, bones.Count);
		Assert.Equal(mesh.Triangles, character.Geometry.Triangles);
		for (int i = 0; i < mesh.Vertices.Count; i++)
		{
			var source = mesh.Vertices[i];
			var bound = character.Geometry.Vertices[i];
			Assert.Equal(source, bound with { Weight0 = default, Weight1 = default, Weight2 = default });
			var weights = bound.Influences().ToArray();
			Assert.InRange(weights.Sum(w => w.Weight), .999999, 1.000001);
			if (Math.Abs(source.Position.X) > .7 || source.Position.Z < .4)
			{
				var side = source.Position.X > 0 ? "_L_" : "_R_";
				Assert.Contains(side, bones[bound.Weight0.BoneIndex].Name);
				Assert.All(weights, w => Assert.DoesNotContain(side == "_L_" ? "_R_" : "_L_", bones[w.BoneIndex].Name));
			}
		}
		var offset = new Vec3(6, -9, 13);
		var movedMesh = mesh with { Vertices = mesh.Vertices.Select(v => v with { Position = v.Position * 4 + offset }).ToArray() };
		var moved = StaticHumanoidBinder.Bind("moved", movedMesh, ["cloth"]);
		foreach (var bone in bones)
		{
			var other = moved.Model.Bones[bone.Index];
			Assert.True(Vec3.Distance(bone.WorldOrigin * 4 + offset, other.WorldOrigin) < 1e-8);
			Assert.True(Vec3.Distance(bone.PoseToBone.TransformPoint(bone.WorldOrigin), Vec3.Zero) < 1e-8);
		}
	}

	[Fact]
	public void TracksLegsInsideALongSkirtFromExposedAnkles()
	{
		var mesh = Humanoid(.22, longSkirt: true);
		var character = StaticHumanoidBinder.Bind("dress", mesh, ["cloth"]);
		foreach (var (side, sign) in new[] { ("L_", 1), ("R_", -1) })
			foreach (var joint in new[] { "Calf", "Foot" })
			{
				var origin = character.Model.Bones.Single(b => b.Name == "ValveBiped.Bip01_" + side + joint).WorldOrigin;
				Assert.InRange(origin.X * sign, .12, .14);
				Assert.InRange(origin.Y, -.01, .01);
			}
	}

	[Fact]
	public void UpperThighCalfInfluenceMovesToThighButKneeIsPreserved()
	{
		var method = typeof(StaticHumanoidBinder).GetMethod("LimitCalfWeight",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		var vertex = new SourceVertex(Vec3.Zero, new(0, 1, 0), 0, 0,
			new(0, .245f), new(1, .473f), new(2, .282f));
		SourceVertex At(double t) => (SourceVertex)method.Invoke(null, [vertex, t, 1, 2])!;
		var upper = At(.4);
		Assert.DoesNotContain(upper.Influences(), w => w.BoneIndex == 2 && w.Weight > 0);
		Assert.Equal(.755f, upper.Influences().Single(w => w.BoneIndex == 1).Weight, 5);
		Assert.Equal(vertex, At(1));
	}

	[Theory]
	[InlineData(0f)]
	[InlineData(.2f)]
	public void CalfTransitionIsContinuousWithoutAnExistingThighInfluence(float thirdWeight)
	{
		var method = typeof(StaticHumanoidBinder).GetMethod("LimitCalfWeight",
			System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
		var vertex = new SourceVertex(Vec3.Zero, new(0, 1, 0), 0, 0,
			new(2, .5f), new(3, .5f - thirdWeight), new(4, thirdWeight));
		SourceVertex At(double t) => (SourceVertex)method.Invoke(null, [vertex, t, 1, 2])!;
		float Weight(SourceVertex v, int bone) => v.Influences().Where(w => w.BoneIndex == bone).Sum(w => w.Weight);
		var upper = At(.45);
		var next = At(.4501);
		Assert.Equal(.5f, Weight(upper, 1), 5);
		Assert.Equal(Weight(upper, 1), Weight(next, 1), 5);
		Assert.Equal(0, Weight(next, 2), 5);
		Assert.InRange(Weight(At(.65), 1), .24f, .26f);
		Assert.InRange(Weight(At(.65), 2), .24f, .26f);
		Assert.Equal(1, At(.65).Influences().Sum(w => w.Weight), 5);
		Assert.Equal(Weight(vertex, 2), Weight(At(.8499), 2), 5);
	}

	[Fact]
	public void StaticBindingDoesNotLetCalfPullTheUpperThigh()
	{
		var mesh = Humanoid(.22, longSkirt: true);
		var reference = StaticHumanoidBinder.Bind("reference", mesh, ["cloth"]);
		SourceBone Bone(string name) => reference.Model.Bones.Single(b => b.Name == "ValveBiped.Bip01_" + name);
		var probes = new List<SourceVertex>();
		foreach (var side in new[] { "L_", "R_" })
		{
			var hip = Bone(side + "Thigh").WorldOrigin;
			var knee = Bone(side + "Calf").WorldOrigin;
			foreach (var depth in new[] { -.2, -.1, 0, .1, .2 })
			foreach (var lateral in new[] { -.1, -.05, 0, .05, .1 })
			{
				var point = hip + (knee - hip) * .44 + new Vec3(lateral, depth, 0);
				probes.Add(new(point, new(0, 1, 0), 0, 0, default, default, default));
			}
		}
		var bound = StaticHumanoidBinder.Bind("probes", mesh with { Vertices = [..mesh.Vertices, ..probes] }, ["cloth"]);
		foreach (var vertex in bound.Geometry.Vertices.Skip(mesh.Vertices.Count))
			Assert.DoesNotContain(vertex.Influences(), w => w.Weight > .0001 &&
				bound.Model.Bones[w.BoneIndex].Name?.EndsWith("Calf", StringComparison.Ordinal) == true);
	}

	[Fact]
	public void RejectsTorsoWithNoSeparatedLegs()
	{
		var mesh = Humanoid(0);
		var vertices = mesh.Vertices.Select(v => v.Position.Z < .6
			? v with { Position = v.Position with { X = v.Position.X - Math.Sign(v.Position.X) * .13 } } : v).ToArray();
		Assert.Contains("小腿", Assert.Throws<InvalidDataException>(() =>
			StaticHumanoidBinder.Bind("joined", mesh with { Vertices = vertices }, [])).Message);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void FollowsBothLegsPastATailAndLocatesArmsInFrontOfOverlappingHair(bool backLayer)
	{
		var mesh = Humanoid(.22, addTail: true, backLayer: backLayer);
		var character = StaticHumanoidBinder.Bind("costumed", mesh, ["cloth"]);
		Vec3 Joint(string name) => character.Model.Bones.Single(b => b.Name == "ValveBiped.Bip01_" + name).WorldOrigin;
		Assert.InRange(Joint("L_Calf").X, .12, .14);
		Assert.InRange(Joint("R_Calf").X, -.14, -.12);
		var shoulder = Joint("L_UpperArm");
		var elbow = Joint("L_Forearm");
		var wrist = Joint("L_Hand");
		Assert.InRange(wrist.Y, -.09, .09);
		Assert.InRange(elbow.Z, wrist.Z, shoulder.Z);
		Assert.InRange(Vec3.Distance(elbow, (shoulder + wrist) / 2), 0, .12);
	}

	[Fact]
	public void LayeredSleevesFollowTheArmDepthAtShoulderAndElbow()
	{
		const double armDepth = .045;
		var character = StaticHumanoidBinder.Bind("sleeves", Humanoid(.22, longSkirt: true, armDepth: armDepth), ["cloth"]);
		foreach (var side in new[] { "L_", "R_" })
			foreach (var joint in new[] { "UpperArm", "Forearm" })
			{
				var bone = character.Model.Bones.Single(b => b.Name == "ValveBiped.Bip01_" + side + joint);
				Assert.InRange(bone.WorldOrigin.Y, armDepth - .005, armDepth + .005);
			}
	}

	[Fact]
	public void GeneratedBonesUseTheSharedStandingShoulderAndWeaponWristFit()
	{
		var character = StaticHumanoidBinder.Bind("tpose", Humanoid(0), ["cloth"]);
		SourceBone Bone(string suffix) => character.Model.Bones.Single(b => b.Name == "ValveBiped.Bip01_" + suffix);
		var shoulder = Bone("L_UpperArm");
		var elbow = Bone("L_Forearm");
		var hand = Bone("L_Hand");
		var shoulderPose = TestRig.TranslationAt(.03, -.02, .01);
		var nativeElbow = new Vec3(.47, .04, 1.32);
		var weaponWrist = new Vec3(.59, -.11, 1.19);
		var rig = new Hd2Rig([TestRig.Hd2Bone(0, "head", z: Bone("Head1").WorldOrigin.Z),
			TestRig.Hd2Bone(1, "l_clavicle"), TestRig.Hd2Bone(2, "l_shoulder", .2, 0, 1.40),
			TestRig.Hd2Bone(3, "l_elbow", nativeElbow.X, nativeElbow.Y, nativeElbow.Z),
			TestRig.Hd2Bone(4, "l_hand", weaponWrist.X, weaponWrist.Y, weaponWrist.Z)])
		{
			StandingPose = new Dictionary<uint, Mat4> { [Hd2NameHash.Of("l_shoulder")] = shoulderPose,
				[Hd2NameHash.Of("l_clavicle")] = Mat4.Identity }
		};
		SourceVertex Probe(SourceBone location, SourceBone driver) =>
			new(location.WorldOrigin, new(0, 1, 0), 0, 0, new(driver.Index, 1), default, default);
		// Two copies at each landmark deliberately take adjacent bone transforms.
		SourceVertex[] probes = [Probe(shoulder, Bone("L_Clavicle")), Probe(shoulder, shoulder),
			Probe(elbow, shoulder), Probe(elbow, elbow), Probe(hand, elbow), Probe(hand, hand)];
		var count = character.Geometry.Vertices.Count;
		var input = character.Geometry with { Vertices = [..character.Geometry.Vertices, ..probes] };
		var options = new RetargetOptions
		{
			Alignment = RetargetAlignment.Identity, Scale = 1 / RetargetConstants.InchesToMetres,
			HeadOffset = 0, LegTilt = 0, LegSplay = 0, UpperScale = 1, HeadScale = 1,
			HandReorient = HandReorientMode.Off, FingerPose = false, LegRefit = LegRefitMode.Off
		};
		var points = SourceRetargetPipeline.Run(new("", "", "", character.Model, input, rig),
			rig, BodyPoseProfile.Parse("{}"), options).Output;
		static void Near(Vec3 expected, Vec3 value) => Assert.InRange(Vec3.Distance(expected, value), 0, 1e-6);
		Near(points[count], shoulderPose.TransformPoint(points[count + 1]));
		Near(nativeElbow, points[count + 2]);
		Near(nativeElbow, points[count + 3]);
		Near(weaponWrist, points[count + 4]);
		Near(weaponWrist, points[count + 5]);
	}

	[Theory]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public void RearLayerOrFlaredSkirtDoesNotMoveShouldersIntoSleeves(bool panel, bool skirt)
	{
		var mesh = Humanoid(.22, rearPanel: panel, flaredSkirt: skirt);
		var character = StaticHumanoidBinder.Bind("panel", mesh, ["cloth"]);
		var model = character.Model;
		foreach (var side in new[] { "L", "R" })
		{
			var shoulder = model.Bones.Single(b => b.Name == $"ValveBiped.Bip01_{side}_UpperArm").WorldOrigin;
			Assert.InRange(Math.Abs(shoulder.X), .18, .26);
			Assert.InRange(Math.Abs(shoulder.Y), 0, .01);
		}
		foreach (var vertex in character.Geometry.Vertices.TakeLast(16))
			Assert.EndsWith("_Head1", model.Bones[vertex.Weight0.BoneIndex].Name);
		foreach (var vertex in character.Geometry.Vertices.TakeLast(24).Take(8))
			Assert.All(vertex.Influences(), weight => Assert.Contains("Spine", model.Bones[weight.BoneIndex].Name));
	}

	private static SourceGeometry Humanoid(double armDrop, bool addTail = false, bool backLayer = false, bool longSkirt = false, double armDepth = 0, bool rearPanel = false, bool flaredSkirt = false)
	{
		var vertices = new List<SourceVertex>();
		var triangles = new List<SourceTriangle>();
		void Box(double x0, double x1, double halfDepth, double bottom, double top, double outerDrop = 0, double depth = 0)
		{
			var start = vertices.Count;
			foreach (double z in new[] { bottom, top })
				foreach (double y in new[] { -halfDepth, halfDepth })
					foreach (double x in new[] { x0, x1 })
					{
						var v = new Vec3(x, y + depth, z - (Math.Abs(x) > .3 ? outerDrop : 0));
						vertices.Add(new(v, new(0, 1, 0), .25f, .75f, default, default, default));
					}
			int[] faces = [0,2,1, 1,2,3, 4,5,6, 6,5,7, 0,1,4, 4,1,5, 2,6,3, 3,6,7,
				0,4,2, 2,4,6, 1,3,5, 5,3,7];
			for (int i = 0; i < faces.Length; i += 3)
				triangles.Add(new(start + faces[i], start + faces[i + 1], start + faces[i + 2], 0));
		}
		Box(-.21, .21, .14, flaredSkirt ? 1.06 : .76, 1.45);
		if (flaredSkirt) Box(-.35, .35, .17, .76, 1.07);
		Box(-.115, .115, .10, 1.41, 1.8);
		Box(.06, .20, .08, 0, .80);
		Box(-.20, -.06, .08, 0, .80);
		Box(.18, .86, .065, 1.34, 1.46, armDrop, armDepth);
		Box(-.86, -.18, .065, 1.34, 1.46, armDrop, armDepth);
		if (addTail) Box(.32, .48, .06, .38, .83, depth: .15);
		if (longSkirt) Box(-.38, .38, .22, .23, .98);
		if (backLayer) Box(-.62, .62, .06, .86, 1.50, depth: .24);
		if (rearPanel) Box(-.36, .36, .04, .90, 1.30, depth: .27);
		if (rearPanel || flaredSkirt)
		{
			Box(.10, .19, .01, 1.23, 1.30, depth: -.14);
			Box(.05, .09, .01, 1.10, 1.63, depth: .16);
			Box(.05, .09, .01, .99, 1.095, depth: .16);
		}
		return new(vertices, triangles, [new("human", "mesh", 0, vertices.Count, 0, triangles.Count)]);
	}
}
