using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction;

namespace HD2SourceMigration.IasConversion;

/// <summary>Resolve a single active group. No input buffers or files are modified.</summary>
internal static partial class IasMaterialResolver
{
	internal const uint MaterialLutSlot = 0x7e662968;
	internal static GameAssetLookup CreateLookup(IGameDataPackageResolver game) =>
		new(game, new HashSet<ulong> { MaterialDependencyResolver.MaterialTypeId, MaterialDependencyResolver.TextureTypeId });

	// A stock child can expose albedo and opacity without owning any vertex
	// program. Replacing it with a generic Ultra root changes the face even
	// at weight zero. Keep the authored material and defer GPU validation to IAS.
	internal static HashSet<ulong> MaterialsWithPrograms(string patch) =>
		new PatchTocScanner().ScanEntries(File.ReadAllBytes(patch), patch)
			.Where(e => e.AssetKey.TypeId == MaterialDependencyResolver.MaterialTypeId && e.GpuResourceSize > 0)
			.Select(e => e.AssetKey.FileId).ToHashSet();

	internal static async Task<Dictionary<ulong, byte[]>> ResolveAsync(
		IReadOnlyDictionary<ulong, byte[]> materials, IReadOnlySet<ulong> provided, GameAssetLookup game,
		CancellationToken ct, IReadOnlyDictionary<ulong, byte[]>? templates = null,
		IReadOnlyList<string>? preferred = null, List<string>? warnings = null)
	{
		ct.ThrowIfCancellationRequested();
		var slots = materials.ToDictionary(m => m.Key, m => IasMaterialDefaults.ReadSlots(m.Value));
		var parents = materials.ToDictionary(m => m.Key, m => IasMaterialDefaults.ReadParent(m.Value));
		var missing = new HashSet<ulong>();
		async ValueTask<bool> Available(ulong id) => provided.Contains(id) ||
			await game.FindAsync(new(MaterialDependencyResolver.TextureTypeId, id), ct, preferred).ConfigureAwait(false) != null;
		foreach (var id in slots.Values.SelectMany(s => s.Values).Where(id => id != 0).Distinct())
			if (!await Available(id).ConfigureAwait(false)) missing.Add(id);

		var result = new Dictionary<ulong, byte[]>(materials);
		if (missing.Count == 0) return result;
		var defaults = new IasMaterialDefaults();
		var direct = new Dictionary<ulong, Dictionary<uint, ulong>>();
		var unresolved = new HashSet<ulong>();
		foreach (var parent in parents.Values.Concat(templates?.Keys ?? []).Where(p => p != 0).Distinct())
		{
			var bytes = await game.ReadAsync(new(MaterialDependencyResolver.MaterialTypeId, parent), ct, preferred).ConfigureAwait(false);
			if (bytes == null)
			{
				unresolved.Add(parent);
				continue;
			}
			var current = IasMaterialDefaults.ReadSlots(bytes);
			direct.Add(parent, current);
			if (templates != null && templates.TryGetValue(parent, out var template))
				defaults.Add(parent, template, bytes);
			else defaults.AddCurrent(parent, current);
		}

		var directOnly = new IasMaterialDefaults();
		foreach (var (id, data) in materials)
		{
			ct.ThrowIfCancellationRequested();
			var parent = parents[id];
			var rules = unresolved.Count == 0 && (parent == 0 || templates?.ContainsKey(parent) == true) ? defaults : directOnly;
			var migrated = rules.MigrateMissing(data, missing.Contains, direct.GetValueOrDefault(parent));
			var after = IasMaterialDefaults.ReadSlots(migrated);
			foreach (var (slot, old) in slots[id])
			{
				if (!missing.Contains(old)) continue;
				var replacement = after[slot];
				if (slot == MaterialLutSlot)
				{
					// A custom LUT can only be inferred from matching exported peers.
					var peers = slots.Where(p => p.Key != id && parents[p.Key] == parent &&
						p.Value.Keys.SequenceEqual(slots[id].Keys)).Select(p => p.Value[slot]).ToArray();
					if (parent == 0 || peers.Length < 2 || !provided.Contains(peers[0]) || peers.Distinct().Count() != 1)
						throw new InvalidDataException($"IAS 材质 {id:x16} 缺少 MaterialLut {old:x16}，同模板调色表候选冲突或证据不足。");
					replacement = peers[0];
					if (ReferenceEquals(data, migrated)) migrated = (byte[])data.Clone();
					var offset = 136 + slots[id].Count * sizeof(uint) + Array.IndexOf(slots[id].Keys.ToArray(), slot) * sizeof(ulong);
					BinaryPrimitives.WriteUInt64LittleEndian(migrated.AsSpan(offset), replacement);
				}
				if (replacement == old || replacement == 0 || !await Available(replacement).ConfigureAwait(false))
				{
					var reason = IasMaterialDefaults.IsAuthoredSlot(slot) ? "作者自定义槽，禁止自动替换"
						: replacement != old ? $"候选贴图 {replacement:x16} 也不存在"
						: defaults.HasConflict(slot) ? "同槽默认贴图候选冲突"
						: unresolved.Count > 0 ? $"缺少原版父材质 {unresolved.First():x16}，无法确认默认值"
						: "分包和游戏均无此贴图，未找到安全替代项";
					throw new InvalidDataException($"IAS 材质 {id:x16} 槽 {slot:x8} 缺少贴图 {old:x16}，{reason}。");
				}
				warnings?.Add($"IAS 材质 {id:x16} 槽 {slot:x8} 已恢复贴图 {old:x16} → {replacement:x16}。");
			}
			result[id] = migrated;
		}
		return result;
	}
}
