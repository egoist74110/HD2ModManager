using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>
/// Where two independently simulated panels are sewn together at their fixed
/// end, fade the existing blend toward the shared support along the surface.
/// </summary>
internal static class PmxAttachmentSeams
{
	private sealed record Strip(int Support, int Anchor, int Root, int Child, Vec3 Origin, Vec3 Span);

	private static IEnumerable<Strip> Strips(SourceModelDocument model, PmxPhysicsData physics)
	{
		var bodies = physics.Bodies;
		var bones = model.Bones;
		var links = physics.Joints.SelectMany(j => new[] { (j.A,j.B,j), (j.B,j.A,j) }).ToLookup(p => p.Item1);
		var excluded = physics.UnsupportedJoints.SelectMany(j => new[] { j.A, j.B }).ToHashSet();
		var moving = bodies.Where(b => b.Mode != 0).Select(b => b.Bone).ToHashSet();
		for (int i = 0; i < bodies.Count; i++)
		{
			var root = bodies[i];
			if (root.Mode == 0 || (uint)root.Bone >= bones.Count || excluded.Contains(i)) continue;
			var bone = bones[root.Bone];
			if (bone.IsPmxHumanoid || bone.PmxMotion?.RigidBodyIndex != i ||
				(uint)bone.ParentIndex >= bones.Count || moving.Contains(bone.ParentIndex)) continue;
			var joints = links[i].ToArray();
			if (joints.Length != 2 || joints.Any(l => (uint)l.Item2 >= bodies.Count ||
				l.j.Type != 0 || l.j.TranslationMinimum != Vec3.Zero ||
				l.j.TranslationMaximum != Vec3.Zero) || joints.Count(l => bodies[l.Item2].Mode == 0) != 1) continue;
			int support = joints.Single(l => bodies[l.Item2].Mode == 0).Item2;
			int child = joints.Single(l => bodies[l.Item2].Mode != 0).Item2;
			int next = bodies[child].Bone;
			if (bodies[support].Bone != bone.ParentIndex || excluded.Contains(support) ||
				(uint)next >= bones.Count || excluded.Contains(child) ||
				bones[next].ParentIndex != root.Bone || bones[next].IsPmxHumanoid ||
				bones[next].PmxMotion?.RigidBodyIndex != child || links[child].Any(l =>
					l.Item2 != i && ((uint)l.Item2 >= bodies.Count || (uint)bodies[l.Item2].Bone >= bones.Count ||
						bones[bodies[l.Item2].Bone].ParentIndex != next)))
				continue;
			var span = bones[next].WorldOrigin - bone.WorldOrigin;
			if (span.Length > 1e-5 && double.IsFinite(span.Length))
				yield return new(support, bone.ParentIndex, root.Bone, next, bone.WorldOrigin, span);
		}
	}

