using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasConversion;

namespace HD2SourceMigration.IasPackaging;

internal static partial class PatchExtractor
{
	// Shader parameter MaterialLut in the SDK shader-variable table.
	internal const uint MaterialLutSlot = 0x7e662968;

	internal static async Task CheckPatchTexturesAsync(RawPatchEntry[] entries, HashSet<ulong> used,
		IGameDataPackageResolver game, List<string> warnings, CancellationToken ct)
	{
		var provided = entries.Where(e => e.TypeId == MaterialDependencyResolver.TextureTypeId)
			.Select(e => e.FileId).ToHashSet();
		var materials = entries.Select((entry, index) => (entry, index))
			.Where(p => p.entry.TypeId == MaterialDependencyResolver.MaterialTypeId && used.Contains(p.entry.FileId))
			.Select(p => (p.entry, p.index, Parent: IasMaterialDefaults.ReadParent(p.entry.TocData),
				Slots: IasMaterialDefaults.ReadSlots(p.entry.TocData))).ToArray();
		var missing = materials.SelectMany(m => m.Slots.Values).Where(id => id != 0 && !provided.Contains(id)).ToHashSet();
		if (missing.Count == 0) return;

		// A game-owned texture must never be mistaken for a broken mod reference.
		// Scan each base TOC at most once, without loading GPU payloads or installed patches.
		var scanner = new PatchTocScanner();
		var archives = await game.GetPackageNamesAsync(ct).ConfigureAwait(false);
		foreach (var name in archives)
		{
			ct.ThrowIfCancellationRequested();
			if (name.Length != 16 || !name.All(Uri.IsHexDigit)) continue;
			var toc = await game.GetPackageTocAsync(name, ct).ConfigureAwait(false);
			if (toc is null) continue;
			foreach (var item in scanner.ScanEntries(toc.Data, name, toc.UsesSlimEntryOffset))
				if (item.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId)
					missing.Remove(item.AssetKey.FileId);
			if (missing.Count == 0) return;
		}

		foreach (var m in materials)
		foreach (var (key, id) in m.Slots.Where(p => missing.Contains(p.Value)))
		{
			var peers = materials.Where(other => other.Parent == m.Parent &&
				other.Slots.Keys.SequenceEqual(m.Slots.Keys) && other.entry.FileId != m.entry.FileId)
				.Select(other => other.Slots[key]).ToArray();
			if (key != MaterialLutSlot || m.Parent == 0 || peers.Length < 2 ||
				!provided.Contains(peers[0]) || peers.Distinct().Count() != 1)
				throw new InvalidDataException($"IAS 材质 {m.entry.FileId:x16} 的贴图槽 {key:x8} 缺少 {id:x16}，请补齐配套材质包。");

			var copy = (byte[])m.entry.TocData.Clone();
			var offset = 136 + m.Slots.Count * sizeof(uint) + Array.IndexOf(m.Slots.Keys.ToArray(), key) * sizeof(ulong);
			if (BinaryPrimitives.ReadUInt64LittleEndian(copy.AsSpan(offset)) != id)
				throw new InvalidDataException("IAS 材质贴图表与读取结果不一致。");
			BinaryPrimitives.WriteUInt64LittleEndian(copy.AsSpan(offset), peers[0]);
			entries[m.index] = m.entry with { TocData = copy };
			warnings.Add($"IAS 材质 {m.entry.FileId:x16} 缺少 MaterialLut {id:x16}，已使用同模板的 {peers.Length} 份材质共用的调色表 {peers[0]:x16}。");
		}
	}
}
