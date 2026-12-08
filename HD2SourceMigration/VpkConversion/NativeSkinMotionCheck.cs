using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>Validate reference weights on the destination mesh using native avatar actions.</summary>
internal static class NativeSkinMotionCheck
{
	private readonly record struct Edge(int A, int B, double Length);
	private static readonly (uint Foot, uint Ball)[] Feet = new[] { "l", "r" }.Select(side =>
		(Hd2NameHash.Of(side + "_foot"), Hd2NameHash.Of(side + "_ball"))).ToArray();

	internal static void Accept(RetargetedVertex[] original, RetargetedVertex[] proposed, IReadOnlyList<RetargetedSection> sections,
		IReadOnlyList<IReadOnlyDictionary<uint, Mat4>> poses, bool preferReference = false)
	{
		var changed = Enumerable.Range(0, original.Length).Where(i => !ReferenceEquals(original[i], proposed[i])).ToArray();
		if (changed.Length == 0 || poses.Count == 0) return;
		var changingPositions = changed.Select(i => original[i].Position).ToHashSet();
		var boundaryEdges = new Dictionary<(Vec3, Vec3), int>();
		var pairs = new HashSet<(int, int)>();
		foreach (var section in sections)
			foreach (var (a, b, c) in section.Triangles)
			{
				Add(a, b); Add(b, c); Add(c, a);
			}
		void Add(int a, int b)
		{
			var p = original[a].Position;
			var q = original[b].Position;
			if (p != q && (changingPositions.Contains(p) || changingPositions.Contains(q)))
			{
				// Open Unit borders have no neighbour from the adjoining Unit in this pass.
				bool ordered = p.X != q.X ? p.X < q.X : p.Y != q.Y ? p.Y < q.Y : p.Z < q.Z;
				var key = ordered ? (p, q) : (q, p);
				boundaryEdges[key] = boundaryEdges.GetValueOrDefault(key) + 1;
			}
			if (!ReferenceEquals(original[a], proposed[a]) || !ReferenceEquals(original[b], proposed[b]))
				pairs.Add(a < b ? (a, b) : (b, a));
		}

		var edges = pairs.Select(e => new Edge(e.Item1, e.Item2, Vec3.Distance(original[e.Item1].Position, original[e.Item2].Position)))
			.Where(e => e.Length > 1e-8).ToArray();
		var retained = new HashSet<Vec3>();
		foreach (var (edge, count) in boundaryEdges)
			if (count == 1) { retained.Add(edge.Item1); retained.Add(edge.Item2); }

		// The clips do not describe independent spring motion. Keep the vertices at that boundary.
		foreach (var edge in edges)
			if (original[edge.A].Influences.Any(w => !poses[0].ContainsKey(w.BoneHash)) ||
				original[edge.B].Influences.Any(w => !poses[0].ContainsKey(w.BoneHash)))
			{
				retained.Add(original[edge.A].Position);
				retained.Add(original[edge.B].Position);
			}
		foreach (int i in changed)
		{
			foreach (var (foot, ball) in Feet)
			{
				bool IsFoot(RetargetedInfluence w) => w.Weight > 0 && (w.BoneHash == foot || w.BoneHash == ball);
				if (!original[i].Influences.Any(IsFoot) && !proposed[i].Influences.Any(IsFoot)) continue;
				foreach (var pose in poses)
				{
					if (!pose.TryGetValue(foot, out var ankle)) continue;
					var rigid = ankle.TransformPoint(original[i].Position);
					if (Vec3.Distance(Skin(proposed[i], pose), rigid) <= Vec3.Distance(Skin(original[i], pose), rigid) + 1e-7) continue;
					retained.Add(original[i].Position);
					break;
				}
			}
		}

		// Limit pose caches to each connected region and its bordering edges.
		var parent = new Dictionary<Vec3, Vec3>();
		foreach (var i in changed)
			if (!retained.Contains(original[i].Position)) parent[original[i].Position] = original[i].Position;
		Vec3 Root(Vec3 x)
		{
			while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
			return x;
		}
		bool Moving(int i) => !ReferenceEquals(original[i], proposed[i]) && parent.ContainsKey(original[i].Position);
		foreach (var edge in edges)
			if (Moving(edge.A) && Moving(edge.B))
				parent[Root(original[edge.A].Position)] = Root(original[edge.B].Position);

		var regions = edges.Where(e => Moving(e.A) || Moving(e.B))
			.GroupBy(e => Root(original[Moving(e.A) ? e.A : e.B].Position)).Select(g => g.ToArray()).ToArray();
		foreach (var region in regions)
		{
			var indices = region.SelectMany(e => new[] { e.A, e.B }).Distinct().ToArray();
			var compact = indices.Select((id, k) => (id, k)).ToDictionary(t => t.id, t => t.k);
			var localEdges = region.Select(e => new Edge(compact[e.A], compact[e.B], e.Length)).ToArray();
			var source = indices.Select(i => original[i]).ToArray();
			var targets = indices.Select(i => Moving(i) ? proposed[i] : original[i]).ToArray();
			if (preferReference) FitFromReference(source, targets, localEdges, poses);
			else FitRegion(source, targets, localEdges, poses);
			for (int k = 0; k < indices.Length; k++) original[indices[k]] = source[k];
		}
	}

