#if WINDOWS
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Ias;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public sealed class IasSourceMatrixRegression(ITestOutputHelper output)
{
    private const string Variable = "HD2_IAS_SOURCE_MATRIX";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, WriteIndented = true
    };

    private sealed class LocalFactAttribute : FactAttribute
    {
        public LocalFactAttribute()
        {
            if (Environment.GetEnvironmentVariable(Variable) is null) Skip = $"设置 {Variable} 后运行真实来源矩阵。";
        }
    }

    private sealed record Config(string Output, string Client, string Version, string GameData, string Sdk,
        Sample[] Samples, string? BoneHashes = null, int TimeoutMinutes = 30);
    private sealed record Sample(string Name, string Kind, string Path, string Sha256, int[] Groups,
        int MinUnits, int MinMaterials, int MinTriangles, string? ModelStem = null,
        string? BodyArchive = null, string? HelmetArchive = null, int? SourceTriangles = null);
    private sealed record Shape(int Triangles, int Bones, ulong[] Materials, string Gpu, string Geometry,
        [property: JsonIgnore] Face[] Faces);
    internal readonly record struct Face(Vector3 A, Vector3 B, Vector3 C);

    private sealed class RecheckFactAttribute : FactAttribute
    {
        public RecheckFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HD2_IAS_RECHECK_PACKAGE") is null)
                Skip = "指定 HD2_IAS_RECHECK_PACKAGE 复查已生成的单个样本。";
        }
    }

    private sealed class ControlFactAttribute : FactAttribute
    {
        public ControlFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("HD2_IAS_CONTROL_OUTPUT") is null)
                Skip = "指定独立输出目录，以相同原包生成仅默认和每组两项的对照包。";
        }
    }

    [ControlFact]
    public async Task PatchDifferenceControls()
    {
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), Json)!;
        var sample = Assert.Single(config.Samples);
        Assert.Equal("patch", sample.Kind);
        Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
        Assert.Equal(sample.Sha256.ToUpperInvariant(), Digest(sample.Path));
        var root = Directory.CreateDirectory(Environment.GetEnvironmentVariable("HD2_IAS_CONTROL_OUTPUT")!);
        Assert.Empty(root.EnumerateFileSystemInfos());
        var game = Directory.GetParent(config.GameData)!.FullName;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(config.TimeoutMinutes));
        var token = timeout.Token;
        foreach (var limit in new[] { 1, 2 })
        {
            var dir = root.CreateSubdirectory($"limit-{limit}").FullName;
            var options = new IasPackagingOptions(Path.Combine(dir, "packages"), config.GameData)
            {
                GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
                BodyArchive = sample.BodyArchive, HelmetArchive = sample.HelmetArchive, PatchLooksPerSlot = limit
            };
            var package = await new IasPackagingService().ConvertPatchModAsync(sample.Path, options, ct: token);
            File.WriteAllText(Path.Combine(dir, "warnings.json"), JsonSerializer.Serialize(package.Warnings, Json));
            Assert.True(package.IsSuccess, string.Join(" | ", package.Errors));
            var work = Directory.CreateTempSubdirectory("ias-control-");
            try
            {
                var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
                    Path.Combine(work.FullName, "worker")) { Diagnostics = output.WriteLine };
                var result = await IasDifferential.CompareAsync(worker,
                    new("convert-official-role", game, config.Client, "", work.FullName, Path.Combine(dir, "official.zip"), "", config.Version)
                    { NativeRole = new(package.MainModZip!, package.CompanionZip!) }, dir, dir, output.WriteLine, token);
                Assert.True(result.Success, result.Error);
                var main = Path.Combine(work.FullName, "main");
                ZipFile.ExtractToDirectory(package.MainModZip!, main);
                var units = new Dictionary<ulong, Shape>();
                await foreach (var (id, shape) in ReadShapes(main, [], token)) units.Add(id, shape);
                var groups = ReadGroups(package.CompanionZip!, units, true, new());
                Assert.Equal(limit == 1 ? Array.Empty<int>() : sample.Groups.Select(_ => 2).ToArray(), groups);
            }
            finally { work.Delete(true); }
        }
    }

    // Diagnose one existing artifact without granting release credit for a fresh source conversion.
    [RecheckFact]
    public async Task CompareExistingPackageToSource()
    {
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), Json)!;
        var sample = Assert.Single(config.Samples);
        Assert.Equal(sample.Sha256.ToUpperInvariant(), Digest(sample.Path));
        var dir = Environment.GetEnvironmentVariable("HD2_IAS_RECHECK_PACKAGE")!;
        var work = Directory.CreateTempSubdirectory("ias-recheck-");
        try
        {
            var result = await InspectAsync(sample, new(Path.Combine(dir, "IAS_MainMod.zip"),
                Path.Combine(dir, "IAS_Companion.hd2irpack.zip"), null, sample.Name, [], []), work.FullName, default);
            output.WriteLine(JsonSerializer.Serialize(result, Json));
        }
        finally { work.Delete(true); }
    }

    [LocalFact]
    public async Task SourcesReachPublishedPackage()
    {
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), Json)!;
        Assert.NotEmpty(config.Samples);
        Assert.Distinct(config.Samples.Select(s => s.Name.ToUpperInvariant()));
        Assert.InRange(config.TimeoutMinutes, 1, 1440);
        Assert.False(string.IsNullOrWhiteSpace(config.Version));
        Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
        var data = new DirectoryInfo(config.GameData);
        Assert.True(data.Exists && data.Name.Equals("data", StringComparison.OrdinalIgnoreCase));
        var game = data.Parent!.FullName;
        var root = Path.GetFullPath(config.Output);
        foreach (var path in config.Samples.Select(s => s.Path).Append(game).Append(config.Client).Append(config.Sdk))
        {
            var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            Assert.False(root.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                         root.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
        Assert.Empty(Directory.CreateDirectory(root).EnumerateFileSystemInfos());
        var workerArchive = new[] { config.Client, Path.Combine(config.Client, "app") }
            .Select(path => Path.Combine(path, "Assets", "Patch", "Worker.zip")).First(File.Exists);
        File.WriteAllText(Path.Combine(root, "inputs.json"), JsonSerializer.Serialize(new
        {
            version = config.Version, Worker = Digest(workerArchive), Code = IasArchiveRegression.Provenance(), config.Samples
        }));
        var failures = new List<string>();
        foreach (var sample in config.Samples)
        {
            Assert.Matches("^[a-zA-Z0-9_-]+$", sample.Name);
            var dir = Directory.CreateDirectory(Path.Combine(root, sample.Name)).FullName;
            var work = Directory.CreateTempSubdirectory("ias-source-");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(config.TimeoutMinutes));
            var token = timeout.Token;
            var outcome = new IasArchiveRegression.Outcome();
            string? error = null;
            object? evidence = null;
            string? digest = null;
            IReadOnlyList<string> warnings = [];
            try
            {
                Assert.True(sample.Kind is "patch" or "model");
                Assert.True(sample.MinUnits > 0 && sample.MinMaterials > 0 && sample.MinTriangles > 0);
                Assert.NotNull(sample.Groups);
                digest = Digest(sample.Path);
                Assert.Equal(sample.Sha256.ToUpperInvariant(), digest);
                var service = new IasPackagingService();
                var options = new IasPackagingOptions(Path.Combine(dir, "packages"), data.FullName)
                {
                    GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
                    ModelStem = sample.ModelStem, BodyArchive = sample.BodyArchive, HelmetArchive = sample.HelmetArchive
                };
                var package = sample.Kind == "patch"
                    ? await service.ConvertPatchModAsync(sample.Path, options, ct: token)
                    : await service.ConvertSourceAsync(sample.Path, options, ct: token);
                warnings = package.Warnings;
                foreach (var warning in warnings) outcome.Observe(warning);
                Assert.True(package.IsSuccess, string.Join(" | ", package.Errors));
                evidence = await InspectAsync(sample, package, work.FullName, token);
                var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
                    Path.Combine(work.FullName, "worker")) { Diagnostics = output.WriteLine };
                var result = await IasDifferential.CompareAsync(worker,
                    new("convert-official-role", game, config.Client, "", work.FullName, Path.Combine(dir, "official.zip"), "", config.Version)
                    { NativeRole = new(package.MainModZip!, package.CompanionZip!) }, dir, dir, output.WriteLine, token);
                if (result.Value is { } warningText) outcome.Observe(warningText);
                Assert.True(result.Success, result.Error);
            }
            catch (Exception ex)
            {
                error = ex.ToString();
                failures.Add($"{sample.Name}: {ex.Message}");
            }
            finally
            {
                File.WriteAllText(Path.Combine(dir, "degradations.json"), JsonSerializer.Serialize(outcome.Degradations));
                File.WriteAllText(Path.Combine(dir, "source.json"), JsonSerializer.Serialize(new
                {
                    status = error is null ? "passed" : "failed", config.Version, sample, digest, evidence, warnings, error
                }, Json));
                work.Delete(true);
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    internal static string Digest(string path)
    {
        if (File.Exists(path)) return FileHash(path);
        var files = Directory.EnumerateFiles(path, "*", new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = true, IgnoreInaccessible = false
        }).Select(f => Path.GetRelativePath(path, f).Replace('\\', '/')).Order(StringComparer.Ordinal).ToArray();
        Assert.NotEmpty(files);
        var rows = new StringBuilder();
        foreach (var file in files) rows.Append(FileHash(Path.Combine(path, file))).Append("  ").Append(file).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rows.ToString())));

        static string FileHash(string file)
        {
            using var stream = File.OpenRead(file);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
    }

    private static async Task<object> InspectAsync(Sample sample, IasPackagingResult package, string work, CancellationToken token)
    {
        var main = Path.Combine(work, "main");
        ZipFile.ExtractToDirectory(package.MainModZip!, main);
        var published = new Dictionary<ulong, Shape>();
        var assets = new HashSet<AssetKey>();
        await foreach (var (unit, shape) in ReadShapes(Path.Combine(main, "Files"), assets, token))
        {
            Assert.InRange(shape.Bones, 1, HD2SourceMigration.IasRigLimits.PaletteSlots);
            published.Add(unit, shape);
        }
        var triangles = published.Values.Sum(s => (long)s.Triangles);
        var materials = published.Values.SelectMany(s => s.Materials).Distinct().ToArray();
        Assert.True(published.Count >= sample.MinUnits, $"Units={published.Count}");
        Assert.True(triangles >= sample.MinTriangles, $"Triangles={triangles}");
        Assert.True(materials.Length >= sample.MinMaterials, $"Materials={materials.Length}");
        foreach (var id in materials)
            Assert.Contains(new AssetKey(MaterialDependencyResolver.MaterialTypeId, id), assets);

        var hosts = new Dictionary<ulong, ulong[]>();
        var groups = ReadGroups(package.CompanionZip!, published, sample.Kind == "patch", hosts);
        Assert.Equal(sample.Groups.Order(), groups.Order());
        object source;
        if (sample.Kind == "patch")
        {
            var shapes = new List<(ulong Id, Shape Shape)>();
            await foreach (var (native, shape) in ReadShapes(sample.Path, [], token))
                if (shape.Triangles > 1) shapes.Add((native, shape));
            Assert.NotEmpty(shapes);
            var emitted = published.Where(p => p.Value.Triangles > 1).ToArray();
            Assert.NotEmpty(emitted);
            var joined = new List<object>();
            foreach (var (id, shape) in emitted)
            {
                if (shapes.Any(s => s.Shape.Geometry == shape.Geometry)) continue;
                // BindAttachments can append one independent decoration to a routed host.
                // Verify both complete surfaces, including duplicates, even when material slots were regrouped.
                // A single supplied body type can populate sibling targets of the same option.
                var host = hosts.GetValueOrDefault(id) ?? [];
                // Rebuilt body-type variants can reorder sections and compact unreferenced
                // vertices even when the selected accessory is empty.
                if (shapes.Any(s => host.Contains(s.Id) && SameFaces(shape.Faces, s.Shape.Faces, []))) continue;
                var pairs = (from basis in shapes where host.Contains(basis.Id)
                             from extra in shapes where !hosts.Values.Any(ids => ids.Contains(extra.Id))
                                 && basis.Shape.Faces.Length + extra.Shape.Faces.Length == shape.Faces.Length
                             select (Body: basis.Shape, Attachment: extra.Shape)).ToArray();
                var match = pairs.FirstOrDefault(p => SameFaces(shape.Faces, p.Body.Faces, p.Attachment.Faces));
                Assert.True(match.Body != null, $"主包 Unit {id:x16} 主体或附件几何不匹配，三角形数 {shape.Faces.Length}，候选组合 {pairs.Length}");
                joined.Add(new { id, host, body = match.Body.Geometry, attachment = match.Attachment.Geometry,
                    bodyTriangles = match.Body.Faces.Length, attachmentTriangles = match.Attachment.Faces.Length });
            }
            source = new { sourceGeometry = shapes.Select(s => s.Shape.Geometry).Distinct().Order(), matchedUnits = emitted.Length, joined };
        }
        else
        {
            using var archive = SourceAssetArchive.IsEmbeddedCharacterPath(sample.Path)
                ? SourceAssetArchive.OpenEmbeddedCharacter(sample.Path, sample.ModelStem, iasVariants: true)
                : SourceAssetArchive.Open(sample.Path);
            var (character, modelPath, _, _) = SourceAssetArchive.ReadCharacter(archive, sample.Path, sample.ModelStem);
            var original = character.Geometry.Triangles.Count;
            Assert.True(original > 0 && character.Model.Bones.Count > 0 && character.Model.MaterialPaths.Count > 0);
            Assert.True(sample.SourceTriangles == original, $"清单须声明源模型 sourceTriangles={original}");
            source = new { modelPath, original, bones = character.Model.Bones.Count, materials = character.Model.MaterialPaths.Count };
        }
        return new { source, groups, triangles, materials = materials.Length, units = published };
    }

    private static async IAsyncEnumerable<(ulong Unit, Shape Shape)> ReadShapes(string root, HashSet<AssetKey> assets,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        var scanner = new PatchTocScanner();
        var reader = new PatchEntryPayloadReader();
        foreach (var file in Directory.EnumerateFiles(root, "*.patch_*", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            if (!ext.StartsWith(".patch_", StringComparison.OrdinalIgnoreCase) || !int.TryParse(ext.AsSpan(7), out _)) continue;
            foreach (var entry in await scanner.ScanEntriesAsync(file, token))
            {
                assets.Add(entry.AssetKey);
                if (entry.AssetKey.TypeId != PatchUnitMeshReader.UnitTypeId) continue;
                var data = await reader.ReadPayloadAsync(entry, token);
                var model = new UnitMeshReader().Read(data.TocData, data.GpuResourceData);
                var meshes = model.RawMeshData.Where(m => m.LodIndex <= 0 && model.Meshes[m.MeshInfoIndex].SemanticInfo.IsVisualMesh
                    && m.Sections.Any(s => s.Triangles.Count > 1)).ToArray();
                var visible = meshes.SelectMany(m => m.Sections).Where(s => s.Triangles.Count > 1).ToArray();
                var materials = visible.Select(s => Assert.Single(model.Materials.Where(m => m.SectionId == s.MaterialSlotId)
                    .Select(m => m.MaterialId).Distinct())).Distinct().ToArray();
                yield return (entry.AssetKey.FileId, new(visible.Sum(s => s.Triangles.Count),
                    model.TransformInfo.NameHashes.Count, materials, Convert.ToHexString(SHA256.HashData(data.GpuResourceData)),
                    GeometryDigest(meshes), Faces(model, meshes)));
            }
        }
    }

    // Rebuilding an empty LOD or substituting a stock customization may repack the GPU buffer.
    // Compare decoded LOD0 positions and index order, independent of offsets and padding.
    private static string GeometryDigest(UnitRawMeshData[] meshes)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        foreach (var mesh in meshes)
        {
            writer.Write(mesh.Vertices.Count);
            foreach (var vertex in mesh.Vertices)
            {
                var position = vertex.Components.First(c => c.Type == 0).FloatValues;
                for (var axis = 0; axis < 3; axis++) writer.Write(position[axis]);
            }
            writer.Write(mesh.Triangles.Count);
            foreach (var t in mesh.Triangles)
            {
                writer.Write(t.A);
                writer.Write(t.B);
                writer.Write(t.C);
            }
        }
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }

    private static Face[] Faces(UnitMeshModel model, UnitRawMeshData[] meshes)
    {
        var faces = new List<Face>();
        foreach (var mesh in meshes)
        {
            var index = model.Meshes[mesh.MeshInfoIndex].TransformIndex;
            var v = model.TransformInfo.Matrices[checked((int)index)].Values;
            var matrix = new Matrix4x4(v[0], v[1], v[2], v[3], v[4], v[5], v[6], v[7],
                v[8], v[9], v[10], v[11], v[12], v[13], v[14], v[15]);
            var points = mesh.Vertices.Select(vertex =>
            {
                var p = vertex.Components.First(c => c.Type == 0).FloatValues;
                return Vector3.Transform(new Vector3(p[0], p[1], p[2]), matrix);
            }).ToArray();
            foreach (var t in mesh.Triangles)
                faces.Add(new(points[t.A], points[t.B], points[t.C]));
        }
        return faces.ToArray();
    }

    internal static bool SameFaces(Face[] emitted, Face[] body, Face[] decoration)
    {
        if (emitted.Length != body.Length + decoration.Length) return false;
        var counts = new Dictionary<Face, int>();
        foreach (var face in emitted) counts[face] = counts.GetValueOrDefault(face) + 1;
        foreach (var face in body.Concat(decoration))
        {
            if (!counts.TryGetValue(face, out int count) || count == 0) return false;
            counts[face] = count - 1;
        }
        return true;
    }

    private static int[] ReadGroups(string companion, Dictionary<ulong, Shape> units, bool requireUniqueGeometry,
        Dictionary<ulong, ulong[]> hosts)
    {
        using var zip = ZipFile.OpenRead(companion);
        var counts = new List<int>();
        var claimed = new HashSet<ulong>();
        static ulong Id(string s) => Convert.ToUInt64(s, 16);
        foreach (var ini in zip.Entries.Where(e => e.Name.EndsWith(".difference.ini", StringComparison.OrdinalIgnoreCase)))
        {
            using var reader = new StreamReader(ini.Open());
            var rows = reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries)
                .Select(line => line.Split('=', 2)).Where(r => r.Length == 2)
                .ToLookup(r => r[0], r => r[1].Split(',', StringSplitOptions.TrimEntries));
            if (!rows.Contains("free_part"))
            {
                var domain = rows["domain"].Single()[0];
                var baseId = rows[domain + "_base_group"].Single()[0];
                var ids = rows[domain + "_group_member"].Select(row => row[0]).Append(baseId).Distinct().ToArray();
                Assert.True(ids.Length > 1);
                foreach (var option in rows[domain + "_option"])
                {
                    Assert.Contains(Id(option[2]), units.Keys);
                    Assert.Contains(Id(option[3]), units.Keys);
                }
                counts.Add(ids.Length);
                continue;
            }
            foreach (var part in rows["free_part"])
            {
                var choices = rows["free_option"].Where(row => row[0] == part[0]).Select(row => row[1]).ToArray();
                Assert.Distinct(choices);
                Assert.Contains(part[2], choices);
                var routes = rows["free_route"].Where(r => r[0] == part[0]).ToLookup(r => r[1]);
                Assert.Equal(choices.Order(), routes.Select(g => g.Key).Order());
                var defaults = routes[part[2]].ToDictionary(r => Id(r[2]), r => Id(r[4]));
                Assert.NotEmpty(defaults);
                foreach (var id in defaults.Keys) Assert.True(claimed.Add(id), $"重复占用 Unit {id:x16}");
                var signatures = new HashSet<string>();
                foreach (var choice in choices)
                {
                    var targets = routes[choice].ToDictionary(r => Id(r[2]), r =>
                    {
                        Assert.Equal(defaults[Id(r[2])], Id(r[3]));
                        var siblings = defaults.Keys.Order().ToArray();
                        Assert.True(hosts.TryAdd(Id(r[4]), siblings) || hosts[Id(r[4])].SequenceEqual(siblings));
                        return units[Id(r[4])].Gpu;
                    });
                    Assert.Equal(defaults.Keys.Order(), targets.Keys.Order());
                    if (requireUniqueGeometry)
                        Assert.True(signatures.Add(string.Join("/", targets.OrderBy(p => p.Key).Select(p => p.Value))),
                            $"重复几何 {part[1]} / {choice}");
                }
                counts.Add(choices.Length);
            }
        }
        return counts.ToArray();
    }
}
#endif
