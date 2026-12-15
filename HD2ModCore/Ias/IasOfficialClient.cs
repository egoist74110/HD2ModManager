using Microsoft.Win32;

namespace HD2ModCore.Ias;

public sealed record IasOfficialInstallation(Version Version, string? Directory, string? Uninstaller);

/// <summary>在 Windows 卸载登记里找已安装的官方 IAS 客户端（管理器更新服务与命令行共用）。</summary>
public static class IasOfficialClient
{
	public static string GamePackage(string directory)
	{
		var nested = Path.Combine(directory, "app", "Assets", "Patch", "Game.zip");
		return File.Exists(nested) ? nested : Path.Combine(directory, "Assets", "Patch", "Game.zip");
	}

	public static IasOfficialInstallation? Find()
	{
		if (!OperatingSystem.IsWindows()) return null;
		const string uninstall = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
		IasOfficialInstallation? latest = null;
		foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
		foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
		{
			using var root = RegistryKey.OpenBaseKey(hive, view);
			using var entries = root.OpenSubKey(uninstall);
			if (entries is null) continue;
			foreach (var name in entries.GetSubKeyNames())
			{
				using var entry = entries.OpenSubKey(name);
				if (entry?.GetValue("DisplayName") is not string display ||
					!(display.StartsWith("HD2 综合护甲系统", StringComparison.OrdinalIgnoreCase) ||
					  display.StartsWith("HD2 Integrated Armor System", StringComparison.OrdinalIgnoreCase) ||
					  display.StartsWith("HD2-IAS", StringComparison.OrdinalIgnoreCase)))
					continue;
				if (!Version.TryParse(entry.GetValue("DisplayVersion") as string, out var version)) continue;
				var directory = entry.GetValue("InstallLocation") as string;
				if (directory is not null && !Path.IsPathFullyQualified(directory)) directory = null;
				if (latest is null || Compare(version, latest.Version) > 0 ||
					(Compare(version, latest.Version) == 0 && latest.Directory is null && directory is not null))
					latest = new(version, directory, entry.GetValue("UninstallString") as string);
			}
		}
		return latest;
	}

	private static int Compare(Version left, Version right) => Normalize(left).CompareTo(Normalize(right));
	private static Version Normalize(Version version) =>
		new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
}
