#if WINDOWS
using System.IO.Compression;
using System.Text.Json;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;

namespace HD2ModCore.Tests;

// Only for the manager's paired model packages. Arbitrary appearance manifests can
// have multiple mutually exclusive Addon directories and require their own selection.
internal static class IasPublishedPackage
{
    public static async Task CheckAsync(string main, string companion, string official, Action<string> log, CancellationToken token)
    {
        var work = Directory.CreateTempSubdirectory("ias-published-");
        try
        {
            using var zip = ZipFile.OpenRead(official);
            using var stream = zip.GetEntry("manifest.json")!.Open();
            using var manifest = JsonDocument.Parse(stream);
            var guid = manifest.RootElement.GetProperty("Guid").GetGuid();
            var include = manifest.RootElement.GetProperty("Options").EnumerateArray().Single()
                .GetProperty("Include").EnumerateArray().Single().GetString();
            Assert.Equal("Addon", include);
            var input = await LoadAsync(main, "Files");
            var output = await LoadAsync(official, "Addon");
            var payloads = new PatchEntryPayloadReader();
            var materials = new HashSet<ulong>();
            var units = new HashSet<ulong>();
            ulong Private(ulong id) => StingrayHash.Murmur64A($"mods/ias_port/ias_{guid:N}/{PatchUnitMeshReader.UnitTypeId:x16}/{id:x16}");
            foreach (var (key, entry) in input.Where(p => p.Key.TypeId == PatchUnitMeshReader.UnitTypeId))
            {
                var published = new AssetKey(key.TypeId, Private(key.FileId));
                Assert.True(output.TryGetValue(published, out var final), $"成品缺少主包 Unit {key.FileId:x16} → {published.FileId:x16}");
                var original = await payloads.ReadPayloadAsync(entry, token);
                var converted = await payloads.ReadPayloadAsync(final, token);
                Assert.True(original.GpuResourceData.AsSpan().SequenceEqual(converted.GpuResourceData),
                    $"成品 Unit {published.FileId:x16} 与主包 GPU 数据不一致");
                var model = new UnitMeshReader().Read(converted.TocData, converted.GpuResourceData);
                Assert.InRange(model.TransformInfo.NameHashes.Count, 1, 256);
                foreach (var mesh in model.RawMeshData.Where(m => model.Meshes[m.MeshInfoIndex].SemanticInfo.IsVisualMesh))
                foreach (var section in mesh.Sections.Where(s => s.Triangles.Count > 1))
                {
                    var material = model.Materials.Single(m => m.SectionId == section.MaterialSlotId).MaterialId;
                    if (!materials.Add(material)) continue;
                    Assert.True(output.ContainsKey(new(MaterialDependencyResolver.MaterialTypeId, material)),
                        $"成品 Unit {published.FileId:x16} 引用缺失材质 {material:x16}");
                }
                units.Add(key.FileId);
            }
            Assert.NotEmpty(units);
            Assert.NotEmpty(materials);
            using var rig = ZipFile.OpenRead(companion);
            var routed = new HashSet<ulong>();
            foreach (var ini in rig.Entries.Where(e => e.Name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase)))
            {
                using var reader = new StreamReader(ini.Open());
                while (await reader.ReadLineAsync(token) is { } line)
                {
                    var row = line.Split('=', 2);
                    if (row.Length != 2) continue;
                    var fields = row[1].Split(',', StringSplitOptions.TrimEntries);
                    if (row[0] == "unit") routed.Add(Convert.ToUInt64(fields[1], 16));
                    if (row[0] is "body_option" or "helmet_option")
                        routed.Add(Convert.ToUInt64(fields[3], 16));
                    if (row[0] == "free_route")
                    {
                        routed.Add(Convert.ToUInt64(fields[3], 16));
                        routed.Add(Convert.ToUInt64(fields[4], 16));
                    }
                }
            }
            Assert.NotEmpty(routed);
            Assert.Subset(units, routed);
            int profiles = 0;
            foreach (var physics in rig.Entries.Where(e => e.Name.EndsWith(".hd2phys", StringComparison.OrdinalIgnoreCase)))
            {
                var stem = Path.GetFileNameWithoutExtension(physics.Name).Split('.').Last();
                if (!ulong.TryParse(stem, System.Globalization.NumberStyles.HexNumber, null, out var id)) continue;
                Assert.Contains(id, units);
                var profile = StingrayHash.Murmur64A($"mods/lc/ias_patch_physics/profiles/v1/{Private(id):x16}");
                Assert.True(output.TryGetValue(new(LuaAssetKeys.LuaTypeId, profile), out var lua) && lua.TocDataSize > 8,
                    $"成品缺少 Unit {id:x16} 的物理配置");
                profiles++;
            }
            log($"主包与成品几何一致 {units.Count} Unit，材质 {materials.Count}，默认与差分引用 {routed.Count}，独立物理配置 {profiles}");

            async Task<Dictionary<AssetKey, PatchTocEntry>> LoadAsync(string archive, string prefix)
            {
                var dir = Path.Combine(work.FullName, prefix);
                ZipFile.ExtractToDirectory(archive, dir);
                var scanner = new PatchTocScanner();
                var entries = new Dictionary<AssetKey, PatchTocEntry>();
                foreach (var path in Directory.GetFiles(Path.Combine(dir, prefix), "*.patch_*")
                    .Where(p => int.TryParse(Path.GetExtension(p).AsSpan(7), out _))
                    .OrderBy(p => int.Parse(Path.GetExtension(p).AsSpan(7))))
                {
                    var items = await scanner.ScanEntriesAsync(path, token);
                    Assert.NotEmpty(items);
                    foreach (var item in items) entries[item.AssetKey] = item;
                }
                Assert.NotEmpty(entries);
                return entries;
            }
        }
        finally { work.Delete(true); }
    }
}
#endif
