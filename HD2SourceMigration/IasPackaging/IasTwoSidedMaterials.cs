using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>HD2 材质只能单面：给指定的源材质补一层反向三角面（法线取反）。</summary>
internal static class IasTwoSidedMaterials
{
	public static SourceGeometry Apply(SourceGeometry geometry, IReadOnlyList<string> materialPaths, string names)
	{
		var counts = geometry.Triangles.GroupBy(t => t.MaterialIndex).ToDictionary(g => g.Key, g => g.Count());
		var wanted = new HashSet<int>();
		foreach (var name in names.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var matches = Enumerable.Range(0, materialPaths.Count).Where(i => string.Equals(
				Path.GetFileName(materialPaths[i].Replace('\\', '/')), name, StringComparison.OrdinalIgnoreCase)).ToArray();
			if (matches.Length == 0)
				throw new InvalidDataException($"双面材质 {name} 不在源模型里。可选（三角面数）：{string.Join("、",
					materialPaths.Select((path, i) => $"{path}({counts.GetValueOrDefault(i)})"))}");
			wanted.UnionWith(matches);
		}

		var vertices = new List<SourceVertex>(geometry.Vertices.Count);
		var triangles = new List<SourceTriangle>(geometry.Triangles.Count);
		var parts = new List<SourceGeometryPart>(geometry.Parts.Count);
		var remap = new int[geometry.Vertices.Count];
		foreach (var part in geometry.Parts)
		{
			int vertexStart = vertices.Count, triangleStart = triangles.Count;
			for (int i = part.VertexStart; i < part.VertexStart + part.VertexCount; i++)
			{
				remap[i] = vertices.Count;
				vertices.Add(geometry.Vertices[i]);
			}
			var backs = new Dictionary<int, int>();
			int Back(int index)
			{
				if (backs.TryGetValue(index, out var at)) return at;
				var v = geometry.Vertices[index];
				vertices.Add(v with { Normal = new(-v.Normal.X, -v.Normal.Y, -v.Normal.Z) });
				return backs[index] = vertices.Count - 1;
			}
			for (int i = part.TriangleStart; i < part.TriangleStart + part.TriangleCount; i++)
			{
				var t = geometry.Triangles[i];
				triangles.Add(new(remap[t.A], remap[t.B], remap[t.C], t.MaterialIndex));
				if (wanted.Contains(t.MaterialIndex))
					triangles.Add(new(Back(t.A), Back(t.C), Back(t.B), t.MaterialIndex));
			}
			parts.Add(part with
			{
				VertexStart = vertexStart, VertexCount = vertices.Count - vertexStart,
				TriangleStart = triangleStart, TriangleCount = triangles.Count - triangleStart,
			});
		}
		if (vertices.Count - geometry.Vertices.Count == 0)
			throw new InvalidDataException("指定的双面材质没有任何三角面。");
		return new(vertices, triangles, parts);
	}
}
