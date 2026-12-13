using HD2ModAdaptation.PatchReconstruction;

namespace HD2SourceMigration.IasConversion;

public static class IasSplitMaterialMigration
{
	// Only called on private copies of split SDK exports. Keep author maps, offsets and sidecars intact.
	public static async Task<int> RepairStagedAsync(string main, IGameDataPackageResolver game, CancellationToken ct)
	{
		var scanner = new PatchTocScanner();
		var materials = new List<(string File, int Offset, byte[] Data)>();
		var textures = new HashSet<ulong>();
		var reader = new StingrayMaterialReferenceReader();
		foreach (var path in Directory.EnumerateFiles(main).Where(f => Path.GetExtension(f).StartsWith(".patch_", StringComparison.OrdinalIgnoreCase)))
		{
			var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
			foreach (var entry in scanner.ScanEntries(bytes, path))
			{
				if (entry.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId) textures.Add(entry.AssetKey.FileId);
				if (entry.AssetKey.TypeId != MaterialDependencyResolver.MaterialTypeId) continue;
				var offset = checked((int)entry.TocDataOffset);
				materials.Add((path, offset, bytes.AsSpan(offset, checked((int)entry.TocDataSize)).ToArray()));
			}
		}
		var missing = materials.SelectMany(m => reader.ReadTextureIds(m.Data)).Where(t => t != 0 && !textures.Contains(t)).ToHashSet();
		if (missing.Count == 0) return 0;
		var parents = materials.Select(m => IasMaterialDefaults.ReadParent(m.Data)).Where(p => p != 0).ToHashSet();
		var slots = new Dictionary<ulong, Dictionary<uint, ulong>>();
		foreach (var name in await game.GetPackageNamesAsync(ct).ConfigureAwait(false))
		{
			ct.ThrowIfCancellationRequested();
			if (name.Length != 16 || !name.All(Uri.IsHexDigit)) continue;
			var toc = await game.GetPackageTocAsync(name, ct).ConfigureAwait(false);
			if (toc is null) continue;
			foreach (var e in scanner.ScanEntries(toc.Data, name, toc.UsesSlimEntryOffset))
			{
				if (e.TocDataSize == 0) continue;
				var key = e.AssetKey;
				if (key.TypeId == MaterialDependencyResolver.TextureTypeId)
				{
					textures.Add(key.FileId);
					missing.Remove(key.FileId);
				}
				else if (key.TypeId == MaterialDependencyResolver.MaterialTypeId && parents.Remove(key.FileId))
				{
					var data = await game.GetPackageResourceAsync(name, e.TocDataOffset, e.TocDataSize, ct).ConfigureAwait(false);
					if (data != null) slots.Add(key.FileId, IasMaterialDefaults.ReadSlots(data));
				}
			}
			if (missing.Count == 0) return 0;
		}

		var defaults = new IasMaterialDefaults();
		int count = 0;
		foreach (var (file, offset, material) in materials)
		{
			var parent = IasMaterialDefaults.ReadParent(material);
			var fixedData = defaults.MigrateMissing(material, missing.Contains, slots.GetValueOrDefault(parent));
			foreach (var id in reader.ReadTextureIds(fixedData))
				if (id != 0 && !textures.Contains(id))
					throw new InvalidDataException($"分包材质缺少贴图 {id:x16}，无法从原版父材质 {parent:x16} 的同名槽安全恢复。");
			if (ReferenceEquals(fixedData, material)) continue;
			await using var output = File.OpenWrite(file);
			output.Position = offset;
			await output.WriteAsync(fixedData, ct).ConfigureAwait(false);
			count++;
		}
		return count;
	}
}
