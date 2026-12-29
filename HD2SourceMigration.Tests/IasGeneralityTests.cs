using HD2SourceMigration.AutoPhysics;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using static HD2SourceMigration.IasConversion.IasStandardConverter;

namespace HD2SourceMigration.Tests;

public class IasGeneralityTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Theory]
    [InlineData(.85, .14)]
    [InlineData(1.85, .32)]
    public void PairedWeightsFollowTorsoHeightAndScale(double height, double span)
    {
        var info = TestRig.TransformInfo([TestRig.RowVectorAt(0,0,height), TestRig.RowVectorAt(0,0,height + span)],
            [Hd2NameHash.Of("chest"), Hd2NameHash.Of("neck")]);
        var rig = new IasFitRig(info, null);
        var mesh = new IasFitMesh([
            new(-.6*span,.2*span,height+.2*span), new(-.1*span,.7*span,height+.7*span),
            new(.6*span,.2*span,height+.2*span), new(.1*span,.7*span,height+.7*span)
        ], [0,1,2,1,2,3])
        {
            SkinData = new(rig, [[(0,1f)],[(0,1f)],[(1,1f)],[(1,1f)]])
        };
        var pair = ChestPair.Find([mesh], TorsoFrame.Read(info));
        Assert.True(pair.Slots.SetEquals([0,1]));
        Assert.Empty(ChestPair.Find([mesh], default).Slots);
        Assert.Empty(ChestPair.Find([mesh], new TorsoFrame(height + 2*span,span)).Slots);
    }

    [Fact]
    public void ThePelvisSinksWithTheAvatarWhileLimbsKeepTheirLength()
    {
        string[] names = ["root", "boss", "hips", "l_thigh"];
        double[] heights = [0, .9, .95, .8];
        var info = TestRig.TransformInfo([.. heights.Select(z => TestRig.RowVectorAt(0, 0, z))], [.. names.Select(Hd2NameHash.Of)]) with
        {
            Entries = [.. names.Select((_, i) => new UnitTransformEntry(1, (ushort)Math.Max(0, i - 1)))],
        };
        // The avatar sinks 6 cm, and its own thigh sits 3 cm further out than the bone length allows.
        var pose = names.ToDictionary(Hd2NameHash.Of, name => TestRig.TranslationAt(0, 0, name == "root" ? 0 : name == "l_thigh" ? -.09 : -.06));
        var rig = new IasFitRig(info, null);
        var palette = rig.Palette(pose, preserveLengths: true);
        double Z(string name) => palette[rig.Slot(name)].TransformPoint(rig.Bind(rig.Slot(name)).Origin).Z;
        Assert.Equal(.84, Z("boss"), 6);
        Assert.Equal(.89, Z("hips"), 6);
        Assert.Equal(.74, Z("l_thigh"), 6);
    }

    [Fact]
    public void GeometryLinksIgnoreLocalOrderingButNeverCrossFamilies()
    {
        IasFitMesh Piece(string id) => new([new(0,0,1),new(1,0,0),new(0,1,0)], [0,1,2]) { UnitId=id, Faces=[3] };
        var a = Piece("a");
        var b = Piece("b") with { MeshIndex=3, SectionIndex=4, Faces=[12], MaterialSlot=42 };
        var c = Piece("c");
        IasAppearance[] looks = [new("a",["a"],"x"),new("b",["b"],"x")];
        Assert.Equal([0,1], PairShapePieces([a,b],looks)[0]);
        Assert.Empty(PairShapePieces([a,b,c], [..looks,new("both",["a","b"],"z")]));
        IasAppearance[] mixed = [..looks,new("B",["b"],"y"),new("C",["c"],"y"),new("AC",["a","c"],"z")];
        Assert.Empty(PairShapePieces([a,b,c],mixed));
        Assert.Empty(PairShapePieces([a,b,c],mixed.Reverse().ToArray()));
    }

    [Fact]
    public void RejectsAmbiguousNamesAndIncompatibleDrivenBones()
    {
        Assert.Single(IasAutoPhysics.BoneNames([(1,"a"),(1,"a")]));
        Assert.Throws<InvalidDataException>(() => IasAutoPhysics.BoneNames([(1,"a"),(1,"b")]));
        var first = new IasAutoChain("part", PartCategory.LongHair, ["base","tip"], [.01f,.01f], 15);
        Assert.True(IasAutoPhysics.TryMergeChains([first,first with { PartId="duplicate" }], out var merged));
        Assert.Single(merged);
        Assert.False(IasAutoPhysics.TryMergeChains([first,first with { Bones=["base","other"] }], out _));
        Assert.False(IasAutoPhysics.TryMergeChains([first,first with { Bones=["other","tip"] }], out _));
        Assert.False(IasAutoPhysics.TryMergeChains([first,first with { Angle=20 }], out _));
    }

    [Fact]
    public async Task HiddenPhysicsUnitDoesNotBreakVisibleLayers()
    {
        if (Environment.GetEnvironmentVariable("IAS_EDITOR_SAMPLE") is not { } root ||
            Environment.GetEnvironmentVariable("IAS_AUDIT_GAME_ZIP") is not { } game) return;
        var files = Directory.GetFiles(root).Where(f => System.Text.RegularExpressions.Regex.IsMatch(f,@"\.patch_\d+$")).ToArray();
        var outfit = (await ReadOutfitAsync(files, default, true)).First();
        var model = await ReadEditorModelAsync(outfit, default);
        var ids = outfit.Ensemble!.Where(p => p.PhysicsEntry != null && outfit.Appearances[0].Units.Contains(p.Id))
            .Select(p => p.Id).ToHashSet();
        var selected = model.Meshes.Select((m,i) => (m,i)).Where(x => ids.Contains(x.m.UnitId))
            .GroupBy(x => x.m.UnitId).OrderBy(g => g.Count()).First();
        var stage = Directory.CreateTempSubdirectory("ias-hidden-physics-");
        try
        {
            var outputs = await WriteEditorAsync(outfit, new(0,0,0,selected.Select(x => x.i).ToArray()), stage.FullName, default);
            var saved = (await ReadOutfitAsync(files.Select(f => outputs.GetValueOrDefault(f, f)), default)).First();
            Assert.Contains(saved.Ensemble!, p => p.Id == selected.Key && p.PhysicsEntry != null);
            var scene = await TestPhysicsAsync(saved, 1, game, default);
            Assert.DoesNotContain(scene.Layers, l => l.Part.Id == selected.Key);
            Assert.NotEmpty(scene.Layers);
            log.WriteLine($"visible={scene.Layers.Count} chains={scene.Chains} hidden={selected.Count()}");
        }
        finally { stage.Delete(true); }
    }

    [Fact]
    public async Task PhysicsLooksAreSeparateAndUseSharedProfiles()
    {
        if (Environment.GetEnvironmentVariable("IAS_EDITOR_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(f => System.Text.RegularExpressions.Regex.IsMatch(f,@"\.patch_\d+$"));
        var parts = await ReadOutfitAsync(files, default);
        Assert.True(parts.First().IsOutfit, parts.First().LayoutIssue);
        var looks = parts.Where(p => p.IsOutfit).ToArray();
        foreach (var look in looks)
        {
            Assert.Equal(looks, look.PhysicsLooks);
            Assert.Equal(Assert.Single(look.Appearances).Units, look.Ensemble!.Select(p => p.Id));
        }
        var units = looks.SelectMany(p => p.Ensemble!).Distinct().ToArray();
        Assert.Equal(units.Length, units.Select(p => p.Id).Distinct().Count());
        log.WriteLine($"looks={looks.Length} units={units.Length} profiles={units.Count(p=>p.PhysicsEntry!=null)}");
        if (Environment.GetEnvironmentVariable("IAS_AUDIT_GAME_ZIP") is not { } game) return;
        var target = looks.Last(p => p.Ensemble!.Any(m => m.PhysicsEntry != null));
        var scene = await TestPhysicsAsync(target, 1, game, default);
        Assert.True(scene.Chains > 0);
        log.WriteLine($"motion={target.Label} chains={scene.Chains} meshes={scene.Model.Meshes.Count}");
        if (Environment.GetEnvironmentVariable("IAS_AUDIT_FRAMES") is not { } path) return;
        using var writer = new BinaryWriter(File.Open(path, FileMode.CreateNew));
        writer.Write(scene.Model.Meshes.Count);
        foreach (var mesh in scene.Model.Meshes)
        {
            writer.Write(mesh.Points.Length);
            writer.Write(mesh.Indices.Length);
            foreach (var index in mesh.Indices) writer.Write(index);
        }
        for (int i = 0; i < scene.Count; i += 2)
            foreach (var mesh in scene.Frame(i,default).Meshes)
                foreach (var v in mesh.Points)
                {
                    writer.Write((float)v.X);
                    writer.Write((float)v.Y);
                    writer.Write((float)v.Z);
                }
    }
}
