using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;

namespace HD2SourceModel;

public static class BlenderProject
{
    private static readonly SemaphoreSlim Gate = new(1);
    public static string IndexPath(string path)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path))));
        return Path.Combine(BlenderLocator.Home, "BlendIndex", key + ".json");
    }

    // Gate protects the single most recent export. Always import a fresh editable model.
    private sealed record Export(string Source, string Tool, List<(string Path, string Hash)> Dependencies, byte[] Glb, string[] Panels, bool Kkbp);
    private static Export? recent;

    internal static string Fingerprint(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    internal static bool Unchanged(IEnumerable<(string Path, string Hash)> inputs)
    {
        try
        {
            foreach (var (path, hash) in inputs)
                if (hash.Length == 0 ? File.Exists(path) : Fingerprint(path) != hash) return false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static EmbeddedCharacterArchive Open(string path, CancellationToken cancellationToken, IProgress<string>? progress)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到 Blender 工程。", path);
        var blender = BlenderLocator.Resolve();
        Gate.Wait(cancellationToken);
        try
        {
            var tool = $"{blender}|{File.GetLastWriteTimeUtc(blender).Ticks}";
            if (recent is { } hit && hit.Source == path && hit.Tool == tool && Unchanged(hit.Dependencies))
            {
                progress?.Report("正在复用 Blender 导出并读取模型。");
                return AvatarAssetArchive.Import(path, (byte[])hit.Glb.Clone(), new AvatarPackage(), hit.Panels, hit.Kkbp);
            }
            progress?.Report("正在用 Blender 导出模型与贴图。");
            recent = null;
            var work = Directory.CreateTempSubdirectory("hd2-blend-");
            try { return ConvertProject(blender, path, work.FullName, tool, cancellationToken); }
            finally { work.Delete(true); }
        }
        finally { Gate.Release(); }
    }

    private static EmbeddedCharacterArchive ConvertProject(string exe, string path, string work, string tool, CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        var sourceHash = Fingerprint(path);
        var script = Path.Combine(work, "export.py");
        foreach (var file in new[] { "blend_export.py", "kkbp_layers.py" })
        {
            using var source = typeof(BlenderProject).Assembly.GetManifestResourceStream($"HD2SourceModel.{file}")
                ?? throw new InvalidDataException($"缺少 Blender 工程读取脚本 {file}。");
            using var output = File.Create(file == "blend_export.py" ? script : Path.Combine(work, file));
            source.CopyTo(output);
        }

        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = work, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "--background", "--factory-startup", "--disable-autoexec", "--python-exit-code", "1",
                "--python", script, "--", path, work }
        };
        start.Environment["PYTHONUTF8"] = "1";
        cancellationToken.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("无法启动 Blender 5.3。");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        try { process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            process.WaitForExit();
            Task.WhenAll(stdout, stderr).GetAwaiter().GetResult();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Blender 读取超过 5 分钟，已结束本次导入。");
        }
        var log = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        var json = Path.Combine(work, "index.json");
        if (File.Exists(json))
        {
            var target = IndexPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(json, target, true);
        }
        if (process.ExitCode != 0 || !File.Exists(json))
            throw new InvalidDataException("Blender 工程读取失败：" + log[Math.Max(0, log.Length - 1200)..]);
        using var index = JsonDocument.Parse(File.ReadAllBytes(json));
        var glb = Path.Combine(work, "model.glb");
        if (!index.RootElement.GetProperty("skinned").GetBoolean()) return GlbAssetArchive.Open(glb);
        if (new FileInfo(glb).Length > 256L << 20) throw new InvalidDataException("导出模型超过 256 MiB，请隐藏不需要的部件或缩小贴图。");
        var bytes = File.ReadAllBytes(glb);
        var panels = index.RootElement.TryGetProperty("double_sided_panels", out var names)
            ? names.Deserialize<string[]>() ?? [] : Array.Empty<string>();
        var kkbp = index.RootElement.TryGetProperty("kkbp", out var kk) && kk.GetBoolean();
        var result = AvatarAssetArchive.Import(path, (byte[])bytes.Clone(), new AvatarPackage(), panels, kkbp);
        if (index.RootElement.GetProperty("dependencies").Deserialize<string[]>() is { } paths)
        {
            try
            {
                var inputs = new List<(string Path, string Hash)> { (path, sourceHash) };
                foreach (var dependency in paths.Distinct(StringComparer.Ordinal))
                {
                    if (File.GetLastWriteTimeUtc(dependency) >= started) return result;
                    // Missing optional KKBP masks must also invalidate the export when added.
                    inputs.Add((dependency, File.Exists(dependency) ? Fingerprint(dependency) : string.Empty));
                }
                if (File.GetLastWriteTimeUtc(path) < started)
                    recent = new(path, tool, inputs, bytes, panels, kkbp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return result;
    }
}
