using System.IO.Compression;
using System.Text.RegularExpressions;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class LilToonTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Fact]
    public void BundledShadersBindTheirOwnMaterialAndColor()
    {
        var toon = LilToon.Load();
        foreach (var part in Enum.GetValues<LilToonPart>())
        for (int layer=0;layer<3;layer++)
        {
            const ulong own = 0x1122334455667788, color = 0x99aabbccddeeff01;
            var (toc,gpu) = toon.Material(part,layer,own,color,own);
            Assert.Equal(color,LilToon.Color(toc));
            Assert.Equal((ulong)gpu.Length,Hd2MaterialAsset.Read(toc).Undat2);
            Assert.Equal(new byte[]{0x44,0x33,0x22,0x11},gpu[4..8]);
            var (shared,empty) = toon.Material(part,layer,own+1,color,own);
            Assert.Empty(empty);
            Assert.Equal(own,Hd2MaterialAsset.Read(shared).ParentMaterialId);
            Assert.Equal(color,LilToon.Color(shared));
        }
        foreach (var part in Enum.GetValues<LilToonPart>())
        for (int layer=0;layer<2;layer++)
        {
            var (toc,gpu) = toon.Material(part,layer,3,4,3,cutout: true);
            Assert.Equal(4ul,LilToon.Color(toc));
            Assert.True(LilToon.IsCutout(toc));
            Assert.NotEqual(toon.Material(part,layer,3,4,3).Gpu,gpu);
            Assert.False(LilToon.IsCutout(toon.Material(part,layer,3,4,3).Toc));
        }
        Assert.Null(LilToon.Color(new byte[448]));
        Assert.False(LilToon.IsCutout(new byte[448]));
        Assert.Equal(7,toon.SharedTextures().Select(t=>t.AssetKey).Distinct().Count());
        Assert.NotEmpty(toon.Prerequisite);
    }

    [Fact]
    public void BaseMapsLoseOnlyTheSrgbFlag()
    {
        var texture = new Hd2TextureAsset();
        texture.FromDds(Hd2TextureAsset.BuildDds(4,4,99,[new byte[16]]));
        var before = texture.WriteToc();
        var after = LilToon.EncodedTexture(before);
        Assert.Equal(98u,Hd2TextureAsset.Read(after).DxgiFormat);
        Assert.Single(before.Zip(after),p=>p.First!=p.Second);
        Assert.Equal(after,LilToon.EncodedTexture(after));
        Assert.Equal(71u,LilToon.EncodedFormat(72));
    }

    [Fact]
    public void RepeatedSlotsAreAllowedOnlyWhenTheyAgree()
    {
        var same = LilToonUnit.Bindings([new(1,10),new(2,20),new(1,10)],out bool ambiguous);
        Assert.False(ambiguous);
        Assert.Equal(2,same.Count);
        LilToonUnit.Bindings([new(1,10),new(1,11)],out ambiguous);
        Assert.True(ambiguous);
    }

    [Fact]
    public void ToneRecordRoundTripsAndRejectsOrdinaryPixels()
    {
        var tone = new AnimeTone(.2f,1.4f);
        Assert.Equal(tone,LilToon.ReadTone(LilToon.WriteTone(tone)));
        Assert.Null(LilToon.ReadTone(new byte[16]));
        var texture = new IasPreviewTexture(1,1,[90,105,120,77],true) { Direct = true };
        // 默认滑块显示原图，不再额外压暗。
        Assert.All(texture.Render(new AnimeTone()).Zip(texture.Bgra),p=>Assert.InRange(p.First-p.Second,-1,1));
    }

    [Fact]
    public void SlidersShowTheOriginalImageAsOne()
    {
        var scale = ToneScale.Relative;
        var neutral = new AnimeTone();
        Assert.Equal((1d,1d),(scale.ShowBrightness(neutral.Brightness),scale.ShowSaturation(neutral.Saturation)));
        var (min,max) = scale.BrightnessRange;
        foreach (var view in new[]{scale,ToneScale.Raw})
        foreach (float value in new[]{.05f,.38f,.5f,.77f,1f})
        {
            // 只打开不改动时，保存值必须原样返回。
            Assert.Equal(value,view.ReadBrightness(view.ShowBrightness(value)));
            Assert.Equal(value*2,view.ReadSaturation(view.ShowSaturation(value*2)));
            Assert.InRange(view.ShowBrightness(value),view.BrightnessRange.Min,view.BrightnessRange.Max);
            Assert.InRange(view.ShowSaturation(value*2),0,view.SaturationMax);
        }
        // 滑块从最小值起每 0.01 一格，吸附到 1.00 时等于默认值。
        Assert.Equal(neutral.Brightness,scale.ReadBrightness(min+Math.Round((1-min)/.01)*.01));
        Assert.Equal((.05f,1f),(scale.ReadBrightness(min),scale.ReadBrightness(max)));
        Assert.Equal((.05,1d,2d),(ToneScale.Raw.BrightnessRange.Min,ToneScale.Raw.BrightnessRange.Max,ToneScale.Raw.SaturationMax));
    }

    private static LilToonParts.Surface Patch(ulong id, double x, double y, double z, double size, float head) =>
        new(id,[new(x-size,y,z-size),new(x+size,y,z-size),new(x+size,y,z+size),new(x-size,y,z+size)],[0,1,2,0,2,3],
            [(0,0),(1,0),(1,1),(0,1)],[head,head,head,head],[y,y,y,y]);

    private static LilToonParts.Image Fill(byte r, byte g, byte b, byte a = 255) =>
        new(8,8,Enumerable.Range(0,64).SelectMany(_=>new[]{r,g,b,a}).ToArray());

    [Fact]
    public void PartsFollowBonesPositionAndColor()
    {
        var surfaces = new[]
        {
            Patch(1,0,.1,1.6,.08,1), Patch(2,.02,.105,1.62,.01,1), Patch(3,0,-.1,1.6,.2,1),
            Patch(4,0,.1,1.2,.2,0), Patch(5,0,.12,1.1,.2,0), Patch(6,0,-.1,1.4,.3,1)
        };
        var images = new Dictionary<ulong,LilToonParts.Image>
        {
            [1]=Fill(250,215,205), [2]=Fill(90,60,60), [3]=Fill(160,170,200), [4]=Fill(245,205,195),
            [5]=Fill(40,50,90), [6]=Fill(230,205,150) // 金发
        };
        var parts = LilToonParts.Classify(surfaces,images);
        Assert.Equal((LilToonPart.Face,true),(parts[1].Part,parts[1].Outline));
        Assert.Equal((LilToonPart.Face,false),(parts[2].Part,parts[2].Outline));
        Assert.Equal(LilToonPart.Hair,parts[3].Part);
        Assert.Equal(LilToonPart.Skin,parts[4].Part);
        Assert.Equal(LilToonPart.Cloth,parts[5].Part);
        Assert.Equal(LilToonPart.Hair,parts[6].Part);
        // 找不到脸时不猜皮肤。
        var masked = LilToonParts.Classify([surfaces[3],surfaces[4]],images);
        Assert.All(masked.Values,p=>Assert.Equal(LilToonPart.Cloth,p.Part));
    }

    [Fact]
    public void CutoutOnlyCountsPixelsTheModelUses()
    {
        var mask = Fill(255,255,255);
        for (int y=0;y<8;y++) for (int x=4;x<8;x++) mask.Rgba[4*(y*8+x)] = 0; // 游戏的遮罩存在红色通道
        var half = Patch(1,0,0,0,1,0) with { Uv=[(0,0),(.45f,0),(.45f,1),(0,1)] };
        Assert.Equal(1,LilToonParts.Opaque([half],mask));
        Assert.InRange(LilToonParts.Opaque([Patch(1,0,0,0,1,0)],mask),.4,.6);
    }

    [Fact]
    public async Task ConvertedProductsStayEditable()
    {
        if (Environment.GetEnvironmentVariable("HD2_LILTOON_ARCHIVES") is not { } archives) return;
        var game = Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        foreach (var archive in archives.Split(';'))
        {
            var work = Directory.CreateTempSubdirectory("liltoon-");
            try
            {
                var root = Path.Combine(work.FullName,"in");
                ZipFile.ExtractToDirectory(archive,root);
                var files = Directory.GetFiles(root,"*",SearchOption.AllDirectories).Where(f=>Regex.IsMatch(f,@"\.patch_\d+$")).ToList();
                async Task<(IasPreviewPart Outfit,IasFitModel Model)> Open()
                {
                    var outfit = (await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
                    await AnimeTone.BindAsync(files,default,outfit);
                    return (outfit,await IasStandardConverter.ReadEditorModelAsync(outfit,default));
                }
                var plain = await Open();
                var before = await IasStandardConverter.ReadPreviewTexturesAsync(plain.Outfit,plain.Model,game,default);
                var changes = await IasStandardConverter.ApplyAnimeRenderingAsync(files,game,Path.Combine(work.FullName,"stage"),default);
                foreach (var (target,path) in changes) File.Copy(path,target,true);
                Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(files[0])!,LilToon.PrerequisiteName)));
                foreach (var file in files)
                {
                    var entries = (await new PatchTocScanner().ScanEntriesAsync(file,default)).ToDictionary(e=>e.AssetKey);
                    foreach (var entry in entries.Values.Where(e=>e.AssetKey.TypeId==MaterialDependencyResolver.MaterialTypeId))
                    {
                        var material = await new PatchEntryPayloadReader().ReadPayloadAsync(entry,default);
                        if (LilToon.Color(material.TocData) is not { } color) continue;
                        var map = await new PatchEntryPayloadReader().ReadPayloadAsync(entries[new(MaterialDependencyResolver.TextureTypeId,color)],default);
                        var format = Hd2TextureAsset.Read(map.TocData).DxgiFormat;
                        Assert.Equal(LilToon.EncodedFormat(format),format);
                    }
                }
                files.Add(changes.Keys.Single(f=>Path.GetFileName(f)==LilToon.PrerequisiteName));
                Assert.Empty(await IasStandardConverter.ApplyAnimeRenderingAsync(files,game,Path.Combine(work.FullName,"again"),default));

                // 叠加层不能变成多余的可选部件。
                var toon = await Open();
                Assert.Equal(plain.Model.Meshes.Count,toon.Model.Meshes.Count);
                foreach (var (a,b) in plain.Model.Meshes.Zip(toon.Model.Meshes))
                {
                    Assert.Equal(a.Points,b.Points);
                    Assert.Equal(a.Faces,b.Faces);
                }
                // 镂空材质并入底图后，预览的透明形状不变，并且可以和其他底图一样调色。
                var after = await IasStandardConverter.ReadPreviewTexturesAsync(toon.Outfit,toon.Model,game,default);
                Assert.Equal(before.Keys.Order(),after.Keys.Order());
                int cutouts = 0;
                foreach (var (id,map) in after.Where(p=>p.Value.Direct && !p.Value.Flat))
                {
                    var source = before[id];
                    Assert.False(source.Flat);
                    Assert.Equal((source.Width,source.Height),(map.Width,map.Height));
                    int moved = Enumerable.Range(0,map.Bgra.Length/4).Count(i=>Math.Abs(source.Bgra[4*i+3]-map.Bgra[4*i+3])>24);
                    Assert.True(moved <= map.Bgra.Length/4/100,$"{id:x16} 透明形状改变 {moved}");
                    cutouts++;
                }
                Assert.DoesNotContain(after.Values,m=>!m.Direct && !m.Flat);
                Assert.Equal(new AnimeTone(),AnimeTone.Read(toon.Outfit,default));
                Assert.False(AnimeTone.HasExposure(toon.Outfit));

                var hidden = toon.Model.Meshes.Select((m,i)=>(m,i)).GroupBy(x=>(x.m.UnitId,x.m.MeshIndex,x.m.SectionIndex))
                    .Where(g=>g.Count()>1).OrderByDescending(g=>g.Count()).First().First().i;
                var results = await IasStandardConverter.WriteEditorAsync(toon.Outfit,new(0,0,0,[hidden]),
                    Directory.CreateDirectory(Path.Combine(work.FullName,"hide")).FullName,default);
                Assert.NotEmpty(results);

                // 调色只动底图和记录，恢复默认后逐字节还原。
                toon.Outfit.ToneGameData = game;
                var tone = new AnimeTone(.3f,1.4f);
                var toned = await IasStandardConverter.WriteEditorAsync(toon.Outfit,new(0,0,0,[]){Tone=tone},
                    Directory.CreateDirectory(Path.Combine(work.FullName,"tone")).FullName,default);
                var original = new Dictionary<string,string>();
                foreach (var (target,path) in toned)
                {
                    File.Copy(target,original[target]=target+".before");
                    File.Copy(path,target,true);
                }
                Assert.Equal(tone,AnimeTone.Read(toon.Outfit,default));
                Assert.Throws<InvalidDataException>(()=>{ toon.Outfit.OriginalGpu = new Dictionary<string,string>();
                    AnimeTone.Process(toon.Outfit,new AnimeTone(),new Dictionary<string,string>(),work.FullName,default); });
                toon.Outfit.OriginalGpu = original;
                var reset = await IasStandardConverter.WriteEditorAsync(toon.Outfit,new(0,0,0,[]){Tone=new AnimeTone()},
                    Directory.CreateDirectory(Path.Combine(work.FullName,"reset")).FullName,default);
                foreach (var (target,path) in reset)
                    Assert.True(File.ReadAllBytes(original[target]).AsSpan().SequenceEqual(File.ReadAllBytes(path)));

                // 重写模型时叠加层继续共用索引。
                int units = 0;
                var reader = new PatchUnitMeshReader();
                foreach (var file in files)
                {
                    var entries = await new PatchTocScanner().ScanEntriesAsync(file,default);
                    foreach (var entry in entries.Where(e=>e.AssetKey.TypeId==PatchUnitMeshReader.UnitTypeId))
                    {
                        var payload = await new PatchEntryPayloadReader().ReadPayloadAsync(entry,default);
                        var model = new UnitMeshReader().Read(payload.TocData,payload.GpuResourceData);
                        int Layers(UnitMeshModel m) => m.Meshes.Sum(x=>x.Sections.Select((_,i)=>i).Count(i=>LilToonUnit.IsOverlay(x.Sections,i)));
                        if (Layers(model) is not (> 0 and var count)) continue;
                        var written = new UnitMeshWriter().Write(model,payload.TocData);
                        Assert.InRange(written.GpuData.Length,payload.GpuResourceData.Length-4096,payload.GpuResourceData.Length+4096);
                        Assert.Equal(count,Layers(new UnitMeshReader().Read(written.TocData,written.GpuData)));
                        if (++units == 3) break;
                    }
                }
                Assert.True(units > 0);
                log.WriteLine($"{Path.GetFileName(archive)} pieces={toon.Model.Meshes.Count} files={changes.Count} cutouts={cutouts}");
            }
            finally { work.Delete(true); }
        }
    }
}
