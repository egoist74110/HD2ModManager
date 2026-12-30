using HD2SourceMigration.VpkConversion;
using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed record IasMaterialChoice(int Id, string Name, IReadOnlySet<int> Hidden, bool Exclusive,
	string? State = null, int? Priority = null, string? BaseStyle = null, bool Preset = false);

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
				var label = Label(region);
				var id = options.Count + (int)region + batch.Key * Enum.GetValues<BodyRegion>().Length;
				if (batch.Key != 0) label = members.Count == 1 ? options[members.Single()].Name : $"{label}饰品";
				yield return new(id, $"{label}（{state}）", hidden, false, state);
			}
		}
		foreach (var outfit in Choices(exclusiveOnly: true)) yield return outfit;
	}

	internal static string Label(BodyRegion region) => region switch
	{
		BodyRegion.LeftArm => "左臂", BodyRegion.RightArm => "右臂",
		BodyRegion.LeftLeg => "左腿", BodyRegion.RightLeg => "右腿",
		BodyRegion.Chest => "上身", BodyRegion.TorsoArmor => "胸甲", BodyRegion.Hips => "腰胯",
		BodyRegion.Head => "头部", _ => region.ToString()
	};

	internal IasPartItem[] PartItems(IReadOnlySet<int> materials) => Enumerable.Range(0, options.Count)
		.Where(i => options[i].ExclusiveGroup is null && options[i].Materials.Any(materials.Contains))
		.Select(i => new IasPartItem(i, options[i].Name, options[i].DefaultEnabled,
			options[i].Materials.Where(materials.Contains).Distinct().ToArray()))
		.ToArray();

	/// <summary>跨部位的整套外观。挑过外观后它们并进各部位菜单，不再单独做整套切换。</summary>
	public IReadOnlySet<int> WholeLooks { get; set; } = new HashSet<int>();

	internal string BaseLookName(int look) => options.FirstOrDefault(option =>
		option.ExclusiveGroup == options[look].ExclusiveGroup && option.DefaultEnabled)?.Name ?? "默认";

	internal IReadOnlySet<int> LookHidden(int? outfit) => Hidden(outfit ?? -1, new HashSet<int>());

	private IReadOnlySet<int> PresetHidden(IasPartItem[] items, IasPartPreset preset) => Hidden(preset.Outfit ?? -1,
		items.Where(item => preset.Items.Contains(item.Id) != item.DefaultOn).Select(item => item.Id).ToHashSet());

	/// <summary>这个部位进游戏时的默认外观。</summary>
	internal IReadOnlySet<int> DefaultHiddenFor(BodyRegion region, IReadOnlySet<int> materials,
		IReadOnlyList<IasPartPreset>? presets) =>
		presets?.FirstOrDefault(preset => preset.Default && preset.Region == region.ToString()) is { } chosen
			? PresetHidden(PartItems(materials), chosen) : DefaultHidden;

	private string LookName(int? outfit) => outfit is { } id ? options[id].Name
		: WholeLooks.Count > 0 ? BaseLookName(WholeLooks.Min()) : "默认";

	private static bool Mixed(IReadOnlyList<IasPartPreset> presets) => presets.Select(preset => preset.Outfit).Distinct().Count() > 1;

	/// <summary>默认项的菜单名；只做一套外观时沿用“默认”。</summary>
	internal string? DefaultLabel(BodyRegion region, IReadOnlyList<IasPartPreset>? presets) =>
		presets is not null && Mixed(presets)
			&& presets.FirstOrDefault(preset => preset.Default && preset.Region == region.ToString()) is { } chosen
			? $"{LookName(chosen.Outfit)}·默认" : null;

	/// <summary>用户配的部位菜单；只影响单个部位的互斥选项照旧保留。</summary>
	internal IEnumerable<IasMaterialChoice> PresetChoices(BodyRegion region, IReadOnlySet<int> materials,
		IReadOnlyList<IasPartPreset> presets)
	{
		var items = PartItems(materials);
		var fallback = DefaultHiddenFor(region, materials, presets);
		// 旧记录和“跳过”没有默认项，整套外观照旧单独切换。
		bool looksChosen = presets.Any(preset => preset.Default);
		bool mixed = Mixed(presets);
		int index = 0;
		foreach (var preset in presets.Where(preset => !preset.Default && preset.Region == region.ToString()))
		{
			var hidden = PresetHidden(items, preset);
			if (materials.All(material => hidden.Contains(material) == fallback.Contains(material))) continue;
			var worn = items.Where(item => preset.Items.Contains(item.Id)).ToArray();
			var name = !string.IsNullOrWhiteSpace(preset.Name) ? preset.Name.Trim()
				: mixed && items.All(item => preset.Items.Contains(item.Id) == item.DefaultOn) ? "默认"
				: worn.Length == 0 ? "不穿戴" : string.Join("＋", worn.Select(item => item.Name));
			if (mixed) name = $"{LookName(preset.Outfit)}·{name}";
			// 编号排在按部位合并的三批开关之后。
			var id = options.Count + (int)region + (3 + index++) * Enum.GetValues<BodyRegion>().Length;
			yield return new(id, name, hidden, false, Preset: true);
		}
		foreach (var outfit in Choices(exclusiveOnly: true))
			if (!looksChosen || !WholeLooks.Contains(outfit.Id)) yield return outfit;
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
