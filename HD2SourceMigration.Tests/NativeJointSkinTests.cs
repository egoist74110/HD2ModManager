using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class NativeJointSkinTests
{
	[Fact]
	public void NativeKneeUsesReferenceOnSkinButKeepsDisconnectedRigidTrimAndOpenSeam()
	{
		var pivots = new Dictionary<string, Vec3>
		{
			["l_thigh"] = new(-1, 0, 2), ["r_thigh"] = new(1, 0, 2),
			["l_knee"] = new(-1, 0, 1), ["l_foot"] = new(-1, 0, 0),
		};
		var rig = UnitTransformInfo.Empty with
		{
			NameHashes = pivots.Keys.Select(Hd2NameHash.Of).ToArray(),
			Matrices = pivots.Values.Select(p => new UnitTransformMatrix(
				[1,0,0,0, 0,1,0,0, 0,0,1,0, (float)p.X,(float)p.Y,(float)p.Z,1])).ToArray()
		};
		uint thigh = Hd2NameHash.Of("l_thigh"), knee = Hd2NameHash.Of("l_knee");
		RetargetedVertex V(double x, double y, double z, uint bone) =>
			new(new(-1+x,y,1+z), new(0,1,0), .4f,.5f, [new(bone,1)]);
		RetargetedVertex[] input = [V(0,0,.01,thigh),V(.02,0,0,knee),V(0,.02,0,knee),V(0,0,-.02,knee),
			V(.03,0,0,knee),V(.04,0,.01,knee),V(.04,.01,.02,knee),
			V(.03,0,-.03,thigh),V(.04,.01,-.03,knee),V(.03,.03,-.02,knee)];
		var output = input.ToArray();
		RetargetedSection[] sections = [new(0, [(0,1,2),(0,3,1),(1,3,2),(2,3,0),(4,5,6),(7,8,9)])];
		var pose = rig.NameHashes.ToDictionary(h => h, _ => Mat4.Identity);
		pose[knee] = new Mat4(1,0,0,0, 0,1,0,.1, 0,0,1,0, 0,0,0,1);
		NativeJointSkin.Apply(output, sections, rig, [pose]);
		Assert.NotEqual(input[0].Influences, output[0].Influences);
		Assert.Contains(output[0].Influences, w => w.BoneHash == knee && w.Weight > 0);
		Assert.Equal(1, output[0].Influences.Sum(w => w.Weight));
		Assert.Equal(input[0].Position, output[0].Position);
		Assert.Equal(input.Skip(4), output.Skip(4));
	}

	[Fact]
	public void RejectsWeightsThatPullTheShoeAwayFromItsAnkle()
	{
		uint foot = Hd2NameHash.Of("l_foot"), ball = Hd2NameHash.Of("l_ball");
		RetargetedVertex V(Vec3 p) => new(p, default, 0, 0, [new(foot, 1)]);
		RetargetedVertex[] original = [V(new(0,0,0)), V(new(1,0,0)), V(new(0,1,0)), V(new(0,0,1))];
		var proposed = original.Select(v => v with { Influences = [new(ball, 1)] }).ToArray();
		var translate = new Mat4(1,0,0,1, 0,1,0,0, 0,0,1,0, 0,0,0,1);
		NativeSkinMotionCheck.Accept(original, proposed, [new(0, [(0,1,2),(0,2,3),(0,3,1),(1,3,2)])],
			[new Dictionary<uint, Mat4> { [foot] = Mat4.Identity, [ball] = translate }]);
		Assert.All(original, v => Assert.Equal(foot, Assert.Single(v.Influences).BoneHash));
	}
}
