using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>
/// 把 PMX 里完全锁死、向下垂挂的长骨链（裙列、飘带）合并成少量等距骨段，并把权重平滑分给新骨段。
/// Bullet 只近似满足锁死的关节，所以这类链在 MMD 里仍像布；IAS 精确求解，照搬就是铁丝。
/// 节数过多时 IAS 求解器会失稳，各列节数不同又无法横向相连，因此在转换前统一。
/// 作者给过活动范围或弹簧的链不处理。
/// </summary>
internal static class PmxClothStrips
{
	internal const int Segments = 5;
	// Shorter locked chains are ornaments or already coarse enough for IAS.
	private const int MinimumLinks = 8;
	private const double Locked = .1 * Math.PI / 180;

	internal static RetargetInputs Apply(RetargetInputs inputs, CancellationToken ct)
	{
		if (inputs.Model.PmxPhysics is not { } physics)
			return inputs;
		var bones = inputs.Model.Bones.ToArray();
		var main = inputs.Geometry.Vertices.SelectMany(v => v.Influences().Where(w => w.Weight >= .5)
			.Select(w => (w.BoneIndex, v.Position))).ToLookup(p => p.BoneIndex, p => p.Position);
		var used = inputs.Geometry.Vertices.SelectMany(v => v.Influences()).Where(w => w.Weight > 1e-3).Select(w => w.BoneIndex).ToHashSet();
		var strips = Find(bones, physics, used, main);
		if (strips.Count == 0)
			return inputs;

		var bodies = physics.Bodies.ToArray();
		var joints = physics.Joints.ToArray();
		var blends = new Dictionary<int, (int A, int B, double Share)>();
		var parents = new Dictionary<int, int>();
		var removed = new HashSet<int>();
		var links = new Dictionary<int, (int Strip, int Level)>();
		foreach (var strip in strips)
		{
			ct.ThrowIfCancellationRequested();
			int length = strip.Points.Count - 1;
			int count = Math.Min(Segments, length);
			var rows = Enumerable.Range(0, count + 1).Select(i => (int)Math.Round(i * (double)length / count)).ToArray();
			var kept = rows.Take(count).Select(row => strip.Bones[row]).ToArray();
			var arc = new double[length + 1];
			for (int i = 0; i < length; i++)
				arc[i + 1] = arc[i] + Vec3.Distance(strip.Points[i], strip.Points[i + 1]);
			double Middle(int segment) => .5 * (arc[rows[segment]] + arc[rows[segment + 1]]);

			for (int i = 0; i < strip.Bones.Count; i++)
			{
				int bone = strip.Bones[i];
				// A bone turns the link below it. Blend between the centres of the new links.
				double at = i < length ? .5 * (arc[i] + arc[i + 1]) : arc[length];
				int lower = 0;
				while (lower < count && Middle(lower) <= at) lower++;
				blends[bone] = lower == 0 ? (kept[0], kept[0], 0)
					: lower == count ? (kept[^1], kept[^1], 0)
					: (kept[lower - 1], kept[lower], (at - Middle(lower - 1)) / (Middle(lower) - Middle(lower - 1)));
				// Anything hanging from a merged bone follows the link that now carries it.
				parents[bone] = kept[Math.Max(0, rows.Take(count).Count(row => row <= i) - 1)];
				if (!kept.Contains(bone)) removed.Add(bone);
			}
			int column = links.Count == 0 ? 0 : links.Values.Max(link => link.Strip) + 1;
			for (int i = 0; i < count; i++)
				links[kept[i]] = (column, i);
			for (int i = 0; i < count; i++)
			{
				var bone = bones[kept[i]];
				bones[kept[i]] = bone with
				{
					ParentIndex = i == 0 ? bone.ParentIndex : kept[i - 1],
					PmxMotion = bone.PmxMotion! with { ClothTip = strip.Points[rows[i + 1]] },
				};
				if (i == 0) continue;
				int self = bone.PmxMotion!.RigidBodyIndex;
				int upper = bones[kept[i - 1]].PmxMotion!.RigidBodyIndex;
				int link = strip.Joints[rows[i]];
				joints[link] = joints[link].A == self ? joints[link] with { B = upper } : joints[link] with { A = upper };
			}
		}
		var own = strips.SelectMany(strip => strip.Bones).ToHashSet();
		for (int i = 0; i < bones.Length; i++)
		{
			if (removed.Contains(i))
				bones[i] = bones[i] with { Jiggle = null, PmxMotion = null };
			else if (parents.TryGetValue(bones[i].ParentIndex, out int parent)
				&& (!own.Contains(i) || strips.Any(strip => strip.Bones[0] == i)))
				bones[i] = bones[i] with { ParentIndex = parent };
		}
		var detached = new HashSet<int>();
		for (int i = 0; i < bodies.Length; i++)
			if (removed.Contains(bodies[i].Bone))
			{
				detached.Add(i);
				bodies[i] = bodies[i] with { Bone = -1, Mask = 0 };
			}
		var vertices = inputs.Geometry.Vertices.Select(v => Blend(v, blends)).ToArray();
		var carried = vertices.SelectMany(v => v.Influences().Where(w => w.Weight >= .25)
			.Select(w => (w.BoneIndex, v.Position))).ToLookup(p => p.BoneIndex, p => p.Position);
		for (int i = 0; i < bones.Length; i++)
			if (bones[i].PmxMotion is { ClothTip: { } tip } motion)
				bones[i] = bones[i] with { PmxMotion = motion with { ClothDrop = Drop(bones[i].WorldOrigin, tip, carried[i]) } };
		return inputs with
		{
			Model = inputs.Model with
			{
				Bones = bones,
				PmxPhysics = physics with
				{
					Bodies = bodies,
					Joints = joints.Where(j => !detached.Contains(j.A) && !detached.Contains(j.B)).ToArray(),
					ClothSeams = Seams(vertices, inputs.Geometry.Triangles, links),
				},
			},
			Geometry = inputs.Geometry with { Vertices = vertices },
		};
	}

