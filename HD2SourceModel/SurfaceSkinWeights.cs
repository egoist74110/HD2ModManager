namespace HD2SourceModel;

/// <summary>用沿网格表面的距离，把骨段附近的可靠权重传播到相连的表面。</summary>
internal static class SurfaceSkinWeights
{
	internal readonly record struct SurfaceBone(string Name, Vec3 Start, Vec3 End);

	private readonly record struct Axis(Vec3 Start, Vec3 Delta, double InverseLengthSquared, double Radius);
	internal readonly record struct Neighbor(int Vertex, float Length);
	private readonly record struct Influence(int Bone, float Distance);
	private readonly record struct Visit(int Vertex, int Bone);

	private const int InfluenceCount = 3;
	private const int SeedBins = 5;
	// Distances are fractions of body height. A garment spans multiple rings
	// of vertices at the elbow; feathering across them avoids pinching its cuff.
	private const float BlendRange = .08f;
	private const float BlendFalloff = .03f;
	private const double WeldScale = 100_000;

	internal static void Apply(
		Vec3[] points, IReadOnlyList<SourceTriangle> triangles, SourceVertex[] skinned, IReadOnlyList<SurfaceBone> bones)
	{
		if (points.Length != skinned.Length)
			throw new ArgumentException("表面坐标和权重顶点数必须相同。", nameof(skinned));
		if (triangles.Count == 0 || bones.Count == 0)
			return;

		var (ids, sites, representatives, siteCount) = Weld(points);
		var (offsets, neighbors) = BuildGraph(triangles, ids, sites, siteCount);
		var (component, sizes) = FindComponents(offsets, neighbors);

		var axes = bones.Select(bone =>
		{
			var delta = bone.End - bone.Start;
			var lengthSquared = Vec3.Dot(delta, delta);
			return new Axis(bone.Start, delta, lengthSquared > 1e-12 ? 1 / lengthSquared : 0, SeedRadius(bone.Name));
		}).ToArray();
		var seeds = new (int Bone, int Cell, double Radial)[siteCount * InfluenceCount];
		Array.Fill(seeds, (-1, 0, 0d));
		var coverage = new ulong[siteCount];
		for (var site = 0; site < siteCount; site++)
		{
			if (component[site] < 0) continue;
			var vertex = skinned[representatives[site]];
			Consider(vertex.Weight0, 0);
			Consider(vertex.Weight1, 1);
			Consider(vertex.Weight2, 2);

			void Consider(SourceVertexWeight weightedBone, int rank)
			{
				var bone = weightedBone.BoneIndex;
				if (weightedBone.Weight < .12f || (uint)bone >= (uint)axes.Length) return;
				var axis = axes[bone];
				if (axis.InverseLengthSquared == 0) return;
				var local = sites[site] - axis.Start;
				var along = Vec3.Dot(local, axis.Delta) * axis.InverseLengthSquared;
				if (along is < -.1 or > 1.1) return;
				var radial = (local - axis.Delta * Math.Clamp(along, 0, 1)).Length;
				if (radial > axis.Radius) return;
				var bin = Math.Clamp((int)(along * SeedBins), 0, SeedBins - 1);
				var cell = bone * SeedBins + bin;
				seeds[site * InfluenceCount + rank] = (bone, cell, radial);
				coverage[component[site]] |= 1UL << bone;
			}
		}

		// A dense detached garment can have more vertices than the character body.
		// Prefer the connected surface that reaches more distinct anatomical seed regions.
		var body = -1;
		var regionCount = 0;
		for (var root = 0; root < coverage.Length; root++)
		{
			var regions = System.Numerics.BitOperations.PopCount(coverage[root]);
			if (regions == 0 || regions < regionCount) continue;
			if (regions == regionCount && sizes[root] <= sizes[body]) continue;
			body = root;
			regionCount = regions;
		}
		if (body == -1)
			return;

		var closest = new double[axes.Length * SeedBins];
		Array.Fill(closest, double.PositiveInfinity);
		for (var site = 0; site < siteCount; site++)
		{
			if (component[site] != body) continue;
			for (var rank = 0; rank < InfluenceCount; rank++)
			{
				var (bone, cell, radial) = seeds[site * InfluenceCount + rank];
				if (bone >= 0) closest[cell] = Math.Min(closest[cell], radial);
			}
		}

		var influences = new Influence[siteCount * InfluenceCount];
		Array.Fill(influences, new Influence(-1, float.PositiveInfinity));
		var queue = new PriorityQueue<Visit, float>();
		for (var site = 0; site < siteCount; site++)
		{
			if (component[site] != body) continue;
			for (var rank = 0; rank < InfluenceCount; rank++)
			{
				var (bone, cell, radial) = seeds[site * InfluenceCount + rank];
				if (bone < 0 || radial > closest[cell] + Math.Max(.010, axes[bone].Radius * .25)) continue;
				Offer(site, bone, (float)(radial * .15));
			}
		}

		// One queue tracks the three nearest distinct bones for each welded vertex.
		while (queue.TryDequeue(out var visit, out var distance))
		{
			var start = visit.Vertex * InfluenceCount;
			if (distance != influences[start].Distance || visit.Bone != influences[start].Bone)
			{
				if ((distance != influences[start + 1].Distance || visit.Bone != influences[start + 1].Bone)
					&& (distance != influences[start + 2].Distance || visit.Bone != influences[start + 2].Bone))
					continue;
			}
			for (var i = offsets[visit.Vertex]; i < offsets[visit.Vertex + 1]; i++)
			{
				var neighbor = neighbors[i];
				Offer(neighbor.Vertex, visit.Bone, distance + neighbor.Length);
			}
		}

		for (var i = 0; i < skinned.Length; i++)
		{
			var start = ids[i] * InfluenceCount;
			var first = influences[start];
			if (first.Bone < 0) continue;
			var second = influences[start + 1];
			var third = influences[start + 2];
			var secondWeight = RelativeWeight(second.Distance - first.Distance);
			var thirdWeight = RelativeWeight(third.Distance - first.Distance);
			var total = 1 + secondWeight + thirdWeight;
			skinned[i] = skinned[i] with
			{
				Weight0 = new(first.Bone, 1 / total),
				Weight1 = new(Math.Max(second.Bone, 0), secondWeight / total),
				Weight2 = new(Math.Max(third.Bone, 0), thirdWeight / total),
			};
		}

		void Offer(int site, int bone, float distance)
		{
			var start = site * InfluenceCount;
			// Four and more labels cannot outrun the closest three after traversing identical edges.
			if (distance >= influences[start + InfluenceCount - 1].Distance) return;
			for (var slot = start; slot < start + InfluenceCount; slot++)
			{
				if (influences[slot].Bone != bone) continue;
				if (distance >= influences[slot].Distance) return;
				// Shorter path for an already tracked bone. Remove its old rank before reinserting.
				for (var next = slot + 1; next < start + InfluenceCount; next++)
					influences[next - 1] = influences[next];
				influences[start + InfluenceCount - 1] = new(-1, float.PositiveInfinity);
				break;
			}
			var rank = start + InfluenceCount - 1;
			while (rank > start && distance < influences[rank - 1].Distance)
			{
				influences[rank] = influences[rank - 1];
				rank--;
			}
			influences[rank] = new(bone, distance);
			queue.Enqueue(new(site, bone), distance);
		}
	}

