using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class NativeHandFitTests
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void FitsFiveDigitsInTargetFrameAndPreservesUnrelatedVertices(bool complete)
	{
		var surface = NativeHandSurface.Both.Value[0];
		var wrist = new Vec3(2, -3, 1);
		var along = new Vec3(0, 1, 0);
		var across = new Vec3(1, 0, 0);
		var hand = surface.Bones[2];
		var pivots = surface.Bones.ToDictionary(key => key, _ => wrist);
		pivots[Hd2NameHash.Of("l_middle_finger1")] = wrist + along * (surface.Middle - surface.Wrist).Length;
		pivots[Hd2NameHash.Of("l_index_finger1")] = wrist + along * .1 + across * .03;
		pivots[Hd2NameHash.Of("l_pinky_finger1")] = wrist + along * .1 - across * .03;
		var rig = UnitTransformInfo.Empty with
		{
			NameHashes = pivots.Keys.ToArray(),
			Matrices = pivots.Values.Select(p => new UnitTransformMatrix(
				[1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, (float)p.X, (float)p.Y, (float)p.Z, 1])).ToArray(),
		};
		var vertices = new List<RetargetedVertex>();
		int Vertex(Vec3 p, uint bone)
		{
			vertices.Add(new(p, new(0, 0, 1), .17f, .38f, [new(bone, 1)]));
			return vertices.Count - 1;
		}
		var heel = Vertex(wrist - along * .035, hand);
		var palm = Vertex(wrist + along * .065, hand);
		var faces = new List<(int, int, int)>();
		for (var d = 0; d < 5; d++)
		{
			var offset = across * ((2 - d) * .017);
			var bone = d == 4 && !complete ? hand : surface.Bones[3 + 3 * d];
			var root = Vertex(wrist + along * .09 + offset, bone);
			var tip = Vertex(wrist + along * .15 + offset + across * .005, bone);
			faces.Add((palm, root, tip));
			faces.Add((heel, root, palm));
		}
		var seam = Vertex(vertices[palm].Position, hand);
		faces.Add((seam, 2, 3));
		// A physical accessory can have a vertex exactly coincident with a skin UV seam.
		var accessory = Vertex(vertices[palm].Position, 0xffff1234);
		var extra1 = Vertex(vertices[palm].Position + across * .002, 0xffff1234);
		var extra2 = Vertex(vertices[palm].Position + along * .002, 0xffff1234);
		faces.Add((accessory, extra1, extra2));
		var input = vertices.ToArray();
		var output = vertices.ToArray();
		NativeHandFit.Apply(output, [new(0, faces)], i => input[i].Position, rig);
		if (!complete)
		{
			Assert.Equal(input, output);
			return;
		}
		Assert.NotEqual(input[palm].Position, output[palm].Position);
		Assert.Equal(output[palm], output[seam]);
		Assert.Equal(input[heel], output[heel]);
		Assert.Equal(input[accessory], output[accessory]);
		Assert.Contains(output, v => v.Influences.Count > 1);
		for (var i = 0; i < input.Length; i++)
		{
			Assert.Equal(input[i].U, output[i].U);
			Assert.Equal(input[i].V, output[i].V);
			Assert.InRange(output[i].Influences.Count, 1, 4);
			Assert.Equal(1f, output[i].Influences.Sum(w => w.Weight));
			Assert.True(double.IsFinite(output[i].Position.Length));
		}
	}
}
