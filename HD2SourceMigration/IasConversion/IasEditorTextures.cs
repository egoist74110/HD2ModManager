using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.IasConversion;

public sealed record IasPreviewTexture(int Width, int Height, byte[] Bgra, bool Flat)
{
    public ulong ColorId { get; init; }
    public bool Editable { get; init; }
    /// <summary>lilToon 直接显示底图，默认滑块数值对应原图。旧动漫材质在着色器里再乘一次亮度。</summary>
    internal bool Direct { get; init; }
    private static readonly double[] Linear = Enumerable.Range(0,256).Select(i =>
        i <= 10 ? i/3294.6 : Math.Pow((i/255d+.055)/1.055,2.4)).ToArray();
    private static readonly byte[] Srgb = Enumerable.Range(0,65536).Select(i =>
        (byte)Math.Round(255*(i<=205 ? 12.92*i/65535 : 1.055*Math.Pow(i/65535d,1/2.4)-.055))).ToArray();

    // Fixed neutral exposure. Scene lighting and post-processing are game-only.
    public byte[] Render(AnimeTone? tone, HD2SourceModel.MaterialColor? adjustment=null)
    {
        if (tone == null) return Bgra;
        var pixels = (byte[])Bgra.Clone();
        var neutral = new AnimeTone();
        double brightness = Direct ? tone.Brightness/neutral.Brightness : tone.Brightness,
            saturation = Direct ? tone.Saturation/neutral.Saturation : tone.Saturation;
        if (adjustment != null)
            IasMaterialResolver.ApplyLocalColor(pixels,adjustment,bgra:true);
        for (int i=0;i<pixels.Length;i+=4)
        {
            double b=Linear[pixels[i]], g=Linear[pixels[i+1]], r=Linear[pixels[i+2]];
            double l=.2126*r+.7152*g+.0722*b;
            byte Channel(double c) => Srgb[(int)Math.Round(65535*Math.Min(1,brightness*Math.Clamp(l+(c-l)*saturation,0,1)))];
            pixels[i]=Channel(b);
            pixels[i+1]=Channel(g);
            pixels[i+2]=Channel(r);
        }
        return pixels;
    }
}

public sealed partial class IasStandardConverter
{
    public static Task<Dictionary<ulong,IasPreviewTexture>> ReadEditorTexturesAsync(IasPreviewPart outfit,
        IasFitModel model,string? gameData,CancellationToken ct) =>
        ReadPreviewTexturesAsync(outfit,model,gameData,ct);

    public static Task<Dictionary<ulong,IasPreviewTexture>> ReadPreviewTexturesAsync(IasPreviewPart outfit,
        IasFitModel model,string? gameData,CancellationToken ct) =>
        ReadPreviewTexturesAsync(model,outfit.ToneEntries,
            string.IsNullOrWhiteSpace(gameData) ? null : IasMaterialResolver.CreateLookup(new GameDataPackageResolver(gameData)),
            ct,outfit.OriginalGpu);

    internal static Task<Dictionary<ulong,IasPreviewTexture>> ReadPreviewTexturesAsync(
        IasFitModel model, IReadOnlyList<PatchTocEntry> entries, GameAssetLookup? game, CancellationToken ct,
        IReadOnlyDictionary<string,string>? originals = null) =>
        IasMaterialResolver.ReadPreviewAsync(entries,model.Meshes.Select(m=>m.MaterialId)
            .Concat(model.Meshes.SelectMany(m=>m.PreviewSections).Select(s=>s.MaterialId)).Where(id=>id!=0).ToHashSet(),
            game,ct,originals ?? new Dictionary<string,string>());

    // Resolve before the caller releases a temporary conversion directory.
    internal static async Task<IasFitModel> WithPreviewTexturesAsync(IasFitModel model,
        IReadOnlyList<PatchTocEntry> entries, GameAssetLookup? game, CancellationToken ct)
    {
        try
        {
            var maps = await ReadPreviewTexturesAsync(model,entries,game,ct).ConfigureAwait(false);
            return model with { PreviewTextures = maps };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            System.Diagnostics.Trace.TraceWarning($"{model.Name} 底色预览失败：{ex.Message}");
            return model;
        }
    }
}

internal static partial class IasMaterialResolver
{
    private const uint AlbedoEmissive = 0xe67ac0c7, BaseColorMetal = 0x848ba63b,
        AlbedoIridescence = 0xff2c91cc, OpacityClip = 0xcbde381b;

    // Baking modifies GPU data. Only allow the original verified shader layouts.
    internal static (ulong Color,ulong? Mask)? EditorSlots(byte[] material)
    {
        if (LilToon.Color(material) is { } toon) return (toon,null);
        var slots=IasMaterialDefaults.ReadSlots(material);
        if (material.Length==2372 && slots.TryGetValue(AlbedoEmissive,out var flat))
            return (flat,null);
        if (material.Length==448 && slots.TryGetValue(BaseColorMetal,out var color) &&
            slots.TryGetValue(OpacityClip,out var mask) && mask!=0)
            return (color,mask);
        return null;
    }

