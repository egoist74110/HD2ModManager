using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal static class RegressionVisibility
{
	internal static async Task<RegressionMetric> MeasureAsync(SourceModelDocument model, RegressionPatch initial,
		string selector, string mod, VpkHostContext host, List<string> details, CancellationToken token)
	{
		const string name = "部件开关";
		var groups = (await VpkModWardrobeService.ReadComponentsAsync(mod, token))?.Groups
			.Where(g => g.Source == SectionGroupSource.MaterialMorph).ToArray() ?? [];
		var options = model.VisibilityOptions;
		var state = (await VpkModWardrobeService.ReadAsync(mod, token)).State;
		using var conversion = JsonDocument.Parse(File.ReadAllText(VpkConversionReport.GetPath(mod)));
		var origins = RegressionTextures.ReadOrigins(conversion.RootElement);
		var materials = origins.SelectMany(bucket => bucket.Select(row => (bucket.Key, row.Material)))
			.ToLookup(item => item.Material, item => item.Key, StringComparer.OrdinalIgnoreCase);
		var enabled = new HashSet<int>(Enumerable.Range(0,model.MaterialPaths.Count));
		foreach (var option in options.Where(o => !o.DefaultEnabled)) enabled.ExceptWith(option.Materials);
		var controlled = options.SelectMany(o => o.Materials).ToHashSet();
		var problems = new List<string>();
		void Verify(string step, RegressionPatch patch)
		{
			var drawn = patch.Surfaces.Where(s => s.Faces.Length > 0).Select(s => s.Material).ToHashSet();
			foreach (int index in controlled)
			{
				var ids = materials[model.MaterialPaths[index]].ToArray();
				if (ids.Length == 0 || ids.Any(drawn.Contains) != enabled.Contains(index))
					problems.Add($"{step} · {model.MaterialPaths[index]} 预期{(enabled.Contains(index) ? "可见" : "隐藏")}，与补丁不符");
			}
		}
		foreach (var option in options)
			if (!groups.Any(group => Matches(option, group))) problems.Add($"没有解析出「{option.Name}」的完整开关");
		Verify("默认", initial);
		if (problems.Count == 0)
		{
			var variant = options.FirstOrDefault(o => o.ExclusiveGroup != null && !o.DefaultEnabled);
			if (variant != null)
			{
				foreach (var sibling in options.Where(o => o.ExclusiveGroup == variant.ExclusiveGroup))
					enabled.ExceptWith(sibling.Materials);
				enabled.UnionWith(variant.Materials);
				await Switch(variant, true);
			}
			var accessory = options.FirstOrDefault(o => o.ExclusiveGroup == null && enabled.Overlaps(o.Materials));
			if (accessory != null)
			{
				var visibleParts = accessory.Materials.Where(enabled.Contains).ToArray();
				enabled.ExceptWith(visibleParts);
				await Switch(accessory, false);
				enabled.UnionWith(visibleParts);
				await Switch(accessory, true);
			}
		}
		details.AddRange(problems);
		return new(name, problems.Count == 0 ? RegressionStatus.Pass : RegressionStatus.Fail,
			problems.Count == 0 ? $"{options.Count} 个作者开关，已核对默认与切换后的生效补丁" : problems[0]);

		bool Matches(SourceVisibilityOption option, SectionGroup group) =>
			option.Materials.Select(i => model.MaterialPaths[i]).ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(group.Materials);
		async Task Switch(SourceVisibilityOption option, bool on)
		{
			var group = groups.First(g => Matches(option, g));
			state = AuthoredVisibility.Set(groups, group, state, on);
			var result = await ModCompileService.CompileAsync(selector, mod, host, disabledSections: state.Disabled, cancellationToken: token);
			if (!result.Ok) throw new InvalidDataException(result.Error);
			var patch = await RegressionPatch.ReadAsync(ModNodePayloadLayout.GetOverwriteDirectory(mod),
				SourceRetargetPipeline.ReadBoneHash(host.Paths.BoneHashesPath), token);
			Verify(option.Name + (on ? " 开" : " 关"), patch);
			details.Add($"部件切换回读 · {option.Name} {(on ? "开" : "关")}，{patch.Units} Unit");
		}
	}
}
