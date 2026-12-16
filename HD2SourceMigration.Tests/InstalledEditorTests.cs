using HD2SourceMigration.IasConversion;
namespace HD2SourceMigration.Tests;
public sealed class InstalledEditorTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Fact]
    public void ShapeLinksStayInsideOneChoiceAndIgnoreMaterialNumbers()
    {
        IasFitMesh Part(string id, uint slot) => new([new(0,0,1),new(1,0,0),new(0,1,0)], [0,1,2])
            { UnitId=id, MaterialSlot=slot, Faces=[3] };
        var pieces = new[] { Part("a",1),Part("b",2),Part("other",1),Part("shared",2) };
        IasAppearance[] looks = [new("A",["a","shared"],"x"),new("B",["b","shared"],"x"),
            new("other",["other"],"y")];
        var links = IasStandardConverter.PairShapePieces(pieces,looks);
        Assert.Equal(new[]{0,1},links[0]);
        Assert.Equal(links[0],links[1]);
        Assert.Equal(2,links.Count);
        Assert.Empty(IasStandardConverter.PairShapePieces([..pieces,Part("a",3)],looks));
        pieces[1]=pieces[1] with { Indices=[1,0,2] };
        Assert.Empty(IasStandardConverter.PairShapePieces(pieces,looks));
    }

    [Fact]
    public async Task EditorIncludesAlternateUnitsAndRoundTripsPieces()
    {
        if (Environment.GetEnvironmentVariable("IAS_EDITOR_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"\.patch_\d+$")).ToArray();
        var outfit = (await IasStandardConverter.ReadOutfitAsync(files, default, true)).First();
        Assert.True(outfit.IsOutfit, outfit.LayoutIssue);
        var model = await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        log.WriteLine($"variants={outfit.Appearances.Length} pieces={model.Meshes.Count}");
        foreach (var a in outfit.Appearances)
        {
            var meshes = model.Meshes.Where(m=>a.Units.Contains(m.UnitId)).ToList();
            var region = IasBodyPreview.LocateChest(IasFitModel.Create(a.Label,meshes));
            log.WriteLine($"{a.Label} meshes={meshes.Count} height={region.Height} active={meshes.Count(m=>m.ChestMask.Any(w=>w>0))}");
            Assert.True(region.Depth > 0, a.Label);
            Assert.Contains(meshes,m=>m.Region.Depth>0 && m.ChestMask.Any(w=>w>0));
        }
        var first = model.Meshes.Select((m,i)=>(m,i)).GroupBy(x=>(x.m.UnitId,x.m.MeshIndex,x.m.SectionIndex))
            .Where(g=>g.Count()>1).OrderByDescending(g=>g.Count()).First();
        var removed = new List<int> { first.First().i };
        if (outfit.Appearances.Length > 1)
        {
            var material = model.Meshes.Select((m,i)=>(m,i))
                .Where(x=>!outfit.Appearances[0].Units.Contains(x.m.UnitId) && x.m.UnitId!=first.Key.UnitId)
                .GroupBy(x=>(x.m.UnitId,x.m.MaterialSlot)).OrderByDescending(g=>g.Count()).First();
            removed.AddRange(material.Select(x=>x.i));
            log.WriteLine($"hidden material pieces={material.Count()}");
        }
        var stage = Directory.CreateTempSubdirectory("ias-pieces-");
        try
        {
            var results = await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,.75,removed.ToArray()),stage.FullName,default);
            Assert.NotEmpty(results);
            var expanded = removed.SelectMany(model.LinkedPieces).ToHashSet();
            var patched = await IasStandardConverter.ReadOutfitAsync(files.Select(f=>results.GetValueOrDefault(f,f)),default,true);
            var saved = await IasStandardConverter.ReadEditorModelAsync(patched.First(),default);
            var expected = model.Meshes.Where((_,i)=>!expanded.Contains(i)).ToArray();
            Assert.Equal(expected.Length,saved.Meshes.Count);
            foreach (var (before,after) in expected.Zip(saved.Meshes))
            {
                Assert.Equal(before.UnitId,after.UnitId);
                Assert.Equal(before.Faces,after.Faces);
            }
        }
        finally { stage.Delete(true); }
    }

    [Fact]
    public void DisconnectedPiecesKeepOriginalFaceNumbers()
    {
        var groups = IasStandardConverter.ConnectedFaces(
            [new(0,1,2),new(0,0,0),new(3,4,5),new(6,7,8),new(2,7,9)], [0,2,3,4]);
        Assert.Equal(2,groups.Length);
        Assert.Equal(new[]{0,3,4},groups[0]);
        Assert.Equal(new[]{2},groups[1]);
    }

    [Fact]
    public void ShapeKeysStayContinuousAndRespectAttachments()
    {
        var region = new IasBodyPreview.ChestRegion(1.45,.16);
        var tip = new HD2SourceModel.Vec3(.075,.16,1.45);
        double previous = 0;
        for (int step=-100;step<=100;step++)
        {
            var size = step/100d;
            var result = IasBodyPreview.Move(tip,0,0,size,region);
            Assert.True(result.Y>previous);
            if (step>-100) Assert.InRange(result.Y-previous,0,.001);
            Assert.Equal(tip,IasBodyPreview.Move(tip,0,0,size,region,0));
            Assert.Equal(-result.X,IasBodyPreview.Move(tip with { X=-tip.X },0,0,size,region).X);
            previous=result.Y;
        }
    }

    [Fact]
    public async Task CaptureInstalledKeys()
    {
        if (Environment.GetEnvironmentVariable("IAS_EDITOR_KEYS") is not { } output) return;
        var root = Environment.GetEnvironmentVariable("IAS_EDITOR_SAMPLE")!;
        var files = Directory.GetFiles(root).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p,@"\.patch_\d+$")).ToArray();
        var outfit = (await IasStandardConverter.ReadOutfitAsync(files, default)).First();
        var original = await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var frames = new List<IasFitModel>();
        foreach (double size in new[]{-1d,-.5,0,.5,1})
        {
            if (size==0) { frames.Add(original); continue; }
            var stage=Directory.CreateTempSubdirectory("ias-key-");
            try
            {
                var results=await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,size,[]),stage.FullName,default);
                var parts=await IasStandardConverter.ReadOutfitAsync(files.Select(f=>results.GetValueOrDefault(f,f)),default);
                var frame=await IasStandardConverter.ReadEditorModelAsync(parts.First(),default);
                int locked=0, moved=0;
                Assert.Equal(original.Meshes.Count,frame.Meshes.Count);
                foreach(var (a,b) in original.Meshes.Zip(frame.Meshes))
                {
                    Assert.True(a.Indices.SequenceEqual(b.Indices));
                    for (int i=0;i<a.Points.Length;i++)
                    {
                        var v=a.Points[i];
                        if (a.ChestInfluence(i)==0 || v.Z<=1.33 || v.Z>=1.57 || Math.Abs(v.X)>.19 || v.Y<=0)
                        {
                            Assert.Equal(v,b.Points[i]);
                            locked++;
                        }
                        if ((v-b.Points[i]).Length>.001) moved++;
                    }
                }
                Assert.True(moved>0);
                log.WriteLine($"key={size} locked={locked} moved={moved}");
                frames.Add(frame);
            }
            finally { stage.Delete(true); }
        }
        using var writer=new BinaryWriter(new FileStream(output,FileMode.CreateNew));
        writer.Write(original.Meshes.Count);
        for(int m=0;m<original.Meshes.Count;m++)
        {
            var mesh=original.Meshes[m];
            writer.Write(mesh.Points.Length);
            writer.Write(mesh.Indices.Length);
            for(int i=0;i<mesh.Points.Length;i++)
            foreach(var frame in frames)
            {
                var p=frame.Meshes[m].Points[i];
                writer.Write((float)p.X); writer.Write((float)p.Y); writer.Write((float)p.Z);
            }
            foreach(int i in mesh.Indices) writer.Write(i);
        }
    }

    [Fact]
    public void PreviewKeepsKneesAndMirrorsThighs()
    {
        var knee = new HD2SourceModel.Vec3(.1, .02, .45);
        Assert.Equal(knee, IasBodyPreview.Move(knee, 1, 1, 1));
        var left = IasBodyPreview.Move(new(-.16, .02, .75), 1, 1, 0);
        var right = IasBodyPreview.Move(new(.16, .02, .75), 1, 1, 0);
        Assert.True(right.X > .16);
        Assert.Equal(-right.X, left.X);
        Assert.Equal(right.Y, left.Y);
    }

    [Fact]
    public void ChestAdjustmentLeavesAbdomenAndBackFixed()
    {
        var region = new IasBodyPreview.ChestRegion(1.45, .158);
        var center = new HD2SourceModel.Vec3(.075, .158, 1.45);
        var abdomen = center with { Z = 1.30 };
        var top = center with { Z = 1.50 };
        var bottom = center with { Z = 1.40 };
        var outer = center with { X = .13 };
        Assert.True(IasBodyPreview.Move(top, 0, 0, 1, region).Z > IasBodyPreview.Move(center, 0, 0, 1, region).Z);
        Assert.True(IasBodyPreview.Move(bottom, 0, 0, 1, region).Z < bottom.Z);
        Assert.True(IasBodyPreview.Move(outer, 0, 0, 1, region).X > outer.X);
        var tune = new ChestTuning(.5,.3,.2,-.2,.1,.4);
        Assert.True(new IasModelEdit(0,0,0,[],tune).HasChanges);
        Assert.NotEqual(center,IasBodyPreview.Move(center,0,0,0,region,1,tune));
        Assert.Equal(center,IasBodyPreview.Move(center,0,0,0,region,0,tune));
        var back = center with { Y = -.12 };
        foreach (var amount in new[] { -1, 1 })
        {
            Assert.Equal(abdomen, IasBodyPreview.Move(abdomen, 0, 0, amount, region));
            Assert.Equal(back, IasBodyPreview.Move(back, 0, 0, amount, region));
            var moved = IasBodyPreview.Move(center, 0, 0, amount, region);
            Assert.InRange((moved.Y - center.Y) * amount, amount > 0 ? .070 : .018, amount > 0 ? .071 : .028);
            Assert.True((moved.Z - center.Z) * amount < 0);
            Assert.Equal(center, IasBodyPreview.Move(center, 0, 0, amount, region, 0));
            var half = IasBodyPreview.Move(center, 0, 0, amount, region, .5);
            Assert.Equal(center.Z + (moved.Z-center.Z)*(amount > 0 ? .75 : .5), half.Z, 10);
        }
    }

    [Fact]
    public async Task InstalledOutfitReadsVisibleSurfaces()
    {
        if (Environment.GetEnvironmentVariable("IAS_EDITOR_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"\.patch_\d+$"));
        var parts = await IasStandardConverter.ReadOutfitAsync(files, default);
        var outfit = parts.First();
        Assert.True(outfit.IsOutfit, outfit.LayoutIssue);
        var model = await IasStandardConverter.ReadEditorModelAsync(outfit, default);
        var targets = model.Meshes.Where(m=>m.ChestMask.Any(w=>w>0)).ToArray();
        Assert.NotEmpty(targets);
        Assert.Contains(model.Meshes, m=>m.ChestMask.All(w=>w==0));
        var stage = Directory.CreateTempSubdirectory("ias-editor-");
        try
        {
            var results = await IasStandardConverter.WriteEditorAsync(outfit, new(.4,.3,.8,[1],new(.2,.1,.2,-.2,.1,.2)),stage.FullName,default);
            var reopened = await IasStandardConverter.ReadOutfitAsync(files.Select(f=>results.GetValueOrDefault(f,f)),default);
            var saved = await IasStandardConverter.ReadEditorModelAsync(reopened.First(),default);
            Assert.Equal(model.Meshes.Count-1,saved.Meshes.Count);
            Assert.Contains(saved.Meshes.Zip(model.Meshes.Where((_,i)=>i!=1)), pair=>!pair.First.Points.SequenceEqual(pair.Second.Points));
            foreach (var (after,before) in saved.Meshes.Zip(model.Meshes.Where((_,i)=>i!=1)))
            for (int i=0;i<before.Points.Length;i++)
                if (before.Points[i].Z > 1.1 && before.ChestInfluence(i)==0)
                    Assert.Equal(before.Points[i],after.Points[i]);
            Assert.Contains(results, p => p.Key.EndsWith(".gpu_resources") && File.Exists(p.Value));
        }
        finally { stage.Delete(true); }
        log.WriteLine($"{model.Name} meshes={model.Meshes.Count} points={model.Meshes.Sum(m=>m.Points.Length)} faces={model.Meshes.Sum(m=>m.Indices.Length)/3} {model.Min} {model.Max}");
        var points = model.Meshes.SelectMany(m => m.Points).ToArray();
        var region = IasBodyPreview.LocateChest(model);
        log.WriteLine($"slice {region}");
        var abdomen = points.Where(p => p.Z is >= 1.20 and <= 1.33).ToArray();
        Assert.NotEmpty(abdomen);
        Assert.True(abdomen.All(p => IasBodyPreview.Move(p,0,0,1,region) == p));
        Assert.True(points.All(p => IasBodyPreview.Move(p,0,0,0,region) == p));
        foreach (var (a,b,c) in new[] { (1,0,0), (0,1,0), (0,0,1) })
        {
            var count = model.Meshes.Sum(m=>m.Points.Where((p,i)=>(IasBodyPreview.Move(p,a,b,c,region,m.ChestInfluence(i))-p).Length>.001).Count());
            log.WriteLine($"moved={count}");
            Assert.InRange(count, 1, points.Length - 1);
        }
        Assert.All(model.Meshes, m => Assert.True(m.Indices.All(i => i >= 0 && i < m.Points.Length)));
    }
}