	internal static RetargetInputs Apply(RetargetInputs input, CancellationToken ct, out int changed,
		RetargetResult? fitted = null)
	{
		changed = 0;
		ct.ThrowIfCancellationRequested();
		if (input.Model.PmxPhysics is not { } physics) return input;
		var retained = fitted?.ExtraBones.Select(e => e.SourceIndex).ToHashSet();
		var strips = Strips(input.Model,physics).Where(s => fitted == null ||
			retained!.Contains(s.Root) && retained.Contains(s.Child) && fitted.Resolved.ContainsKey(s.Anchor) &&
			fitted.JiggleWeightTargets.ContainsKey(s.Root) && fitted.JiggleWeightTargets.ContainsKey(s.Child) &&
			!fitted.JiggleWeightTargets.ContainsKey(s.Anchor)).GroupBy(s => s.Support)
			.Where(g => g.Count() > 1).SelectMany(g => g).ToDictionary(s => s.Root);
		if (strips.Count == 0) return input;
		var geometry = input.Geometry;
		var vertices = geometry.Vertices;
		var nodes = new Dictionary<(int Root, Vec3 Position, float Anchor, float Child), int>();
		var samples = new List<(Strip Strip, Vec3 Point, float Anchor)>();
		var ids = new Dictionary<int,int>();
		for (int i = 0; i < vertices.Count; i++)
		{
			if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
			var v = vertices[i];
			if (!strips.ContainsKey(v.Weight0.BoneIndex) && !strips.ContainsKey(v.Weight1.BoneIndex) &&
				!strips.ContainsKey(v.Weight2.BoneIndex)) continue;
			var weights = v.Influences().ToArray();
			if (weights.Length != 3) continue;
			var dominant = weights.MaxBy(w => w.Weight);
			if (!strips.TryGetValue(dominant.BoneIndex, out var strip) ||
				weights.Any(w => w.BoneIndex != strip.Root && w.BoneIndex != strip.Child && w.BoneIndex != strip.Anchor))
				continue;
			float anchor = weights.FirstOrDefault(w => w.BoneIndex == strip.Anchor).Weight;
			float child = weights.FirstOrDefault(w => w.BoneIndex == strip.Child).Weight;
			if (anchor <= 0 || child <= 0) continue;
			var key = (strip.Root, v.Position, anchor, child);
			if (nodes.TryAdd(key, samples.Count)) samples.Add((strip, v.Position, anchor));
			ids.Add(i,nodes[key]);
		}
		if (samples.Count == 0) return input;
		var graph = Enumerable.Range(0,samples.Count).Select(_ => new List<(int To,double Length)>()).ToArray();
		var seams = new Dictionary<(int,int), HashSet<(int A,int B)>>();
		void Edge(int u, int v)
		{
			if (!ids.TryGetValue(u,out var i) || !ids.TryGetValue(v,out var j) || i == j) return;
			var a = samples[i].Strip;
			var b = samples[j].Strip;
			double length = Vec3.Distance(samples[i].Point,samples[j].Point);
			if (a == b)
			{
				graph[i].Add((j,length));
				graph[j].Add((i,length));
				return;
			}
			// Separate, nearly parallel strips, a short connecting edge and
			// support skin on both sides. Mere spatial proximity is insufficient.
			if (a.Support != b.Support || length <= 1e-6 ||
				length * 2 >= Math.Min(a.Span.Length,b.Span.Length) ||
				Vec3.Distance(a.Origin,b.Origin) <= Math.Max(a.Span.Length,b.Span.Length) ||
				Vec3.Dot(a.Span,b.Span) <= .5*a.Span.Length*b.Span.Length) return;
			if (a.Root > b.Root) { (a,b) = (b,a); (i,j) = (j,i); }
			if (!seams.TryGetValue((a.Root,b.Root),out var edges)) seams[(a.Root,b.Root)] = edges = [];
			edges.Add((i,j));
		}
		foreach (var t in geometry.Triangles)
		{
			Edge(t.A,t.B); Edge(t.B,t.C); Edge(t.C,t.A);
		}
		var distance = samples.Select(s => s.Strip.Span.Length*.5).ToArray();
		var queue = new PriorityQueue<int,double>();
		void Visit(int i, double d)
		{
			if (d >= distance[i]) return;
			distance[i] = d;
			queue.Enqueue(i,d);
		}
		foreach (var links in seams.Values)
		{
			// A single isolated triangle or a fan at one vertex is ambiguous.
			if (links.Select(e => e.A).Distinct().Count() < 2 || links.Select(e => e.B).Distinct().Count() < 2) continue;
			foreach (var (i,j) in links)
			{
				var d = .5 * Vec3.Distance(samples[i].Point,samples[j].Point);
				Visit(i,d); Visit(j,d);
			}
		}
		while (queue.TryDequeue(out int i,out double d))
		{
			ct.ThrowIfCancellationRequested();
			if (d > distance[i]) continue;
			foreach (var (to,length) in graph[i]) Visit(to,d+length);
		}
		SourceVertex[]? output = null;
		foreach (var (index,node) in ids)
		{
			var (strip,_,anchor) = samples[node];
			var factor = (float)(2*distance[node]/strip.Span.Length);
			if (factor >= 1) continue;
			var v = vertices[index];
			float moving = v.Weight0.Weight + v.Weight1.Weight + v.Weight2.Weight - anchor;
			SourceVertexWeight Scale(SourceVertexWeight w) => w with { Weight = w.BoneIndex == strip.Anchor
				? anchor + (1-factor)*moving : w.Weight*factor };
			output ??= vertices.ToArray();
			output[index] = v with { Weight0=Scale(v.Weight0), Weight1=Scale(v.Weight1), Weight2=Scale(v.Weight2) };
			changed++;
		}
		return output == null ? input : input with { Geometry = geometry with { Vertices = output } };
	}
}
