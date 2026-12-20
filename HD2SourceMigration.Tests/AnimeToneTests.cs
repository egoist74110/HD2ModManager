using System.IO.Compression;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public class AnimeToneTests
{
    [Fact]
    public void LocalColorUsesTheSameChannelsInPreviewAndBake()
    {
        var map=new IasPreviewTexture(1,1,[90,105,120,77],true);
        var color=new MaterialColor(.6f,-.1f,.8f,1.1f);
        byte[] rgba=[120,105,90,77];
        IasMaterialResolver.ApplyColor(rgba,new AnimeTone(),color);
        Assert.True(rgba[0]>120 && rgba[2]<90);
        Assert.Equal(77,rgba[3]);
        Assert.Equal(new byte[]{rgba[2],rgba[1],rgba[0],77},map.Render(new AnimeTone(1,1),color));
        Assert.Equal(map.Bgra,map.Render(new AnimeTone(1,1),MaterialColor.Neutral));
        Assert.Throws<InvalidDataException>(()=>map.Render(new AnimeTone(),new MaterialColor(float.NaN)));
        Assert.Throws<InvalidDataException>(()=>map.Render(new AnimeTone(),new MaterialColor(Tint:2)));
    }

    [Fact]
    public void HairGroupsOverrideOnlyTheirOwnBrightness()
    {
        var tone=new AnimeTone(.2f,1.3f,false);
        var hair=new HairTone(.55f,.15f,new HashSet<ulong>{1,2},new HashSet<ulong>{3});
        Assert.Equal(tone with { Brightness=.55f },hair.ForTexture(1,tone));
        Assert.Equal(tone with { Brightness=.55f },hair.ForTexture(2,tone));
        Assert.Equal(tone with { Brightness=.15f },hair.ForTexture(3,tone));
        Assert.Equal(tone,hair.ForTexture(4,tone));
        Assert.Throws<InvalidDataException>(()=>(hair with { Front=float.NaN }).ForTexture(1,tone));
    }

    [Fact]
    public void LowToneDarkensAndDesaturatesWithoutChangingAlpha()
    {
        byte[] pixels = [35,110,230,147];
        IasMaterialResolver.ApplyColor(pixels,new AnimeTone(.10f,.10f));
        Assert.InRange(pixels[2],1,100);
        Assert.InRange(pixels[2]-pixels[0],0,20);
        Assert.Equal(147,pixels[3]);
    }

    [Fact]
    public void PreviewUsesOriginalColorOnEveryAdjustmentAndPreservesAlpha()
    {
        byte[] original = [20,90,245,112];
        var map = new IasPreviewTexture(1,1,original.ToArray(),true);
        var gray = map.Render(new AnimeTone(.05f,0));
        Assert.Equal(gray[0],gray[1]);
        Assert.Equal(gray[1],gray[2]);
        Assert.Equal(112,gray[3]);
        Assert.Equal(original,map.Render(new AnimeTone(1,1)));
        Assert.Equal(original,map.Bgra);
        Assert.Equal(gray,(map with { Flat=false }).Render(new AnimeTone(.05f,0)));
    }

    [Fact]
    public void OrdinaryMaterialsRemainUntouched()
    {
        var bytes = new byte[13000];
        "DXBC"u8.CopyTo(bytes);
        var before = bytes.ToArray();
        Assert.Null(AnimeTone.Adjust(bytes,new AnimeTone()));
        Assert.Equal(before,bytes);
        Assert.Throws<InvalidDataException>(() => AnimeTone.Adjust(bytes,new AnimeTone(float.NaN)));
    }

    [Fact]
    public async Task LocalShaderSamplesRoundTrip()
    {
        if (Environment.GetEnvironmentVariable("HD2_TONE_SAMPLES") is not { } root) return;
        using var temp = new TemporaryDirectoryForTone();
        foreach (var name in new[]{"AnimeV3","AnimeMogador","AnimeLouis","AnimeKashino","AnimeTianyi"})
        {
            var dir = Path.Combine(temp.Path,name);
            ZipFile.ExtractToDirectory(Path.Combine(root,name,"IAS_MainMod.zip"),dir);
            var tocs = Directory.GetFiles(Path.Combine(dir,"Files"),"*.patch_*").Where(p=>char.IsDigit(p[^1]));
            var outfit = await AnimeTone.BindAsync(tocs,default);
            Assert.NotNull(outfit);
            outfit.ToneGameData = Environment.GetEnvironmentVariable("HD2_TONE_GAME");
            Assert.Equal(new AnimeTone(), AnimeTone.Read(outfit,default));
            if (name=="AnimeMogador")
            {
                var entry=outfit.ToneEntries.First(e=>e.TocDataSize==448);
                var toc=File.ReadAllBytes(entry.SourceFilePath);
                var slots=IasMaterialResolver.EditorSlots(toc.AsSpan((int)entry.TocDataOffset,448).ToArray())!.Value;
                var hair=new HairTone(.15f,.38f,new HashSet<ulong>{slots.Color},new HashSet<ulong>());
                var onlyHair=Assert.Single(await IasStandardConverter.WriteEditorAsync(outfit,
                    new IasModelEdit(0,0,0,[]){Tone=new AnimeTone(),Hair=hair},temp.Path,default));
                var before=File.ReadAllBytes(onlyHair.Key);
                var after=File.ReadAllBytes(onlyHair.Value);
                var differences=outfit.ToneEntries.Where(e=>e.SourceFilePath==entry.SourceFilePath &&
                    e.GpuResourceSize>0 && e.TocDataSize!=2372).Where(e=>{
                        int start=(int)e.GpuResourceOffset, size=(int)e.GpuResourceSize;
                        return !before.AsSpan(start,size).SequenceEqual(after.AsSpan(start,size));
                    });
                Assert.Equal(slots.Color,Assert.Single(differences).AssetKey.FileId);
                var colors=new HairTone(.38f,.38f,new HashSet<ulong>(),new HashSet<ulong>())
                {
                    Colors=new Dictionary<ulong,MaterialColor>{{slots.Color,new(.4f,.1f,.85f,1.05f)}}
                };
                var local=new IasModelEdit(0,0,0,[]){Tone=new AnimeTone(),Hair=colors};
                var recolored=Assert.Single(await IasStandardConverter.WriteEditorAsync(outfit,local,temp.Path,default));
                after=File.ReadAllBytes(recolored.Value);
                Assert.Equal(slots.Color,Assert.Single(differences).AssetKey.FileId);
                var backup=recolored.Key+".untinted";
                File.Copy(recolored.Key,backup);
                File.Copy(recolored.Value,recolored.Key,true);
                outfit.OriginalGpu=new Dictionary<string,string>{{recolored.Key,backup}};
                var repeat=Assert.Single(await IasStandardConverter.WriteEditorAsync(outfit,local,temp.Path,default));
                Assert.True(after.AsSpan().SequenceEqual(File.ReadAllBytes(repeat.Value)));
                var restored=Assert.Single(await IasStandardConverter.WriteEditorAsync(outfit,
                    local with { Hair=null },temp.Path,default));
                Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(restored.Value)));
                File.Copy(restored.Value,recolored.Key,true);
            }
            var changed = new AnimeTone(.26f,1.32f,false);
            var outputs = await IasStandardConverter.WriteEditorAsync(outfit,
                new IasModelEdit(0,0,0,[]) { Tone=changed },temp.Path,default);
            var file = Assert.Single(outputs);
            var original = file.Key+".before";
            File.Copy(file.Key,original);
            File.Copy(file.Value,file.Key,true);
            Assert.Equal(changed,AnimeTone.Read(outfit,default));
            var bytes = File.ReadAllBytes(file.Value);
            Assert.Equal(changed,AnimeTone.Adjust(bytes,new AnimeTone()));
            Assert.False(bytes.AsSpan().SequenceEqual(File.ReadAllBytes(original)));
            outfit.OriginalGpu = new Dictionary<string,string>{{file.Key,original}};
            if (name=="AnimeLouis")
            {
                var second = new AnimeTone(.1f,.1f);
                var adjusted = await IasStandardConverter.WriteEditorAsync(outfit,
                    new IasModelEdit(0,0,0,[]) { Tone=second },temp.Path,default);
                File.Copy(adjusted[file.Key],file.Key,true);
                Assert.Equal(second,AnimeTone.Read(outfit,default));
                var output = File.ReadAllBytes(file.Key);
                File.Copy(original,file.Key,true);
                var direct=await IasStandardConverter.WriteEditorAsync(outfit,
                    new IasModelEdit(0,0,0,[]) { Tone=second },temp.Path,default);
                Assert.True(output.AsSpan().SequenceEqual(File.ReadAllBytes(direct[file.Key])));
                File.Copy(adjusted[file.Key],file.Key,true);
                AnimeTone.Adjust(output,new AnimeTone());
                Assert.False(output.AsSpan().SequenceEqual(File.ReadAllBytes(original)));
                Assert.False(output.AsSpan().SequenceEqual(bytes));
            }
            var reset=await IasStandardConverter.WriteEditorAsync(outfit,
                new IasModelEdit(0,0,0,[]) { Tone=new AnimeTone() },temp.Path,default);
            Assert.True(File.ReadAllBytes(reset[file.Key]).AsSpan().SequenceEqual(File.ReadAllBytes(original)));
        }
    }

    private sealed class TemporaryDirectoryForTone : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;
        public void Dispose() => Directory.Delete(Path,true);
    }
}
