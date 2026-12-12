using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed record IasMaterialChoice(int Id, string Name, IReadOnlySet<int> Hidden, bool Exclusive);

internal sealed class IasMaterialVisibility(IReadOnlyList<SourceVisibilityOption> options)
{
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
		var visible = choiceIds.Distinct().Select(id => options[id]).ToArray();
		if (visible is [{ ExclusiveGroup: null } toggle])
			return ToggleName(toggle, toggle.DefaultEnabled);
		var group = visible.FirstOrDefault(option => option.ExclusiveGroup is not null)?.ExclusiveGroup;
		return group is null ? null : options.FirstOrDefault(option => option.ExclusiveGroup == group && option.DefaultEnabled)?.Name;
	}

	public IEnumerable<IasMaterialChoice> Choices()
	{
		var defaultHidden = DefaultHidden;
		for (int i = 0; i < options.Count; i++)
		{
			var option = options[i];
			if (option.ExclusiveGroup is not null && option.DefaultEnabled)
				continue;
			var hidden = Hidden(i);
			if (!defaultHidden.SetEquals(hidden))
			{
				string name = option.ExclusiveGroup is not null ? option.Name : ToggleName(option, !option.DefaultEnabled);
				yield return new(i, name, hidden, option.ExclusiveGroup is not null);
			}
		}
	}

	private static string ToggleName(SourceVisibilityOption option, bool enabled) =>
		$"{option.Name}（{(enabled ? "开" : "关")}）";

	private HashSet<int> Hidden(int choice = -1)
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
			if (option.ExclusiveGroup is null && option.DefaultEnabled == (choice == i))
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
