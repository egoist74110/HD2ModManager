using System.IO.Compression;
using HD2ModCore.Domain;
using HD2ModCore.Ias;
using HD2ModCore.Localization;

namespace HD2ModCore.Infrastructure;

public sealed partial class ModExporter
{
	// 兼容模式把 Include 拆成负序号的物理节点。只处理能完整还原为分组、选项、资源的普通包。
	internal sealed record Appearance(IasConversionOption Option, ModNode[] Parts)
	{
		internal ulong[] Units { get; init; } = [];
	}

	internal Appearance[]? GetAppearances(ModNode root, LibrarySnapshot snapshot)
	{
		if (!root.Metadata.IsLogicalContainer || root.PatchGroups.Count != 0 ||
			string.IsNullOrEmpty(root.Metadata.SourcePackageGuid)) return null;
		var tree = CollectSubtree(snapshot, root.Id);
		ModNode[] Children(ModNode node) => [.. tree.ChildrenByParent[node.Id].Select(id => snapshot.Nodes[id])
			.OrderBy(child => child.Metadata.OptionOrder)];
		bool Logical(ModNode node) => node.Metadata.IsLogicalContainer && node.PatchGroups.Count == 0 &&
			node.Metadata.SourcePackageGuid == root.Metadata.SourcePackageGuid && node.Metadata.OptionOrder >= 0;
		var result = new List<Appearance>();
		foreach (var top in Children(root))
		{
			if (!Logical(top)) return null;
			var grouped = top.Metadata.IsOptionGroup;
			ModNode[] choices = grouped ? Children(top) : [top];
			if (choices.Length == 0) return null;
			foreach (var choice in choices)
			{
				if (!Logical(choice) || choice.Metadata.IsOptionGroup) return null;
				var parts = Children(choice);
				if (parts.Length == 0 || parts.Any(part => part.Metadata.OptionOrder is not < 0 ||
					part.Metadata.SourcePackageGuid != root.Metadata.SourcePackageGuid ||
					part.PatchGroups.Count == 0 || tree.ChildrenByParent[part.Id].Count != 0)) return null;
				var dir = ResolveNodeDirectory(choice);
				var key = choice.Id.Value.ToString("N");
				result.Add(new(new(key, choice.Metadata.Name)
				{
					GroupTitle = grouped ? top.Metadata.Name : null,
					ParentKey = (grouped ? top : root).Id.Value.ToString("N"),
					Notes = choice.Metadata.Notes,
					PreviewPath = FindIconPath(dir) is { } icon ? Path.Combine(dir, icon) : null
				}, parts));
			}
		}
		return result.Count > 0 ? result.ToArray() : null;
	}

	internal static string[] InitialAppearance(Appearance[] items, ModNode root, LibrarySnapshot snapshot,
		OptionActivationSnapshot states, CancellationToken token)
	{
		// 复用普通模组库的选择与缺省规则。描述是作者给玩家看的文字，不用于判定必选或互斥。
		var defaults = new OptionActivationDefaultInitializer().PlanMissingStates(snapshot, states, [root.Id],
			cancellationToken: token).Where(state => state.Enabled).Select(state => (state.OptionId, state.HostId)).ToHashSet();
		bool Enabled(string child, string parent) => states.IsEnabled(child, parent) || defaults.Contains((child, parent));
		var rootKey = root.Id.Value.ToString("N");
		return [.. items.Select(item => item.Option).Where(option => option.ParentKey is { } parent &&
			(parent == rootKey || Enabled(parent, rootKey)) && Enabled(option.Key, parent)).Select(option => option.Key)];
	}

	internal static bool ValidAppearance(Appearance[] items, string[]? keys)
	{
		if (keys is not { Length: > 0 }) return false;
		var selected = keys.ToHashSet();
		var chosen = items.Where(i => selected.Contains(i.Option.Key)).ToArray();
		return selected.Count == keys.Length && chosen.Length == keys.Length &&
			chosen.All(i => i.Option.Unavailable is null) &&
			items.All(i => !i.Option.Required || selected.Contains(i.Option.Key)) &&
			!chosen.Where(i => i.Option.Exclusive).GroupBy(i => i.Option.ParentKey).Any(g => g.Count() > 1);
	}

