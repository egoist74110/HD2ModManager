#if WINDOWS
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using HD2ModManager.Services.Ias;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasRegressionTriggerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ias-auto-").FullName;
    private readonly List<bool> runs = [];
    private string Manifest => Path.Combine(root, "config.json");
    private string Work => Path.Combine(root, "tmp", "ias-auto-regression");
    private string Status => JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(Work, "state.json"))).GetProperty("Status").GetString()!;

    private string Create(string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, relative);
        return path;
    }

    public IasRegressionTriggerTests()
    {
        Create("client/app/Assets/Patch/Worker.zip");
        Create("sdk/hd2_system/preview_transport.py");
        Create("game/data/game/game.dll");
        Create("HD2SourceMigration/Rules.cs");
        File.WriteAllText(Manifest, JsonSerializer.Serialize(new
        {
            output = Path.Combine(root, "game"), gameData = Path.Combine(root, "game/data"),
            client = Path.Combine(root, "client"), sdk = Path.Combine(root, "sdk"), version = "2.0.7",
            bootstrap = Create("Game.zip"), index = Create("index.sqlite"),
            repi = new { path = Create("one.zip") }, springfield = new { path = Create("two.rar") }
        }));
    }

    private Task<int> Report(ProcessStartInfo start, CancellationToken token)
    {
        Assert.Equal("dotnet", start.FileName);
        Assert.DoesNotContain("HD2_IAS_ARCHIVE_SHARD", start.Environment.Keys);
        Assert.DoesNotContain("HD2_IAS_AUTO_REGRESSION_ROOT", start.Environment.Keys);
        var matrix = start.Environment["HD2_IAS_ARCHIVE_MATRIX"] == "1";
        runs.Add(matrix);
        var config = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(start.Environment["HD2_IAS_ARCHIVE_CONFIG"]!));
        var output = config.GetProperty("output").GetString()!;
        Assert.StartsWith(Work + Path.DirectorySeparatorChar, output);
        var dir = Directory.CreateDirectory(Path.Combine(output, $"ias-{runs.Count}")).FullName;
        var names = matrix ? new[] { "pair-000" } : ["forward", "reverse", "repi", "springfield", "batch", "rollback"];
        if (matrix)
        {
            File.WriteAllText(Path.Combine(dir, "coverage.tsv"), "pair\t1\t1\t1");
            File.WriteAllText(Path.Combine(dir, "pairs.tsv"), "case\tbody\thelmet\npair-000\tb\th\n");
        }
        File.WriteAllLines(Path.Combine(dir, "summary.tsv"), new[] { "case\tstatus" }.Concat(names.Select(name => name + "\tPASS")));
        return Task.FromResult(0);
    }

    [Fact]
    public async Task ReleaseAndInputsTriggerOnlyOneIsolatedRunPerChange()
    {
        var original = File.ReadAllText(Manifest);
        var trigger = new IasRegressionTrigger(root, Manifest, _ => "2.0.7", Report);
        Assert.False(await trigger.CheckAsync("2.0.8", default));
        Assert.Equal("blocked", Status);
        Assert.Empty(runs);
        Assert.True(await trigger.CheckAsync("2.0.7", default));
        Assert.True(await trigger.CheckAsync("2.0.7", default));
        Assert.Equal([false, true], runs);
        Create("HD2SourceMigration/obj/Generated.cs");
        Create("HD2SourceMigration/bin/Output.py");
        Assert.True(await trigger.CheckAsync("2.0.7", default));
        Assert.Equal(2, runs.Count);
        Create("HD2SourceMigration/Other.cs");
        Assert.True(await trigger.CheckAsync("2.0.7", default));
        Create("game/data/game/new.data");
        Assert.True(await trigger.CheckAsync("2.0.7", default));
        Create("sdk/other.py");
        Assert.True(await trigger.CheckAsync("2.0.7", default));
        Assert.Equal([false, true, false, false, true, false, true], runs);
        Assert.Equal("passed", Status);
        Assert.Equal(original, File.ReadAllText(Manifest));
    }

    [Fact]
    public async Task ConcurrentProcessIsSkippedAndMissingReportNeverCountsAsPassed()
    {
        var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var trigger = new IasRegressionTrigger(root, Manifest, _ => "2.0.7", (_, _) => { calls++; return gate.Task; });
        var first = trigger.CheckAsync("2.0.7", default);
        Assert.Equal("running", Status);
        Assert.Null(await trigger.CheckAsync("2.0.7", default));
        gate.SetResult(0);
        Assert.False(await first);
        Assert.False(await trigger.CheckAsync("2.0.7", default));
        Assert.Equal("failed", Status);
        Assert.Equal(1, calls);
    }

    public void Dispose() => Directory.Delete(root, true);
}
#endif
