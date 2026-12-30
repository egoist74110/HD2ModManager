using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using HD2ModAdaptation.PatchReconstruction;

namespace HD2SourceMigration.IasConversion;

/// <summary>
/// 调色滑块显示的数值和保存数值之间的换算。lilToon 的默认值就是原图，显示成 1。
/// 旧版动漫材质的数值直接写进着色器，照原样显示。
/// </summary>
public sealed record ToneScale(double Brightness, double Saturation)
{
    private const double MinBrightness = .05, MaxBrightness = 1, MaxSaturation = 2;
    public static ToneScale Raw { get; } = new(1,1);
    public static ToneScale Relative { get; } = new(new AnimeTone().Brightness,new AnimeTone().Saturation);

    // 范围向外取整到两位小数，滑块按 0.01 吸附时能准确停在 1.00。
    public (double Min,double Max) BrightnessRange =>
        (Math.Floor(100*MinBrightness/Brightness+1e-9)/100,Math.Ceiling(100*MaxBrightness/Brightness-1e-9)/100);
    public double SaturationMax => Math.Ceiling(100*MaxSaturation/Saturation-1e-9)/100;
    public double ShowBrightness(float value) => value/Brightness;
    public double ShowSaturation(float value) => value/Saturation;
    public float ReadBrightness(double shown) => (float)Math.Clamp(shown*Brightness,MinBrightness,MaxBrightness);
    public float ReadSaturation(double shown) => (float)Math.Clamp(shown*Saturation,0,MaxSaturation);
}

public sealed record AnimeTone(float Brightness = .38f, float Saturation = 1.15f, bool AutoExposure = true)
{
    // The cel variant declares t1 and two extra interpolants before the exposure
    // test. Its three editable operands move together by 40 bytes.
    // Match its full instruction sequence through RET, excluding trailing NOP padding.
    private const int Size = 12164, Width = 2156, Chroma = 2532, Gain = 2580;
    private static readonly byte[] ProgramDigest = Convert.FromHexString(
        "7381A3304D4F13AA9AD69EBEF077F351193E27FE16EB53873DE6EFD34BD9F710");
    private static readonly byte[] CelDigest = Convert.FromHexString(
        "04E224592612F71C74B88E2DFA22C267FAABD655D5E8AC8A07A5A460ED265D9F");

    internal static void UseCelProgram(byte[] gpu)
    {
        using var stream=typeof(AnimeTone).Assembly.GetManifestResourceStream("HD2.AnimeCel")
            ?? throw new InvalidDataException("缺少分层动漫着色器。");
        var program=new byte[Size];
        stream.ReadExactly(program);
        if (stream.ReadByte()!=-1 || !SHA256.HashData(program.AsSpan(1936,2220)).AsSpan().SequenceEqual(CelDigest))
            throw new InvalidDataException("分层动漫着色器不匹配。");
        int replaced=0;
        for (int i=0;i<=gpu.Length-Size;i++)
        {
            if (gpu[i]!='D' || !gpu.AsSpan(i,4).SequenceEqual("DXBC"u8) ||
                !SHA256.HashData(gpu.AsSpan(i+1936,712)).AsSpan().SequenceEqual(ProgramDigest)) continue;
            program.CopyTo(gpu,i);
            replaced++;
            i+=Size-1;
        }
        if (replaced!=9 || Adjust(gpu,null)!=new AnimeTone())
            throw new InvalidDataException("分层动漫着色器回读失败。");
    }

    internal static bool IsPreviewResource(PatchTocEntry entry) =>
        entry.AssetKey.TypeId is MaterialDependencyResolver.MaterialTypeId or MaterialDependencyResolver.TextureTypeId;

    public static Task<IasPreviewPart?> BindAsync(IEnumerable<string> files, CancellationToken ct, IasPreviewPart? outfit = null)
        => BindPreviewAsync(files,ct,true,outfit);

    public static async Task<IasPreviewPart?> BindPreviewAsync(IEnumerable<string> files, CancellationToken ct,
        bool requireTone, IasPreviewPart? outfit = null)
    {
        var parts = new List<IasPreviewPart>();
        var materials = new List<PatchTocEntry>();
        var scanner = new PatchTocScanner();
        foreach (var file in files)
        {
            var entries = await scanner.ScanEntriesAsync(file,ct).ConfigureAwait(false);
            materials.AddRange(entries.Where(IsPreviewResource));
            var unit = entries.FirstOrDefault(e => e.AssetKey.TypeId ==
                HD2ModAdaptation.PatchReconstruction.UnitMesh.PatchUnitMeshReader.UnitTypeId);
            if (unit != null) parts.Add(new(new("",unit,entries)));
        }
        if (outfit == null && parts.Count == 0) return null;
        outfit ??= new IasPreviewPart(parts[0].Data) { Ensemble = parts, MaterialOnly = true };
        outfit.ToneEntries = materials;
        return requireTone && outfit.MaterialOnly && Read(outfit,ct) == null ? null : outfit;
    }