	internal async Task<Appearance[]> InspectAppearancesAsync(Appearance[] items, CancellationToken token)
	{
		var scanner = new PatchTocScanner();
		var parser = new PatchFileNameParser();
		var assets = new Dictionary<string, HashSet<AssetKey>>();
		foreach (var item in items)
		{
			var keys = new HashSet<AssetKey>();
			try
			{
				foreach (var part in item.Parts)
				foreach (var file in EnumeratePayloadFiles(ResolveNodeDirectory(part), token))
				{
					if (parser.TryParse(file.FullPath, out var info) && info?.SidecarKind == PatchSidecarKind.Base)
						keys.UnionWith(await scanner.ScanAssetKeysAsync(file.FullPath, token).ConfigureAwait(false));
				}
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException)
			{
				// Unrecognized TOCs cannot establish exclusivity. Let the converter decide.
				keys.Clear();
			}
			assets.Add(item.Option.Key, keys);
		}
		return ClassifyAppearances(items, assets);
	}

	internal static Appearance[] ClassifyAppearances(Appearance[] items, Dictionary<string, HashSet<AssetKey>> assets)
	{
		// ordinary.py accepts unit, package, bones, material and texture.
		static bool Supported(AssetKey key) => key.TypeId is 0xe0a48d0be9a7453f or 0xad9c6d9ed1e5e77a
			or 0x18dead01056b72e9 or 0xeac0b497876adedf or 0xcd4238c6a0c69e32;
		var exclusive = items.Where(i => i.Option.GroupTitle != null)
			.GroupBy(i => i.Option.ParentKey).Where(g => g.Count() > 1 &&
				assets[g.First().Option.Key].Count > 0 &&
				g.All(i => assets[i.Option.Key].SetEquals(assets[g.First().Option.Key])))
			.Select(g => g.Key).ToHashSet();
		return [.. items.Select(i => i with
		{
			Units = [.. assets[i.Option.Key].Where(k => k.TypeId == 0xe0a48d0be9a7453f).Select(k => k.FileId)],
			Option = i.Option with
			{
				Exclusive = exclusive.Contains(i.Option.ParentKey),
				Required = i.Option.GroupTitle is null && i.Option.Notes?.Trim().ToUpperInvariant() is "MUST SELECT" or "REQUIRED" or "必选",
				Unavailable = assets[i.Option.Key].All(Supported) ? null : L.T("含 IAS 不支持的非护甲资源")
			}
		})];
	}

	internal static string[] Recommend(Appearance[] items, string[] initial)
	{
		var available = items.Select(i => i.Option).Where(o => o.Unavailable is null).ToArray();
		var selected = available.Where(o => o.Required || initial.Contains(o.Key)).Select(o => o.Key).ToHashSet();
		foreach (var group in available.Where(o => o.Exclusive).GroupBy(o => o.ParentKey))
		{
			var pick = group.FirstOrDefault(o => selected.Contains(o.Key)) ?? group.First();
			selected.ExceptWith(group.Select(o => o.Key));
			selected.Add(pick.Key);
		}
		return [.. available.Where(o => selected.Contains(o.Key)).Select(o => o.Key)];
	}

	internal async Task<string> ExportAppearanceAsync(Appearance[] items, string[] keys, string work, CancellationToken token)
	{
		if (!ValidAppearance(items, keys)) throw new InvalidDataException("外观选择为空或已失效，请重新选择。");
		var path = Path.Combine(work, $"appearance-{Guid.NewGuid():N}.zip");
		var parser = new PatchFileNameParser();
		var next = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
		// 按清单顺序给同一归档的补丁连续编号，主文件和两个侧车必须使用同一个编号。
		foreach (var part in items.Where(item => keys.Contains(item.Option.Key)).SelectMany(item => item.Parts))
		{
			var groups = EnumeratePayloadFiles(ResolveNodeDirectory(part), token)
				.Where(file => parser.TryParse(file.FullPath, out _))
				.Select(file => (file.FullPath, Info: parser.Parse(file.FullPath)))
				.GroupBy(file => (Path.GetDirectoryName(file.FullPath), file.Info.ArchiveHex16, file.Info.PatchIndex))
				.OrderBy(group => group.Key.PatchIndex).ToArray();
			if (groups.Length == 0) throw new InvalidDataException($"缺少补丁：{part.Metadata.Name}");
			foreach (var group in groups)
			{
				if (group.Count(file => file.Info.SidecarKind == PatchSidecarKind.Base) != 1)
					throw new InvalidDataException($"补丁主文件缺失或重复：{part.Metadata.Name}");
				var archive = group.Key.ArchiveHex16;
				var index = next.GetValueOrDefault(archive);
				next[archive] = index + 1;
				foreach (var (file, info) in group)
				{
					var suffix = info.SidecarKind == PatchSidecarKind.Base ? "" : Path.GetExtension(file);
					var entry = zip.CreateEntry($"{archive}.patch_{index}{suffix}", CompressionLevel.Fastest);
					await using var input = File.OpenRead(file);
					await using var output = entry.Open();
					await input.CopyToAsync(output, token).ConfigureAwait(false);
				}
			}
		}
		return path;
	}
}
