using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using HD2ModCore.Updates;
using HD2ModManager.Services;
using HD2ModManager.ViewModels;
using HD2ModManager.Views;

namespace UiSnapshot;

// 临时诊断：真实点“重新测速”，看界面线程是否被卡住或陷入通知循环。用完删除。
internal static class SpeedTestProbe
{
    private static string _log = "probe.log";

    private static void Log(string text)
    {
        lock (typeof(SpeedTestProbe)) File.AppendAllText(_log, $"{DateTime.Now:HH:mm:ss.fff} {text}{Environment.NewLine}");
    }

    private sealed class Host : IAppUpdateHost
    {
        public AppUpdater Updater { get; }
        public InstalledPackage? Package => new("1.1.15", "complete");
        public event Action? Changed;
        public int Raised;

        public Host(string fastest, bool real, string preset)
        {
            var dir = Path.Combine(Path.GetTempPath(), "hd2-probe-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(dir, "config"));
            if (preset == "mirror")
                File.WriteAllText(Path.Combine(dir, "config", "app-update.json"),
                    """{"DownloadSource":"Mirror","MirrorId":"gh-proxy","SourceChosen":true,"SpeedTest":{"At":"2026-12-01T00:00:00Z","Results":[{"Id":"","Host":"GitHub 直连","BytesPerSecond":1},{"Id":"gh-proxy","Host":"gh-proxy.com","BytesPerSecond":900},{"Id":"fastgit","Host":"fastgit.cc","BytesPerSecond":500}]}}""");
            FetchFn fake = async (url, _, ct) =>
            {
                var host = new Uri(url).Host;
                await Task.Delay(host == fastest ? 20 : 300, ct);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[SourceSpeedTest.MinBytes * 4]) };
            };
            Updater = new AppUpdater(new AppUpdaterOptions
            {
                Current = "1.1.15", Repo = "egoist74110/HD2ModManager", Variant = "complete",
                ConfigDir = Path.Combine(dir, "config"), RunDir = Path.Combine(dir, "run"),
                Raw = real ? null : fake, FirstCheckDelay = TimeSpan.FromDays(1), CheckInterval = TimeSpan.FromDays(1),
            });
            Updater.Changed += () =>
            {
                var n = Interlocked.Increment(ref Raised);
                var p = Updater.View().Prefs;
                if (n <= 8 || n is 100 or 101 or 102)
                    Log($"changed #{n} mode={p.DownloadSource} mirror='{p.MirrorId}' testing={Updater.View().SpeedTesting}{Environment.NewLine}{""}");
                if (n > 2000) return; // 打断循环，让探针能结束
                var dispatcher = Application.Current?.Dispatcher;
                _ = dispatcher?.InvokeAsync(() => Changed?.Invoke());
            };
        }
    }

    private static string Selected(Window window) => string.Join(",", VisualTree.All<System.Windows.Controls.ComboBox>(window)
        .Where(c => c.DisplayMemberPath == "Label").Select(c => $"{c.SelectedValue}|visible={c.IsVisible}"));

    public static int Run(string[] args)
    {
        // probe <log> <fastestHost> <preset: fresh|mirror> [real]
        _log = Path.GetFullPath(args[1]);
        var fastest = args[2];
        var preset = args[3];
        var real = args.Length > 4;
        var app = new HD2ModManager.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.InitializeComponent();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"CRASH: {e.ExceptionObject}");
        var errors = 0;
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            if (Interlocked.Increment(ref errors) <= 2) Log($"UI Exception: {e.Exception}");
        };
        var beat = Stopwatch.StartNew();
        long lastBeat = 0;
        new Thread(() =>
        {
            Thread.Sleep(150_000);
            Log($"WATCHDOG: UI thread stuck, last heartbeat {(beat.ElapsedMilliseconds - Interlocked.Read(ref lastBeat)) / 1000}s ago");
            Environment.Exit(3);
        }) { IsBackground = true }.Start();

        var host = new Host(fastest, real, preset);
        var vm = new AppUpdateSectionViewModel(host) { IsSettingsOpen = true };
        var window = new Window { Width = 860, Height = 1000, Content = new AppUpdateCard { DataContext = vm } };
        window.Show();
        long maxGap = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            var now = beat.ElapsedMilliseconds;
            if (lastBeat != 0) maxGap = Math.Max(maxGap, now - lastBeat);
            Interlocked.Exchange(ref lastBeat, now);
        };
        timer.Start();

        void Wait(int ms)
        {
            var frame = new DispatcherFrame();
            var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            t.Tick += (_, _) => { t.Stop(); frame.Continue = false; };
            t.Start();
            Dispatcher.PushFrame(frame);
        }

        Wait(1500);
        for (var click = 1; click <= 2; click++)
        {
            var before = host.Raised;
            maxGap = 0;
            Log($"--- click {click} (preset={preset}, fastest={fastest}, real={real})");
            window.Dispatcher.BeginInvoke(() => vm.SpeedTestCommand.Execute(null));
            Wait(100);
            var deadline = beat.ElapsedMilliseconds + (real ? 60_000 : 6_000);
            while (beat.ElapsedMilliseconds < deadline) Wait(250);
            Log($"RESULT click {click}: changed={host.Raised - before} maxUiGapMs={maxGap} testing={host.Updater.View().SpeedTesting} errors={errors} mirrorBox='{Selected(window)}'");
        }
        Log("DONE");
        return 0;
    }
}