    public static AnimeTone? Read(IasPreviewPart outfit, CancellationToken ct) =>
        Process(outfit, null, null, null, ct);

    /// <summary>lilToon 按场景光照着色，没有自动曝光开关。</summary>
    public static bool HasExposure(IasPreviewPart outfit) => !outfit.ToneEntries.Any(e =>
        e.AssetKey.TypeId == MaterialDependencyResolver.MaterialTypeId && e.TocDataSize == LilToon.MaterialSize);

    internal static AnimeTone? Process(IasPreviewPart outfit, AnimeTone? change,
        Dictionary<string,string>? outputs, string? stage, CancellationToken ct)
    {
        AnimeTone? found = null;
        foreach (var entry in outfit.ToneEntries.Where(e => e.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId &&
            e.GpuResourceSize == LilToon.ToneSize).DistinctBy(e => (e.SourceFilePath, e.GpuResourceOffset)))
        {
            ct.ThrowIfCancellationRequested();
            var gpu = entry.SourceFilePath + ".gpu_resources";
            var record = new byte[LilToon.ToneSize];
            using (var input = File.OpenRead(gpu))
            {
                input.Position = checked((long)entry.GpuResourceOffset);
                input.ReadExactly(record);
            }
            if (LilToon.ReadTone(record) is not { Valid: true } tone) continue;
            if (found != null && found != tone) throw new InvalidDataException("渲染材质参数不一致。");
            found = tone;
            if (change == null) continue;
            if (!change.Valid) throw new InvalidDataException("渲染材质参数超出范围。");
            if (tone != new AnimeTone() && !outfit.OriginalGpu.ContainsKey(gpu))
                throw new InvalidDataException("找不到调色前的底图备份，已停止以避免重复调色。");
            if (!outputs!.TryGetValue(gpu, out var dest))
            {
                dest = Path.Combine(stage!, Guid.NewGuid().ToString("N")+".gpu_resources");
                File.Copy(gpu, dest);
                File.SetAttributes(dest, FileAttributes.Normal);
                outputs.Add(gpu, dest);
            }
            using var output = File.OpenWrite(dest);
            output.Position = checked((long)entry.GpuResourceOffset);
            output.Write(LilToon.WriteTone(change));
        }
        if (found != null) return found;
        var materials = outfit.ToneEntries
            .Where(e => e.AssetKey.TypeId == MaterialDependencyResolver.MaterialTypeId && e.GpuResourceSize >= Size)
            .DistinctBy(e => (e.SourceFilePath, e.GpuResourceOffset));
        foreach (var entry in materials)
        {
            ct.ThrowIfCancellationRequested();
            var gpu = entry.SourceFilePath + ".gpu_resources";
            using var input = File.OpenRead(gpu);
            var offset = checked((long)entry.GpuResourceOffset);
            input.Position = offset;
            if (entry.GpuResourceSize > 64*1024*1024 || entry.GpuResourceSize > input.Length-offset) continue;
            var bytes = new byte[checked((int)entry.GpuResourceSize)];
            input.ReadExactly(bytes);
            var tone = Adjust(bytes, change, out bool baked);
            if (tone == null) continue;
            if (found != null && found != tone) throw new InvalidDataException("渲染材质参数不一致。");
            found = tone;
            if (change == null) continue;
            if (baked && !outfit.OriginalGpu.ContainsKey(gpu))
                throw new InvalidDataException("找不到调色前的底图备份，已停止以避免重复调色。");
            if (!outputs!.TryGetValue(gpu, out var dest))
            {
                dest = Path.Combine(stage!, Guid.NewGuid().ToString("N")+".gpu_resources");
                File.Copy(gpu, dest);
                File.SetAttributes(dest, FileAttributes.Normal);
                outputs.Add(gpu, dest);
            }
            using var output = File.Open(dest,FileMode.Open,FileAccess.ReadWrite);
            output.Position = offset;
            output.Write(bytes);
            output.Position = offset;
            output.ReadExactly(bytes);
            if (Adjust(bytes,null) != change) throw new InvalidDataException("渲染材质回读失败。");
        }
        return found;
    }

    private bool Valid => Brightness is >= .05f and <= 1f && Saturation is >= 0 and <= 2f;

    internal static AnimeTone? Adjust(Span<byte> data, AnimeTone? change) => Adjust(data,change,out _);

