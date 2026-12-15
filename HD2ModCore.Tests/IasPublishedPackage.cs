#if WINDOWS
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.VpkConversion;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;

namespace HD2ModCore.Tests;

// Only for the manager's paired model packages. Arbitrary appearance manifests can
// have multiple mutually exclusive Addon directories and require their own selection.
internal static class IasPublishedPackage
{
    // The library exporter repacks Files under a node directory. A paired
    // model has one patch directory. Never merge mutually exclusive options.
    internal static string[] ModelPatches(string root)
    {
        var files = Directory.GetFiles(root, "*.patch_*", SearchOption.AllDirectories)
            .Where(p => Path.GetExtension(p).StartsWith(".patch_", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(Path.GetExtension(p).AsSpan(7), out _)).ToArray();
        if (files.Select(p => Path.GetDirectoryName(p)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != 1)
            throw new InvalidDataException("IAS 双包主模型需要唯一的补丁目录。");
        return files;
    }

    public static async Task<SortedDictionary<string, string>> CheckAsync(string main, string companion, string official,
        Action<string> log, CancellationToken token, string? gameData = null,
        Action<string, byte[]>? inspectAddon = null)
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
            var semantics = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["Guid"] = guid.ToString("N"),
                ["Options"] = JsonSerializer.Serialize(manifest.RootElement.GetProperty("Options"))
            };
            var payloads = new PatchEntryPayloadReader();
            var input = await LoadAsync(main, "Files");
            var output = await LoadAsync(official, "Addon");
            var materials = new HashSet<ulong>();
            var external = new HashSet<AssetKey>();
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
                Assert.InRange(model.TransformInfo.NameHashes.Count, 1, IasRigLimits.PaletteSlots);
                foreach (var mesh in model.RawMeshData.Where(m => model.Meshes[m.MeshInfoIndex].SemanticInfo.IsVisualMesh))
                foreach (var section in mesh.Sections.Where(s => s.Triangles.Count > 1))
                {
                    var material = Assert.Single(model.Materials.Where(m => m.SectionId == section.MaterialSlotId)
                        .Select(m => m.MaterialId).Distinct());
                    materials.Add(material);
                    var asset = new AssetKey(MaterialDependencyResolver.MaterialTypeId, material);
                    if (output.ContainsKey(asset)) continue;
                    // Only unchanged stock bindings may rely on the game archives.
                    Assert.True(gameData != null && !input.ContainsKey(asset),
                        $"成品 Unit {published.FileId:x16} 引用缺失材质 {material:x16}");
                    var sourceModel = new UnitMeshReader().Read(original.TocData, original.GpuResourceData);
                    Assert.Contains(sourceModel.Materials, m => m.SectionId == section.MaterialSlotId && m.MaterialId == material);
                    external.Add(asset);
                }
                units.Add(key.FileId);
            }
            Assert.NotEmpty(units);
            Assert.NotEmpty(materials);
            if (gameData != null)
            {
                var reader = new StingrayMaterialReferenceReader();
                foreach (var id in materials)
                {
                    if (external.Contains(new(MaterialDependencyResolver.MaterialTypeId, id))) continue;
                    var entry = output[new(MaterialDependencyResolver.MaterialTypeId, id)];
                    var material = await payloads.ReadPayloadAsync(entry, token);
                    foreach (var texture in reader.ReadTextureIds(material.TocData).Where(t => t != 0))
                    {
                        if (!output.TryGetValue(new(MaterialDependencyResolver.TextureTypeId, texture), out var found))
                            external.Add(new(MaterialDependencyResolver.TextureTypeId, texture));
                        else Assert.True(found.TocDataSize > 0, $"空贴图 {texture:x16}");
                    }
                }
                if (external.Count != 0)
                {
                    var game = new GameDataPackageResolver(gameData);
                    var lookup = new GameAssetLookup(game, new HashSet<ulong> { MaterialDependencyResolver.MaterialTypeId, MaterialDependencyResolver.TextureTypeId });
                    foreach (var key in external.ToArray())
                        if (await lookup.FindAsync(key, token) != null) external.Remove(key);
                    Assert.True(external.Count == 0, $"成品及原版游戏均缺少资源 {string.Join(", ", external.Select(x => $"{x.TypeId:x16}/{x.FileId:x16}"))}");
                }
            }
            using var rig = ZipFile.OpenRead(companion);
            // A Unit's scene table can exceed the runtime bone count. Validate
            // source and target counts in each actual HD2IRG1 record instead.
            var rigCount = 0;
            var consumers = new Dictionary<string, IReadOnlyDictionary<ulong, IasRigProfile>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in rig.Entries.Where(e => e.Name.EndsWith(".rigbin", StringComparison.OrdinalIgnoreCase)))
            {
                using var inputStream = entry.Open();
                using var bytes = new MemoryStream();
                await inputStream.CopyToAsync(bytes, token);
                if (bytes.GetBuffer().AsSpan(0, (int)bytes.Length).StartsWith("HD2SHARE"u8)) continue;
                bytes.Position = 0;
                var profilesByUnit = IasRigReader.Read(bytes);
                const string suffix = ".consumers.rigbin";
                if (entry.FullName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                    consumers.Add(entry.FullName[..^suffix.Length], profilesByUnit);
                Assert.NotEmpty(profilesByUnit);
                foreach (var profile in profilesByUnit.Values)
                {
                    Assert.InRange(profile.SourceNames.Count, 1, IasRigLimits.RuntimeBones);
                    Assert.InRange(profile.Nodes.Count, 1, IasRigLimits.RuntimeBones);
                }
                rigCount++;
            }
            Assert.True(rigCount > 0, "伴生包缺少可验证骨架。");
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
            int shared = 0;
            foreach (var (stem, table) in consumers)
            {
                var canonical = rig.GetEntry(stem + ".canonical.hd2phys");
                if (canonical is null) continue;
                await using var physicsStream = canonical.Open();
                using var bytes = new MemoryStream();
                await physicsStream.CopyToAsync(bytes, token);
                var source = IasPhysicsReader.Read(bytes.ToArray());
                // IAS make_binding requires a non-root joint present in this consumer's rig.
                var driven = source.Chains.SelectMany(c => c.Joints.Skip(1)).Select(j => j.Name).ToHashSet();
                foreach (var (id, consumer) in table)
                {
                    if (!units.Contains(id) || !consumer.Nodes.Any(n => driven.Contains(n.Name))) continue;
                    var profile = StingrayHash.Murmur64A($"mods/lc/ias_patch_physics/profiles/v1/{Private(id):x16}");
                    Assert.True(output.TryGetValue(new(LuaAssetKeys.LuaTypeId, profile), out var lua) && lua.TocDataSize > 8,
                        $"成品缺少 Unit {id:x16} 的共享物理配置");
                    shared++;
                }
            }
            log($"主包与成品几何一致 {units.Count} Unit，材质 {materials.Count}，默认与差分引用 {routed.Count}，独立物理配置 {profiles}，共享物理配置 {shared}");
            return semantics;

            async Task<Dictionary<AssetKey, PatchTocEntry>> LoadAsync(string archive, string prefix)
            {
                var dir = Path.Combine(work.FullName, prefix);
                ZipFile.ExtractToDirectory(archive, dir);
                var scanner = new PatchTocScanner();
                var entries = new Dictionary<AssetKey, PatchTocEntry>();
                var paths = prefix == "Files" ? ModelPatches(dir) : Directory.GetFiles(Path.Combine(dir, prefix), "*.patch_*");
                foreach (var path in paths
                    .Where(p => Path.GetExtension(p).StartsWith(".patch_", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(Path.GetExtension(p).AsSpan(7), out _))
                    .OrderBy(p => int.Parse(Path.GetExtension(p).AsSpan(7))).ThenBy(p => p, StringComparer.Ordinal))
                {
                    var items = await scanner.ScanEntriesAsync(path, token);
                    Assert.NotEmpty(items);
                    if (prefix == "Addon") IasPatchStructure.Validate(path, items);
                    foreach (var item in items)
                    {
                        entries[item.AssetKey] = item;
                        if (prefix != "Addon") continue;
                        var data = await payloads.ReadPayloadAsync(item, token);
                        var key = $"{Path.GetFileName(path)}/{item.AssetKey.TypeId:x16}/{item.AssetKey.FileId:x16}";
                        semantics.Add(key, string.Join("/", Digest(data.TocData), Digest(data.StreamData), Digest(data.GpuResourceData)));
                        if (item.AssetKey.TypeId == LuaAssetKeys.LuaTypeId && data.TocData.AsSpan(8).StartsWith("-- HD2-Addon:"u8))
                            inspectAddon?.Invoke(key, data.TocData);
                    }
                }
                Assert.NotEmpty(entries);
                return entries;

                static string Digest(byte[] data) => data.Length == 0 ? "-" : Convert.ToHexString(SHA256.HashData(data));
            }
        }
        finally { work.Delete(true); }
    }
}
#endif
