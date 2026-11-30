using System.Numerics;
using static HD2SourceMigration.AutoPhysics.AutoPhysicsPolicy;

namespace HD2SourceMigration.AutoPhysics;

internal static class GeometryChainBuilder
{
	internal sealed record Chain(Vector3[] Points, float[] Fractions, float AngleLimit);
	internal sealed record SkinPoint(int Chain, int Neighbor, float Progress, float NeighborProgress, float Mix,
		float TransitionEnd, float Takeover)
	{
		internal float? GeometricProgress { get; init; }
		internal float? GuideTakeover { get; init; }
		internal HairSpan? Span { get; init; }
		internal float HeadShare { get; init; }
		internal float SupportBlend { get; init; }
	}
	internal readonly record struct HairSpan(int ChainA, int NodeA, int ChainB, int NodeB, float Mix);
	internal sealed record MeshPlan(AnalysisMesh Mesh, IReadOnlyDictionary<int, SkinPoint> Skin);
	internal sealed record Result(Chain[] Chains, MeshPlan[] Meshes, float SeamTolerance)
	{
		internal bool HasUpperHair { get; init; }
	}

	private sealed record Sample(int Mesh, int Vertex, AnalysisVertex Value, Vector3 Projected, bool Free);
	private sealed record Surface(AnalysisMesh[] Meshes, Sample[] Samples, float[] Distances, float Resolution);