    private static AnimeTone? Adjust(Span<byte> data, AnimeTone? change,out bool baked)
    {
        baked = false;
        if (change is { Valid: false }) throw new InvalidDataException("渲染材质参数超出范围。");
        AnimeTone? found = null;
        int count = 0;
        while (data.Length >= Size)
        {
            int pos = data.IndexOf("DXBC"u8);
            if (pos < 0 || data.Length-pos < Size) break;
            var blob = data.Slice(pos,Size);
            data = data[(pos+4)..];
            if (BinaryPrimitives.ReadInt32LittleEndian(blob[24..]) != Size ||
                !blob[1936..1940].SequenceEqual("SHEX"u8)) continue;
            var normalized = blob[..2648].ToArray();
            new AnimeTone().Write(normalized);
            int delta=0;
            if (!SHA256.HashData(normalized.AsSpan(1936)).AsSpan().SequenceEqual(ProgramDigest))
            {
                normalized=blob[..4156].ToArray();
                delta=40;
                new AnimeTone().Write(normalized.AsSpan(delta));
                if (!SHA256.HashData(normalized.AsSpan(1936)).AsSpan().SequenceEqual(CelDigest)) continue;
            }
            var operands=blob[delta..];
            bool marked = BinaryPrimitives.ReadSingleLittleEndian(operands[(Gain+12)..]) < 0;
            int shift = marked ? 12 : 0;
            var tone = new AnimeTone(BinaryPrimitives.ReadSingleLittleEndian(operands[(Gain+shift)..])*(marked?-1:1),
                BinaryPrimitives.ReadSingleLittleEndian(operands[(Chroma+shift)..]),operands[Width]==1);
            tone.Write(normalized.AsSpan(delta),marked);
            if (!tone.Valid || !blob[..normalized.Length].SequenceEqual(normalized) ||
                !Checksum(blob[20..]).AsSpan().SequenceEqual(blob[4..20]) || (found != null && found != tone))
                return null;
            found = tone;
            baked |= marked;
            count++;
            if (change != null)
            {
                change.Write(operands,change.Brightness != .38f || change.Saturation != 1.15f);
                Checksum(blob[20..]).CopyTo(blob[4..20]);
            }
            data = data[(Size-4)..];
        }
        return count == 9 ? found : null;
    }

    private void Write(Span<byte> blob,bool baked=false)
    {
        // A texture cannot be zero pixels wide and one pixel high. Force the fallback exposure of 1.
        BinaryPrimitives.WriteInt32LittleEndian(blob[Width..], AutoExposure ? 1 : 0);
        for (int i=0;i<12;i+=4)
        {
            BinaryPrimitives.WriteSingleLittleEndian(blob[(Chroma+i)..],baked ? 1.15f : Saturation);
            BinaryPrimitives.WriteSingleLittleEndian(blob[(Gain+i)..],baked ? .38f : Brightness);
        }
        // MAD and MUL write XYZ only. Keep editor values in the unused fourth literals.
        BinaryPrimitives.WriteSingleLittleEndian(blob[(Gain+12)..],baked ? -Brightness : 0);
        BinaryPrimitives.WriteSingleLittleEndian(blob[(Chroma+12)..],baked ? Saturation : 0);
    }

    // DXBC uses MD5 compression with a nonstandard length block (tools/build_signed_ps.py).
    private static readonly int[] Shifts = [7,12,17,22,5,9,14,20,4,11,16,23,6,10,15,21];
    private static readonly uint[] Constants = Enumerable.Range(1,64)
        .Select(i => (uint)(Math.Abs(Math.Sin(i))*4294967296d)).ToArray();

    private static byte[] Checksum(ReadOnlySpan<byte> src)
    {
        var padded = new byte[((src.Length+8)/64+1)*64];
        int end = padded.Length-64;
        int split = src.Length/64*64;
        src[..split].CopyTo(padded);
        int tail = split == end ? split+4 : split;
        src[split..].CopyTo(padded.AsSpan(tail));
        padded[tail+src.Length-split] = 128;
        BinaryPrimitives.WriteInt32LittleEndian(padded.AsSpan(end),src.Length*8);
        BinaryPrimitives.WriteInt32LittleEndian(padded.AsSpan(end+60),src.Length*2+1);
        uint[] state = [0x67452301,0xefcdab89,0x98badcfe,0x10325476];
        unchecked
        {
            for (int block=0;block<padded.Length;block+=64)
            {
                uint a=state[0], b=state[1], c=state[2], d=state[3];
                for (int i=0;i<64;i++)
                {
                    var (f,k) = i switch
                    {
                        <16 => ((b&c)|(~b&d),i),
                        <32 => ((d&b)|(~d&c),5*i+1),
                        <48 => (b^c^d,3*i+5),
                        _ => (c^(b|~d),7*i)
                    };
                    uint word = BinaryPrimitives.ReadUInt32LittleEndian(padded.AsSpan(block+4*(k%16)));
                    uint next = b+BitOperations.RotateLeft(a+f+Constants[i]+word,Shifts[i/16*4+i%4]);
                    (a,b,c,d)=(d,next,b,c);
                }
                state[0]+=a; state[1]+=b; state[2]+=c; state[3]+=d;
            }
        }
        var result = new byte[16];
        for (int i=0;i<4;i++) BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(i*4),state[i]);
        return result;
    }
}