	private static float RelativeWeight(float distance)
		=> distance >= BlendRange ? 0 : (1 - distance / BlendRange) * MathF.Exp(-distance / BlendFalloff);

	private static double SeedRadius(string bone)
	{
		if (bone.Contains("Head", StringComparison.Ordinal)) return .105;
		if (bone.Contains("Spine", StringComparison.Ordinal) || bone.Contains("Pelvis", StringComparison.Ordinal)) return .125;
		if (bone.Contains("Thigh", StringComparison.Ordinal)) return .078;
		if (bone.Contains("Neck", StringComparison.Ordinal) || bone.Contains("Clavicle", StringComparison.Ordinal)) return .069;
		if (bone.Contains("Calf", StringComparison.Ordinal) || bone.Contains("Foot", StringComparison.Ordinal)) return .055;
		return .047;
	}

	internal static (int[] Ids, Vec3[] Sites, int[] Representatives, int Count) Weld(Vec3[] points)
	{
		var byPosition = new Dictionary<(long X, long Y, long Z), int>(points.Length);
		var ids = new int[points.Length];
		var sites = new Vec3[points.Length];
		var representatives = new int[points.Length];
		var count = 0;
		for (var i = 0; i < points.Length; i++)
		{
			var point = points[i];
			var key = (Quantize(point.X), Quantize(point.Y), Quantize(point.Z));
			if (!byPosition.TryGetValue(key, out var id))
			{
				id = count++;
				byPosition.Add(key, id);
				sites[id] = point;
				representatives[id] = i;
			}
			ids[i] = id;
		}
		return (ids, sites, representatives, count);
	}

