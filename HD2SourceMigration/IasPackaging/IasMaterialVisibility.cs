using HD2SourceMigration.VpkConversion;
using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed record IasMaterialChoice(int Id, string Name, IReadOnlySet<int> Hidden, bool Exclusive,
	string? State = null, int? Priority = null, string? BaseStyle = null);

internal sealed class IasMaterialVisibility(IReadOnlyList<SourceVisibilityOption> options)
{
	internal int BodygroupId(BodyRegion region, int index) =>
		region == BodyRegion.TorsoArmor ? int.MaxValue - index :
			checked(options.Count + index * BodyRegions.All.Count + (int)region);

	// IAS free parts own one slot each. A material spanning several slots must
	// change only on the selected slot, alongside that slot's other switches.
	internal IEnumerable<IasMaterialChoice> SlotChoices(BodyRegion region, IReadOnlySet<int> materials)
	{
		var switches = Enumerable.Range(0, options.Count).Where(i => options[i].ExclusiveGroup is null
			&& options[i].Materials.Any(materials.Contains));
		foreach (var batch in switches.GroupBy(i => !options[i].InferredPart ? 0 : options[i].DefaultEnabled ? 1 : 2))
		{
			var members = batch.ToHashSet();
			var hidden = Hidden(toggled: members);
			var defaultHidden = DefaultHidden;
			if (materials.Any(m => hidden.Contains(m) != defaultHidden.Contains(m)))
			{
				var state = members.All(i => options[i].DefaultEnabled) ? "关"
					: members.All(i => !options[i].DefaultEnabled) ? "开" : "切换";
				var label = region switch
				{
					BodyRegion.LeftArm => "左臂", BodyRegion.RightArm => "右臂",
					BodyRegion.LeftLeg => "左腿", BodyRegion.RightLeg => "右腿",
					BodyRegion.Chest => "上身", BodyRegion.Hips => "腰胯",
					BodyRegion.Head => "头部", _ => region.ToString()
				};
				var id = options.Count + (int)region + batch.Key * Enum.GetValues<BodyRegion>().Length;
				if (batch.Key != 0) label = members.Count == 1 ? options[members.Single()].Name : $"{label}饰品";
				yield return new(id, $"{label}（{state}）", hidden, false, state);
			}
		}
		foreach (var outfit in Choices(exclusiveOnly: true)) yield return outfit;
	}

	internal static IEnumerable<SourceVisibilityOption> FromSwitches(
		IReadOnlyList<string> paths, IReadOnlyList<VpkComponentSwitch> switches)
	{
		var stems = paths.Select(path => Path.GetFileNameWithoutExtension(path.Replace('\\', '/'))).ToArray();
		var seen = new HashSet<string>();
		// 仅稳定 F4 开关的编号。解压或重试时文件枚举顺序可能变化，材质覆盖顺序保持原样。
		foreach (var component in switches.OrderBy(item => Path.GetFileName(item.VpkPath), StringComparer.OrdinalIgnoreCase)
			.ThenBy(item => item.VpkPath, StringComparer.OrdinalIgnoreCase))
		{
			var indices = Enumerable.Range(0, stems.Length)
				.Where(i => component.MaterialStems.Contains(stems[i], StringComparer.OrdinalIgnoreCase)).ToArray();
			if (indices.Length == 0 || !seen.Add(string.Join(",", indices))) continue;
			var label = System.Text.RegularExpressions.Regex.Replace(component.DisplayName, @"^.*附加材质\s*[A-Za-z]\s+", "");
			yield return new(label.Length == 0 ? component.DisplayName : label, indices, null, true);
		}
	}

	private readonly string?[] groups = options.Select(option => option.ExclusiveGroup)
		.Where(group => group is not null).Distinct().ToArray();

	public IReadOnlySet<int> DefaultHidden => Hidden();
	public string? DefaultNameFor(IEnumerable<int> choiceIds)
	{
		var visible = choiceIds.Distinct().Where(id => id < options.Count).Select(id => options[id]).ToArray();
		if (visible is [{ ExclusiveGroup: null } toggle])
			return ToggleName(toggle, toggle.DefaultEnabled);
		var group = visible.FirstOrDefault(option => option.ExclusiveGroup is not null)?.ExclusiveGroup;
		return group is null ? null : options.FirstOrDefault(option => option.ExclusiveGroup == group && option.DefaultEnabled)?.Name;
	}

	public IEnumerable<IasMaterialChoice> Choices(bool exclusiveOnly = false)
	{
		var defaultHidden = DefaultHidden;
		for (int i = 0; i < options.Count; i++)
		{
			var option = options[i];
			if (exclusiveOnly && option.ExclusiveGroup is null) continue;
			if (option.ExclusiveGroup is not null && option.DefaultEnabled)
				continue;
			var hidden = Hidden(i);
			if (!defaultHidden.SetEquals(hidden))
			{
				string name = option.ExclusiveGroup is not null ? option.Name : ToggleName(option, !option.DefaultEnabled);
				var basis = option.InferredPart && option.ExclusiveGroup is not null
					? options.FirstOrDefault(o => o.ExclusiveGroup == option.ExclusiveGroup && o.DefaultEnabled)?.Name : null;
				yield return new(i, name, hidden, option.ExclusiveGroup is not null && !option.InferredPart, BaseStyle: basis);
			}
		}
	}

	private static string ToggleName(SourceVisibilityOption option, bool enabled) =>
		$"{option.Name}（{(enabled ? "开" : "关")}）";

	private HashSet<int> Hidden(int choice = -1, IReadOnlySet<int>? toggled = null)
	{
		var hidden = new HashSet<int>();
		foreach (var group in groups)
		{
			var members = options.Where(option => option.ExclusiveGroup == group).ToArray();
			var active = choice >= 0 && options[choice].ExclusiveGroup == group ? options[choice]
				: members.FirstOrDefault(option => option.DefaultEnabled);
			var shown = active?.Materials.ToHashSet() ?? [];
			hidden.UnionWith(members.SelectMany(option => option.Materials).Where(material => !shown.Contains(material)));
		}
		for (int i = 0; i < options.Count; i++)
		{
			var option = options[i];
			if (option.ExclusiveGroup is null && option.DefaultEnabled == (toggled?.Contains(i) ?? (choice == i)))
				hidden.UnionWith(option.Materials);
		}
		return hidden;
	}

	internal static RetargetedMesh Apply(RetargetedMesh mesh, IReadOnlySet<int> hidden)
	{
		if (!mesh.Sections.Any(section => hidden.Contains(section.SourceMaterialIndex)))
			return mesh;
		var vertices = new List<RetargetedVertex>();
		var remap = new int[mesh.VertexCount];
		Array.Fill(remap, -1);
		var sections = mesh.Sections.Where(section => !hidden.Contains(section.SourceMaterialIndex))
			.Select(section => section with
			{
				Triangles = section.Triangles.Select(triangle => (Map(triangle.A), Map(triangle.B), Map(triangle.C))).ToArray(),
			}).ToArray();
		return new(vertices, sections);

		int Map(int index)
		{
			if (remap[index] < 0)
			{
				remap[index] = vertices.Count;
				vertices.Add(mesh.Vertices[index]);
			}
			return remap[index];
		}
	}
}