	private readonly record struct Score(double Energy, double Peak, int Extreme);

	// Start the entire connected patch at the authored reference weights. Attenuate
	// only the welded endpoints of an edge that newly collapses or overstretches.
	// Recheck its neighbours after each reduction so the join to retained skin is tested too.
	private static void FitFromReference(RetargetedVertex[] source, RetargetedVertex[] targets, Edge[] edges,
		IReadOnlyList<IReadOnlyDictionary<uint, Mat4>> poses)
	{
		var groups = Enumerable.Range(0, source.Length).Where(i => !ReferenceEquals(source[i], targets[i]))
			.GroupBy(i => source[i].Position).Select(g => g.ToArray()).ToArray();
		var groupOf = Enumerable.Repeat(-1, source.Length).ToArray();
		for (int g = 0; g < groups.Length; g++)
			foreach (int i in groups[g]) groupOf[i] = g;
		var originalPose = source.Select(v => poses.Select(p => Skin(v, p)).ToArray()).ToArray();
		var posed = targets.Select((v,i) => groupOf[i] < 0 ? originalPose[i] : poses.Select(p => Skin(v, p)).ToArray()).ToArray();
		var accepted = targets.ToArray();
		var strength = Enumerable.Repeat(1.0, groups.Length).ToArray();
		var adjacent = groups.Select(_ => new List<int>()).ToArray();
		for (int e = 0; e < edges.Length; e++)
		{
			var edge = edges[e];
			if (groupOf[edge.A] >= 0) adjacent[groupOf[edge.A]].Add(e);
			if (groupOf[edge.B] >= 0) adjacent[groupOf[edge.B]].Add(e);
		}
		var pending = Enumerable.Range(0, edges.Length).ToHashSet();
		while (pending.Count > 0)
		{
			var reduce = new HashSet<int>();
			foreach (int e in pending)
			{
				var edge = edges[e];
				for (int frame = 0; frame < poses.Count; frame++)
				{
					var strain = Strain(posed[edge.A][frame], posed[edge.B][frame], edge.Length);
					if (strain <= 2 || strain <= Strain(originalPose[edge.A][frame], originalPose[edge.B][frame], edge.Length) + 1e-6) continue;
					if (groupOf[edge.A] >= 0 && strength[groupOf[edge.A]] > 0) reduce.Add(groupOf[edge.A]);
					if (groupOf[edge.B] >= 0 && strength[groupOf[edge.B]] > 0) reduce.Add(groupOf[edge.B]);
					break;
				}
			}
			pending.Clear();
			foreach (int g in reduce)
			{
				strength[g] = strength[g] <= 1.0/16 ? 0 : strength[g]*.5;
				foreach (int i in groups[g])
				{
					accepted[i] = strength[g] == 0 ? source[i] : Blend(source[i], targets[i], strength[g]);
					posed[i] = strength[g] == 0 ? originalPose[i] : poses.Select(p => Skin(accepted[i], p)).ToArray();
				}
				pending.UnionWith(adjacent[g]);
			}
		}
		Array.Copy(accepted, source, source.Length);
	}

