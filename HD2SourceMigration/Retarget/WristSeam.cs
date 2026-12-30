using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Retarget;

/// <summary>
/// 有些移植模型的手掌和前臂是两块网格，腕口边缘能一一对应，却横向错开。
/// 这里把两圈边缘接到一起，形变沿表面向两侧淡出，手指不动。
/// 只看骨架、网格边界和蒙皮，不看名字。套口式手套等对不准的情况保持原样。
/// </summary>
internal static class WristSeam
{
	// 前臂更长，承担更多位移，掌根的变形就更小。
	private const double ForearmShare = .5;

	internal static SourceGeometry Apply(SourceModelDocument model, SourceGeometry geometry, out int joined)
	{
		joined = 0;
		var bones = model.Bones;
		var byName = bones.Where(b => b.Name is not null).ToLookup(b => b.Name!, b => b.Index, StringComparer.Ordinal);
		Surface? surface = null;
		foreach (var side in new[] { "L_", "R_" })
		{
			int Joint(string name) => byName[SourceToHd2RigMap.SourceBonePrefix + side + name].Take(2).ToArray() is [var only] ? only : -1;
			int forearm = Joint("Forearm"), hand = Joint("Hand");
			if (forearm < 0 || hand < 0) continue;
			var fingers = new Dictionary<int, int>();
			for (int f = 0; f < 5; f++)
				foreach (var suffix in new[] { "", "1", "2" })
					if (Joint($"Finger{f}{suffix}") is var bone and >= 0) fingers.Add(bone, f);
			var limb = new HashSet<int>(fingers.Keys) { forearm, hand };
			var elbow = bones[forearm].WorldOrigin;
			var wrist = bones[hand].WorldOrigin;
			double length = Vec3.Distance(elbow, wrist);
			if (!(length > 1e-6)) continue;
			surface ??= Surface.Create(geometry);
			// 拇指根部的骨覆盖掌根，不能当作“手指起点”。
			var thumb = Joint("Finger0");
			if (Find(geometry, surface, limb, fingers, wrist, (wrist - elbow) / length, length) is not { } seam) continue;
			geometry = Join(geometry, surface, seam, bone => fingers.ContainsKey(bone) && bone != thumb, length);
			surface = null;
			joined++;
		}
		return geometry;
	}

	private sealed record Seam(int[] Hand, int[] Forearm);

	private static Seam? Find(SourceGeometry geometry, Surface surface, HashSet<int> limb, Dictionary<int, int> fingers,
		Vec3 wrist, Vec3 axis, double length)
	{
		var found = new Dictionary<int, HashSet<int>>();
		var near = new double[surface.Points.Length];
		var reach = new Dictionary<int, (double Min, double Max)>();
		for (int i = 0; i < geometry.Vertices.Count; i++)
		{
			int node = surface.Node[i];
			double weight = 0;
			foreach (var w in geometry.Vertices[i].Influences())
			{
				if (w.Weight <= 0 || !limb.Contains(w.BoneIndex)) continue;
				weight += w.Weight;
				if (w.Weight >= .5f && fingers.TryGetValue(w.BoneIndex, out var finger))
				{
					if (!found.TryGetValue(surface.Component[node], out var set)) found.Add(surface.Component[node], set = []);
					set.Add(finger);
				}
			}
			near[node] = Math.Max(near[node], weight);
			if (weight < .5) continue;
			double at = Vec3.Dot(surface.Points[node] - wrist, axis) / length;
			var range = reach.GetValueOrDefault(surface.Component[node], (double.MaxValue, double.MinValue));
			reach[surface.Component[node]] = (Math.Min(range.Item1, at), Math.Max(range.Item2, at));
		}

		var hands = new List<int[]>();
		var arms = new List<int[]>();
		foreach (var loop in surface.Loops)
		{
			if (loop.Length < 8 || loop.Any(n => near[n] < .5)) continue;
			var center = Center(surface, loop);
			double at = Vec3.Dot(center - wrist, axis) / length, radius = Radius(surface, loop, center);
			if (at is < -.4 or > .1 || radius < .02 * length || radius > .3 * length ||
				Vec3.Distance(center, wrist + axis * (at * length)) > .3 * length) continue;
			int component = surface.Component[loop[0]];
			if (found.TryGetValue(component, out var set)) { if (set.Count >= 3) hands.Add(loop); }
			// 前臂这一块要从肘部附近一直延伸到这圈边缘为止。
			else if (reach[component].Min < -.5 && reach[component].Max < at + .1) arms.Add(loop);
		}
		// 多层手套或多个开口无法确认哪一圈是腕口。
		if (hands.Count != 1) return null;
		var matches = arms.Select(arm => Match(surface, hands[0], arm, axis)).OfType<Seam>().Take(2).ToArray();
		return matches.Length == 1 ? matches[0] : null;
	}