	private static long Quantize(double value) => (long)Math.Round(value * WeldScale);

	internal static (int[] Offsets, Neighbor[] Neighbors) BuildGraph(
		IReadOnlyList<SourceTriangle> triangles, int[] ids, Vec3[] sites, int siteCount)
	{
		var edges = new ulong[checked(triangles.Count * 3)];
		var count = 0;
		foreach (var triangle in triangles)
		{
			var a = ids[triangle.A];
			var b = ids[triangle.B];
			var c = ids[triangle.C];
			AddEdge(a, b);
			AddEdge(b, c);
			AddEdge(c, a);
		}
		Array.Sort(edges, 0, count);
		var edgeCount = 0;
		var offsets = new int[siteCount + 1];
		for (var i = 0; i < count; i++)
		{
			if (i > 0 && edges[i] == edges[i - 1]) continue;
			var edge = edges[i];
			edges[edgeCount++] = edge;
			offsets[(int)(edge >> 32) + 1]++;
			offsets[(int)(uint)edge + 1]++;
		}
		for (var i = 1; i < offsets.Length; i++)
			offsets[i] += offsets[i - 1];
		var neighbors = new Neighbor[offsets[^1]];
		var cursors = (int[])offsets.Clone();
		for (var i = 0; i < edgeCount; i++)
		{
			var a = (int)(edges[i] >> 32);
			var b = (int)(uint)edges[i];
			var length = (float)Vec3.Distance(sites[a], sites[b]);
			neighbors[cursors[a]++] = new(b, length);
			neighbors[cursors[b]++] = new(a, length);
		}
		return (offsets, neighbors);

		void AddEdge(int a, int b)
		{
			if (a != b)
				edges[count++] = ((ulong)(uint)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
		}
	}

	internal static (int[] Component, int[] Sizes) FindComponents(
		int[] offsets, Neighbor[] neighbors, bool[]? included = null)
	{
		var siteCount = offsets.Length - 1;
		var component = new int[siteCount];
		Array.Fill(component, -1);
		var pending = new int[siteCount];
		var sizes = new int[siteCount];
		for (var root = 0; root < siteCount; root++)
		{
			if (component[root] >= 0 || offsets[root] == offsets[root + 1] || included?[root] == false) continue;
			pending[0] = root;
			component[root] = root;
			var count = 1;
			for (var i = 0; i < count; i++)
			{
				var site = pending[i];
				for (var edge = offsets[site]; edge < offsets[site + 1]; edge++)
				{
					var next = neighbors[edge].Vertex;
					if (component[next] >= 0 || included?[next] == false) continue;
					component[next] = root;
					pending[count++] = next;
				}
			}
			sizes[root] = count;
		}
		return (component, sizes);
	}
}
