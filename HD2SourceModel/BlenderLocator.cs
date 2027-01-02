using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace HD2SourceModel;

public static class BlenderLocator
{
    internal static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HD2ModManager");
    private static string Cache => Path.Combine(Home, "blender.path");
    public static Func<IEnumerable<string>>? SteamLibraries { get; set; }
    public static Func<string?, string?>? PickExecutable { get; set; }

    public enum Source { EnvironmentVariable, Saved, Detected, Missing }

    public static (string? Path, Source Origin) Inspect()
    {
        var configured = Environment.GetEnvironmentVariable("HD2_BLENDER");
        if (IsCompatible(configured)) return (configured, Source.EnvironmentVariable);
        string? cached = null;
        try { if (File.Exists(Cache)) cached = File.ReadAllText(Cache).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (IsCompatible(cached)) return (cached, Source.Saved);
        var found = Candidates().Distinct(StringComparer.OrdinalIgnoreCase).FirstOrDefault(IsCompatible);
        return (found, found == null ? Source.Missing : Source.Detected);
    }

    public static void Save(string path)
    {
        if (!IsCompatible(path))
            throw new FileNotFoundException("请选择 Blender 5.3 的 blender.exe。");
        Directory.CreateDirectory(Home);
        File.WriteAllText(Cache, path);
    }

    public static string Resolve()
    {
        var (path, origin) = Inspect();
        if (origin is Source.EnvironmentVariable or Source.Saved) return path!;
        if (PickExecutable is { } pick)
        {
            var selected = pick(path) ?? throw new OperationCanceledException("已取消 Blender 设置。");
            Save(selected);
            return selected;
        }
        if (path == null)
            throw new FileNotFoundException("未找到 Blender 5.3，请指定该版本的 blender.exe 或设置 HD2_BLENDER。");
        try { Save(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return path;
    }

    public static bool IsCompatible(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path)) return false;
        if (!OperatingSystem.IsWindows()) return Path.GetFileName(path) == "blender";
        if (!Path.GetFileName(path).Equals("blender.exe", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.ProductName == "Blender" && v.FileMajorPart == 5 && v.FileMinorPart == 3;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }

    private static IEnumerable<string> Candidates()
    {
        if (!OperatingSystem.IsWindows()) yield break;
        foreach (var path in Registered()) yield return path;
        foreach (var root in SteamLibraries?.Invoke() ?? [])
            yield return Path.Combine(root, "steamapps", "common", "Blender", "blender.exe");
        var roots = new List<string> { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs") };
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
            foreach (string folder in new[] { "Program Files", "ProgramData", "Apps", "Programs", "" })
                roots.Add(Path.Combine(drive.Name, folder));
        foreach (var root in roots)
            foreach (string folder in new[] { @"Blender Foundation\Blender 5.3", "Blender 5.3", "Blender" })
                yield return Path.Combine(root, folder, "blender.exe");
    }

    [SupportedOSPlatform("windows")]
    private static List<string> Registered()
    {
        var result = new List<string>();
        foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using var app = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\blender.exe");
                if (app?.GetValue("") is string exe) result.Add(exe.Trim('"'));
                using var uninstall = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (var key in uninstall?.GetSubKeyNames() ?? [])
                {
                    using var entry = uninstall!.OpenSubKey(key);
                    if (entry?.GetValue("DisplayName") is string name && name.StartsWith("Blender", StringComparison.OrdinalIgnoreCase)
                        && entry.GetValue("InstallLocation") is string folder)
                        result.Add(Path.Combine(folder, "blender.exe"));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return result;
    }
}
