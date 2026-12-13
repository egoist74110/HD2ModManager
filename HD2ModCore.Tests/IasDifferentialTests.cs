using HD2ModAdaptation.PatchReconstruction;
using HD2ModCore.Ias;
using System.Text.Json;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasDifferentialTests
{
#if WINDOWS
    [Theory]
    [InlineData("Files")]
    [InlineData("Nodes/001/Armor")]
    public void PairedModelAllowsRepackedDirectoryButNeverMergesOptions(string folder)
    {
        var root = Directory.CreateTempSubdirectory("ias-pair-");
        try
        {
            var path = Path.Combine(root.CreateSubdirectory(folder).FullName, "a.patch_0");
            File.WriteAllBytes(path, []);
            File.WriteAllBytes(path + ".gpu_resources", []);
            Assert.Equal(path, Assert.Single(IasPublishedPackage.ModelPatches(root.FullName)));
            File.WriteAllBytes(Path.Combine(root.CreateSubdirectory("other").FullName, "b.patch_0"), []);
            Assert.Throws<InvalidDataException>(() => IasPublishedPackage.ModelPatches(root.FullName));
        }
        finally { root.Delete(true); }
    }
#endif
    [Theory]
    [InlineData(60)]
    [InlineData(72)]
    public async Task ValidatePatchChecksCountsRangesAlignmentAndSharedPayloads(int header)
    {
        var dir = Directory.CreateTempSubdirectory("ias-layout-");
        try
        {
            var path = Path.Combine(dir.FullName, "test.patch_0");
            var table = header + 32;
            var end = table + 160;
            var bytes = new byte[end + 8];
            void Set(int offset, int value) => BitConverter.GetBytes(value).CopyTo(bytes, offset);
            Set(0, unchecked((int)4026531857));
            Set(4, 1);
            Set(8, 2);
            Set(header + 8, 45);
            Set(header + 16, 2);
            for (int i = 0; i < 2; i++)
            {
                int entry = table + 80 * i;
                Set(entry, i + 1);
                Set(entry + 8, 45);
                Set(entry + 16, end + i * 4);
                Set(entry + 32, 64);
                Set(entry + 56, 4);
                Set(entry + 64, 4);
                Set(entry + 76, i + 1);
            }
            File.WriteAllBytes(path, bytes);
            File.WriteAllBytes(path + ".gpu_resources", new byte[68]);
            var scanner = new PatchTocScanner();
            var items = await scanner.ScanEntriesAsync(path);
            IasPatchStructure.Validate(path, items);
            foreach (var invalid in new[]
            {
                items[0] with { TocDataOffset = (ulong)end - 1 },
                items[0] with { TocDataOffset = ulong.MaxValue },
                items[0] with { TocDataOffset = (ulong)end + 1 },
                items[0] with { GpuResourceOffset = 1 },
                items[0] with { GpuResourceSize = 5 },
                items[0] with { StreamSize = 1 },
                items[0] with { DeclaredStreamSize = 1 }
            })
                Assert.Throws<InvalidDataException>(() => IasPatchStructure.Validate(path, [invalid, items[1]]));
            Set(header + 16, 1);
            File.WriteAllBytes(path, bytes);
            Assert.Throws<InvalidDataException>(() => IasPatchStructure.Validate(path, items));
        }
        finally { dir.Delete(true); }
    }

#if WINDOWS
    [Fact]
    public void MergedAttachmentMayReorderSectionsButMustPreserveEveryOrientedFace()
    {
        var a = System.Numerics.Vector3.UnitX;
        var b = System.Numerics.Vector3.UnitY;
        var c = System.Numerics.Vector3.UnitZ;
        var body = new IasSourceMatrixRegression.Face(a, b, c);
        var decoration = new IasSourceMatrixRegression.Face(a + b, b, c);
        Assert.True(IasSourceMatrixRegression.SameFaces([decoration, body], [body], [decoration]));
        Assert.False(IasSourceMatrixRegression.SameFaces([body], [body], [decoration]));
        Assert.False(IasSourceMatrixRegression.SameFaces([body, body], [body], [decoration]));
        Assert.False(IasSourceMatrixRegression.SameFaces([body, decoration with { A = a + b + c }], [body], [decoration]));
        Assert.False(IasSourceMatrixRegression.SameFaces([body, decoration with { B = c, C = b }], [body], [decoration]));
    }

    [Fact]
    public void DegradationEvidenceRetainsOriginalMessagesOnly()
    {
        var outcome = new IasArchiveRegression.Outcome();
        outcome.Observe("重新打包");
        Assert.Empty(outcome.Degradations);
        outcome.Observe("重试保留差分=3");
        outcome.Observe("已跳过「可选组件」：无法作为开关。");
        Assert.Equal(new[] { "重试保留差分=3", "已跳过「可选组件」：无法作为开关。" }, outcome.Degradations);
    }

    private sealed class FailedWorker : IIasWorker
    {
        public List<IasWorkerRequest> Requests { get; } = [];

        public Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (request.DisableLegacyRoleAdaptation) throw new IOException("missing runtime");
            return Task.FromResult(new IasWorkerResponse(false, Error: "conversion failed"));
        }
    }

    [Fact]
    public async Task BaselineExceptionDoesNotHideAdaptedFailure()
    {
        var dir = Directory.CreateTempSubdirectory("ias-compare-");
        try
        {
            var worker = new FailedWorker();
            var path = dir.FullName;
            var model = Path.Combine(path, "main");
            var rig = Path.Combine(path, "rig");
            File.WriteAllText(model, "model");
            File.WriteAllText(rig, "rig");
            var request = new IasWorkerRequest("convert-official-role", "", "", "", path, Path.Combine(path, "out.zip"), "", "")
                { NativeRole = new(model, rig) };
            var result = await IasDifferential.CompareAsync(worker, request, path, path, _ => { }, default);
            Assert.False(result.Success);
            Assert.Equal(new[] { true, false }, worker.Requests.Select(r => r.DisableLegacyRoleAdaptation));
            Assert.All(worker.Requests, r => Assert.Equal(request.NativeRole, r.NativeRole));
            Assert.NotEqual(worker.Requests[0].Export, worker.Requests[1].Export);
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "differential.json")));
            Assert.Equal("adapted_failed", report.RootElement.GetProperty("status").GetString());
            Assert.Contains("missing runtime", report.RootElement.GetProperty("baseline").GetProperty("error").GetString());
            Assert.Contains("conversion failed", report.RootElement.GetProperty("adapted").GetProperty("error").GetString());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CompareIgnoresEnumerationOrderButReportsChangedMissingAndExtraAssets()
    {
        var left = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" };
        var right = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" };
        Assert.Empty(IasDifferential.Differences(left, right));
        right.Remove("a");
        right["b"] = "3";
        right["c"] = "1";
        Assert.Equal(new[] { "a", "b", "c" }, IasDifferential.Differences(left, right));
    }
#endif
}
