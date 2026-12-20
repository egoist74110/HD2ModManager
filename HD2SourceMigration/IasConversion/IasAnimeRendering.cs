using System.Buffers.Binary;
using System.IO.Compression;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.IasConversion;

public sealed partial class IasStandardConverter
{
    public static Task<IReadOnlyDictionary<string,string>> ApplyAnimeRenderingAsync(
        IReadOnlyList<string> files,string gameData,string stage,CancellationToken ct) =>
        IasMaterialResolver.ApplyAnimeAsync(files,IasMaterialResolver.CreateLookup(
            new GameDataPackageResolver(gameData)),stage,ct);
}

internal static partial class IasMaterialResolver
{
    // The embedded V3 container has a material header followed by its GPU program.
    // Only the private program handles and the six surface inputs are relocated.
    private sealed record AnimeProgram(byte[] Template,byte[] Gpu);
    private static readonly Lazy<AnimeProgram> Anime = new(() =>
    {
        using var resource=typeof(AnimeTone).Assembly.GetManifestResourceStream("HD2.AnimeV3")
            ?? throw new InvalidDataException("缺少内置动漫材质。");
        using var zip=new GZipStream(resource,CompressionMode.Decompress);
        var template=new byte[2372];
        zip.ReadExactly(template);
        var gpu=new byte[checked((int)Hd2MaterialAsset.Read(template).Undat2)];
        zip.ReadExactly(gpu);
        if (zip.ReadByte()!=-1 || AnimeTone.Adjust(gpu,null)!=new AnimeTone())
            throw new InvalidDataException("内置动漫材质校验失败。");
        return new(template,gpu);
    });

    // One BC7 block per neutral input (white, tangent normal, packed surface).
    private static readonly string[] SurfaceBlocks = [
        "10ffffffffff03000000000000000000","a040e0ffffff03020200000000000000","10ff03f0ffff03000000000000000000"];

    internal static async Task<IReadOnlyDictionary<string,string>> ApplyAnimeAsync(
        IReadOnlyList<string> files,GameAssetLookup game,string stage,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scanner=new PatchTocScanner();
        var reader=new PatchEntryPayloadReader();
        var output=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        bool existing=false;
        foreach (var file in files)
        {
            var entries=await scanner.ScanEntriesAsync(file,ct).ConfigureAwait(false);
            var materials=entries.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.MaterialTypeId).ToArray();
            if (materials.Length==0) continue;
            foreach (var entry in materials.Where(e=>e.TocDataSize==2372 && e.GpuResourceSize>0))
            {
                var shader=await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
                existing |= AnimeTone.Adjust(shader.GpuResourceData,null)!=null;
            }
            if (!materials.Any(e=>e.TocDataSize==1408)) continue;
            // Never merge alternative packages or replace an author's custom shader.
            if (materials.Any(e=>e.TocDataSize is not (1408 or 448) || e.GpuResourceSize!=0 || e.StreamSize!=0))
                continue;
            var textures=entries.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.TextureTypeId)
                .ToDictionary(e=>e.AssetKey.FileId);
            var data=new Dictionary<ulong,byte[]>();
            var targets=new List<PatchEntryPayload>();
            foreach (var entry in materials)
            {
                var payload=await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
                data.Add(entry.AssetKey.FileId,payload.TocData);
                if (entry.TocDataSize==448) continue;
                var slots=IasMaterialDefaults.ReadSlots(payload.TocData);
                if (Hd2MaterialAsset.Read(payload.TocData).ParentName!="advanced" ||
                    !slots.TryGetValue(AlbedoEmissive,out var albedo) || !textures.ContainsKey(albedo))
                    throw new InvalidDataException("无法确认不透明材质或独立底图，已保留原材质。");
                targets.Add(payload);
            }
            var root=targets[0].Entry.AssetKey.FileId;
            var gpu=Anime.Value.Gpu.ToArray();
            foreach (int offset in new[]{4,267432})
                BinaryPrimitives.WriteUInt32LittleEndian(gpu.AsSpan(offset),(uint)(root>>32));
            var additions=new List<PatchArchiveAdditionalEntry>();
            var ids=new ulong[SurfaceBlocks.Length];
            var provided=textures.Keys.ToHashSet();
            for (int i=0;i<ids.Length;i++)
            {
                ids[i]=Hd2AssetId.Texture($"anime_v3_{root:x16}_{i}");
                if (!provided.Add(ids[i])) throw new InvalidDataException("动漫材质贴图编号冲突。");
                var texture=new Hd2TextureAsset();
                texture.FromDds(Hd2TextureAsset.BuildDds(4,4,98,[Convert.FromHexString(SurfaceBlocks[i])]));
                additions.Add(new(new(MaterialDependencyResolver.TextureTypeId,ids[i]),texture.WriteToc(),[],texture.Pixels));
            }
            var edits=new List<PatchUnitMeshEditResult>();
            foreach (var payload in targets)
            {
                var id=payload.Entry.AssetKey.FileId;
                var mat=Hd2MaterialAsset.Read(Anime.Value.Template);
                var albedo=IasMaterialDefaults.ReadSlots(payload.TocData)[AlbedoEmissive];
                mat.TextureIds=[albedo,ids[2],ids[1],ids[0],ids[0],ids[0],..mat.TextureIds.Skip(6)];
                if (id!=root) { mat.ParentMaterialId=root; mat.Undat2=0; }
                data[id]=mat.Write();
                if (EditorSlots(data[id])?.Color!=albedo) throw new InvalidDataException("动漫底图引用不一致。");
                edits.Add(new(payload.Entry,payload,data[id],id==root ? gpu : []));
            }
            var verified=await ResolveAsync(data,provided,game,ct).ConfigureAwait(false);
            foreach (var (id,bytes) in verified)
            {
                if (!data[id].AsSpan().SequenceEqual(bytes))
                    throw new InvalidDataException("材质依赖需要迁移，保留原材质。");
                var parent=IasMaterialDefaults.ReadParent(bytes);
                if (parent!=0 && !data.ContainsKey(parent) &&
                    await game.FindAsync(new(MaterialDependencyResolver.MaterialTypeId,parent),ct).ConfigureAwait(false)==null)
                    throw new InvalidDataException("无法确认父材质。");
            }
            var written=await new PatchArchiveWriter().WriteAsync(file,Path.Combine(stage,Guid.NewGuid().ToString("N")),
                edits,additions,cancellationToken:ct).ConfigureAwait(false);
            var reopened=(await scanner.ScanEntriesAsync(written.TocFilePath,ct).ConfigureAwait(false)).ToDictionary(e=>e.AssetKey);
            if (reopened.Count!=entries.Count+additions.Count) throw new InvalidDataException("动漫补丁条目数量不一致。");
            foreach (var edit in edits)
            {
                var read=await reader.ReadPayloadAsync(reopened[edit.Entry.AssetKey],ct).ConfigureAwait(false);
                if (!read.TocData.AsSpan().SequenceEqual(edit.TocData) ||
                    !read.GpuResourceData.AsSpan().SequenceEqual(edit.GpuResourceData))
                    throw new InvalidDataException("动漫材质回读不一致。");
            }
            // The writer preserves the source stream offsets. An empty .stream is omitted.
            output.Add(file,written.TocFilePath);
            output.Add(file+".gpu_resources",written.TocFilePath+".gpu_resources");
        }
        if (output.Count==0 && !existing) throw new InvalidDataException("没有找到支持的角色材质，已保留原渲染。");
        return output;
    }
}
