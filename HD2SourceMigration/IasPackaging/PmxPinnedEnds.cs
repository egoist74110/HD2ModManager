using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>
/// A terminal rigid body can have a second joint to a kinematic support.
/// A serial spring cannot enforce its positional closure. Keep the authored
/// attachment and bound abrupt changes of its blend across short mesh edges.
/// </summary>
internal static class PmxPinnedEnds
{
	private sealed record Pin(int Tip, int Parent, int Anchor, Vec3 Pivot, double Length);

	private static IEnumerable<Pin> Find(SourceModelDocument model, PmxPhysicsData physics)
	{
		var bodies = physics.Bodies;
		var bones = model.Bones;
		var joints = physics.Joints.SelectMany(j => new[] { (j.A,j.B,j), (j.B,j.A,j) }).ToLookup(p => p.Item1);
		var excluded = physics.UnsupportedJoints.SelectMany(j => new[] { j.A,j.B }).ToHashSet();
		var movingBones = bodies.Where(b => b.Mode != 0).Select(b => b.Bone).ToHashSet();
		var children = bones.Where(b => b.PmxMotion != null).Select(b => b.ParentIndex).ToHashSet();
		for (int i = 0; i < bodies.Count; i++)
		{
			var body = bodies[i];
			if (body.Mode == 0 || (uint)body.Bone >= bones.Count || excluded.Contains(i) || children.Contains(body.Bone))
				continue;
			var tip = bones[body.Bone];
			if (tip.PmxMotion?.RigidBodyIndex != i || tip.IsPmxHumanoid || (uint)tip.ParentIndex >= bones.Count ||
				bones[tip.ParentIndex].PmxMotion is not { RigidBodyIndex: >= 0 } parent) continue;
			var connected = joints[i].ToArray();
			if (connected.Length != 2 || connected.Count(c => c.Item2 == parent.RigidBodyIndex) != 1) continue;
			var (_, other, joint) = connected.Single(c => c.Item2 != parent.RigidBodyIndex);
			if ((uint)other >= bodies.Count || joint.Type > 1 ||
				joint.TranslationMinimum != Vec3.Zero || joint.TranslationMaximum != Vec3.Zero) continue;
			var anchor = bodies[other];
			if (anchor.Mode != 0 || (uint)anchor.Bone >= bones.Count || movingBones.Contains(anchor.Bone)) continue;
			var pivot = joint.BindPosition;
			var length = Vec3.Distance(pivot, tip.WorldOrigin);
			// Reject a fixed support near the root, or a joint located on
			// another attachment. The rigid body must span the two ends.
			if (!(length > 1e-5) || !double.IsFinite(length) ||
				Vec3.Distance(body.Center, (pivot + tip.WorldOrigin)*.5) > .2*length) continue;
			yield return new(body.Bone, tip.ParentIndex, anchor.Bone, pivot, length);
		}
	}

