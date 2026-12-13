using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using HD2ModCore.Ias;
using HD2ModCore.Updates;
using Microsoft.Win32;

namespace HD2ModManager.Services.Ias;

public sealed class IasInstallerUpdateService
{
    // Display only. Update after real conversion regression, never gate compatibility on it.
    public const string ReferenceVersion = "2.0.8";

    private sealed record CheckState(DateOnly? AutomaticCheckDay = null, string? LatestVersion = null, string? NotifiedVersion = null,
        string? LatestNotes = null, string? PendingRegressionVersion = null, DateOnly? VerifiedDay = null);
    private sealed record OfficialInstallation(Version Version, string? Directory, string? Uninstaller);

    private readonly NotificationService _notifications;
    private readonly string _cacheRoot;
    private readonly UpdateNetwork _network;
    private readonly Func<Version?> _readInstalled;
    private readonly Func<string, CancellationToken, Task<string>> _runInstaller;
    private readonly Func<string, IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> _deploy;
    private readonly Func<bool> _isGameRunning;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _lifetime = new();
    private CheckState _state;
    private DispatcherTimer? _timer;
    private Task<IasInstallerRelease?>? _check;
    private IasRegressionTrigger? _regression;
    private Task _regressionTask = Task.CompletedTask;

    public IasInstallerUpdateService(NotificationService notifications, string cacheRoot, UpdateNetwork network,
        Func<Version?> readInstalled,
        Func<string, IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> deploy, Func<bool> isGameRunning,
        TimeProvider? clock = null, Func<string, CancellationToken, Task<string>>? runInstaller = null)
    {
        _notifications = notifications;
        _cacheRoot = cacheRoot;
        _network = network;
        _readInstalled = readInstalled;
        _runInstaller = runInstaller ?? RunInstallerAsync;
        _deploy = deploy;
        _isGameRunning = isGameRunning;
        _clock = clock ?? TimeProvider.System;
        _state = ReadState();
    }

    public event Action? Changed;
    public string? LatestVersion => _state.LatestVersion;
    public string? LatestNotes => _state.LatestNotes;
    public string? PendingRegressionVersion => _state.PendingRegressionVersion;
    public Version? InstalledVersion { get; private set; }
    public string? Error { get; private set; }
    public bool IsChecking { get; private set; }
    public bool HasUpdate => InstalledVersion is { } installed && Version.TryParse(LatestVersion, out var latest) &&
        Compare(installed, latest) < 0;
    private string StatePath => Path.Combine(_cacheRoot, "official-release.json");

