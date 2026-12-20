using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;
using static HD2SourceMigration.IasConversion.IasStandardConverter;

namespace HD2SourceMigration.Tests;

public class EditorLodTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Fact]
    public async Task LocalEditorTextureCoverage()
    {
        if (Environment.GetEnvironmentVariable("IAS_TEXTURE_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"\.patch_\d+$")).ToArray();
        var outfit = (await ReadOutfitAsync(files,default,true)).First(p=>p.IsOutfit);
        await AnimeTone.BindAsync(files,default,outfit);
        var model = await ReadEditorModelAsync(outfit,default);
        var maps = await ReadEditorTexturesAsync(outfit,model,Environment.GetEnvironmentVariable("IAS_TEXTURE_GAME"),default);
        var ids = model.Meshes.Select(m=>m.MaterialId).Distinct().ToArray();
        var covered = model.Meshes.Count(m=>maps.ContainsKey(m.MaterialId) && m.TextureCoordinates.Length==m.Points.Length);
        log.WriteLine($"Materials {maps.Count}/{ids.Length}, textured meshes {covered}/{model.Meshes.Count}, masked {maps.Values.Count(m=>!m.Flat)}");
        var active = model.Meshes.Where(m=>outfit.Appearances[0].Units.Contains(m.UnitId)).ToArray();
        log.WriteLine($"Default: {active.Select(m=>(m.UnitId,m.MaterialSlot)).Distinct().Count()} slots, {active.Count(m=>maps.ContainsKey(m.MaterialId))}/{active.Length} meshes");
        Assert.NotEmpty(maps);
        Assert.Equal(model.Meshes.Count,covered);
    }

    [Fact]
    public void MatchesRenumberedGeometryAndRejectsAmbiguousOrChangedCopies()
    {
        static UnitRawMeshData Mesh(int id, uint slot, uint last = 2) =>
            new(id, 0, 0, 0, [new(0, slot, [new(0, 1, last)])], [],
                Enumerable.Range(0, 3).Select(i => new UnitRawVertexRecord((uint)i, [], [])).ToArray());
        static Vec3 Point(UnitRawMeshData mesh, int i) => new(i, mesh.MeshInfoIndex == 4 ? 1 : 0, 0);
        var source = Mesh(0, 7);
        Assert.Equal(1, MatchEditorLod(source, [Mesh(1, 8), Mesh(4, 9)], Point));
        Assert.Equal(2, MatchEditorLod(source, [Mesh(1, 8), Mesh(2, 7)], Point));
        Assert.Equal(3, MatchEditorLod(source, [Mesh(3, 7, 0)], Point));
        Assert.Throws<InvalidDataException>(() => MatchEditorLod(source, [Mesh(1, 8), Mesh(2, 8)], Point));
        Assert.Throws<InvalidDataException>(() => MatchEditorLod(source, [Mesh(4, 8)], Point));
        Assert.Throws<InvalidDataException>(() => MatchEditorLod(source, [Mesh(1, 8, 0)], Point));
    }

    [Fact]
    public async Task RoundTripSelectedFacesAtEveryLevel()
    {
        if (Environment.GetEnvironmentVariable("IAS_EDITOR_SAMPLE") is not { } root) return;
        var files = Directory.GetFiles(root).Where(p => System.Text.RegularExpressions.Regex.IsMatch(p, @"\.patch_\d+$")).ToArray();
        var outfit = (await ReadOutfitAsync(files, default, true)).First();
        var model = await ReadEditorModelAsync(outfit, default);
        var pieces = model.Meshes.Select((m, i) => (m, i)).ToArray();
        var split = pieces.Where(x => outfit.Appearances[0].Units.Contains(x.m.UnitId))
            .GroupBy(x => (x.m.UnitId, x.m.MeshIndex, x.m.SectionIndex))
            .OrderByDescending(g => g.Count()).First(g => g.Count() > 1);
        var slot = pieces.Where(x => x.m.UnitId != split.Key.UnitId && !outfit.Appearances[0].Units.Contains(x.m.UnitId))
            .GroupBy(x => (x.m.UnitId, x.m.MaterialSlot)).OrderByDescending(g => g.Count()).First();
        int[] hidden = [split.First().i, .. slot.Select(x => x.i)];
        var expanded = hidden.SelectMany(model.LinkedPieces).ToHashSet();
        var stage = Directory.CreateTempSubdirectory("ias-lod-");
        try
        {
            var outputs = await WriteEditorAsync(outfit, new(0, 0, 0, hidden), stage.FullName, default);
            var saved = (await ReadOutfitAsync(files.Select(f => outputs.GetValueOrDefault(f, f)), default, true)).First();
            var reader = new PatchUnitMeshReader();
            int compared = 0, changed = 0;
            foreach (var unit in pieces.Where(x => expanded.Contains(x.i)).GroupBy(x => x.m.UnitId))
            {
                var original = outfit.Ensemble!.Single(p => p.Id == unit.Key).Data;
                var result = saved.Ensemble!.Single(p => p.Id == unit.Key).Data;
                var before = (await reader.ReadPreviewAsync(original.Unit, original.Entries, default)).Model;
                var after = (await reader.ReadPreviewAsync(result.Unit, result.Entries, default)).Model;
                foreach (var mesh in before.RawMeshData.Where(m => m.LodIndex >= 0 &&
                    !before.Meshes.Single(info => info.Index == m.MeshInfoIndex).SemanticInfo.IsCullingBody))
                {
                    var output = after.RawMeshData.Single(m => m.MeshInfoIndex == mesh.MeshInfoIndex);
                    int removed = 0;
                    for (int i = 0; i < mesh.Sections.Count; i++)
                    {
                        var faces = unit.Where(x => x.m.SectionIndex == i).SelectMany(x => x.m.Faces).ToHashSet();
                        var src = mesh.Sections[i].Triangles;
                        var dst = output.Sections[i].Triangles;
                        Assert.Equal(src.Count, dst.Count);
                        for (int j = 0; j < src.Count; j++)
                        {
                            var t = src[j];
                            var expected = faces.Contains(j) ? new UnitTriangleIndices(t.A, t.A, t.A) : t;
                            Assert.True(expected == dst[j], $"LOD {mesh.LodIndex}, section {i}, face {j}");
                            if (expected != t) removed++;
                        }
                    }
                    Assert.True(removed > 0);
                    compared++;
                    changed += removed;
                }
            }
            log.WriteLine($"looks={outfit.Appearances.Length} pieces={hidden.Length} linked={expanded.Count} meshes={compared} removedFaces={changed}");
            Assert.True(compared > 0);
        }
        finally { stage.Delete(true); }
    }
}