	private static void FitRegion(RetargetedVertex[] current, RetargetedVertex[] targets, Edge[] edges,
		IReadOnlyList<IReadOnlyDictionary<uint, Mat4>> poses)
	{
		var groups = Enumerable.Range(0, current.Length).Where(i => !ReferenceEquals(current[i], targets[i]))
			.GroupBy(i => current[i].Position).OrderBy(g => g.Key.X).ThenBy(g => g.Key.Y).ThenBy(g => g.Key.Z);
		var adjacent = Enumerable.Range(0, current.Length).Select(_ => new List<int>()).ToArray();
		for (int i = 0; i < edges.Length; i++)
		{
			adjacent[edges[i].A].Add(i);
			adjacent[edges[i].B].Add(i);
		}
		var posed = current.Select(v => poses.Select(pose => Skin(v, pose)).ToArray()).ToArray();
		foreach (var group in groups)
		{
			var copies = group.ToArray();
			var incident = copies.SelectMany(i => adjacent[i]).Distinct().ToArray();
			var initial = Evaluate();
			var best = initial;
			var saved = copies.Select(i => posed[i]).ToArray();
			var chosen = copies.Select(i => current[i]).ToArray();
			// Keep the other end of each incident edge at its currently accepted location.
			// Trying quantized weights here also checks the actual four-slot output.
			for (double amount = 1; amount >= 1.0 / 16; amount *= .5)
			{
				var trial = new RetargetedVertex[copies.Length];
				for (int k = 0; k < copies.Length; k++)
				{
					int i = copies[k];
					trial[k] = Blend(current[i], targets[i], amount);
					var candidate = trial[k];
					posed[i] = poses.Select(pose => Skin(candidate, pose)).ToArray();
				}
				var score = Evaluate();
				if (score.Peak > initial.Peak + 1e-6 || score.Extreme > initial.Extreme ||
					score.Energy >= best.Energy - 1e-10) continue;
				chosen = trial;
				best = score;
				for (int k = 0; k < copies.Length; k++) saved[k] = posed[copies[k]];
			}
			for (int k = 0; k < copies.Length; k++)
			{
				posed[copies[k]] = saved[k];
				current[copies[k]] = chosen[k];
			}

			Score Evaluate()
			{
				double energy = 0, peak = 1;
				int extreme = 0;
				foreach (int index in incident)
				{
					var edge = edges[index];
					var a = posed[edge.A];
					var b = posed[edge.B];
					for (int frame = 0; frame < a.Length; frame++)
					{
						var strain = Strain(a[frame], b[frame], edge.Length);
						var delta = strain - 1;
						energy += delta * delta;
						peak = Math.Max(peak, strain);
						if (strain > 2) extreme++;
					}
				}
				return new(energy, peak, extreme);
			}
		}
	}

	private static RetargetedVertex Blend(RetargetedVertex source, RetargetedVertex target, double amount)
	{
		if (ReferenceEquals(source, target) || amount == 1) return target;
		var weights = source.Influences.ToDictionary(w => w.BoneHash, w => w.Weight * (1 - amount));
		foreach (var w in target.Influences) weights[w.BoneHash] = weights.GetValueOrDefault(w.BoneHash) + w.Weight * amount;
		return source with { Influences = RetargetedMeshBuilder.PackWeights(weights) };
	}

	private static double Strain(Vec3 a, Vec3 b, double length)
	{
		var ratio = Vec3.Distance(a, b) / length;
		return Math.Max(ratio, 1 / Math.Max(1e-12, ratio));
	}

	private static Vec3 Skin(RetargetedVertex vertex, IReadOnlyDictionary<uint, Mat4> pose)
	{
		var p = Vec3.Zero;
		double total = 0;
		foreach (var w in vertex.Influences)
		{
			var m = pose.GetValueOrDefault(w.BoneHash, Mat4.Identity);
			p += m.TransformPoint(vertex.Position) * w.Weight;
			total += w.Weight;
		}
		return total > 0 ? p / total : vertex.Position;
	}
}