    public void Start()
    {
        _regression = IasRegressionTrigger.FromEnvironment();
        _timer = new DispatcherTimer(TimeSpan.FromMinutes(15), DispatcherPriority.Background,
            (_, _) => _ = CheckAsync(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        _ = CheckAsync();
    }

    public Task<IasInstallerRelease?> CheckAsync(bool manual = false)
    {
        if (_lifetime.IsCancellationRequested) return Task.FromResult<IasInstallerRelease?>(null);
        if (IsChecking) return _check!;
        ReadInstalled();
        var today = DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
        if (!manual && _state.AutomaticCheckDay == today)
        {
            if (_state.VerifiedDay == today) CheckRegression();
            Changed?.Invoke();
            return Task.FromResult<IasInstallerRelease?>(null);
        }
        return _check = CheckCoreAsync(today);
    }

    private async Task<IasInstallerRelease?> CheckCoreAsync(DateOnly today)
    {
        IsChecking = true;
        Error = null;
        try
        {
            Changed?.Invoke();
            var release = await IasInstallerRelease.GetLatestAsync(_network.Direct, _lifetime.Token);
            _state = _state with
            {
                LatestVersion = release.Version, LatestNotes = release.Notes, VerifiedDay = today,
                PendingRegressionVersion = release.Version != LatestVersion ? release.Version : PendingRegressionVersion
            };
            CheckRegression();
            if (HasUpdate && _state.NotifiedVersion != release.Version)
            {
                _state = _state with { NotifiedVersion = release.Version };
                _notifications.Show($"IAS {release.Version} 可更新。到 IAS 页面点击「更新 IAS」。",
                    NotificationLevel.Info, TimeSpan.FromSeconds(10), "IAS", "ias-official-update");
            }
            return release;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return null; }
        catch (Exception exception)
        {
            Error = exception.Message;
            LogService.Warn($"检查 IAS 官方版本失败：{exception.Message}");
            return null;
        }
        finally
        {
            IsChecking = false;
            if (!_lifetime.IsCancellationRequested)
            {
                _state = _state with { AutomaticCheckDay = today };
                SaveState();
                Changed?.Invoke();
            }
        }
    }

    private void CheckRegression()
    {
        if (_regression is null || LatestVersion is not { } latest || !_regressionTask.IsCompleted) return;
        _regressionTask = ObserveRegressionAsync(_regression, latest, _lifetime.Token);
    }

    private async Task ObserveRegressionAsync(IasRegressionTrigger trigger, string latest, CancellationToken token)
    {
        try
        {
            var verified = await Task.Run(() => trigger.CheckAsync(latest, token), token);
            if (token.IsCancellationRequested || latest != LatestVersion || verified is null) return;
            _state = _state with { PendingRegressionVersion = verified.Value ? null : latest };
            SaveState();
            Changed?.Invoke();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { LogService.Warn($"IAS 开发回归未完成：{error.Message}"); }
    }

    public async Task<IasOperationResult> DownloadAndInstallAsync(IProgress<IasPageProgress> progress, CancellationToken token)
    {
        progress.Report(new("正在查找 IAS 安装器…", null, null, true));
        var release = await CheckAsync(manual: true).WaitAsync(token)
            ?? throw new InvalidOperationException(Error ?? "无法获取 IAS 官方安装器。");
        return await InstallReleaseAsync(release, progress, token);
    }

    internal Task<IasInstallerRelease[]> ListVersionsAsync() =>
        IasInstallerRelease.GetStableAsync(_network.Direct, _lifetime.Token);

    internal async Task<IasOperationResult> InstallReleaseAsync(IasInstallerRelease release,
        IProgress<IasPageProgress> progress, CancellationToken token)
    {
        var asset = release.Installer;
        var folder = Path.Combine(_cacheRoot, "installers");
        Directory.CreateDirectory(folder);
        using var lease = new FileStream(Path.Combine(folder, ".download.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        UpdateDownloader.CleanupParts(folder);
        var installer = Path.Combine(folder, asset.Name);
        if (!File.Exists(installer) || new FileInfo(installer).Length != asset.Size ||
            !string.Equals(await UpdateDownloader.Sha256FileAsync(installer, token), asset.Digest![7..], StringComparison.OrdinalIgnoreCase))
        {
            var source = _network.Source();
            await UpdateDownloader.DownloadAsync(source.Fetch, asset, installer, token, new DownloadOptions
            {
                SourceFailed = source.Failed,
                OnProgress = (received, total) => progress.Report(new($"正在下载 IAS {release.Version}",
                    total is > 0 ? received * 100d / total.Value : null,
                    $"{received / 1048576d:0.0} / {total / 1048576d:0.0} MB", true))
            });
        }

        token.ThrowIfCancellationRequested();
        progress.Report(new($"正在自动安装 IAS {release.Version}", null, null, false));
        var package = await _runInstaller(installer, token);
        InstalledVersion = null;
        ReadInstalled();
        Changed?.Invoke();
        if (!IsInstalled(release.Version))
            throw new InvalidOperationException($"安装后检测到 IAS {InstalledVersion?.ToString() ?? "版本未知"}，与目标 {release.Version} 不符，未部署引导包。");
        var result = await DeployWhenReadyAsync(package, progress, token);
        return result.Success ? result with { Message = $"IAS {release.Version} 已安装并部署到当前配置。" } : result;
    }

    internal bool IsInstalled(string version) => InstalledVersion is { } current && Compare(current, Version.Parse(version)) == 0;

    public Task<IasOperationResult> DeployInstalledAsync(IProgress<IasPageProgress> progress, CancellationToken token) =>
        DeployWhenReadyAsync(FindGamePackage(ReadOfficialDirectory() ??
            throw new InvalidOperationException("找不到已安装的 IAS 客户端。")), progress, token);

    private async Task<IasOperationResult> DeployWhenReadyAsync(string package, IProgress<IasPageProgress> progress, CancellationToken token)
    {
        if (_isGameRunning())
        {
            progress.Report(new("等待游戏退出", null, "IAS 已安装，退出游戏后会自动部署。", true));
            while (_isGameRunning())
                await Task.Delay(TimeSpan.FromSeconds(2), _clock, token);
        }
        token.ThrowIfCancellationRequested();
        return await _deploy(package, progress, token);
    }

    private static async Task<string> RunInstallerAsync(string installer, CancellationToken token)
    {
        var directory = FindOfficialInstallation()?.Directory ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "HD2 IAS");
        var start = new ProcessStartInfo(installer) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(installer)! };
        foreach (var argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/DIR=" + directory })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("无法打开 IAS 安装器。");
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"IAS 安装器未完成安装（退出码 {process.ExitCode}）。");

        var package = FindGamePackage(directory);
        var client = Path.Combine(Path.GetDirectoryName(package)!, "..", "..", "HD2综合护甲系统.exe");
        var product = FileVersionInfo.GetVersionInfo(Path.GetFullPath(client)).ProductVersion?.Split('+')[0];
        if (!Version.TryParse(product, out var actual) || FindOfficialInstallation() is not { } installed ||
            Compare(installed.Version, actual) != 0)
            throw new InvalidOperationException("IAS 客户端与安装登记版本不一致，未部署引导包。请关闭 IAS 客户端后重试。");
        return package;
    }

    private static string FindGamePackage(string directory)
    {
        var package = Path.Combine(directory, "app", "Assets", "Patch", "Game.zip");
        if (File.Exists(package)) return package;
        package = Path.Combine(directory, "Assets", "Patch", "Game.zip");
        if (File.Exists(package)) return package;
        throw new FileNotFoundException("IAS 客户端已安装，但安装目录没有官方引导包 Assets/Patch/Game.zip。", package);
    }

    public async Task StopAsync()
    {
        _timer?.Stop();
        _timer = null;
        _lifetime.Cancel();
        if (_check is not null) await _check;
        await _regressionTask;
        _lifetime.Dispose();
    }

    public static Version? ReadOfficialVersion() => FindOfficialInstallation()?.Version;
    internal static string? ReadOfficialDirectory() => FindOfficialInstallation()?.Directory;

    internal async Task<IasOperationResult> UninstallClientAsync(CancellationToken token)
    {
        var installed = FindOfficialInstallation();
        if (installed is not null)
        {
            var directory = installed.Directory ?? throw new InvalidOperationException("找不到 IAS 官方安装目录。");
            var registered = installed.Uninstaller?.Trim();
            var path = registered?.StartsWith('"') == true ? registered.Split('"')[1] : registered;
            if (path is null || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                    StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(path).StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new FileNotFoundException("找不到注册的 IAS 官方卸载程序。", path);
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = directory };
            foreach (var argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 IAS 卸载程序。");
            await process.WaitForExitAsync(token);
            if (process.ExitCode != 0 || FindOfficialInstallation() is not null)
                return new(false, $"IAS 客户端卸载未完成（退出码 {process.ExitCode}）。", []);
        }
        ReadInstalled();
        Changed?.Invoke();
        return new(true, "IAS 已卸载。", []);
    }

    private static OfficialInstallation? FindOfficialInstallation() =>
        IasOfficialClient.Find() is { } found ? new(found.Version, found.Directory, found.Uninstaller) : null;

    private static int Compare(Version left, Version right) => Normalize(left).CompareTo(Normalize(right));
    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private void ReadInstalled()
    {
        try { InstalledVersion = _readInstalled(); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or
            UnauthorizedAccessException or System.Security.SecurityException)
        {
            LogService.Warn($"读取 IAS 安装版本失败：{exception.Message}");
        }
    }

    private CheckState ReadState()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<CheckState>(File.ReadAllText(StatePath)) ?? new() : new(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            LogService.Warn($"读取 IAS 更新缓存失败：{exception.Message}");
            return new();
        }
    }

    private void SaveState()
    {
        var temporary = StatePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(_cacheRoot);
            File.WriteAllText(temporary, JsonSerializer.Serialize(_state));
            File.Move(temporary, StatePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogService.Warn($"保存 IAS 更新缓存失败：{exception.Message}");
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogService.Warn($"清理 IAS 更新缓存失败：{exception.Message}");
            }
        }
    }
}
