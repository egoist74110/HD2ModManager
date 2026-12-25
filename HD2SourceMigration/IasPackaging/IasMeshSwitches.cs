using System.Text.Json;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>按源网格名定义穿戴开关：给这些网格单独分配材质序号，再走公共的开关流程。</summary>
internal static class IasMeshSwitches
{
	// Combined：可与前面的开关共用网格，作为同一分区里的另一档（例如“脱鞋”和“脱鞋袜”）。
	// Group：互斥组合名，同组内各档各自独立生成变体，不再被合并成单一“饰品（关）”。
	private sealed record Entry(string Name, string[] Meshes, bool Combined = false, string? Group = null);

	public static (SourceModelDocument Model, SourceGeometry Geometry) Apply(SourceModelDocument model,
		SourceGeometry geometry, string path)
	{
		var entries = JsonSerializer.Deserialize<Entry[]>(File.ReadAllText(path),
			new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
		var materials = model.MaterialPaths.ToList();
		var triangles = geometry.Triangles.ToArray();
		var options = model.VisibilityOptions.ToList();
		var clones = new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
		var entryHidden = new List<(Entry Entry, int[] Hidden)>();
		foreach (var entry in entries)
		{
			var hidden = new List<int>();
			foreach (var mesh in entry.Meshes)
			{
				if (clones.TryGetValue(mesh.Trim(), out var existing))
				{
					if (!entry.Combined && entry.Group is null)
						throw new InvalidDataException($"网格 {mesh} 被两个开关同时控制。");
					hidden.AddRange(existing);
					continue;
				}
				var parts = geometry.Parts.Where(p => string.Equals(p.BodyPart.Trim(), mesh.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
				if (parts.Length == 0)
					throw new InvalidDataException($"开关网格 {mesh} 不存在。可选：{string.Join("、", geometry.Parts.Select(p => p.BodyPart))}");
				var owned = new Dictionary<int, int>();
				foreach (var part in parts)
					for (int i = part.TriangleStart; i < part.TriangleStart + part.TriangleCount; i++)
					{
						var source = triangles[i].MaterialIndex;
						if (!owned.TryGetValue(source, out var clone))
						{
							owned[source] = clone = materials.Count;
							materials.Add(model.MaterialPaths[source]);
						}
						triangles[i] = triangles[i] with { MaterialIndex = clone };
					}
				clones[mesh.Trim()] = [.. owned.Values];
				hidden.AddRange(owned.Values);
			}
			entryHidden.Add((entry, [.. hidden.Distinct()]));
		}
		foreach (var (entry, hidden) in entryHidden.Where(x => x.Entry.Group is null))
			options.Add(new SourceVisibilityOption(entry.Name, hidden, null, true) { InferredPart = !entry.Combined });
		foreach (var group in entryHidden.Where(x => x.Entry.Group is not null).GroupBy(x => x.Entry.Group!, StringComparer.Ordinal))
		{
			var all = group.SelectMany(x => x.Hidden).Distinct().ToArray();
			options.Add(new SourceVisibilityOption($"{group.Key}:默认", all, group.Key, true));
			foreach (var (entry, hidden) in group)
			{
				var hiddenSet = hidden.ToHashSet();
				var shown = all.Where(m => !hiddenSet.Contains(m)).ToArray();
				options.Add(new SourceVisibilityOption(entry.Name, shown, group.Key, false));
			}
		}
		return (model with { MaterialPaths = materials, VisibilityOptions = options },
			geometry with { Triangles = triangles });
	}
}