	internal static Result Build(AnalysisUnit unit, PartCandidate part, int capacity)
	{
		var frame = PartAnalysis.Frame.Create(unit.Bones) ?? throw new InvalidDataException("骨架坐标系退化。");
		var tolerance = Math.Max(MinScale, frame.Scale * SeamDistance);
		var surfaces = part.Lods.GroupBy(lod => lod.Lod).OrderBy(group => group.Key)
			.Select(group => ReadSurface(unit, part, group, frame, tolerance)).ToArray();
		var reference = surfaces[0];
		var free = reference.Samples.Where(sample => sample.Free).Select(sample => sample.Projected).ToArray();
		var span = reference.Distances.Max();
		if (free.Length == 0 || span <= tolerance) throw new InvalidDataException("部位没有可用的自由区或测地跨度。");
		var xMin = free.Min(point => point.X);
		var xMax = free.Max(point => point.X);
		var zMin = free.Min(point => point.Z);
		var zMax = free.Max(point => point.Z);
		var radial = part.Category == PartCategory.Skirt;
		var wide = radial || part.Category is PartCategory.Veil or PartCategory.CapeOrRibbon or PartCategory.CoatHem;
		var across = part.Category == PartCategory.LongHair || xMax - xMin >= zMax - zMin;
		var width = Math.Max(xMax - xMin, zMax - zMin);
		var reach = Math.Max(span, reference.Resolution);
		var verticalSpan = reference.Samples.Max(sample => sample.Projected.Y) - reference.Samples.Min(sample => sample.Projected.Y);
		var targetWidth = Math.Max(reference.Resolution, Math.Min(reach, verticalSpan));
		var radialOrigin = frame.Project(unit.Bones[part.AnchorIndex].Origin);
		var radialWidth = free.Average(point => Vector2.Distance(new(point.X, point.Z), new(radialOrigin.X, radialOrigin.Z))) * MathF.Tau;
		// 窄而长的发束共享一条中心线。横向跨度明显增大时才分链，避免同一辫子分成几条不同姿态。
		var hairWidth = Math.Max(2.2f * Math.Max(frame.NeckLength, reference.Resolution), 0.5f * span);
		var directions = part.Category == PartCategory.LongHair ? (xMax - xMin) / hairWidth :
			wide ? (radial ? radialWidth : width) / targetWidth : 1f;
		var count = Math.Min(capacity / 2, Math.Max(1, (int)MathF.Ceiling(directions)));
		if (count < 1) throw new InvalidDataException("Unit 没有足够的节点容量容纳链和末端。");

		float Direction(Sample sample)
		{
			var p = sample.Projected;
			if (radial) return (MathF.Atan2(p.Z - radialOrigin.Z, p.X - radialOrigin.X) + MathF.PI) / MathF.Tau;
			var extent = across ? xMax - xMin : zMax - zMin;
			return extent <= tolerance ? 0.5f : Math.Clamp((across ? p.X - xMin : p.Z - zMin) / extent, 0, 1);
		}
		int Sector(Sample sample) => Math.Min(count - 1, (int)(Direction(sample) * count));
		var groups = Enumerable.Range(0, count).Select(sector => Enumerable.Range(0, reference.Samples.Length)
			.Where(i => Sector(reference.Samples[i]) == sector).ToArray()).ToArray();
		var populated = Enumerable.Range(0, count).Where(sector =>
			groups[sector].Any(i => reference.Samples[i].Free && reference.Distances[i] > tolerance)).ToArray();
		if (populated.Length == 0) throw new InvalidDataException("每条方向分区都缺少自由区。");
		var interval = AutoPhysicsPresets.UsesSuspendedCenterline(part.Category)
			? LongHairInterval(frame.Scale, reference.Resolution) : (float?)null;
		Chain FitSector(int sector, int budget) => Fit(reference, groups[sector],
			groups[sector].Max(i => reference.Distances[i]), budget, tolerance, interval);
		var chains = populated.Select(sector => FitSector(sector, capacity)).ToArray();
		var sectorToChain = populated.Select((sector, chain) => (sector, chain)).ToDictionary(row => row.sector, row => row.chain);
		if (chains.Sum(chain => chain.Points.Length) > capacity)
		{
			// 保证每个方向有根和末端，再优先细分当前最长的平均段，避免先处理的链占完骨容量。
			var budgets = Enumerable.Repeat(2, chains.Length).ToArray();
			var lengths = chains.Select(chain => chain.Points.Zip(chain.Points.Skip(1), Vector3.Distance).Sum()).ToArray();
			for (var remaining = capacity - 2 * budgets.Length; remaining > 0; remaining--)
			{
				var i = Enumerable.Range(0, chains.Length).Where(i => budgets[i] < chains[i].Points.Length)
					.MaxBy(i => lengths[i] / (budgets[i] - 1));
				budgets[i]++;
			}
			chains = populated.Select((sector, i) => FitSector(sector, budgets[i])).ToArray();
		}

		var plans = new List<MeshPlan>();
		foreach (var surface in surfaces)
		{
			var lengths = populated.ToDictionary(sector => sector, sector =>
				surface.Distances.Where((_, i) => Sector(surface.Samples[i]) == sector).DefaultIfEmpty(0).Max());
			var skin = surface.Meshes.Select(_ => new Dictionary<int, SkinPoint>()).ToArray();
			for (var i = 0; i < surface.Samples.Length; i++)
			{
				var sample = surface.Samples[i];
				var (left, right, mix) = BetweenSectors(Direction(sample) * count - 0.5f, populated, count, radial);
				var distance = surface.Distances[i];
				var a = lengths[left] > tolerance ? lengths[left] : span;
				var b = lengths[right] > tolerance ? lengths[right] : span;
				var length = a + (b - a) * mix;
				var transition = TransitionWidth(frame.Scale, length);
				if (part.Category == PartCategory.CoatHem && sample.Projected.Y >= 0) distance = 0;
				skin[sample.Mesh].Add(sample.Vertex, new(sectorToChain[left], sectorToChain[right],
					Math.Clamp(distance / a, 0, 1), Math.Clamp(distance / b, 0, 1), mix, transition / length,
					AutoSkinWeights.Smooth(Math.Clamp(distance / transition, 0, 1))));
			}
			plans.AddRange(surface.Meshes.Select((mesh, i) => new MeshPlan(mesh, skin[i])));
		}
		return new(chains, plans.ToArray(), tolerance);
	}

	internal static float TransitionWidth(float scale, float length)
		=> Math.Clamp(0.17f * scale, 0.20f * length, 0.40f * length);