	private static Seam? Match(Surface surface, int[] hand, int[] arm, Vec3 axis)
	{
		int n = hand.Length;
		if (arm.Length != n) return null;
		Vec3 handCenter = Center(surface, hand), armCenter = Center(surface, arm), offset = armCenter - handCenter;
		double handRadius = Radius(surface, hand, handCenter), armRadius = Radius(surface, arm, armCenter);
		double along = Vec3.Dot(offset, axis), lateral = (offset - axis * along).Length;
		// 同心的袖口是作者有意套叠的，不是错位。
		if (Math.Abs(along) > .5 * armRadius || lateral < .3 * armRadius || lateral > 1.5 * armRadius ||
			handRadius / armRadius is < .6 or > 1.67) return null;
		int[]? best = null;
		double least = double.MaxValue;
		foreach (var ring in new[] { arm, arm.Reverse().ToArray() })
			for (int shift = 0; shift < n; shift++)
			{
				double sum = 0;
				for (int i = 0; i < n; i++)
				{
					var d = surface.Points[ring[(i + shift) % n]] - surface.Points[hand[i]];
					sum += Vec3.Dot(d, d);
				}
				if (sum >= least) continue;
				least = sum;
				best = Enumerable.Range(0, n).Select(i => ring[(i + shift) % n]).ToArray();
			}
		// 去掉平移和粗细差别后，对应点仍须朝同一方向，否则只是点数碰巧相同。
		double agree = 0;
		for (int i = 0; i < n; i++)
			agree += Vec3.Dot((surface.Points[hand[i]] - handCenter).Normalized(), (surface.Points[best![i]] - armCenter).Normalized());
		return agree / n >= .85 ? new(hand, best!) : null;
	}

	private static SourceGeometry Join(SourceGeometry geometry, Surface surface, Seam seam, Func<int, bool> finger, double length)
	{
		int n = seam.Hand.Length;
		var points = surface.Points.ToArray();
		var target = Enumerable.Range(0, n).Select(i => surface.Points[seam.Forearm[i]] +
			(surface.Points[seam.Hand[i]] - surface.Points[seam.Forearm[i]]) * ForearmShare).ToArray();
		var fingers = new HashSet<int>();
		for (int i = 0; i < geometry.Vertices.Count; i++)
			if (geometry.Vertices[i].Influences().Any(w => w.Weight > 0 && finger(w.BoneIndex))) fingers.Add(surface.Node[i]);
		var palm = surface.Distances(seam.Hand, length);
		Move(seam.Hand, palm, fingers.Where(palm.ContainsKey).Select(i => palm[i]).DefaultIfEmpty(.4 * length).Min());
		Move(seam.Forearm, surface.Distances(seam.Forearm, .6 * length), .6 * length);

		void Move(int[] ring, Dictionary<int, double> distances, double fade)
		{
			foreach (var (node, distance) in distances)
			{
				if (distance >= fade) continue;
				var sum = Vec3.Zero;
				double total = 0;
				for (int i = 0; i < n; i++)
				{
					var d = surface.Points[node] - surface.Points[ring[i]];
					double w = 1 / (Vec3.Dot(d, d) + 1e-8 * length * length);
					sum += (target[i] - surface.Points[ring[i]]) * w;
					total += w;
				}
				double t = distance / fade;
				points[node] = surface.Points[node] + sum * ((1 - t * t * (3 - 2 * t)) / total);
			}
			for (int i = 0; i < n; i++) points[ring[i]] = target[i];
		}

		var old = geometry.Vertices;
		var positions = old.Select((v, i) => points[surface.Node[i]] is var p && p == surface.Points[surface.Node[i]] ? v.Position : p).ToArray();
		var normals = RetargetedMeshBuilder.TransportNormals(old.Select(v => v.Position).ToArray(), old.Select(v => v.Normal).ToArray(),
			positions, [geometry.Triangles.Select(t => (t.A, t.B, t.C)).ToList()]);
		// 两圈共用同一组权重和法线，姿势变化时才不会重新裂开。
		var pair = new Dictionary<int, int>();
		for (int i = 0; i < n; i++) pair[seam.Hand[i]] = pair[seam.Forearm[i]] = i;
		var shared = new SourceVertex?[n];
		var facing = new Vec3[n];
		for (int i = 0; i < old.Count; i++)
			if (pair.TryGetValue(surface.Node[i], out var at))
			{
				facing[at] += normals[i];
				if (surface.Node[i] == seam.Forearm[at]) shared[at] ??= old[i];
			}
		var output = old.ToArray();
		for (int i = 0; i < output.Length; i++)
		{
			if (pair.TryGetValue(surface.Node[i], out var at) && shared[at] is { } source)
				output[i] = output[i] with { Position = positions[i], Weight0 = source.Weight0, Weight1 = source.Weight1, Weight2 = source.Weight2,
					Normal = facing[at].Length > 1e-6 ? facing[at].Normalized() : normals[i] };
			else if (positions[i] != old[i].Position)
				output[i] = output[i] with { Position = positions[i], Normal = normals[i] };
		}
		return geometry with { Vertices = output };
	}

