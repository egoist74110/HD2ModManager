using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class LocalSculptTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Fact]
    public void LocalSculptNeedsNoSkinAndRespectsUnitsAndRadius()
    {
        var field = new IasLocalSculpt(new(.08,.02,.93),.1,.8,true,["first"]);
        var edit = new IasModelEdit(0,0,0,[],Sculpt:field);
        var mesh = new IasFitMesh([],[]) { UnitId="first" };
        var point = new Vec3(.08,.06,.93);
        var moved = edit.Transform(point,0,mesh,out var influence);
        Assert.True(edit.HasChanges);
        Assert.True(influence>0 && moved.Y>point.Y);
        Assert.Equal(point,edit.Transform(point,0,mesh with { UnitId="other" },out _));
        var left = point with { X=-point.X };
        Assert.Equal(moved with { X=-moved.X },edit.Transform(left,0,mesh,out _));
        Assert.Equal(0,field.Offset(point with { X=0 },out _).X);
        Assert.Equal(Vec3.Zero,(field with { Mirror=false }).Offset(left,out _));
        Assert.Equal(Vec3.Zero,field.Offset(point with { Z=1.2 },out _));
        Assert.False((field with { Radius=double.NaN }).Valid);
        Assert.False((field with { Strength=2 }).Valid);
        Assert.True((field with { Strength=-1 }).Offset(point,out _).Y<0);
    }

    [Fact]
    public async Task LocalSculptRoundTripsVisibleLayers()
    {
        if (Environment.GetEnvironmentVariable("IAS_SCULPT_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(p=>System.Text.RegularExpressions.Regex.IsMatch(p,@"\.patch_\d+$")).ToArray();
        var outfit = (await IasStandardConverter.ReadOutfitAsync(files,default,true)).First();
        Assert.True(outfit.IsOutfit,outfit.LayoutIssue);
        var model = await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var point = model.Meshes.Where(m=>outfit.Appearances[0].Units.Contains(m.UnitId))
            .SelectMany(m=>m.Points).MinBy(p=>(p-new Vec3(.11,.13,.75)).Length);
        log.WriteLine($"anchor={point}");
        var field = new IasLocalSculpt(point-new Vec3(0,.035,0),.10,.55,true,null);
        var edit = new IasModelEdit(0,0,0,[],Sculpt:field);
        var stage = Directory.CreateTempSubdirectory("ias-local-test-");
        try
        {
            var changed = await IasStandardConverter.WriteEditorAsync(outfit,edit,stage.FullName,default);
            Assert.NotEmpty(changed);
            var result = await IasStandardConverter.ReadOutfitAsync(files.Select(f=>changed.GetValueOrDefault(f,f)),default,true);
            var actual = await IasStandardConverter.ReadEditorModelAsync(result.First(),default);
            int moved=0, fixedCount=0, left=0, right=0;
            foreach (var (a,b) in model.Meshes.Zip(actual.Meshes))
            for (int i=0;i<a.Points.Length;i++)
            {
                var expected = edit.Transform(a.Points[i],0,a,out var weight);
                if (weight == 0) { Assert.Equal(a.Points[i],b.Points[i]); fixedCount++; }
                else if ((b.Points[i]-a.Points[i]).Length>.0001)
                {
                    moved++;
                    if (a.Points[i].X<0) left++;
                    else right++;
                }
                Assert.True((expected-b.Points[i]).Length<.00001);
            }
            log.WriteLine($"moved={moved} locked={fixedCount} left={left} right={right}");
            Assert.True(left>0 && right>0);
            Assert.True(moved>0 && fixedCount>0);
            if (Environment.GetEnvironmentVariable("IAS_SCULPT_DUMP") is { } output)
            {
                var visible = model.Meshes.Zip(actual.Meshes).Where(x=>outfit.Appearances[0].Units.Contains(x.First.UnitId)).ToArray();
                using var w = new BinaryWriter(new FileStream(output,FileMode.CreateNew));
                w.Write(visible.Length);
                foreach (var (a,b) in visible)
                {
                    w.Write(a.Points.Length);
                    w.Write(a.Indices.Length);
                    for (int i=0;i<a.Points.Length;i++)
                    foreach (var v in new[]{a.Points[i],b.Points[i]})
                    {
                        w.Write((float)v.X);
                        w.Write((float)v.Y);
                        w.Write((float)v.Z);
                    }
                    foreach (var index in a.Indices) w.Write(index);
                }
            }
        }
        finally { stage.Delete(true); }
    }
}
