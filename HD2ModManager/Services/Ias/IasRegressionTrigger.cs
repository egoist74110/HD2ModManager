using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HD2ModManager.Services.Ias;

// Only a developer who explicitly supplies a checkout AND a local fixture
// manifest can run tests. Never take a command or output location from it.
internal sealed class IasRegressionTrigger(string root, string manifest,
    Func<string, string?>? readVersion = null, Func<ProcessStartInfo, CancellationToken, Task<int>>? execute = null)
{
    private const string ConfigKey = "HD2_IAS_ARCHIVE_CONFIG";
    private const string RootKey = "HD2_IAS_AUTO_REGRESSION_ROOT";
    private sealed record State(string Version, string Status, string? Inputs = null, string? Code = null,
        string? Report = null, string? Reason = null);

    internal static IasRegressionTrigger? FromEnvironment() =>
        Environment.GetEnvironmentVariable(RootKey) is { } repo && Path.IsPathFullyQualified(repo) &&
        Environment.GetEnvironmentVariable(ConfigKey) is { } file && Path.IsPathFullyQualified(file) &&
        File.Exists(Path.Combine(repo, "HD2ModCore.Tests", "IasArchiveRegression.cs"))
            ? new(Path.GetFullPath(repo), Path.GetFullPath(file)) : null;

    internal async Task<bool?> CheckAsync(string latest, CancellationToken token)
    {
        var work = Directory.CreateDirectory(Path.Combine(root, "tmp", "ias-auto-regression")).FullName;
        var stateFile = Path.Combine(work, "state.json");
        FileStream lease;
        try { lease = File.Open(Path.Combine(work, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when ((error.HResult & 0xffff) == 32) { return null; }
        using var held = lease;
        State? previous = File.Exists(stateFile) ? JsonSerializer.Deserialize<State>(File.ReadAllText(stateFile)) : null;
        void Save(State state)
        {
            File.WriteAllText(stateFile + ".tmp", JsonSerializer.Serialize(state));
            File.Move(stateFile + ".tmp", stateFile, true);
        }
        if (previous?.Version != latest) Save(new(latest, "pending"));
        try
        {
            var config = JsonNode.Parse(File.ReadAllText(manifest),
                new JsonNodeOptions { PropertyNameCaseInsensitive = true })!.AsObject();
            string Source(string key) => config[key]?.GetValue<string>() is { } path && Path.IsPathFullyQualified(path)
                ? path : throw new InvalidDataException($"清单缺少绝对路径 {key}");
            var app = Path.Combine(Source("client"), "app");
            var exe = Path.Combine(app, "HD2综合护甲系统.exe");
            var version = readVersion != null ? readVersion(exe) : FileVersionInfo.GetVersionInfo(exe).ProductVersion?.Split('+')[0];
            if (version != latest || config["version"]?.GetValue<string>() != latest)
                throw new InvalidDataException($"待验证 IAS {latest}，本机客户端为 {version}，请核对客户端和清单。");
            var game = Source("gameData");
            var sdk = Source("sdk");
            if (!Directory.Exists(game) || !File.Exists(Path.Combine(sdk, "hd2_system", "preview_transport.py")))
                throw new InvalidDataException("游戏数据或 AQ SDK 不完整。");
            foreach (var dir in new[] { Directory.GetParent(Path.TrimEndingDirectorySeparator(game))!.FullName, sdk, Source("client") })
                if (work.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir)) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("回归输出必须与游戏及依赖隔离。");
            var required = new List<string> { manifest, Source("index"), Source("bootstrap"),
                Path.Combine(app, "Assets", "Patch", "Worker.zip") };
            if (config["boneHashes"] != null) required.Add(Source("boneHashes"));
            foreach (var sample in new[] { "repi", "springfield" })
                required.Add(config[sample]?["path"]?.GetValue<string>() ?? "");
            if (required.Any(path => !Path.IsPathFullyQualified(path) || !File.Exists(path)))
                throw new InvalidDataException("缺少原包、索引或转换依赖。");
            var inputs = Fingerprint(required.Concat(Files(sdk)).Concat(Files(game)), token);
            var code = Fingerprint(Directory.EnumerateDirectories(root, "HD2*").SelectMany(Files)
                .Where(path => Path.GetExtension(path) is ".cs" or ".csproj" or ".py" or ".targets" or ".props"), token);
            if (previous is { Status: "passed" or "failed" } && previous.Version == latest &&
                previous.Inputs == inputs && previous.Code == code) return previous.Status == "passed";

            var matrix = previous?.Version != latest || previous.Inputs != inputs || previous.Status != "passed";
            var run = Directory.CreateDirectory(Path.Combine(work, Guid.NewGuid().ToString("N"))).FullName;
            var state = new State(latest, "running", inputs, code, run);
            Save(state);
            config["output"] = run;
            var copy = Path.Combine(run, "config.json");
            File.WriteAllText(copy, config.ToJsonString());
            foreach (var full in matrix ? new[] { false, true } : new[] { false })
            {
                token.ThrowIfCancellationRequested();
                var start = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                    ArgumentList = { "test", "HD2ModCore.Tests", "-c", "Debug", "--no-restore",
                        "--filter", "FullyQualifiedName=HD2ModCore.Tests.IasArchiveRegression.ImportArchives",
                        "-p:BaseOutputPath=bin/IasAutoRegression/" }
                };
                start.Environment.Remove(RootKey);
                start.Environment.Remove("HD2_IAS_ARCHIVE_SHARD");
                start.Environment.Remove("HD2_IAS_ARCHIVE_PAIRS");
                start.Environment[ConfigKey] = copy;
                start.Environment["HD2_IAS_ARCHIVE_MATRIX"] = full ? "1" : "0";
                var exit = await (execute ?? RunAsync)(start, token).ConfigureAwait(false);
                if (exit != 0 || !HasReport(run, full))
                {
                    Save(state with { Status = "failed", Reason = $"dotnet test 退出码 {exit}，请核对本轮报告。" });
                    return false;
                }
            }
            Save(state with { Status = "passed" });
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Save(new(latest, "pending", Reason: "管理器停止，回归中断。"));
            throw;
        }
        catch (Exception error)
        {
            Save(new(latest, "blocked", Reason: error.Message));
            return false;
        }
    }

    private static bool HasReport(string run, bool matrix) =>
        Directory.EnumerateDirectories(run, "ias-*").Any(dir =>
        {
            var summary = Path.Combine(dir, "summary.tsv");
            if (!File.Exists(summary) || File.Exists(Path.Combine(dir, "coverage.tsv")) != matrix) return false;
            var rows = File.ReadLines(summary).Skip(1).ToArray();
            if (rows.Length == 0 || rows.Any(row => row.Split('\t').ElementAtOrDefault(1) != "PASS")) return false;
            var expected = matrix
                ? File.ReadLines(Path.Combine(dir, "pairs.tsv")).Skip(1).Select(line => line.Split('\t')[0]).ToArray()
                : new[] { "forward", "reverse", "repi", "springfield", "batch", "rollback" };
            return rows.Select(line => line.Split('\t')[0]).Order().SequenceEqual(expected.Order());
        });

    private static IEnumerable<string> Files(string root)
    {
        foreach (var path in Directory.EnumerateFiles(root)) yield return path;
        foreach (var child in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (child.Name is "bin" or "obj" or "__pycache__" or ".git" || child.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var path in Files(child.FullName)) yield return path;
        }
    }

    private static string Fingerprint(IEnumerable<string> files, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var path in files.Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            hash.AppendData(Encoding.UTF8.GetBytes($"{path}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\n"));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static async Task<int> RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 dotnet test。");
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().ConfigureAwait(false);
            throw;
        }
        return process.ExitCode;
    }
}