	private static Vec3 Center(Surface surface, int[] loop) =>
		loop.Aggregate(Vec3.Zero, (sum, n) => sum + surface.Points[n]) / loop.Length;

	private static double Radius(Surface surface, int[] loop, Vec3 center) =>
		loop.Average(n => Vec3.Distance(surface.Points[n], center));

	/// <summary>按位置焊接后的表面。UV 和材质接缝不算开口。</summary>
	private sealed class Surface
	{
		internal required int[] Node { get; init; }
		internal required Vec3[] Points { get; init; }
		internal required int[] Component { get; init; }
		internal required List<int[]> Loops { get; init; }
		private Dictionary<int, HashSet<int>> links = [];

		internal static Surface Create(SourceGeometry geometry)
		{
			var ids = new Dictionary<Vec3, int>();
			var points = new List<Vec3>();
			var node = new int[geometry.Vertices.Count];
			for (int i = 0; i < node.Length; i++)
			{
				var p = geometry.Vertices[i].Position;
				if (!ids.TryGetValue(p, out node[i])) { ids.Add(p, node[i] = points.Count); points.Add(p); }
			}
			var parent = Enumerable.Range(0, points.Count).ToArray();
			int Root(int i)
			{
				while (parent[i] != i) i = parent[i] = parent[parent[i]];
				return i;
			}
			var edges = new Dictionary<(int, int), int>();
			var links = new Dictionary<int, HashSet<int>>();
			void Edge(int a, int b)
			{
				edges[a < b ? (a, b) : (b, a)] = edges.GetValueOrDefault(a < b ? (a, b) : (b, a)) + 1;
				if (!links.TryGetValue(a, out var x)) links.Add(a, x = []);
				if (!links.TryGetValue(b, out var y)) links.Add(b, y = []);
				x.Add(b);
				y.Add(a);
				parent[Root(a)] = Root(b);
			}
			foreach (var t in geometry.Triangles)
			{
				int a = node[t.A], b = node[t.B], c = node[t.C];
				if (a == b || b == c || c == a) continue;
				Edge(a, b); Edge(b, c); Edge(c, a);
			}
			var open = new Dictionary<int, List<int>>();
			foreach (var ((a, b), count) in edges)
			{
				if (count != 1) continue;
				if (!open.TryGetValue(a, out var x)) open.Add(a, x = []);
				if (!open.TryGetValue(b, out var y)) open.Add(b, y = []);
				x.Add(b);
				y.Add(a);
			}
			var loops = new List<int[]>();
			var used = new HashSet<int>();
			foreach (var start in open.Keys)
			{
				if (used.Contains(start)) continue;
				var loop = new List<int>();
				bool simple = true;
				for (int at = start; at >= 0;)
				{
					used.Add(at);
					loop.Add(at);
					simple &= open[at].Count == 2;
					at = open[at].FirstOrDefault(next => !used.Contains(next), -1);
				}
				if (simple && loop.Count > 2 && open[loop[^1]].Contains(start)) loops.Add([.. loop]);
			}
			return new() { Node = node, Points = [.. points], Component = Enumerable.Range(0, points.Count).Select(Root).ToArray(), Loops = loops, links = links };
		}

		internal Dictionary<int, double> Distances(int[] seeds, double limit)
		{
			var result = new Dictionary<int, double>();
			var queue = new PriorityQueue<int, double>(seeds.Select(s => (s, 0d)));
			while (queue.TryDequeue(out int at, out double d))
			{
				if (!result.TryAdd(at, d)) continue;
				foreach (var next in links[at])
					if (d + Vec3.Distance(Points[at], Points[next]) is var far && far < limit && !result.ContainsKey(next)) queue.Enqueue(next, far);
			}
			return result;
		}
	}
}
