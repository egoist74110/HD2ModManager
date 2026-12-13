using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed class IasBodygroups
{
	internal sealed record Variant(string Name, int Priority, IReadOnlyList<MeshGroup> Parts);
	private sealed record Family(int Id, string Name, BodyRegion Region, MeshGroup? Default,
		List<(string Name, MeshGroup? Mesh)> Alternatives);
	private readonly List<Family> families = [];

	// The source model number, not its index among non-empty meshes, selects a bodygroup.
	internal IReadOnlyList<MeshGroup> Bind(IReadOnlyList<SourceBodyPart> parts, IReadOnlyList<MeshGroup> groups)
	{
		families.Clear();
		var result = groups.Where(g => g.Kind != MeshGroupKind.Component || g.SourceVariantCount <= 1).ToList();
		foreach (var group in groups.Where(g => g.Kind == MeshGroupKind.Component && g.SourceVariantCount > 1)
			.GroupBy(g => g.SourceBodyPartIndex).OrderBy(g => g.Key))
		{
			var part = parts[group.Key];
			var meshes = group.Where(g => g.TriangleCount > 0).ToDictionary(g => g.SourceModelIndex);
			if (meshes.Count == 0) continue;
			var baseline = meshes.GetValueOrDefault(0);
			var region = (baseline ?? meshes.OrderBy(p => p.Key).First().Value).Region;
			var name = part.Name.TrimStart('⭐', ' ');
			var family = new Family(group.Key, string.IsNullOrWhiteSpace(name) ? $"部件 {group.Key + 1}" : name,
				region, baseline, []);
			var hasEmpty = baseline is null;
			for (var i = 1; i < part.Models.Count; i++)
			{
				var model = part.Models[i];
				if (!meshes.TryGetValue(i, out var mesh))
				{
					if (hasEmpty || model.VertexCount != 0) continue;
					hasEmpty = true;
					family.Alternatives.Add(("关闭", null));
					continue;
				}
				var styleName = Path.GetFileNameWithoutExtension(model.Name.Replace('\\', '/')).Replace('_', ' ');
				family.Alternatives.Add((string.IsNullOrWhiteSpace(styleName) ? $"款式 {i + 1}" : styleName, mesh));
			}
			if (family.Alternatives.Count > 0) families.Add(family);
			result.AddRange(meshes.Values.Select(mesh => mesh with { Region = region }));
		}
		return result;
	}

	internal IReadOnlyList<MeshGroup> SplitEyewear(IReadOnlyList<MeshGroup> groups,
		Func<MeshGroup, bool> rigidHead, out string message)
	{
		message = "独立眼饰：没有唯一且可关闭的刚性头骨眼饰，保留原分区。";
		if (groups.Any(g => g.Region == BodyRegion.TorsoArmor)) return groups;
		var result = MoveFamily(groups, BodyRegion.TorsoArmor,
			name => name is "眼饰" or "眼鏡" or "眼镜" or "glasses" or "eyewear" or "メガネ", rigidHead);
		if (result != groups) message = "独立眼饰：已分配至胸甲，跟随护甲切换，请搭配原头盔使用。";
		return result;
	}

	internal IReadOnlyList<MeshGroup> SplitWings(IReadOnlyList<MeshGroup> groups,
		Func<MeshGroup, bool> canMove, Func<MeshGroup, bool> hasSwitch, out string message)
	{
		message = "独立光翼：右臂缺少固定网格或存在其他差分，保留原分区。";
		var arm = groups.Where(g => g.Region == BodyRegion.RightArm && g.TriangleCount > 0).ToArray();
		if (arm.Length == 0 || families.Any(f => f.Region == BodyRegion.RightArm) || arm.Any(hasSwitch))
			return groups;
		message = "独立光翼：未找到唯一、可关闭且骨骼和材质兼容的光翼，保留原分区。";
		var result = MoveFamily(groups, BodyRegion.RightArm,
			name => name is "光翼" or "翅膀" or "羽翼" or "wings" or "翼",
			g => !hasSwitch(g) && canMove(g));
		if (result != groups) message = "独立光翼：已分配至右臂，关闭光翼时保留右臂。光翼跟随护甲切换。";
		return result;
	}

	// Move only the family before merging regions. SelectMesh subtracts its unselected
	// source triangles, so a blank choice still contains the destination's fixed mesh.
	private IReadOnlyList<MeshGroup> MoveFamily(IReadOnlyList<MeshGroup> groups, BodyRegion target,
		Func<string, bool> matchesName, Func<MeshGroup, bool> compatible)
	{
		var candidates = families.Where(f => f.Region == BodyRegion.Head && matchesName(f.Name.Trim().ToLowerInvariant()) &&
			f.Default is not null && f.Alternatives.Any(a => a.Mesh is null)).ToArray();
		if (candidates.Length != 1) return groups;
		var family = candidates[0];
		bool Matches(MeshGroup g) => g.Kind == MeshGroupKind.Component &&
			g.Region == BodyRegion.Head && g.SourceBodyPartIndex == family.Id;
		var moving = groups.Where(Matches).ToArray();
		var triangles = moving.SelectMany(g => g.TriangleIndices).ToHashSet();
		if (moving.Length == 0 || !moving.All(compatible) ||
			!groups.Any(g => g.Region == BodyRegion.Head && !Matches(g) && g.TriangleCount > 0) ||
			groups.Where(g => !Matches(g)).Any(g => g.TriangleIndices.Any(triangles.Contains)))
			return groups;
		families[families.IndexOf(family)] = family with { Region = target };
		return groups.Select(g => Matches(g) ? g with { Region = target } : g).ToArray();
	}

	internal string? SlotName(BodyRegion region)
	{
		var local = families.Where(f => f.Region == region).Select(f => f.Name).Distinct().ToArray();
		return local is { Length: 1 or 2 or 3 } ? string.Join("、", local) : null;
	}

	internal IEnumerable<Variant> Plan(BodyRegion region)
	{
		var local = families.Where(f => f.Region == region).ToArray();
		if (local.Length == 0) yield break;
		var styles = local.Where(f => f.Alternatives.Count > 1 ||
			f.Default is not null && f.Alternatives[0].Mesh is not null).ToArray();
		var toggles = local.Except(styles).ToArray();
		Variant Select(string label, int priority, IEnumerable<(Family Family, MeshGroup? Mesh)> changes)
		{
			var selected = changes.ToDictionary(c => c.Family.Id, c => c.Mesh);
			return new(label, priority, local.Select(f => selected.GetValueOrDefault(f.Id, f.Default))
				.OfType<MeshGroup>().ToArray());
		}
		yield return Select("默认", 0, []);
		// Round-robin gives every family a turn before adding another style to the same one.
		for (int index = 0; styles.Any(f => index < f.Alternatives.Count); index++)
			foreach (var f in styles.Where(f => index < f.Alternatives.Count))
			{
				var item = f.Alternatives[index];
				yield return Select($"{f.Name} · {item.Name}", item.Mesh is null ? 2 : 1, [(f, item.Mesh)]);
			}
		if (toggles.Length > 0)
			yield return Select(string.Join("、", toggles.Select(f => f.Name)) + " · 切换", 2,
				toggles.Select(f => (f, f.Alternatives[0].Mesh)));
		// Pair corresponding styles only. Never build the Cartesian product.
		for (int i = 0; i < 2; i++)
		{
			var pair = styles.Where(f => i < f.Alternatives.Count && f.Alternatives[i].Mesh is not null).Take(2).ToArray();
			if (pair.Length == 2)
				yield return Select(string.Join(" + ", pair.Select(f => f.Alternatives[i].Name)), 3,
					pair.Select(f => (f, f.Alternatives[i].Mesh)));
		}
	}

	// Some packs implement the very same switch both as a blank model and
	// as a material override. Compare source triangles, not labels or materials.
	internal static bool DuplicatesVisibility(MeshGroup candidate, MeshGroup baseline, SourceGeometry geometry,
		IReadOnlySet<int> defaultHidden, IReadOnlyList<IasMaterialChoice> choices)
	{
		IEnumerable<int> Visible(MeshGroup mesh, IReadOnlySet<int> hidden) =>
			mesh.TriangleIndices.Where(i => !hidden.Contains(geometry.Triangles[i].MaterialIndex));
		var visible = Visible(candidate, defaultHidden);
		return visible.SequenceEqual(Visible(baseline, defaultHidden))
			|| choices.Any(c => visible.SequenceEqual(Visible(baseline, c.Hidden)));
	}

	internal MeshGroup SelectMesh(MeshGroup all, Variant variant, SourceGeometry geometry)
	{
		var excluded = families.Where(f => f.Region == all.Region)
			.SelectMany(f => f.Alternatives.Select(item => item.Mesh).Append(f.Default))
			.OfType<MeshGroup>().Except(variant.Parts).SelectMany(g => g.TriangleIndices).ToHashSet();
		var triangles = all.TriangleIndices.Where(t => !excluded.Contains(t)).ToArray();
		var vertices = new SortedSet<int>();
		foreach (var index in triangles)
		{
			var t = geometry.Triangles[index];
			vertices.Add(t.A);
			vertices.Add(t.B);
			vertices.Add(t.C);
		}
		return all with { TriangleIndices = triangles, VertexIndices = vertices.ToArray() };
	}
}
