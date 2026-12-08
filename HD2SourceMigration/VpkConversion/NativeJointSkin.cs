using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>Transfer anatomical joint transitions measured on native skin, in the destination rig's bind frame.</summary>
internal static class NativeJointSkin
{
	private sealed record Profile(string Parent, string Child, string Anchor, string End, double[] Gradient,
		double Offset, double[] Low, double[] High, double[]? Quadratic);
	private sealed record Joint(Profile Rule, uint Parent, uint Child, Vec3 Origin, Vec3 Along, Vec3 Across, Vec3 Normal, double Length, ulong Excluded = 0);
	private static readonly uint Hips = Hd2NameHash.Of("hips");

	private static readonly Lazy<Profile[]> Profiles = new(() =>
	{
		using var stream = typeof(NativeJointSkin).Assembly.GetManifestResourceStream("HD2.NativeJointSkin")
			?? throw new InvalidDataException("Missing native joint skin profile.");
		return JsonSerializer.Deserialize<Profile[]>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
			?? throw new InvalidDataException("Empty native joint skin profile.");
	});

	internal static void Apply(RetargetedVertex[] vertices, IReadOnlyList<RetargetedSection> sections, UnitTransformInfo rig,
		IReadOnlyList<IReadOnlyDictionary<uint, Mat4>> poses)
	{
		if (poses.Count == 0) return;
		bool Head(string bone, out Vec3 head) => ForearmWeightReweight.TryHead(rig, Hd2NameHash.Of(bone), out head);
		if (!Head("l_thigh", out var left) || !Head("r_thigh", out var right)) return;
		var joints = new List<Joint>();
		var boneBits = new Dictionary<uint, ulong>();
		foreach (var rule in Profiles.Value)
		{
			uint parent = Hd2NameHash.Of(rule.Parent), child = Hd2NameHash.Of(rule.Child);
			if (!rig.NameHashes.Contains(parent) || !rig.NameHashes.Contains(child) ||
				!Head(rule.Anchor, out var origin) || !Head(rule.End, out var end)) continue;
			var axis = end - origin;
			if (axis.Length < 1e-6) continue;
			var along = axis.Normalized();
			var normal = Vec3.Cross(along, right - left).Normalized();
			if (normal.Length < .99) continue;
			var joint = new Joint(rule, parent, child, origin, along, Vec3.Cross(normal, along), normal, axis.Length);
			joints.Add(joint);
			foreach (var hash in new[] { parent, child })
				if (!boneBits.ContainsKey(hash)) boneBits.Add(hash, 1UL << boneBits.Count);
			// Some source rigs weight the upper native spine link for the entire waist.
			// Retain that link and evaluate in the same measured bind frame.
			var lower = Hd2NameHash.Of("spine1");
			var upper = Hd2NameHash.Of("spine2");
			if ((parent == lower || child == lower) && rig.NameHashes.Contains(upper))
			{
				if (!boneBits.ContainsKey(upper)) boneBits.Add(upper, 1UL << boneBits.Count);
				joints.Add(joint with { Parent = parent == lower ? upper : parent, Child = child == lower ? upper : child,
					Excluded = boneBits[lower] });
			}
		}
		if (joints.Count == 0) return;

		// A rigid accessory never acquires a neighbouring joint just because it passes near it.
		// UV splits with identical positions and bone membership share the adjacent-face evidence.
		var masks = new ulong[vertices.Length];
		for (int i = 0; i < vertices.Length; i++)
			foreach (var weight in vertices[i].Influences)
			{
				if (weight.Weight <= 0) continue;
				if (!boneBits.TryGetValue(weight.BoneHash, out var bit)) { masks[i] = 0; break; }
				masks[i] |= bit;
			}
		var neighbors = new Dictionary<(Vec3, ulong), ulong>();
		foreach (var section in sections)
			foreach (var (a, b, c) in section.Triangles)
			{
				var face = masks[a] | masks[b] | masks[c];
				if (face == 0 || (face & (face - 1)) == 0) continue;
				Include(a, face); Include(b, face); Include(c, face);
			}
		void Include(int index, ulong mask)
		{
			if (masks[index] == 0) return;
			var key = (vertices[index].Position, masks[index]);
			neighbors[key] = neighbors.GetValueOrDefault(key) | mask;
		}
		var proposed = (RetargetedVertex[])vertices.Clone();
		for (int i = 0; i < vertices.Length; i++)
		{
			var vertex = vertices[i];
			if (!neighbors.TryGetValue((vertex.Position, masks[i]), out var nearby)) continue;
			Joint? best = null;
			double confidence = 0, transfer = 0;
			foreach (var joint in joints)
			{
				var pair = boneBits[joint.Parent] | boneBits[joint.Child];
				if ((nearby & pair) != pair || (masks[i] & pair) == 0 || (nearby & joint.Excluded) != 0) continue;
				if (vertex.Influences.Count >= 4 && (masks[i] & pair) != pair) continue;
				var d = (vertex.Position - joint.Origin) / joint.Length;
				var x = Vec3.Dot(d, joint.Along);
				var y = Vec3.Dot(d, joint.Across);
				var z = Vec3.Dot(d, joint.Normal);
				var rule = joint.Rule;
				var fade = Support(x, rule, 0) * Support(y, rule, 1) * Support(z, rule, 2);
				if (fade <= 0) continue;
				double parent = 0, child = 0;
				foreach (var w in vertex.Influences)
				{
					if (w.BoneHash == joint.Parent) parent = w.Weight;
					if (w.BoneHash == joint.Child) child = w.Weight;
				}
				var total = parent + child;
				if (fade * total <= confidence) continue;
				var g = rule.Gradient;
				var target = rule.Offset + g[0] * x + g[1] * y + g[2] * z;
				if (rule.Quadratic is { } q)
					target += q[0]*x*x + q[1]*y*y + q[2]*z*z + q[3]*x*y + q[4]*y*z + q[5]*x*z;
				best = joint;
				confidence = fade * total;
				transfer = fade * (total * Math.Clamp(target, 0, 1) - child);
			}
			if (best is null || Math.Abs(transfer) < .5 / 2048) continue;
			var weights = vertex.Influences.ToDictionary(w => w.BoneHash, w => (double)w.Weight);
			weights[best.Parent] = weights.GetValueOrDefault(best.Parent) - transfer;
			weights[best.Child] = weights.GetValueOrDefault(best.Child) + transfer;
			var skin = RetargetedMeshBuilder.PackWeights(weights.Where(p => p.Value > 0));
			if (best.Parent != Hips || !LosesThighDriver(vertex.Influences, skin, best.Child))
				proposed[i] = vertex with { Influences = skin };
		}
		NativeSkinMotionCheck.Accept(vertices, proposed, sections, poses);
	}

	// A surface that follows the thigh can still blend at the hip. Keep its main driver
	// when the donor transition would make it follow the pelvis instead.
	internal static bool LosesThighDriver(IReadOnlyList<RetargetedInfluence> before,
		IReadOnlyList<RetargetedInfluence> after, uint thigh) =>
		before.MaxBy(w => w.Weight).BoneHash == thigh && after.MaxBy(w => w.Weight).BoneHash == Hips;

	private static double Support(double coordinate, Profile rule, int axis)
	{
		var low = rule.Low[axis];
		var high = rule.High[axis];
		var outside = Math.Max(low - coordinate, coordinate - high);
		var t = Math.Clamp(outside / (high - low), 0, 1);
		return 1 - t * t * (3 - 2 * t);
	}
}
