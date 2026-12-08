namespace HD2SourceModel;

internal sealed partial class PmxReader
{
	// Some PMX meshes contain seam copies rigidly bound to a distant toe
	// among otherwise spring-skinned vertices. Only repair exact duplicates
	// when every material using the vertex provides the same local skin.
	internal static int RepairCoincidentFootWeights(SourceVertex[] vertices, SourceTriangle[] triangles, SourceBone[] bones)
	{
		var feet = new Dictionary<int, (Vec3 Ankle, Vec3 Knee)>();
		foreach (var side in new[] { "L_", "R_" })
		{
			string prefix = SourceRigRecognition.Prefix + side;
			var knee = Array.Find(bones, b => b.Name == prefix + "Calf");
			var ankle = Array.Find(bones, b => b.Name == prefix + "Foot");
			if (knee is null || ankle is null || knee.WorldOrigin == ankle.WorldOrigin) continue;
			foreach (var bone in bones.Where(b => b.Index == ankle.Index || b.Name == prefix + "Toe0"))
				feet[bone.Index] = (ankle.WorldOrigin, knee.WorldOrigin);
		}
		var candidates = new HashSet<int>();
		for (int i = 0; i < vertices.Length; i++)
		{
			var v = vertices[i];
			if (v.Weight0.Weight == 1 && v.Weight1.Weight == 0 && v.Weight2.Weight == 0 &&
				feet.TryGetValue(v.Weight0.BoneIndex, out var leg) &&
				Vec3.Dot(v.Position - leg.Knee, leg.Knee - leg.Ankle) > 0)
				candidates.Add(i);
		}
		if (candidates.Count == 0) return 0;

		var repairs = new Dictionary<int, SourceVertex?>();
		foreach (var material in triangles.GroupBy(t => t.MaterialIndex))
		{
			var used = new HashSet<int>();
			foreach (var face in material)
			{
				used.Add(face.A);
				used.Add(face.B);
				used.Add(face.C);
			}
			var suspects = used.Where(candidates.Contains).ToArray();
			if (suspects.Length == 0) continue;
			var keys = suspects.Select(i => Key(vertices[i])).ToHashSet();
			var copies = used.Where(i => !candidates.Contains(i) && keys.Contains(Key(vertices[i])))
				.ToLookup(i => Key(vertices[i]), i => vertices[i]);
			foreach (int i in suspects)
			{
				var v = vertices[i];
				SourceVertex? replacement = null;
				foreach (var copy in copies[Key(v)])
				{
					// Preserve intentionally overlapping garments and ambiguous seams.
					if (copy.Influences().Any(w => bones[w.BoneIndex].Jiggle is null ||
						Vec3.Distance(v.Position, bones[w.BoneIndex].WorldOrigin) >=
						Vec3.Distance(v.Position, bones[v.Weight0.BoneIndex].WorldOrigin)))
					{
						replacement = null;
						break;
					}
					var skin = v with { Weight0 = copy.Weight0, Weight1 = copy.Weight1, Weight2 = copy.Weight2 };
					if (replacement is not null && replacement != skin)
					{
						replacement = null;
						break;
					}
					replacement = skin;
				}
				repairs[i] = repairs.TryGetValue(i, out var prior) && prior != replacement ? null : replacement;
			}
		}
		int count = 0;
		foreach (var (i, replacement) in repairs)
			if (replacement is { } v) { vertices[i] = v; count++; }
		return count;

		static (Vec3, float, float) Key(SourceVertex v) => (v.Position, v.U, v.V);
	}
}
