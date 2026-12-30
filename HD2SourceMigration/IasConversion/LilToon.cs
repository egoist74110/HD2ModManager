using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.IasConversion;

internal enum LilToonPart { Skin, Face, Hair, Cloth }

/// <summary>
/// 内置的公用 lilToon 着色器：四种部位各有主体、前置通道和描边三层。
/// 镂空版参数相同，按底图透明通道裁切，没有描边。
/// 由天才材质工坊（AGPL-3.0）和 lilToon（MIT）编译，来源、参数和编译方法见 LilToon/README.md。
/// </summary>
internal sealed class LilToon
{
    internal const int MaterialSize = 2028;
    internal const uint BaseMap = 0x8172b593, OutlineMap = 0x98be94f5;
    private const uint Neutral = 0xe67ac0c7, Dither = 0x415769fd;
    private const ulong TemplateBase = 0x1f7bc2fa;
    private static readonly string[] Layers = ["main", "FA", "outline"];

    internal sealed record Resource(byte[] Toc, byte[] Gpu);
    private readonly Dictionary<string,Resource> resources;
    private LilToon(Dictionary<string,Resource> items) => resources = items;

    // 展开后约 85 MB，用完即释放，不常驻。
    internal static LilToon Load()
    {
        using var packed = typeof(LilToon).Assembly.GetManifestResourceStream("HD2.LilToon")
            ?? throw new InvalidDataException("缺少内置 lilToon 着色器。");
        using var source = new BrotliStream(packed,CompressionMode.Decompress);
        using var reader = new BinaryReader(source);
        var names = Enumerable.Range(0,reader.ReadInt32()).Select(_ =>
            (Name: Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadByte())), Toc: reader.ReadInt32(), Gpu: reader.ReadInt32())).ToArray();
        var items = new Dictionary<string,Resource>();
        foreach (var (name,toc,gpu) in names)
        {
            var item = new Resource(new byte[toc],new byte[gpu]);
            source.ReadExactly(item.Toc);
            source.ReadExactly(item.Gpu);
            items.Add(name,item);
        }
        return new(items);
    }

    internal static ulong Layer(ulong material, int layer) => Hd2AssetId.Material($"liltoon/{material:x16}/{Layers[layer]}");
    private static ulong Shared(string name) => Hd2AssetId.Texture($"liltoon_v1_{name}");
    private static readonly ulong NeutralId = Shared("alb"), CutoutId = Shared("alb_cutout");

    /// <summary>只认本管理器写出的材质。别的工坊成品贴图行序不同，不能按同一方式预览或调色。</summary>
    internal static ulong? Color(byte[] material)
    {
        if (material.Length != MaterialSize) return null;
        var slots = IasMaterialDefaults.ReadSlots(material);
        if (slots.GetValueOrDefault(Neutral) is var mark && mark != NeutralId && mark != CutoutId) return null;
        return slots.TryGetValue(BaseMap,out var id) || slots.TryGetValue(OutlineMap,out id) ? id : null;
    }

    /// <summary>镂空版的底图带真实透明通道，用另一份内容相同的中性图编号标记。</summary>
    internal static bool IsCutout(byte[] material) => Color(material) != null &&
        IasMaterialDefaults.ReadSlots(material).GetValueOrDefault(Neutral) == CutoutId;

    internal static ulong CutoutTexture(ulong color, ulong mask) => Hd2AssetId.Texture($"liltoon_cutout_{color:x16}_{mask:x16}");

    /// <summary>
    /// 着色器自己把底图从 sRGB 换算成线性。实机证明这里的 sRGB 贴图标记不会让显卡换算，
    /// 底图统一写成不带标记的格式，避免两边都不换算或重复换算。像素不变。
    /// </summary>
    internal static uint EncodedFormat(uint format) => format switch
    {
        29 => 28, 72 => 71, 75 => 74, 78 => 77, 91 => 87, 93 => 88, 99 => 98, _ => format
    };

    internal static byte[] EncodedTexture(byte[] toc)
    {
        var texture = Hd2TextureAsset.Read(toc);
        BinaryPrimitives.WriteUInt32LittleEndian(texture.DdsHeader.AsSpan(128),EncodedFormat(texture.DxgiFormat));
        return texture.WriteToc();
    }

    internal static ulong SeparateTexture(ulong color) => Hd2AssetId.Texture($"liltoon_base_{color:x16}");

    internal (byte[] Toc, byte[] Gpu) Material(LilToonPart part, int layer, ulong id, ulong color, ulong root, bool cutout = false)
    {
        var source = resources[$"{part.ToString().ToLowerInvariant()}_{(cutout ? "cutout_" : "")}{Layers[layer]}"];
        var asset = Hd2MaterialAsset.Read(source.Toc);
        if (asset.Undat2 != (ulong)source.Gpu.Length || asset.ParentMaterialId != 0)
            throw new InvalidDataException("内置 lilToon 着色器校验失败。");
        asset.TextureIds = asset.TextureIds.Select(texture => texture switch
        {
            TemplateBase => color,
            0x3b04d81890e0a192 => Shared("atlas"),
            0xf172be78cafcbd6c => Shared("zero"),
            0x1c0ef99bcb15e70d => cutout ? CutoutId : NeutralId,
            0x2519a3bf9fe2024b => Shared("nar"),
            0x1ecf521b3d81cfa2 => Shared("tg"),
            0xcdc150e1a5822c8b => Shared("dither"),
            _ => throw new InvalidDataException("内置 lilToon 着色器校验失败。")
        }).ToArray();
        // 同一部位、同一层共用第一份程序，其余材质指向它。旧动漫渲染已用同样的方式。
        if (id != root)
        {
            asset.ParentMaterialId = root;
            asset.Undat2 = 0;
            return (asset.Write(),[]);
        }
        var gpu = source.Gpu.ToArray();
        var handle = gpu[4..8];
        int found = 0;
        for (int at = 0; at <= gpu.Length-4;)
        {
            int next = gpu.AsSpan(at).IndexOf(handle);
            if (next < 0) break;
            BinaryPrimitives.WriteUInt32LittleEndian(gpu.AsSpan(at+next),(uint)(id>>32));
            at += next+4;
            found++;
        }
        if (found != 2) throw new InvalidDataException("内置 lilToon 着色器校验失败。");
        return (asset.Write(),gpu);
    }

    internal IEnumerable<PatchArchiveAdditionalEntry> SharedTextures()
    {
        foreach (var name in new[]{"atlas","zero","alb","alb_cutout","nar","tg"})
        {
            var item = resources[name.Replace("_cutout","")];
            var texture = new Hd2TextureAsset();
            texture.FromDds([.. item.Toc, .. item.Gpu]);
            yield return new(new(MaterialDependencyResolver.TextureTypeId,Shared(name)),texture.WriteToc(),[],texture.Pixels);
        }
        yield return new(new(MaterialDependencyResolver.TextureTypeId,Shared("dither")),resources["dither"].Toc,[],resources["dither"].Gpu);
    }

    // ── 渲染前置 ──────────────────────────────────────────────

    internal const string PrerequisiteName = "ee6b1ba7e22d71ed.patch_0";
    internal static readonly AssetKey Configuration = new(0x27862fe24795319c,0xee6b1ba7e22d71ed);
    // 前置是在这份原版配置上只增加绘制通道得到的。游戏改了配置就不能再用它覆盖。
    private static readonly byte[] Baseline = Convert.FromHexString(
        "589E1F95C498EEBA8B45DEE8D5E85AE09718A5F620D438DA1BE1A23DAFF5F79D");
    internal byte[] Prerequisite => resources["prerequisite"].Toc;

    internal static async Task CheckGameAsync(IGameDataPackageResolver game, CancellationToken ct)
    {
        var lookup = new GameAssetLookup(game,new HashSet<ulong>{Configuration.TypeId});
        var stock = await lookup.ReadAsync(Configuration,ct,[Configuration.FileId.ToString("x16")]).ConfigureAwait(false)
            ?? throw new InvalidDataException("找不到游戏的渲染配置，已保留原渲染。");
        if (!SHA256.HashData(stock).AsSpan().SequenceEqual(Baseline))
            throw new InvalidDataException("游戏更新后渲染配置有变化，内置的 lilToon 前置还不兼容，已保留原渲染。");
    }

    // ── 调色记录 ──────────────────────────────────────────────
    // 编译好的着色器不能改参数，调色直接作用在底图上。滑块数值存进一张不被引用的 4×4 贴图，重新打开时读回。

    private static ReadOnlySpan<byte> ToneMagic => "HTN1"u8;
    internal const int ToneSize = 16;

    internal static PatchArchiveAdditionalEntry ToneEntry(ulong root)
    {
        var texture = new Hd2TextureAsset();
        texture.FromDds(Hd2TextureAsset.BuildDds(4,4,98,[WriteTone(new AnimeTone())]));
        return new(new(MaterialDependencyResolver.TextureTypeId,Hd2AssetId.Texture($"liltoon_tone_{root:x16}")),
            texture.WriteToc(),[],texture.Pixels);
    }

    internal static byte[] WriteTone(AnimeTone tone)
    {
        var data = new byte[ToneSize];
        ToneMagic.CopyTo(data);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(4),tone.Brightness);
        BinaryPrimitives.WriteSingleLittleEndian(data.AsSpan(8),tone.Saturation);
        return data;
    }

    internal static AnimeTone? ReadTone(ReadOnlySpan<byte> data) =>
        data.Length == ToneSize && data[..4].SequenceEqual(ToneMagic) && BinaryPrimitives.ReadInt32LittleEndian(data[12..]) == 0
            ? new(BinaryPrimitives.ReadSingleLittleEndian(data[4..]),BinaryPrimitives.ReadSingleLittleEndian(data[8..])) : null;
}
