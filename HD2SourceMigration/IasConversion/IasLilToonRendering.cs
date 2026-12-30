using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.IasConversion;

public sealed partial class IasStandardConverter
{
    /// <summary>把支持的角色材质换成公用 lilToon。返回要替换或新增的文件。</summary>
    public static async Task<IReadOnlyDictionary<string,string>> ApplyAnimeRenderingAsync(
        IReadOnlyList<string> files,string gameData,string stage,CancellationToken ct)
    {
        var game = new GameDataPackageResolver(gameData);
        return await IasMaterialResolver.ApplyLilToonAsync(files,game,stage,ct).ConfigureAwait(false);
    }
}

internal static partial class IasMaterialResolver
{
    private sealed record ToonFile(string Path, IReadOnlyList<PatchTocEntry> Entries, Dictionary<ulong,PatchEntryPayload> Materials);

    internal static async Task<IReadOnlyDictionary<string,string>> ApplyLilToonAsync(IReadOnlyList<string> files,
        IGameDataPackageResolver resolver,string stage,CancellationToken ct,Action<ulong,LilToonParts.Result>? report=null)
    {
        ct.ThrowIfCancellationRequested();
        var scanner = new PatchTocScanner();
        var reader = new PatchEntryPayloadReader();
        var dependencies = new StingrayMaterialReferenceReader();
        var scanned = new Dictionary<string,IReadOnlyList<PatchTocEntry>>(StringComparer.OrdinalIgnoreCase);
        var targets = new List<ToonFile>();
        var references = new Dictionary<ulong,HashSet<ulong>>(); // 材质 → 用到的贴图
        bool existing = false;
        foreach (var file in files)
        {
            var entries = scanned[file] = await scanner.ScanEntriesAsync(file,ct).ConfigureAwait(false);
            var materials = new Dictionary<ulong,PatchEntryPayload>();
            foreach (var entry in entries.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.MaterialTypeId))
                materials.Add(entry.AssetKey.FileId,await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false));
            foreach (var (id,payload) in materials)
            {
                if (!references.TryGetValue(id,out var used)) references.Add(id,used = []);
                used.UnionWith(dependencies.ReadTextureIds(payload.TocData));
            }
            existing |= materials.Values.Any(m=>LilToon.Color(m.TocData)!=null ||
                m.TocData.Length==2372 && m.GpuResourceData.Length>0 && AnimeTone.Adjust(m.GpuResourceData,null)!=null);
            if (!materials.Values.Any(m=>m.TocData.Length==1408)) continue;
            // Never merge alternative packages or replace an author's custom shader.
            if (materials.Values.Any(m=>m.TocData.Length is not (1408 or 448) || m.GpuResourceData.Length!=0 || m.StreamData.Length!=0)) continue;
            targets.Add(new(file,entries,materials));
        }
        if (targets.Count == 0)
            return existing ? new Dictionary<string,string>() : throw new InvalidDataException("没有找到支持的角色材质，已保留原渲染。");
        await LilToon.CheckGameAsync(resolver,ct).ConfigureAwait(false);

        // 同一编号的材质出现在多个文件里时无法确认哪份生效，不处理。
        var repeated = targets.SelectMany(t=>t.Materials.Keys).GroupBy(id=>id).Where(g=>g.Count()>1).Select(g=>g.Key).ToHashSet();
        var wanted = targets.SelectMany(t=>t.Materials.Keys).Where(id=>!repeated.Contains(id)).ToHashSet();
        var units = scanned.Values.SelectMany(e=>e).Where(e=>e.AssetKey.TypeId==PatchUnitMeshReader.UnitTypeId).ToArray();
        var surfaces = await LilToonParts.ReadAsync(units,scanned,wanted,ct).ConfigureAwait(false);

        var colors = new Dictionary<ulong,ulong>();
        var images = new Dictionary<ulong,LilToonParts.Image>();
        var cutouts = new Dictionary<ulong,(ulong Source,ulong Mask)>();
        var merged = new Dictionary<(string File,ulong Id),PatchArchiveAdditionalEntry?>();
        Bc7Encoder? codec = null;
        foreach (var target in targets)
        {
            var textures = target.Entries.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.TextureTypeId).ToDictionary(e=>e.AssetKey.FileId);
            var decoded = new Dictionary<ulong,LilToonParts.Image?>();
            async Task<LilToonParts.Image?> Decode(ulong id)
            {
                if (decoded.TryGetValue(id,out var known)) return known;
                if (!textures.TryGetValue(id,out var entry) || entry.StreamSize != 0 || entry.TocDataSize != Hd2TextureAsset.TocSize) return decoded[id]=null;
                var payload = await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
                return decoded[id] = DecodePixels(payload.TocData,payload.GpuResourceData,ref codec,ct) is { } p ? new(p.Width,p.Height,p.Rgba) : null;
            }
            foreach (var (id,payload) in target.Materials)
            {
                if (repeated.Contains(id)) continue;
                var slots = IasMaterialDefaults.ReadSlots(payload.TocData);
                ulong color;
                if (payload.TocData.Length == 1408)
                {
                    if (Hd2MaterialAsset.Read(payload.TocData).ParentName!="advanced" ||
                        !slots.TryGetValue(AlbedoEmissive,out color) || !textures.ContainsKey(color))
                        throw new InvalidDataException("无法确认不透明材质或独立底图，已保留原材质。");
                }
                else
                {
                    // 遮罩在模型用到的范围内全不透明时按不透明处理，否则把遮罩并进底图，用镂空版。
                    if (EditorSlots(payload.TocData) is not { Mask: { } mask } cut || !textures.ContainsKey(cut.Color)) continue;
                    color = cut.Color;
                    if (await Decode(mask).ConfigureAwait(false) is not { } alpha) continue;
                    if (LilToonParts.Opaque(surfaces.Where(s=>s.Material==id),alpha) < .99)
                    {
                        var own = LilToon.CutoutTexture(color,mask);
                        if (!merged.TryGetValue((target.Path,own),out var texture))
                            merged[(target.Path,own)] = texture = await MergeAsync(own,color,mask).ConfigureAwait(false);
                        if (texture == null) continue; // 贴图规格不支持合并，保留原生裁切。
                        cutouts.Add(id,(color,mask));
                    }
                }
                colors.Add(id,cutouts.TryGetValue(id,out var cutout) ? LilToon.CutoutTexture(cutout.Source,cutout.Mask) : color);
                if (await Decode(color).ConfigureAwait(false) is { } image) images.Add(id,image);
            }

            async Task<PatchArchiveAdditionalEntry?> MergeAsync(ulong own, ulong color, ulong mask)
            {
                if (await Full(color).ConfigureAwait(false) is not { } a || await Full(mask).ConfigureAwait(false) is not { } b) return null;
                for (int y=0;y<a.Height;y++)
                for (int x=0;x<a.Width;x++)
                    a.Rgba[4*(y*a.Width+x)+3] = b.Rgba[4*((int)((long)y*b.Height/a.Height)*b.Width+(int)((long)x*b.Width/a.Width))];
                codec ??= new Bc7Encoder(Bc7Encoder.Locate() ?? throw new FileNotFoundException("缺少 texconv。"));
                // 保持已编码的 sRGB 数值，由着色器换算。
                var dds = codec.EncodeToBc7(Hd2TextureAsset.BuildDds(a.Width,a.Height,28,[a.Rgba]),false);
                var texture = new Hd2TextureAsset();
                texture.FromDds(Hd2TextureAsset.BuildDds(a.Width,a.Height,98,[dds[Hd2TextureAsset.DdsHeaderSize..]]));
                return new(new(MaterialDependencyResolver.TextureTypeId,own),texture.WriteToc(),[],texture.Pixels);
            }

            async Task<LilToonParts.Image?> Full(ulong id)
            {
                if (!textures.TryGetValue(id,out var entry) || entry.StreamSize != 0 || entry.TocDataSize != Hd2TextureAsset.TocSize) return null;
                var payload = await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
                var asset = Hd2TextureAsset.Read(payload.TocData);
                int w = asset.Width, h = asset.Height;
                if (asset.ArraySize != 1 || asset.DxgiFormat is not (98 or 99) || w is <4 or >8192 || h is <4 or >8192 || w%4 != 0 || h%4 != 0) return null;
                int size = Hd2TextureAsset.ExpectedMipSize(w,h,98);
                if (payload.GpuResourceData.Length < size) return null;
                codec ??= new Bc7Encoder(Bc7Encoder.Locate() ?? throw new FileNotFoundException("缺少 texconv。"));
                var rgba = codec.DecodeToRgba(Hd2TextureAsset.BuildDds(w,h,98,[payload.GpuResourceData[..size]]));
                return rgba.Length == w*h*4 ? new(w,h,rgba) : null;
            }
        }
        // 底图要改成不带 sRGB 标记的格式。还有原生材质在用的底图不能动，另存一份。
        var native = references.Where(r=>!colors.ContainsKey(r.Key)).SelectMany(r=>r.Value)
            .Concat(cutouts.Values.Select(c=>c.Mask)).ToHashSet();
        var separate = new Dictionary<ulong,ulong>();
        foreach (var id in colors.Keys.Where(id=>!cutouts.ContainsKey(id) && native.Contains(colors[id])).ToArray())
            colors[id] = separate[colors[id]] = LilToon.SeparateTexture(colors[id]);
        var parts = LilToonParts.Classify(surfaces.Where(s=>colors.ContainsKey(s.Material)).ToList(),images);
        var toon = LilToon.Load();
        var game = CreateLookup(resolver);
        var layers = colors.Keys.ToDictionary(id=>id,id=>
        {
            var part = parts.GetValueOrDefault(id) ?? new(LilToonPart.Cloth,true);
            if (cutouts.ContainsKey(id)) part = part with { Outline = false };
            report?.Invoke(id,part);
            return (part.Part, Extra: part.Outline ? new[]{LilToon.Layer(id,1),LilToon.Layer(id,2)} : [LilToon.Layer(id,1)]);
        });
        var extras = layers.ToDictionary(p=>p.Key,p=>p.Value.Extra);

        var output = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        int rewritten = 0;
        foreach (var file in files)
        {
            var entries = scanned[file];
            var edits = new List<PatchUnitMeshEditResult>();
            var additions = new List<PatchArchiveAdditionalEntry>();
            if (targets.FirstOrDefault(t=>t.Path==file) is { } target)
                await AddMaterialsAsync(target).ConfigureAwait(false);
            foreach (var entry in entries.Where(e=>e.AssetKey.TypeId==PatchUnitMeshReader.UnitTypeId))
            {
                var payload = await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
                if (LilToonUnit.Rewrite(payload.TocData,payload.GpuResourceData,extras) is not { } unit) continue;
                edits.Add(new(entry,payload,unit.Toc,unit.Gpu));
                rewritten++;
            }
            if (edits.Count == 0) continue;
            var written = await new PatchArchiveWriter().WriteAsync(file,Path.Combine(stage,Guid.NewGuid().ToString("N")),
                edits,additions,cancellationToken:ct).ConfigureAwait(false);
            var reopened = (await scanner.ScanEntriesAsync(written.TocFilePath,ct).ConfigureAwait(false)).ToDictionary(e=>e.AssetKey);
            if (reopened.Count != entries.Count+additions.Count) throw new InvalidDataException("lilToon 补丁条目数量不一致。");
            foreach (var (key,toc,gpu) in edits.Select(e=>(e.Entry.AssetKey,e.TocData,e.GpuResourceData))
                .Concat(additions.Select(a=>(a.AssetKey,a.TocData,a.GpuResourceData))))
            {
                var read = await reader.ReadPayloadAsync(reopened[key],ct).ConfigureAwait(false);
                if (!read.TocData.AsSpan().SequenceEqual(toc) || !read.GpuResourceData.AsSpan().SequenceEqual(gpu))
                    throw new InvalidDataException("lilToon 材质或模型回读不一致。");
            }
            output.Add(file,written.TocFilePath);
            output.Add(file+".gpu_resources",written.TocFilePath+".gpu_resources");

            async Task AddMaterialsAsync(ToonFile source)
            {
                var provided = source.Entries.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.TextureTypeId)
                    .Select(e=>e.AssetKey.FileId).ToHashSet();
                var data = source.Materials.ToDictionary(p=>p.Key,p=>p.Value.TocData);
                var converted = source.Materials.Keys.Where(colors.ContainsKey).ToArray();
                if (converted.Length == 0) return;
                var roots = new Dictionary<(LilToonPart,int,bool),ulong>();
                foreach (var texture in toon.SharedTextures().Append(LilToon.ToneEntry(converted[0]))
                    .Concat(merged.Where(m=>m.Key.File==source.Path && m.Value!=null).Select(m=>m.Value!)))
                {
                    if (!provided.Add(texture.AssetKey.FileId)) throw new InvalidDataException("lilToon 贴图编号冲突。");
                    additions.Add(texture);
                }
                var bases = converted.Where(id=>!cutouts.ContainsKey(id)).Select(id=>colors[id]).ToHashSet();
                foreach (var entry in source.Entries.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.TextureTypeId))
                {
                    var id = entry.AssetKey.FileId;
                    bool copy = separate.TryGetValue(id,out var own) && bases.Contains(own);
                    if (!copy && !bases.Contains(id)) continue;
                    var payload = await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
                    var toc = LilToon.EncodedTexture(payload.TocData);
                    if (copy)
                    {
                        if (!provided.Add(own)) throw new InvalidDataException("lilToon 贴图编号冲突。");
                        additions.Add(new(new(MaterialDependencyResolver.TextureTypeId,own),toc,payload.StreamData,payload.GpuResourceData));
                    }
                    else edits.Add(new(entry,payload,toc,payload.GpuResourceData));
                }
                foreach (var id in converted)
                {
                    var (part,extra) = layers[id];
                    bool cutout = cutouts.ContainsKey(id);
                    for (int layer=0;layer<=extra.Length;layer++)
                    {
                        var own = layer == 0 ? id : extra[layer-1];
                        if (!roots.TryGetValue((part,layer,cutout),out var root)) roots.Add((part,layer,cutout),root=own);
                        var (toc,gpu) = toon.Material(part,layer,own,colors[id],root,cutout);
                        if (LilToon.Color(toc) != colors[id] || LilToon.IsCutout(toc) != cutout) throw new InvalidDataException("lilToon 底图引用不一致。");
                        if (layer == 0)
                        {
                            data[own] = toc;
                            edits.Add(new(source.Materials[id].Entry,source.Materials[id],toc,gpu));
                        }
                        else
                        {
                            if (!data.TryAdd(own,toc)) throw new InvalidDataException("lilToon 材质编号冲突。");
                            additions.Add(new(new(MaterialDependencyResolver.MaterialTypeId,own),toc,[],gpu));
                        }
                    }
                }
                await VerifyUnchangedAsync(data,provided,game,ct).ConfigureAwait(false);
            }
        }
        if (rewritten == 0) throw new InvalidDataException("没有找到使用这些材质的模型，已保留原渲染。");
        // 前置和角色放在一起：角色停用时前置也随之移除，不影响游戏的其他画面。
        var folder = Directory.CreateDirectory(Path.Combine(stage,Guid.NewGuid().ToString("N"))).FullName;
        var prerequisite = Path.Combine(folder,LilToon.PrerequisiteName);
        await File.WriteAllBytesAsync(prerequisite,toon.Prerequisite,ct).ConfigureAwait(false);
        output[Path.Combine(Path.GetDirectoryName(targets[0].Path)!,LilToon.PrerequisiteName)] = prerequisite;
        return output;
    }
}