	private static (int Left, int Right, float Mix) BetweenSectors(float coordinate, int[] sectors, int count, bool radial)
	{
		if (sectors.Length == 1) return (sectors[0], sectors[0], 0);
		var next = Array.FindIndex(sectors, sector => sector > coordinate);
		if (!radial && next == 0) return (sectors[0], sectors[0], 0);
		if (!radial && next < 0) return (sectors[^1], sectors[^1], 0);
		var a = next > 0 ? sectors[next - 1] : sectors[^1] - (next == 0 ? count : 0);
		var b = next < 0 ? sectors[0] + count : sectors[next];
		return ((a + count) % count, b % count, AutoSkinWeights.Smooth((coordinate - a) / (b - a)));
	}

	private static Surface ReadSurface(AnalysisUnit unit, PartCandidate part, IEnumerable<PartLod> lods,
		PartAnalysis.Frame frame, float tolerance)
	{
		var meshes = new List<AnalysisMesh>();
		var samples = new List<Sample>();
		var edges = new List<List<(int To, float Length)>>();
		var lengths = new List<float>();
		void Link(int a, int b, float length)
		{
			if (a == b) return;
			edges[a].Add((b, length));
			edges[b].Add((a, length));
		}
		foreach (var lod in lods)
		{
			var mesh = unit.Meshes.Single(mesh => mesh.Lod == lod.Lod && mesh.Mesh == lod.Mesh);
			var index = new Dictionary<int, int>();
			var free = lod.FreeVertexIndices.ToHashSet();
			foreach (var vertex in lod.VertexIndices)
			{
				var value = mesh.Vertices[vertex];
				index.Add(vertex, samples.Count);
				samples.Add(new(meshes.Count, vertex, value, frame.Project(value.Position), free.Contains(vertex)));
				edges.Add([]);
			}
			meshes.Add(mesh);
			foreach (var (a, b, c) in mesh.Triangles)
			{
				Join(a, b);
				Join(b, c);
				Join(c, a);
			}
			void Join(int a, int b)
			{
				if (!index.TryGetValue(a, out var i) || !index.TryGetValue(b, out var j)) return;
				var length = Vector3.Distance(samples[i].Value.Position, samples[j].Value.Position);
				Link(i, j, length);
				if (length > tolerance) lengths.Add(length);
			}
		}
		if (lengths.Count == 0) throw new InvalidDataException("候选没有可用网格边。");
		lengths.Sort();
		var resolution = lengths[lengths.Count / 2];
		var seams = new SeamLookup<int>(tolerance);
		for (var i = 0; i < samples.Count; i++)
		{
			var value = samples[i].Value;
			foreach (var j in seams.Find(value.Position))
				if (PartAnalysis.Compatible(value, samples[j].Value)) Link(i, j, 0);
			seams.Add(value.Position, i);
		}

		var distances = Enumerable.Repeat(float.PositiveInfinity, samples.Count).ToArray();
		var queue = new PriorityQueue<int, (float Distance, int Vertex)>();
		float Height(Sample s) => part.Category == PartCategory.Tail ? s.Projected.Z : s.Projected.Y;
		var headAttached = part.Category is PartCategory.LongHair or PartCategory.Veil or PartCategory.ShortHair;
		var anchor = frame.Project(unit.Bones[part.AnchorIndex].Origin);
		bool OnScalp(Sample sample) => headAttached && frame.NeckLength > MinScale &&
			sample.Projected.Y >= anchor.Y - 0.30f * frame.NeckLength &&
			Vector3.Distance(sample.Projected, anchor) <= 1.6f * frame.NeckLength;
		if (part.Category == PartCategory.LongHair && frame.NeckLength > MinScale)
		{
			var components = Components().ToArray();
			var owners = new int[samples.Count];
			var bridgeRadius = frame.NeckLength * 0.18f;
			var bridges = new SeamLookup<int>(bridgeRadius);
			for (var j = 0; j < components.Length; j++)
			foreach (var i in components[j])
			{
				owners[i] = j;
				bridges.Add(samples[i].Value.Position, i);
			}
			for (var j = 0; j < components.Length; j++)
			{
				var component = components[j];
				if (component.Any(i => OnScalp(samples[i]))) continue;
				var highest = component.Max(i => Height(samples[i]));
				foreach (var i in component.Where(i => Height(samples[i]) >= highest - bridgeRadius))
				{
					var p = samples[i].Value.Position;
					var contact = bridges.Find(p).Where(k => owners[k] != j && Height(samples[k]) >= Height(samples[i]))
						.Select(k => (Index: k, Distance: Vector3.Distance(p, samples[k].Value.Position)))
						.OrderBy(hit => hit.Distance).ThenBy(hit => hit.Index).FirstOrDefault((Index: -1, Distance: 0));
					if (contact.Index >= 0) Link(i, contact.Index, contact.Distance);
				}
			}
		}
		foreach (var component in Components())
		{
			var fixedScalp = component.Where(j => OnScalp(samples[j])).ToArray();
			var candidates = component.Where(j => !samples[j].Free).ToArray();
			// 阶段 1 可把同一部位的断开碎片归在一起。碎片仍从自身的上缘渐入。
			if (candidates.Length == 0) candidates = component.ToArray();
			var top = candidates.Max(j => Height(samples[j]));
			var depth = top - component.Min(j => Height(samples[j]));
			var roots = fixedScalp.Length > 0 ? fixedScalp :
				candidates.Where(j => top - Height(samples[j]) <= Math.Min(resolution, depth * FreeRegionFraction));
			foreach (var root in roots)
			{
				distances[root] = 0;
				queue.Enqueue(root, (0, root));
			}
		}
		while (queue.TryDequeue(out var i, out var priority))
		{
			if (priority.Distance != distances[i]) continue;
			foreach (var (next, length) in edges[i])
			{
				var distance = priority.Distance + length;
				if (distance >= distances[next]) continue;
				distances[next] = distance;
				queue.Enqueue(next, (distance, next));
			}
		}
		return new(meshes.ToArray(), samples.ToArray(), distances, resolution);

		IEnumerable<List<int>> Components()
		{
			var seen = new bool[samples.Count];
			for (var i = 0; i < samples.Count; i++)
			{
				if (seen[i]) continue;
				var component = new List<int> { i };
				seen[i] = true;
				for (var j = 0; j < component.Count; j++)
				foreach (var (next, _) in edges[component[j]])
				{
					if (seen[next]) continue;
					seen[next] = true;
					component.Add(next);
				}
				yield return component;
			}
		}
	}

