#if WINDOWS
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasPackaging;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

// Optional local regression. The JSON path is supplied by HD2_IAS_LIBRARY_REAL_CONFIG:
// {client, version, workerSha256, gameData, sdk, boneHashes?, bodyArchive, helmetArchive,
//  samples:[{directory, kind, modelFile}]} (VPK, GMod and PMX, in that order).
// The caller must check the official latest stable version before each run.
public sealed class IasLibraryRealSourceRegression(ITestOutputHelper output)
{
    private const string ConfigKey = "HD2_IAS_LIBRARY_REAL_CONFIG";

    private sealed class LocalTheoryAttribute : TheoryAttribute
    {
        public LocalTheoryAttribute()
        {
            if (Environment.GetEnvironmentVariable(ConfigKey) is null)
                Skip = $"设置 {ConfigKey} 后运行隔离真实库来源回归。";
        }
    }

    private sealed record Config(string Client, string Version, string WorkerSha256, string GameData, string Sdk,
        string BodyArchive, string HelmetArchive, Sample[] Samples, string? BoneHashes = null);
    private sealed record Sample(string Directory, string Kind, string ModelFile);

    [LocalTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task OriginalSurvivesLibrarySelectionAndSharedConversionDispatch(int index)
    {
        var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(ConfigKey)!),
            JsonSerializerOptions.Web)!;
        Assert.Equal(3, config.Samples.Length);
        var sample = config.Samples[index];
        Assert.Equal(new[] { "VPK", "GMod", "PMX" }[index], sample.Kind);
        Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
        var workerZip = new[] { config.Client, Path.Combine(config.Client, "app") }
            .Select(p => Path.Combine(p, "Assets", "Patch", "Worker.zip")).First(File.Exists);
        using (var stream = File.OpenRead(workerZip))
            Assert.Equal(config.WorkerSha256.ToUpperInvariant(), Convert.ToHexString(SHA256.HashData(stream)));

        var root = Directory.CreateTempSubdirectory("ias-library-real-");
        try
        {
            var mod = Path.Combine(root.FullName, "library", "mod");
            CopyTree(sample.Directory, mod);
            var facts = await IasLibraryCandidateReader.InspectAsync(mod, default);
            output.WriteLine($"{sample.Kind}: body={facts.IsBody}; route={facts.Source}; error={facts.Error}");
            Assert.True(facts.IsBody);
            Assert.Null(IasLibraryCandidateReader.UnavailableReason(facts));
            Assert.Equal(index == 0 ? IasLibrarySource.L4d2Vpk : IasLibrarySource.SourceModel, facts.Source);
            Assert.Contains(facts.SourcePackages!, p => Path.GetFileName(p) == sample.ModelFile);
            Assert.All(facts.Files, p => Assert.StartsWith(mod + Path.DirectorySeparatorChar, p, StringComparison.OrdinalIgnoreCase));

            // Simulate a normal converted mod by removing only the copied body markers.
            foreach (var subdir in new[] { "", "sectional", "vpk2patch", "Overwrite" })
            {
                var marker = Path.Combine(mod, subdir, "custom-model.json");
                if (File.Exists(marker)) File.Delete(marker);
            }
            var normal = await IasLibraryCandidateReader.InspectAsync(mod, default);
            Assert.False(normal.IsBody);
            Assert.Equal(facts.Source, normal.Source);
            Assert.Equal(facts.Files, normal.Files);
            Assert.Equal(facts.SourcePackages, normal.SourcePackages);

            using var workspace = new IasDropWorkspace();
            var inputs = new List<IasInputContents>();
            var origins = new Dictionary<string, IasSourceStamp>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in normal.SourcePackages!)
            {
                inputs.Add(await workspace.InspectAsync(path, default));
                origins[path] = await IasSourceStamp.CaptureAsync(path, sample.Kind, default);
            }
            var warnings = new List<string>();
            var plan = IasModuleService.PlanDropConversions(inputs, origins, sample.Kind, warnings,
                new Progress<IasPageProgress>(), default);
            var planned = Assert.Single(plan.Conversions);
            Assert.Equal(sample.ModelFile, Path.GetFileName(planned.Path));
            Assert.Equal(index == 0 ? IasDropItemKind.L4d2Vpk : IasDropItemKind.SourceModel, planned.Kind);
            Assert.All(planned.MaterialVpks, p => Assert.Contains(p, facts.Files));
            output.WriteLine($"dispatch: {planned.Kind} {planned.Path}; materials={string.Join(", ", planned.MaterialVpks)}");

            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(45));
            var calls = 0;
            var result = await IasModuleService.AddDropConversionsAsync(plan.Conversions, 0, warnings, plan.NoModels,
                async (selected, ct) =>
                {
                    calls++;
                    Assert.Equal(planned.Path, selected.Path);
                    var options = new IasPackagingOptions(Path.Combine(root.FullName, "packages"), config.GameData)
                    {
                        GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
                        BodyArchive = config.BodyArchive, HelmetArchive = config.HelmetArchive,
                        MaterialVpkPaths = selected.MaterialVpks, ModelStem = selected.ModelStem,
                        PmxAccessories = selected.PmxAccessories
                    };
                    var package = await new IasPackagingService().ConvertSourceAsync(selected.Path, options, ct: ct);
                    Assert.True(package.IsSuccess, string.Join("; ", package.Errors));
                    using (var main = ZipFile.OpenRead(package.MainModZip!)) Assert.NotEmpty(main.Entries);
                    using (var companion = ZipFile.OpenRead(package.CompanionZip!)) Assert.NotEmpty(companion.Entries);
                    var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
                        Path.Combine(root.FullName, "worker")) { Diagnostics = output.WriteLine };
                    var final = Path.Combine(root.FullName, "official.zip");
                    var response = await worker.RunAsync(new IasWorkerRequest("convert-official-role",
                        Directory.GetParent(Path.TrimEndingDirectorySeparator(config.GameData))!.FullName,
                        config.Client, "", root.FullName, final, "", config.Version)
                        { NativeRole = new(package.MainModZip!, package.CompanionZip!) }, ct);
                    Assert.True(response.Success, response.Error);
                    await IasPublishedPackage.CheckAsync(package.MainModZip!, package.CompanionZip!, final, output.WriteLine, ct);
                    return package.Warnings;
                }, timeout.Token);
            Assert.Equal(1, calls);
            Assert.True(result.Success, result.Message + " " + string.Join("; ", result.Warnings));
        }
        finally { root.Delete(true); }
    }

    private static void CopyTree(string source, string destination)
    {
        var directory = new DirectoryInfo(source);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Source directory is a link.");
        Directory.CreateDirectory(destination);
        foreach (var file in directory.EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Source file is a link.");
            var copy = file.CopyTo(Path.Combine(destination, file.Name));
            copy.IsReadOnly = false;
        }
        foreach (var child in directory.EnumerateDirectories().Where(d => d.Name is "sectional" or "vpk2patch" or "Overwrite"))
            CopyTree(child.FullName, Path.Combine(destination, child.Name));
    }
}
#endif
