using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasConversion;

namespace HD2SourceMigration.IasPackaging;

internal static partial class PatchExtractor
{
	// Shader parameter MaterialLut in the SDK shader-variable table.
	internal const uint MaterialLutSlot = IasMaterialResolver.MaterialLutSlot;

	internal static async Task CheckPatchTexturesAsync(RawPatchEntry[] entries, HashSet<ulong> used,
		IGameDataPackageResolver game, List<string> warnings, CancellationToken ct)
	{
		var provided = entries.Where(e => e.TypeId == MaterialDependencyResolver.TextureTypeId)
			.Select(e => e.FileId).ToHashSet();
		var materials = entries.Where(e => e.TypeId == MaterialDependencyResolver.MaterialTypeId && used.Contains(e.FileId))
			.ToDictionary(e => e.FileId, e => e.TocData);
		var resolved = await IasMaterialResolver.ResolveAsync(materials, provided,
			IasMaterialResolver.CreateLookup(game), ct, warnings: warnings).ConfigureAwait(false);
		for (var i = 0; i < entries.Length; i++)
			if (entries[i].TypeId == MaterialDependencyResolver.MaterialTypeId && resolved.TryGetValue(entries[i].FileId, out var data))
				entries[i] = entries[i] with { TocData = data };
	}
}