	internal static float LongHairInterval(float scale, float resolution)
		=> Math.Max(scale * LongHairSegmentScale, resolution * LongHairEdgesPerSegment);

	private static Chain Fit(Surface surface, int[] indices, float span, int capacity, float tolerance, float? hairInterval)
	{
		var resolution = surface.Resolution;
		var lowEnd = Mean(indices.Where(i => surface.Distances[i] <= span * FreeRegionFraction)
			.DefaultIfEmpty(indices.MinBy(i => surface.Distances[i])).Select(i => surface.Samples[i].Value.Position));
		var highEnd = Mean(indices.Where(i => surface.Distances[i] >= span * (1 - FreeRegionFraction))
			.Select(i => surface.Samples[i].Value.Position));
		var widths = indices.Select(i => Vector3.Distance(surface.Samples[i].Value.Position,
			Vector3.Lerp(lowEnd, highEnd, Math.Clamp((surface.Distances[i] / span - 0.15f) / 0.70f, 0, 1)))).Order().ToArray();
		// 分箱尺度至少覆盖局部横截面，减少不规则三角剖分在中心线上产生的锯齿。
		var spacing = Math.Max(MathF.Sqrt(span * resolution), widths[widths.Length / 2]);
		var bands = Math.Max(1, Math.Min(indices.Length - 1, (int)MathF.Ceiling(span / spacing)));
		var bins = indices.GroupBy(i => (int)MathF.Round(surface.Distances[i] / span * bands)).OrderBy(group => group.Key)
			.Select(group => (Progress: (float)group.Key / bands, Point: Mean(group.Select(i => surface.Samples[i].Value.Position)))).ToArray();
		if (bins.Length < 2 || Vector3.Distance(bins[0].Point, bins[^1].Point) <= tolerance)
			throw new InvalidDataException("固定边与自由端的中心线退化。");
		if (hairInterval.HasValue)
			return FitHangingCurve(bins, capacity, hairInterval.Value, tolerance);
		var retained = new SortedSet<int> { 0, bins.Length - 1 };
		// 曲率误差超过网格分辨率，或长段超过网格密度允许的跨度时进一步采样。
		var fitError = Math.Max(spacing / 2, tolerance);
		var interval = spacing * 2;
		while (retained.Count < capacity)
		{
			var best = (Index: -1, Score: 1f);
			foreach (var (start, end) in retained.Zip(retained.Skip(1)))
			for (var i = start + 1; i < end; i++)
			{
				var t = (bins[i].Progress - bins[start].Progress) / (bins[end].Progress - bins[start].Progress);
				var a = bins[start].Point;
				var b = bins[end].Point;
				var p = bins[i].Point;
				if (Math.Min(Vector3.Distance(a, p), Vector3.Distance(b, p)) <= tolerance) continue;
				var score = Math.Max(Vector3.Distance(p, Vector3.Lerp(a, b, t)) / fitError,
					2 * Math.Min(Vector3.Distance(a, p), Vector3.Distance(b, p)) / interval);
				if (score > best.Score) best = (i, score);
			}
			if (best.Index < 0) break;
			retained.Add(best.Index);
		}
		var samples = retained.Select(i => bins[i]).ToList();
		var referenceSegment = samples.Zip(samples.Skip(1), (a, b) => Vector3.Distance(a.Point, b.Point)).Max();
		var points = samples.Select(sample => sample.Point).ToArray();
		var crossSection = indices.Select(i => Vector3.Distance(surface.Samples[i].Value.Position,
			Vector3.Lerp(points[0], points[^1], surface.Distances[i] / span))).Order().ToArray();
		var radius = Math.Max(resolution, crossSection[crossSection.Length / 2]);
		// 用细分前的拟合尺度求限位，避免仅因分节更细就放大整条链的弯折。
		var angle = MathF.Atan2(radius, referenceSegment);
		return new(points, samples.Select(sample => sample.Progress).ToArray(), angle);
	}