    internal static (ulong Color,ulong? Mask)? PreviewSlots(byte[] material)
    {
        if (LilToon.Color(material) is { } toon) return (toon,null);
        var slots = IasMaterialDefaults.ReadSlots(material);
        // Layered materials can repeat the main albedo in a second input
        // alongside a separate iridescence layer. Do not guess between unrelated maps.
        var primary = slots.GetValueOrDefault(AlbedoEmissive);
        bool layered = primary != 0 && slots.GetValueOrDefault(0xc364cf09u) == primary;
        ulong color = 0;
        foreach (var (key,id) in slots)
        {
            if (id == 0 || key is not (AlbedoEmissive or BaseColorMetal or AlbedoIridescence)) continue;
            if (layered && key == AlbedoIridescence) continue;
            if (color != 0 && color != id) return null;
            color = id;
        }
        var mask = slots.GetValueOrDefault(OpacityClip);
        return color == 0 ? null : (color, mask == 0 || mask == color ? null : mask);
    }

    private sealed record PreviewPixels(int Width,int Height,byte[] Rgba,uint Format,int Mips);

    internal static async Task<Dictionary<ulong,IasPreviewTexture>> ReadPreviewAsync(
        IReadOnlyList<PatchTocEntry> entries, HashSet<ulong> wanted, GameAssetLookup? game, CancellationToken ct,
        IReadOnlyDictionary<string,string> originals)
    {
        ct.ThrowIfCancellationRequested();
        // A duplicate in the active set is ambiguous. Never substitute a game asset for it.
        var local = entries.GroupBy(e=>e.AssetKey).ToDictionary(g=>g.Key,g=>g.Count()==1 ? g.Single() : null);
        var materials = new Dictionary<ulong,byte[]>();
        var output = new Dictionary<ulong,IasPreviewTexture>();
        var cache = new Dictionary<(ulong Id,bool Mask),PreviewPixels?>();
        Bc7Encoder? codec = null;
        foreach (var id in wanted)
        {
            ct.ThrowIfCancellationRequested();
            if (id == 0) continue;
            try
            {
                var key = new AssetKey(MaterialDependencyResolver.MaterialTypeId,id);
                byte[]? material = null;
                if (local.TryGetValue(key,out var entry))
                {
                    if (entry is { TocDataSize: >=136 and <=1048576 }) material = Read(entry,false);
                }
                else if (game != null) material = await game.ReadAsync(key,ct).ConfigureAwait(false);
                if (material != null && PreviewSlots(material) != null) materials.Add(id,material);
            }
            catch (Exception ex) when (Unreadable(ex)) { System.Diagnostics.Trace.TraceWarning($"材质 {id:x16} 预览失败：{ex.Message}"); }
        }
        if (game != null && materials.Count != 0 && !local.Any(p=>p.Value==null))
        {
            var provided = local.Where(p=>p.Key.TypeId==MaterialDependencyResolver.TextureTypeId && p.Value!=null)
                .Select(p=>p.Key.FileId).ToHashSet();
            try
            {
                materials = await IasMaterialResolver.ResolveAsync(materials,provided,game,ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (Unreadable(ex))
            {
                // No guessed replacements after incomplete verification. Exact references
                // can still be displayed even when an unrelated LUT or normal is broken.
                System.Diagnostics.Trace.TraceWarning($"预览仅使用原始贴图引用：{ex.Message}");
            }
        }
        var requests = materials.Select(m => (m.Key,m.Value,Slots:PreviewSlots(m.Value)))
            .Where(m => m.Slots.HasValue).ToArray();
        int side = PreviewSide(requests.Length);
        var remaining = requests.GroupBy(m => m.Slots!.Value.Color).ToDictionary(g=>g.Key,g=>g.Count());
        foreach (var (id,material,request) in requests)
        {
            ct.ThrowIfCancellationRequested();
            var slots = request!.Value;
            var map = await Decode(slots.Color).ConfigureAwait(false);
            if (--remaining[slots.Color] == 0) cache.Remove((slots.Color,false));
            if (map == null) continue;
            var mask = slots.Mask is { } maskId ? await Decode(maskId,mask:true).ConfigureAwait(false) : null;
            // 只有本管理器写出的镂空材质，底图透明通道才表示不透明度。
            bool cutout = LilToon.IsCutout(material);
            var bgra = new byte[map.Rgba.Length];
            for (int y=0;y<map.Height;y++)
            for (int x=0;x<map.Width;x++)
            {
                int i=4*(y*map.Width+x);
                bgra[i]=map.Rgba[i+2];
                bgra[i+1]=map.Rgba[i+1];
                bgra[i+2]=map.Rgba[i];
                // Albedo alpha can encode metalness or emission, never assume opacity.
                bgra[i+3]=cutout ? map.Rgba[i+3] : mask is { } a ? a.Rgba[4*((y*a.Height/map.Height)*a.Width+x*a.Width/map.Width)] : (byte)255;
            }
            // Older patches have the faint fade baked into their dithered opacity mask.
            if (mask != null && !cutout) OpacityEdgeFade.CleanPreview(bgra,map.Width,map.Height,mask.Height);
            output[id]=new(map.Width,map.Height,bgra,mask==null && !cutout)
            {
                ColorId=slots.Color, Direct=LilToon.Color(material)!=null,
                Editable=map.Mips==1 && (map.Format==99 || map.Format==98 && LilToon.Color(material)!=null) && EditorSlots(material)?.Color==slots.Color &&
                    local.GetValueOrDefault(new(MaterialDependencyResolver.MaterialTypeId,id)) is { } mat &&
                    local.GetValueOrDefault(new(MaterialDependencyResolver.TextureTypeId,slots.Color)) is { } tex &&
                    mat.SourceFilePath==tex.SourceFilePath
            };
        }
        ct.ThrowIfCancellationRequested();
        return output;

        static bool Unreadable(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
            or OverflowException or System.ComponentModel.Win32Exception;

        async ValueTask<PreviewPixels?> Decode(ulong id,bool mask=false)
        {
            if (cache.TryGetValue((id,mask),out var cached)) return cached;
            ct.ThrowIfCancellationRequested();
            const uint maxGpu = 384 * 1024 * 1024;
            var key = new AssetKey(MaterialDependencyResolver.TextureTypeId,id);
            try
            {
                if (local.TryGetValue(key,out var entry))
                {
                    if (entry is { TocDataSize: Hd2TextureAsset.TocSize, GpuResourceSize: >0 and <=maxGpu, StreamSize: 0 })
                        return cache[(id,mask)]=DecodePixels(Read(entry,false),Read(entry,true),ref codec,ct,mask,mask ? Math.Min(side,512) : side);
                }
                else if (game != null && await game.ReadWithGpuAsync(key,Hd2TextureAsset.TocSize,maxGpu,ct).ConfigureAwait(false) is { } data)
                    return cache[(id,mask)]=DecodePixels(data.Toc,data.Gpu,ref codec,ct,mask,mask ? Math.Min(side,512) : side);
            }
            catch (Exception ex) when (Unreadable(ex)) { System.Diagnostics.Trace.TraceWarning($"贴图 {id:x16} 预览失败：{ex.Message}"); }
            return cache[(id,mask)]=null;
        }

        byte[] Read(PatchTocEntry entry,bool gpu)
        {
            var path=entry.SourceFilePath+(gpu?".gpu_resources":"");
            using var stream=File.OpenRead(gpu ? originals.GetValueOrDefault(path,path) : path);
            stream.Position=checked((long)(gpu?entry.GpuResourceOffset:entry.TocDataOffset));
            int size=checked((int)(gpu?entry.GpuResourceSize:entry.TocDataSize));
            if (size>stream.Length-stream.Position) throw new EndOfStreamException();
            var bytes=new byte[size];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    // Bound the retained BGRA output per preview, excluding WPF copies and decoder scratch.
    // Independent masks retain their filtering scale to avoid resolving the dither pattern.
    internal static int PreviewSide(int count)
    {
        const long pixels = 160L * 1024 * 1024 / 4;
        int limit = (int)Math.Sqrt(pixels / Math.Max(1,count));
        return limit >= 2048 ? 2048 : Math.Max(1,Math.Min(1024,limit));
    }

    private static PreviewPixels? DecodePixels(byte[] toc,byte[] gpu,ref Bc7Encoder? codec,CancellationToken ct,bool mask=false,int side=0)
    {
        bool preview = side > 0;
        if (!preview) side=512; // Preserve the separate lilToon bake path.
        var asset=Hd2TextureAsset.Read(toc);
        int w=asset.Width,h=asset.Height;
        if (asset.ArraySize!=1 || w is <1 or >8192 || h is <1 or >8192 ||
            asset.MipCount>1+System.Numerics.BitOperations.Log2((uint)Math.Max(w,h))) return null;
        // Preserve the encoded RGB bytes when texconv expands sRGB blocks.
        uint format=asset.DxgiFormat switch
        {
            70 or 71 or 72 => 71, 73 or 74 or 75 => 74, 76 or 77 or 78 => 77,
            79 or 80 => 80, 97 or 98 or 99 => 98,
            28 or 29 => 28, 87 or 91 => 87, 88 or 93 => 88, 61 => 61,
            _ => 0
        };
        if (format==0) return null;
        int offset=0,start=0,size=0,width=w,height=h;
        for (int level=0;level<Math.Max(1,asset.MipCount);level++)
        {
            int bytes=format switch
            {
                61 => w*h, 88 => w*h*4,
                _ => Hd2TextureAsset.ExpectedMipSize(w,h,format)
            };
            if (level==0 || (preview ? Math.Max(w,h)>=side : Math.Max(width,height)>side))
                (start,size,width,height)=(offset,bytes,w,h);
            offset=checked(offset+bytes);
            w=Math.Max(1,w/2);
            h=Math.Max(1,h/2);
        }
        if (offset!=gpu.Length) return null;
        ct.ThrowIfCancellationRequested();
        byte[] source;
        if (format is 28 or 87 or 88 or 61) source=gpu;
        else
        {
            codec ??= new Bc7Encoder(Bc7Encoder.Locate() ?? throw new FileNotFoundException("缺少 texconv。"));
            source=codec.DecodeToRgba(Hd2TextureAsset.BuildDds(width,height,format,[gpu[start..(start+size)]]));
            if (source.Length!=width*height*4) return null;
            start=0;
        }
        // Cache only the preview, not an entire 4K/8K image per material.
        int longest=Math.Max(side,Math.Max(width,height));
        if (!preview) longest=((longest+side-1)/side)*side;
        w=Math.Max(1,width*side/longest);
        h=Math.Max(1,height*side/longest);
        var rgba=new byte[w*h*4];
        int red=format is 87 or 88 ? 2 : 0;
        if (mask && longest>side)
        {
            ReduceOpacity(source.AsSpan(start+red),format==61 ? 1 : 4,width,height,rgba,w,h,ct);
            return new(w,h,rgba,asset.DxgiFormat,asset.MipCount);
        }
        if (longest>side && preview)
        {
            ReduceColor(source.AsSpan(start),format,width,height,rgba,w,h,ct);
            return new(w,h,rgba,asset.DxgiFormat,asset.MipCount);
        }
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            int src=start+((y*height/h)*width+x*width/w)*(format==61 ? 1 : 4), dst=4*(y*w+x);
            rgba[dst]=source[src+red];
            rgba[dst+1]=source[src+(format==61 ? 0 : 1)];
            rgba[dst+2]=source[src+(format==61 ? 0 : 2-red)];
            rgba[dst+3]=format==98 ? source[src+3] : (byte)255;
        }
        return new(w,h,rgba,asset.DxgiFormat,asset.MipCount);
    }

    // Single-mip assets need filtering too. Sample the whole footprint, including thin strokes.
    internal static void ReduceColor(ReadOnlySpan<byte> source,uint format,int width,int height,
        Span<byte> rgba,int w,int h,CancellationToken ct)
    {
        int stride=format==61 ? 1 : 4;
        int red=format is 87 or 88 ? 2 : 0;
        for (int y=0;y<h;y++)
        {
            ct.ThrowIfCancellationRequested();
            int top=y*height/h, bottom=(y+1)*height/h;
            for (int x=0;x<w;x++)
            {
                int left=x*width/w, right=(x+1)*width/w;
                int count=(right-left)*(bottom-top), dst=4*(y*w+x);
                long r=0,g=0,b=0,a=0;
                for (int row=top;row<bottom;row++)
                for (int col=left;col<right;col++)
                {
                    int i=(row*width+col)*stride;
                    r+=source[i+red];
                    g+=source[i+(stride==1 ? 0 : 1)];
                    b+=source[i+(stride==1 ? 0 : 2-red)];
                    a+=format==98 ? source[i+3] : 255;
                }
                rgba[dst]=(byte)((r+count/2)/count);
                rgba[dst+1]=(byte)((g+count/2)/count);
                rgba[dst+2]=(byte)((b+count/2)/count);
                rgba[dst+3]=(byte)((a+count/2)/count);
            }
        }
    }

    // Only the mask's red channel is consumed. Point sampling aliases dither into diagonal stripes.
    internal static void ReduceOpacity(ReadOnlySpan<byte> red,int stride,int width,int height,
        Span<byte> rgba,int w,int h,CancellationToken ct)
    {
        for (int y=0;y<h;y++)
        {
            ct.ThrowIfCancellationRequested();
            int top=y*height/h, bottom=(y+1)*height/h;
            for (int x=0;x<w;x++)
            {
                int left=x*width/w, right=(x+1)*width/w;
                int sum=0, count=(right-left)*(bottom-top);
                for (int row=top;row<bottom;row++)
                for (int col=left;col<right;col++)
                    sum+=red[(row*width+col)*stride];
                rgba[4*(y*w+x)]=(byte)((sum+count/2)/count);
            }
        }
    }
}
