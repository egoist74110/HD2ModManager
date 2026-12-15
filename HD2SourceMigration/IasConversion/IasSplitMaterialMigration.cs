using HD2ModAdaptation.PatchReconstruction;

namespace HD2SourceMigration.IasConversion;

public static class IasSplitMaterialMigration
{
	// Only called on private copies of split SDK exports. Keep author maps, offsets and sidecars intact.
	public static async Task<int> RepairStagedAsync(string main, IGameDataPackageResolver game, CancellationToken ct,
		IReadOnlyDictionary<ulong, byte[]>? templates = null, List<string>? diagnostics = null)
	{
		var scanner = new PatchTocScanner();
		var materials = new List<(ulong Id, string File, int Offset, byte[] Data)>();
		var textures = new HashSet<ulong>();
		foreach (var path in Directory.EnumerateFiles(main).Where(f => Path.GetExtension(f).StartsWith(".patch_", StringComparison.OrdinalIgnoreCase)))
		{
			var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
			foreach (var entry in scanner.ScanEntries(bytes, path))
			{
				if (entry.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId) textures.Add(entry.AssetKey.FileId);
				if (entry.AssetKey.TypeId != MaterialDependencyResolver.MaterialTypeId) continue;
				var offset = checked((int)entry.TocDataOffset);
				materials.Add((entry.AssetKey.FileId, path, offset, bytes.AsSpan(offset, checked((int)entry.TocDataSize)).ToArray()));
			}
		}
		var resolved = await IasMaterialResolver.ResolveAsync(materials.ToDictionary(m => m.Id, m => m.Data),
			textures, IasMaterialResolver.CreateLookup(game), ct, templates, warnings: diagnostics).ConfigureAwait(false);
		int count = 0;
		foreach (var (id, file, offset, material) in materials)
		{
			var fixedData = resolved[id];
			if (ReferenceEquals(fixedData, material)) continue;
			await using var output = File.OpenWrite(file);
			output.Position = offset;
			await output.WriteAsync(fixedData, ct).ConfigureAwait(false);
			count++;
		}
		return count;
	}
}