	/// <summary>
	/// Links that carry the corners of one triangle belong to one piece of cloth, even where the
	/// author left out the side joint. A slit has no triangles across it and stays open.
	/// </summary>
	internal static (int A, int B)[] Seams(SourceVertex[] vertices, IReadOnlyList<SourceTriangle> triangles,
		Dictionary<int, (int Strip, int Level)> links)
	{
		var main = vertices.Select(v => v.Influences().OrderByDescending(w => w.Weight).Select(w => w.BoneIndex).FirstOrDefault(-1)).ToArray();
		var seams = new HashSet<(int, int)>();
		foreach (var triangle in triangles)
			foreach (var (i, j) in new[] { (triangle.A, triangle.B), (triangle.B, triangle.C), (triangle.C, triangle.A) })
				if (links.TryGetValue(main[i], out var a) && links.TryGetValue(main[j], out var b) && a.Strip != b.Strip && a.Level == b.Level)
					seams.Add((Math.Min(main[i], main[j]), Math.Max(main[i], main[j])));
		return seams.Order().ToArray();
	}

	/// <summary>
	/// A strip keeps the slant it was modelled with. Swing the link level, as the floor does,
	/// and measure how far the lower edge hangs below the link.
	/// </summary>
	private static double Drop(Vec3 origin, Vec3 tip, IEnumerable<Vec3> points)
	{
		var link = (tip - origin).Normalized();
		var level = new Vec3(link.X, link.Y, 0);
		// A plumb link has no preferred side to fall to.
		if (level.Length < .05) return 0;
		level = level.Normalized();
		var normal = new Vec3(0, 0, 1);
		// The swing turns the plane of link and vertical onto itself, so only these two axes mix.
		return points.Select(p => p - origin)
			.Select(p => Vec3.Dot(p, level) * link.Z - Vec3.Dot(p, normal) * Vec3.Dot(link, level))
			.DefaultIfEmpty().Max() is var drop && drop > 0 ? drop : 0;
	}

