using System.Diagnostics;
using Microsoft.Win32;

namespace HD2SourceMigration.IasConversion;

public sealed record IasPythonProbe(string Path, string? Version, bool Lua, string Status)
{
    public bool Ready => Version != null;
    public bool Numpy { get; init; }
}

public sealed record IasPythonStatus(IasPythonProbe Managed, IasPythonProbe SystemPython)
{
    public IasPythonProbe? Select(bool physics) =>
        new[] { Managed, SystemPython }.FirstOrDefault(p=>p.Ready && (!physics || p.Lua));
}

// This layer only discovers and probes interpreters. Launching a preview never downloads anything.
public static class IasPreviewPython
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "HD2ModManager", "IasPreviewPython");
    public static string PrivateExe => Path.Combine(Root,"runtime","python.exe");
    private static readonly SemaphoreSlim Gate = new(1,1);
    private static (IasPythonStatus Status,long Time)? cached;
    private const string Probe = """
        import sys, json, math, re, struct, zipfile, copy, typing
        print(sys.version.split()[0], flush=True)
        try:
            from lupa.luajit21 import LuaRuntime
            assert LuaRuntime(register_eval=False,register_builtins=False).eval("6*7") == 42
            print("lua-ok")
        except Exception:
            print("lua-missing")
        try:
            import numpy as np
            np.linalg.solve(np.eye(2), np.ones(2))
            print("numpy-ok")
        except Exception:
            print("numpy-missing")
        """;

    internal static IEnumerable<string> SystemCandidates()
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p=>p.Trim().Trim('"')).Where(Path.IsPathFullyQualified)
            .Select(p=>Path.Combine(p,"python.exe")).ToList();
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            try
            {
                using var key = hive.OpenSubKey(@"Software\Python\PythonCore");
                if (key == null) continue;
                foreach (var version in key.GetSubKeyNames().Where(s=>s.StartsWith("3.",StringComparison.Ordinal)))
                {
                    using var dir = key.OpenSubKey(version+@"\InstallPath");
                    if (dir?.GetValue("") is string path && Path.IsPathFullyQualified(path))
                        paths.Add(Path.Combine(path,"python.exe"));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return paths.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(p=>!p.StartsWith(Root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)
                && !p.StartsWith(@"\\",StringComparison.Ordinal) && File.Exists(p))
            .OrderBy(p=>p.Contains(@"\WindowsApps\",StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsStoreAlias(string exe) =>
        exe.Contains(@"\WindowsApps\",StringComparison.OrdinalIgnoreCase) && new FileInfo(exe).Length == 0;

    public static async Task<IasPythonProbe> ProbeAsync(string exe, CancellationToken ct)
    {
        if (!File.Exists(exe)) return new(exe,null,false,"未安装");
        try
        {
            // Avoid launching the Microsoft Store placeholder.
            if (IsStoreAlias(exe))
                return new(exe,null,false,"仅找到 Windows 商店别名");
            using var proc = new Process { StartInfo = new(exe)
            {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true,
                ArgumentList={"-I","-B","-c",Probe}
            }};
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            proc.Start();
            try
            {
                var stdout = proc.StandardOutput.ReadToEndAsync(timeout.Token);
                var stderr = proc.StandardError.ReadToEndAsync(timeout.Token);
                await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await stderr.ConfigureAwait(false);
                var lines = (await stdout.ConfigureAwait(false)).Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
                if (proc.ExitCode == 0 && lines.Length >= 3 && Version.TryParse(lines[^3],out var v) && v.Major == 3 && v.Minor >= 10)
                {
                    bool lua = lines[^2] == "lua-ok", numpy = lines[^1] == "numpy-ok";
                    return new(exe,v.ToString(),lua,$"Python {v} · " + (lua ? "LuaJIT 可用" : "缺少可用的 lupa")
                        + (numpy ? " · NumPy 可用" : " · NumPy 不可用")) { Numpy = numpy };
                }
                return new(exe,null,false,"Python 不兼容或启动失败");
            }
            finally
            {
                if (!proc.HasExited) proc.Kill(entireProcessTree:true);
                await proc.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(exe,null,false,"检测超时"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return new(exe,null,false,"无法启动 Python"); }
    }

    public static async Task<string> ResolveAsync(bool physics, CancellationToken ct, string? bundled = null)
    {
        var status = await DetectAsync(false,ct).ConfigureAwait(false);
        if (status.Select(physics) is { } available) return available.Path;
        // An official packaging job already has a temporary SDK interpreter.
        // Keep that offline fallback without installing or changing the SDK.
        if (bundled != null)
        {
            var sdk = await ProbeAsync(bundled,ct).ConfigureAwait(false);
            if (sdk.Ready && (!physics || sdk.Lua)) return sdk.Path;
        }
        throw new InvalidOperationException(physics
            ? "物理计算需要 Python 和 lupa。请打开 IAS 页的「Python 环境」安装或检查。"
            : "模型工具需要 Python。请打开 IAS 页的「Python 环境」安装或检查。");
    }

    public static async Task<IasPythonStatus> DetectAsync(bool refresh, CancellationToken ct)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!refresh && cached is { } prior && Environment.TickCount64-prior.Time < 60000 &&
                prior.Status.Managed.Ready == File.Exists(PrivateExe) &&
                (!prior.Status.SystemPython.Ready || File.Exists(prior.Status.SystemPython.Path)))
                return prior.Status;
            var local = await ProbeAsync(PrivateExe,ct).ConfigureAwait(false);
            IasPythonProbe system = new("",null,false,"未找到 Python");
            foreach (var path in SystemCandidates())
            {
                ct.ThrowIfCancellationRequested();
                var candidate = await ProbeAsync(path,ct).ConfigureAwait(false);
                if (!system.Ready || candidate.Lua) system = candidate;
                if (system.Lua) break;
            }
            var result = new IasPythonStatus(local,system);
            cached = (result,Environment.TickCount64);
            return result;
        }
        finally { Gate.Release(); }
    }
}
