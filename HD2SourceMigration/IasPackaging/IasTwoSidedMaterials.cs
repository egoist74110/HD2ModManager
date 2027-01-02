using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>HD2 材质只能单面：给指定的源材质补一层反向三角面（法线取反）。</summary>
internal static class IasTwoSidedMaterials
{
	public static SourceGeometry Apply(SourceGeometry geometry, IReadOnlyList<string> materialPaths, string? names, IReadOnlyList<int>? panels = null)
	{
		var counts = geometry.Triangles.GroupBy(t => t.MaterialIndex).ToDictionary(g => g.Key, g => g.Count());
		var wanted = new HashSet<int>();
		foreach (var name in (names ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var matches = Enumerable.Range(0, materialPaths.Count).Where(i => string.Equals(
				Path.GetFileName(materialPaths[i].Replace('\\', '/')), name, StringComparison.OrdinalIgnoreCase)).ToArray();
			if (matches.Length == 0)
				throw new InvalidDataException($"双面材质 {name} 不在源模型里。可选（三角面数）：{string.Join("、",
					materialPaths.Select((path, i) => $"{path}({counts.GetValueOrDefault(i)})"))}");
			wanted.UnionWith(matches);
		}

		if (names is not null && !wanted.Any(counts.ContainsKey))
			throw new InvalidDataException("指定的双面材质没有任何三角面。");
		if (panels is not null) wanted.UnionWith(panels);
		var vertices = new List<SourceVertex>(geometry.Vertices.Count);
		var triangles = new List<SourceTriangle>(geometry.Triangles.Count);
		var parts = new List<SourceGeometryPart>(geometry.Parts.Count);
		var remap = new int[geometry.Vertices.Count];
		var fourth = new Dictionary<int, (SourceVertex, SourceVertexWeight)>();
		void Append(int index, SourceVertex vertex)
		{
			if (geometry.FourthWeights is { } weights && weights.TryGetValue(index, out var entry)
				&& entry.Original == geometry.Vertices[index])
				fourth.Add(vertices.Count, (vertex, entry.Fourth));
			vertices.Add(vertex);
		}
		foreach (var part in geometry.Parts)
		{
			int vertexStart = vertices.Count, triangleStart = triangles.Count;
			for (int i = part.VertexStart; i < part.VertexStart + part.VertexCount; i++)
			{
				remap[i] = vertices.Count;
				Append(i, geometry.Vertices[i]);
			}
			// Match winding across UV and normal seams, but never across independently switched parts.
			var points = new Dictionary<Vec3, int>();
			int Point(int index)
			{
				var position = geometry.Vertices[index].Position;
				if (!points.TryGetValue(position, out int id)) points.Add(position, id = points.Count);
				return id;
			}
			SourceTriangle Key(SourceTriangle t)
			{
				int a = Point(t.A), b = Point(t.B), c = Point(t.C);
				return b < a && b < c ? new(b, c, a, t.MaterialIndex) :
					c < a && c < b ? new(c, a, b, t.MaterialIndex) : new(a, b, c, t.MaterialIndex);
			}
			var existing = new HashSet<SourceTriangle>();
			for (int i = part.TriangleStart; i < part.TriangleStart + part.TriangleCount; i++)
			{
				var t = geometry.Triangles[i];
				if (wanted.Contains(t.MaterialIndex)) existing.Add(Key(t));
			}
			var backs = new Dictionary<int, int>();
			int Back(int index)
			{
				if (backs.TryGetValue(index, out var at)) return at;
				var v = geometry.Vertices[index];
				Append(index, v with { Normal = new(-v.Normal.X, -v.Normal.Y, -v.Normal.Z) });
				return backs[index] = vertices.Count - 1;
			}
			for (int i = part.TriangleStart; i < part.TriangleStart + part.TriangleCount; i++)
			{
				var t = geometry.Triangles[i];
				triangles.Add(new(remap[t.A], remap[t.B], remap[t.C], t.MaterialIndex));
				if (wanted.Contains(t.MaterialIndex) && existing.Add(Key(new(t.A, t.C, t.B, t.MaterialIndex))))
					triangles.Add(new(Back(t.A), Back(t.C), Back(t.B), t.MaterialIndex));
			}
			parts.Add(part with
			{
				VertexStart = vertexStart, VertexCount = vertices.Count - vertexStart,
				TriangleStart = triangleStart, TriangleCount = triangles.Count - triangleStart,
			});
		}
		if (vertices.Count == geometry.Vertices.Count) return geometry;
		return new(vertices, triangles, parts) { FourthWeights = fourth.Count == 0 ? null : fourth };
	}
}
