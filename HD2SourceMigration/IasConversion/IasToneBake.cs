using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record HairTone(float Front,float Back,IReadOnlySet<ulong> FrontTextures,IReadOnlySet<ulong> BackTextures)
{
    public IReadOnlyDictionary<ulong,MaterialColor> Colors { get; init; } = new Dictionary<ulong,MaterialColor>();

    public AnimeTone ForTexture(ulong id,AnimeTone tone)
    {
        float brightness=FrontTextures.Contains(id) ? Front : BackTextures.Contains(id) ? Back : tone.Brightness;
        if (brightness is not (>=.05f and <=1f)) throw new InvalidDataException("头发亮度超出范围。");
        return tone with { Brightness=brightness };
    }
}

internal static partial class IasMaterialResolver
{
    internal static async Task BakeToneAsync(IasPreviewPart outfit, AnimeTone tone,
        Dictionary<string,string> outputs, CancellationToken ct, HairTone? hair)
    {
        var game=CreateLookup(new GameDataPackageResolver(outfit.ToneGameData ??
            throw new InvalidDataException("请设置游戏目录后再调整底色。")));
        Bc7Encoder? codec=null;
        if (hair!=null && hair.FrontTextures.Overlaps(hair.BackTextures))
            throw new InvalidDataException("同一张底图不能同时分配给刘海和后发。");
        var assigned = hair?.FrontTextures.Concat(hair.BackTextures).ToHashSet() ?? [];
        if (hair != null) assigned.UnionWith(hair.Colors.Keys);
        int written=0;
        foreach (var group in outfit.ToneEntries.GroupBy(e=>e.SourceFilePath))
        {
            var gpu=group.Key+".gpu_resources";
            if (!outputs.TryGetValue(gpu,out var dest)) continue;
            var toc=await File.ReadAllBytesAsync(group.Key,ct).ConfigureAwait(false);
            byte[] Data(PatchTocEntry e)=>toc.AsSpan(checked((int)e.TocDataOffset),checked((int)e.TocDataSize)).ToArray();
            var textures=group.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.TextureTypeId)
                .ToDictionary(e=>e.AssetKey.FileId);
            var materials=group.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.MaterialTypeId && e.TocDataSize is 2372 or 448 or LilToon.MaterialSize)
                .ToDictionary(e=>e.AssetKey.FileId,Data);
            var roots=group.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.MaterialTypeId &&
                e.GpuResourceSize>0 && e.TocDataSize==2372 && materials.ContainsKey(e.AssetKey.FileId)).ToArray();
            bool toon=materials.Values.Any(m=>LilToon.Color(m)!=null);
            if (!toon && roots.Length!=1) throw new InvalidDataException("无法确认唯一渲染材质，未修改底图。");
            var root=toon ? 0 : roots[0].AssetKey.FileId;
            var verified=await ResolveAsync(materials,textures.Keys.ToHashSet(),game,ct).ConfigureAwait(false);
            var slots=verified.Where(p=>toon ? LilToon.Color(p.Value)!=null || p.Value.Length==448
                    : p.Key==root || IasMaterialDefaults.ReadParent(p.Value)==root || p.Value.Length==448)
                .Select(p=>EditorSlots(p.Value) ?? throw new InvalidDataException("不能确认底色与遮罩槽位。")).ToArray();
            var colors=slots.Select(s=>s.Color).Distinct().ToArray();
            if (slots.Any(s=>s.Mask is { } mask && colors.Contains(mask)))
                throw new InvalidDataException("底色与透明遮罩共用贴图，已取消调色。");
            using var input=File.OpenRead(outfit.OriginalGpu.GetValueOrDefault(gpu,gpu));
            using var output=File.Open(dest,FileMode.Open,FileAccess.ReadWrite);
            if (input.Length!=output.Length) throw new InvalidDataException("原始贴图备份大小不匹配。");
            foreach (var id in colors)
            {
                assigned.Remove(id);
                var localTone=hair?.ForTexture(id,tone) ?? tone;
                var adjustment=hair?.Colors.GetValueOrDefault(id);
                ct.ThrowIfCancellationRequested();
                if (!textures.TryGetValue(id,out var entry)) throw new InvalidDataException("底色引用跨包，未改动共享贴图。");
                var asset=Hd2TextureAsset.Read(Data(entry));
                int w=asset.Width,h=asset.Height;
                if (asset.DxgiFormat!=99 && !(toon && asset.DxgiFormat==98) || asset.MipCount!=1 || w is <1 or >8192 || h is <1 or >8192 ||
                    entry.GpuResourceSize!=((w+3)/4)*((h+3)/4)*16)
                    throw new InvalidDataException("当前调色仅支持单层 BC7 底图。");
                long offset=checked((long)entry.GpuResourceOffset);
                var pixels=new byte[entry.GpuResourceSize];
                input.Position=offset;
                input.ReadExactly(pixels);
                if (localTone.Brightness!=.38f || localTone.Saturation!=1.15f ||
                    adjustment != null && adjustment != MaterialColor.Neutral)
                {
                    codec??=new Bc7Encoder(Bc7Encoder.Locate() ??
                        throw new FileNotFoundException("找不到 texconv，未保存调色。"));
                    var rgba=codec.DecodeToRgba(Hd2TextureAsset.BuildDds(w,h,98,[pixels]));
                    if (rgba.Length!=w*h*4) throw new InvalidDataException("底色解码失败。");
                    ApplyColor(rgba,localTone,adjustment);
                    var encoded=codec.EncodeToBc7(Hd2TextureAsset.BuildDds(w,h,28,[rgba]),false);
                    if (encoded.Length!=Hd2TextureAsset.DdsHeaderSize+pixels.Length)
                        throw new InvalidDataException("调色后的贴图尺寸不匹配。");
                    encoded.AsSpan(Hd2TextureAsset.DdsHeaderSize).CopyTo(pixels);
                }
                output.Position=offset;
                output.Write(pixels);
                output.Position=offset;
                var check=new byte[pixels.Length];
                output.ReadExactly(check);
                if (!pixels.AsSpan().SequenceEqual(check)) throw new InvalidDataException("调色底图回读失败。");
                written++;
            }
        }
        if (written==0) throw new InvalidDataException("未找到可写入的底图。");
        if (assigned.Count>0) throw new InvalidDataException("所选底图与当前角色不符，请重新选择材质或头发分组。");
    }

    // The shared shader still applies its default gain and saturation. Precompensate in linear space.
    private static readonly double[] LinearRgb=Enumerable.Range(0,256).Select(i=>
        i<=10 ? i/3294.6 : Math.Pow((i/255d+.055)/1.055,2.4)).ToArray();
    private static readonly byte[] EncodedRgb=Enumerable.Range(0,65536).Select(i=>
        (byte)Math.Round(255*(i<=205 ? 12.92*i/65535 : 1.055*Math.Pow(i/65535d,1/2.4)-.055))).ToArray();

    internal static void ApplyLocalColor(byte[] rgba,MaterialColor adjustment,bool bgra)
    {
        if (adjustment == MaterialColor.Neutral) return;
        var gains=adjustment.Gains();
        int red=bgra ? 2 : 0, blue=2-red;
        for(int i=0;i<rgba.Length;i+=4)
        {
            double r=LinearRgb[rgba[i+red]]*gains.Red, g=LinearRgb[rgba[i+1]]*gains.Green,
                b=LinearRgb[rgba[i+blue]]*gains.Blue;
            double l=r*.2126+g*.7152+b*.0722;
            byte Channel(double c)=>EncodedRgb[(int)Math.Round(65535*Math.Clamp(l+(c-l)*adjustment.Saturation,0,1))];
            rgba[i+red]=Channel(r);
            rgba[i+1]=Channel(g);
            rgba[i+blue]=Channel(b);
        }
    }

    internal static void ApplyColor(byte[] rgba,AnimeTone tone,MaterialColor? adjustment=null)
    {
        if (adjustment!=null) ApplyLocalColor(rgba,adjustment,bgra:false);
        if (tone.Brightness==.38f && tone.Saturation==1.15f) return;
        double scale=tone.Brightness/.38f, saturation=tone.Saturation/1.15f;
        for(int i=0;i<rgba.Length;i+=4)
        {
            double r=LinearRgb[rgba[i]],g=LinearRgb[rgba[i+1]],b=LinearRgb[rgba[i+2]];
            double l=r*.2126+g*.7152+b*.0722;
            byte Channel(double c)=>EncodedRgb[(int)Math.Round(65535*Math.Clamp((l+(c-l)*saturation)*scale,0,1))];
            rgba[i]=Channel(r);
            rgba[i+1]=Channel(g);
            rgba[i+2]=Channel(b);
        }
    }
}