	private static SourceVertex Blend(SourceVertex vertex, Dictionary<int, (int A, int B, double Share)> blends)
	{
		if (!vertex.Influences().Any(w => blends.ContainsKey(w.BoneIndex)))
			return vertex;
		var mixed = new Dictionary<int, double>();
		foreach (var weight in vertex.Influences())
		{
			var (a, b, share) = blends.GetValueOrDefault(weight.BoneIndex, (weight.BoneIndex, weight.BoneIndex, 0));
			mixed[a] = mixed.GetValueOrDefault(a) + weight.Weight * (1 - share);
			if (share > 0) mixed[b] = mixed.GetValueOrDefault(b) + weight.Weight * share;
		}
		return Reduce(vertex, mixed);
	}

	/// <summary>Writes a blend back into the three weights a vertex can hold.</summary>
	internal static SourceVertex Reduce(SourceVertex vertex, IReadOnlyDictionary<int, double> mixed)
	{
		double total = mixed.Values.Sum();
		var ordered = mixed.OrderByDescending(p => p.Value).ThenBy(p => p.Key).ToArray();
		// Lowering every channel by the first dropped one keeps the result continuous
		// where neighbouring vertices keep a different set of three bones.
		double floor = ordered.Length > SourceVertex.MaxInfluences ? ordered[SourceVertex.MaxInfluences].Value : 0;
		var result = ordered.Take(SourceVertex.MaxInfluences).Select(p => (p.Key, Value: p.Value - floor)).Where(p => p.Value > 1e-6).ToArray();
		if (result.Length == 0)
			result = ordered.Take(SourceVertex.MaxInfluences).Select(p => (p.Key, p.Value)).ToArray();
		double sum = result.Sum(p => p.Value);
		var weights = result.Select(p => new SourceVertexWeight(p.Key, (float)(p.Value / sum * total))).ToArray();
		return vertex with { Weight0 = weights[0], Weight1 = weights.ElementAtOrDefault(1), Weight2 = weights.ElementAtOrDefault(2) };
	}

	/// <param name="Bones">Dynamic bones from the root down, then an unsimulated end bone if there is one.</param>
	/// <param name="Joints">For each dynamic bone below the first, the joint to the bone above it.</param>
	private sealed record Strip(IReadOnlyList<int> Bones, IReadOnlyList<Vec3> Points, IReadOnlyList<int> Joints);

