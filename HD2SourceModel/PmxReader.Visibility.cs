namespace HD2SourceModel;

internal sealed partial class PmxReader
{
	private void ReadVisibility(string name, int count, PmxMaterial[] materials, List<SourceVisibilityOption> options)
	{
		var hides = new List<int>();
		var shows = new List<int>();
		var seen = new HashSet<int>();
		bool valid = count > 0 && !string.IsNullOrWhiteSpace(name);
		for (int i = 0; i < count; i++)
		{
			int index = Index(globals[4]);
			int operation = reader.ReadByte();
			Skip(12);
			float alpha = Number();
			Skip(96);
			if ((uint)index >= materials.Length || !seen.Add(index) || materials[index].IndexCount == 0)
			{
				valid = false;
				continue;
			}
			// A full-strength local alpha switch also describes the hidden counterpart of a garment.
			if (operation == 1 && alpha == -1 || operation == 0 && alpha == 0) hides.Add(index);
			else if (operation == 1 && alpha == 1 && materials[index].Diffuse.W == 0) shows.Add(index);
			else valid = false;
		}
		if (!valid) return;
		if (hides.Count > 0 && shows.Count > 0)
		{
			if (hides.Any(i => materials[i].Diffuse.W != 1)) return;
			hides.Sort();
			shows.Sort();
			var baseline = options.FirstOrDefault(o => o.ExclusiveGroup != null && o.Materials.SequenceEqual(hides));
			if (options.Any(o => o.ExclusiveGroup != null && o != baseline && o.Materials.Any(seen.Contains))) return;
			if (baseline != null)
			{
				var family = baseline.ExclusiveGroup!;
				var firstOption = options.FindIndex(o => o.ExclusiveGroup == family && o.DefaultEnabled);
				bool earlier = shows[0] < options[firstOption].Materials[0];
				if (earlier) options[firstOption] = options[firstOption] with { DefaultEnabled = false };
				options.Add(new(materials[shows[0]].Name, shows.ToArray(), family, earlier));
				return;
			}
			bool first = hides[0] < shows[0];
			options.Add(new(materials[hides[0]].Name, hides.ToArray(), name, first));
			options.Add(new(materials[shows[0]].Name, shows.ToArray(), name, !first));
			return;
		}
		var indices = hides.Count != 0 ? hides : shows;
		if (indices.Count == 0 || indices.Count >= materials.Count(m => m.IndexCount > 0)) return;
		if (hides.Count != 0 && !hides.Any(i => materials[i].Diffuse.W > 0)) return;
		string label = name;
		foreach (var prefix in new[] { "隐藏", "去除", "移除", "去" })
			if (label.StartsWith(prefix, StringComparison.Ordinal) && label.Length > prefix.Length)
			{
				label = label[prefix.Length..];
				break;
			}
		options.Add(new(label, indices.ToArray(), null, hides.Count != 0));
	}
}
