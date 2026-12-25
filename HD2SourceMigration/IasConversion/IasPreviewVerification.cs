using HD2ModAdaptation.PatchReconstruction;

namespace HD2SourceMigration.IasConversion;

public sealed partial class IasStandardConverter
{
    public static IReadOnlyList<(int Slot, float Weight)> ReadPreviewWeights(IasFitMesh mesh, int vertex)
        => mesh.SkinData?.Weights[vertex] ?? [];

    // Check an already selected, active group without migrating or repairing the product.
    public static async Task VerifyPublishedMaterialsAsync(IReadOnlyList<PatchTocEntry> entries,
        string gameData, CancellationToken ct)
    {
        var game = IasMaterialResolver.CreateLookup(new GameDataPackageResolver(gameData));
        var reader = new PatchEntryPayloadReader();
        var materials = new Dictionary<ulong,byte[]>();
        var textures = new HashSet<ulong>();
        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.AssetKey.TypeId == MaterialDependencyResolver.MaterialTypeId)
                materials.Add(entry.AssetKey.FileId,(await reader.ReadPayloadAsync(entry,ct)).TocData);
            if (entry.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId)
            {
                var data = await reader.ReadPayloadAsync(entry,ct);
                if (data.GpuResourceData.Length == 0 && data.StreamData.Length == 0)
                    throw new InvalidDataException($"Empty texture {entry.AssetKey.FileId:x16}");
                textures.Add(entry.AssetKey.FileId);
            }
        }
        await IasMaterialResolver.VerifyUnchangedAsync(materials,textures,game,ct).ConfigureAwait(false);
    }
}

internal static partial class IasMaterialResolver
{
    internal static async Task VerifyUnchangedAsync(IReadOnlyDictionary<ulong,byte[]> materials,
        IReadOnlySet<ulong> textures, GameAssetLookup game, CancellationToken ct)
    {
        var resolved = await ResolveAsync(materials,textures,game,ct).ConfigureAwait(false);
        foreach (var (id,bytes) in materials)
        {
            if (!resolved[id].AsSpan().SequenceEqual(bytes))
                throw new InvalidDataException("材质依赖需要迁移，保留原材质。");
            var parent = IasMaterialDefaults.ReadParent(bytes);
            if (parent!=0 && !materials.ContainsKey(parent) &&
                await game.FindAsync(new(MaterialDependencyResolver.MaterialTypeId,parent),ct)==null)
                throw new InvalidDataException("无法确认父材质。");
        }
    }
}