	private static List<Strip> Find(SourceBone[] bones, PmxPhysicsData physics, HashSet<int> used, ILookup<int, Vec3> main)
	{
		var excluded = physics.UnsupportedJoints.SelectMany(j => new[] { j.A, j.B })
			.Where(i => (uint)i < physics.Bodies.Count).Select(i => physics.Bodies[i].Bone).ToHashSet();
		bool Moving(int i) => (uint)i < bones.Length && !bones[i].IsPmxHumanoid && !excluded.Contains(i)
			&& bones[i].PmxMotion is { BodyMode: not 0, RigidBodyIndex: >= 0 };
		var children = bones.ToLookup(bone => bone.ParentIndex, bone => bone.Index);
		var linked = new Dictionary<(int, int), int>();
		var fixedTo = new HashSet<int>();
		for (int i = 0; i < physics.Joints.Count; i++)
		{
			var a = physics.Bodies[physics.Joints[i].A];
			var b = physics.Bodies[physics.Joints[i].B];
			linked.TryAdd((a.Bone, b.Bone), i);
			linked.TryAdd((b.Bone, a.Bone), i);
			if (a.Mode == 0) fixedTo.Add(b.Bone);
			if (b.Mode == 0) fixedTo.Add(a.Bone);
		}

		var chains = new List<Strip>();
		foreach (var bone in bones)
		{
			if (!Moving(bone.Index) || Moving(bone.ParentIndex) && children[bone.ParentIndex].Count(Moving) == 1)
				continue;
			var path = new List<int> { bone.Index };
			var joints = new List<int> { -1 };
			while (children[path[^1]].Where(Moving).ToArray() is [var next] && linked.TryGetValue((path[^1], next), out int joint))
			{
				path.Add(next);
				joints.Add(joint);
			}
			var points = path.Select(i => bones[i].WorldOrigin).ToList();
			var ends = children[path[^1]].Where(i => !children[i].Any() && bones[i].PmxMotion is null && !bones[i].IsPmxHumanoid).ToArray();
			if (ends.Length == 1)
			{
				path.Add(ends[0]);
				points.Add(bones[ends[0]].WorldOrigin);
			}
			// Links without vertices are not exported. Dividing them too would leave
			// this column one link short of its neighbours.
			int last = path.FindLastIndex(used.Contains);
			if (last < 0) continue;
			path = path.Take(last + 1).ToList();
			points = points.Take(last + 2).ToList();
			// The cloth may reach past the last joint. The strip has to end where its
			// vertices do, or that part sinks through the floor.
			if (points.Count > 1)
			{
				bool ended = points.Count > path.Count;
				var root = points[ended ? ^2 : ^1];
				var span = ended ? points[^1] - root : root - points[^2];
				var along = span.Normalized();
				double reach = main[path[^1]].Select(p => Vec3.Dot(p - root, along)).DefaultIfEmpty().Max();
				if (!ended && reach > .1 * span.Length) points.Add(root + along * reach);
				else if (ended && reach > span.Length) points[^1] = root + along * reach;
			}
			if (points.Count < 3 || points.Zip(points.Skip(1), Vec3.Distance).Any(d => !(d > 1e-5) || !double.IsFinite(d)))
				continue;
			// A second fixed end is a strap, not something that hangs.
			if (path.Skip(1).Any(fixedTo.Contains))
				continue;
			double length = points.Zip(points.Skip(1), Vec3.Distance).Sum();
			if (points[0].Z - points[^1].Z < .5 * length)
				continue;
			if (path.Skip(1).Where(i => bones[i].PmxMotion is not null).Any(i => !IsLocked(bones[i].PmxMotion!)))
				continue;
			chains.Add(new(path, points, joints));
		}

		// A sheet keeps its short edge columns, so take everything joined sideways to a long strip.
		var owner = chains.SelectMany((chain, index) => chain.Bones.Select(bone => (bone, index))).ToDictionary(p => p.bone, p => p.index);
		var accepted = new Queue<int>(Enumerable.Range(0, chains.Count).Where(i => chains[i].Points.Count > MinimumLinks));
		var taken = accepted.ToHashSet();
		var sideways = linked.Keys.Where(k => owner.ContainsKey(k.Item1) && owner.ContainsKey(k.Item2) && owner[k.Item1] != owner[k.Item2])
			.ToLookup(k => owner[k.Item1], k => owner[k.Item2]);
		while (accepted.TryDequeue(out int index))
			foreach (int other in sideways[index].GroupBy(i => i).Where(g => g.Count() > 1).Select(g => g.Key))
				if (taken.Add(other)) accepted.Enqueue(other);
		return taken.Order().Select(i => chains[i]).ToList();

		static bool IsLocked(PmxJointMotion motion) =>
			Range(motion.Minimum, motion.Maximum) <= Locked && motion.Spring.X <= 0 && motion.Spring.Y <= 0 && motion.Spring.Z <= 0;
		static double Range(Vec3 lo, Vec3 hi) => lo.X > hi.X || lo.Y > hi.Y || lo.Z > hi.Z ? Math.PI
			: new[] { lo.X, lo.Y, lo.Z, hi.X, hi.Y, hi.Z }.Max(Math.Abs);
	}
}