	private static Chain FitHangingCurve((float Progress, Vector3 Point)[] bins, int capacity, float interval, float tolerance)
	{
		var start = bins[0].Point;
		var end = bins[^1].Point;
		var chord = end - start;
		var length = chord.Length();
		var axis = chord / length;
		var residual = Vector3.Zero;
		var factor = 0f;
		foreach (var (t, point) in bins)
		{
			var blend = 2 * t * (1 - t);
			var offset = point - Vector3.Lerp(start, end, t);
			residual += blend * (offset - axis * Vector3.Dot(offset, axis));
			factor += blend * blend;
		}
		var controlOffset = residual / Math.Max(factor, tolerance);
		// 相邻剖面的离群值不会让中心线折返。控制点最多离弦长的三分之一。
		if (controlOffset.Length() > length / 3) controlOffset = Vector3.Normalize(controlOffset) * (length / 3);
		var control = Vector3.Lerp(start, end, 0.5f) + controlOffset;
		var arcEstimate = Vector3.Distance(start, control) + Vector3.Distance(control, end);
		var segments = Math.Clamp((int)MathF.Ceiling(arcEstimate / interval), Math.Min(2, capacity - 1), capacity - 1);
		var fractions = Enumerable.Range(0, segments + 1).Select(i => (float)i / segments).ToArray();
		var points = fractions.Select(t => Vector3.Lerp(Vector3.Lerp(start, control, t), Vector3.Lerp(control, end, t), t)).ToArray();
		// 点和切线都来自作者网格。悬垂类别的圆锥半角由部位预设定义。
		return new(points, fractions, 0);
	}

	private static Vector3 Mean(IEnumerable<Vector3> points)
	{
		var sum = Vector3.Zero;
		var count = 0;
		foreach (var point in points)
		{
			sum += point;
			count++;
		}
		return sum / count;
	}
}