	internal static RetargetInputs Apply(RetargetInputs input, CancellationToken ct, out int changed,
		RetargetResult? fitted = null)
	{
		changed = 0;
		if (input.Model.PmxPhysics is not { } physics) return input;
		var retained = fitted?.ExtraBones.Select(b => b.SourceIndex).ToHashSet();
		var pins = Find(input.Model, physics).Where(p => fitted == null ||
			retained!.Contains(p.Tip) && retained.Contains(p.Parent) &&
			fitted.JiggleWeightTargets.ContainsKey(p.Tip) && !fitted.JiggleWeightTargets.ContainsKey(p.Anchor) &&
			fitted.Resolved.ContainsKey(p.Anchor)).ToDictionary(p => p.Tip);
		if (pins.Count == 0) return input;
		var geometry = input.Geometry;
		var vertices = geometry.Vertices;
		// Match split normals and UV seams with identical skin. Never add a
		// new influence or move weights to/from a neighbouring chain.
		var nodes = new Dictionary<(int Tip, Vec3 Position, float Anchor, float Moving), int>();
		var samples = new List<(Pin Pin, Vec3 Position, double Anchor, double Moving)>();
		var index = new Dictionary<int,int>();
		for (int i = 0; i < vertices.Count; i++)
		{
			if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
			var v = vertices[i];
			if (!pins.ContainsKey(v.Weight0.BoneIndex) && !pins.ContainsKey(v.Weight1.BoneIndex) &&
				!pins.ContainsKey(v.Weight2.BoneIndex)) continue;
			var w = v.Influences().ToArray();
			foreach (var tip in w)
			{
				if (!pins.TryGetValue(tip.BoneIndex, out var pin) ||
					w.Any(t => t.BoneIndex != pin.Anchor && t.BoneIndex != pin.Parent && t.BoneIndex != pin.Tip) ||
					Vec3.Distance(v.Position, pin.Pivot) > 1.5*pin.Length) continue;
				var anchor = w.FirstOrDefault(t => t.BoneIndex == pin.Anchor);
				if (anchor.Weight <= 0 || w.Select(t => t.BoneIndex).Distinct().Count() != w.Length) continue;
				var key = (pin.Tip, v.Position, anchor.Weight, tip.Weight);
				if (nodes.TryAdd(key, samples.Count)) samples.Add((pin, v.Position, anchor.Weight, tip.Weight));
				index.Add(i, nodes[key]);
				break;
			}
		}
		if (index.Count == 0) return input;
		var edges = new HashSet<(int A, int B)>();
		void Add(int i, int j)
		{
			if (!index.TryGetValue(i, out var a) || !index.TryGetValue(j, out var b) || a == b ||
				samples[a].Pin != samples[b].Pin) return;
			edges.Add(a < b ? (a,b) : (b,a));
		}
		foreach (var t in geometry.Triangles)
		{
			Add(t.A, t.B);
			Add(t.B, t.C);
			Add(t.C, t.A);
		}
		// Let the blend pass from moving to fixed over one terminal span
		// on either side of the pivot. Corrections are simultaneous, so
		// reordering triangles cannot bias propagation along the strip.
		var bounds = edges.Select(e => (e.A, e.B, Limit:
			Vec3.Distance(samples[e.A].Position, samples[e.B].Position)/(2*samples[e.A].Pin.Length)))
			.Where(e => e.Limit is > 0 and < 1).OrderBy(e => e.A).ThenBy(e => e.B).ToArray();
		var values = samples.Select(s => s.Anchor).ToArray();
		var sum = new double[values.Length];
		var count = new int[values.Length];
		for (int pass = 0; pass < 8; pass++)
		{
			ct.ThrowIfCancellationRequested();
			Array.Clear(sum);
			Array.Clear(count);
			foreach (var (a,b,limit) in bounds)
			{
				var (high,low) = values[a] > values[b] ? (a,b) : (b,a);
				var delta = (values[high]-values[low]-limit)*.5;
				if (delta <= 1e-5) continue;
				sum[high] -= delta;
				sum[low] += delta;
				count[high]++;
				count[low]++;
			}
			for (int i = 0; i < values.Length; i++)
			{
				if (count[i] == 0) continue;
				var s = samples[i];
				values[i] = Math.Clamp(values[i]+sum[i]/count[i], .05*s.Anchor, s.Anchor+.95*s.Moving);
			}
		}
		SourceVertex[]? updated = null;
		foreach (var (v,i) in index)
		{
			var s = samples[i];
			var delta = values[i] - s.Anchor;
			if (Math.Abs(delta) < 1e-5) continue;
			var vertex = vertices[v];
			SourceVertexWeight Adjust(SourceVertexWeight w) =>
				w.Weight <= 0 ? w : w.BoneIndex == s.Pin.Anchor ? w with { Weight = (float)values[i] } :
				w.BoneIndex == s.Pin.Tip ? w with { Weight = (float)(s.Moving-delta) } : w;
			updated ??= vertices.ToArray();
			updated[v] = vertex with { Weight0 = Adjust(vertex.Weight0), Weight1 = Adjust(vertex.Weight1),
				Weight2 = Adjust(vertex.Weight2) };
			changed++;
		}
		return updated == null ? input : input with { Geometry = geometry with { Vertices = updated } };
	}
}
