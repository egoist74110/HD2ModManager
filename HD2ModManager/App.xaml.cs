using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using HD2ModCore.Infrastructure.Diagnostics;
using HD2ModCore.Localization;
using HD2ModManager.Services;
using HD2ModManager.ViewModels;

namespace HD2ModManager
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        private const int RenderThreadFailureHResult = unchecked((int)0x88980406);
        private const string SoftwareRenderingArgument = "--software-rendering";
        private readonly UiExceptionNotice _uiExceptionNotice = new();
        private Guid _diagnosticSessionOperation;

        protected override void OnStartup(StartupEventArgs e)
        {
            // 必须最先执行：判断是否全新安装要看 settings.json，后面的步骤会创建它。
            SettingsService.InitializeLanguage(CultureInfo.CurrentUICulture.Name);
            if (Array.Exists(e.Args, argument => string.Equals(argument, SoftwareRenderingArgument, StringComparison.OrdinalIgnoreCase)))
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
                LogService.Info("管理器已按启动参数启用 WPF 软件渲染。");
            }
            _diagnosticSessionOperation = DiagnosticOperations.Journal.Record(DiagnosticAction.ManagerSession, DiagnosticResult.Started, DiagnosticTrigger.Automatic);
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            // 启动时把设置里的三项 lua 相关项同步到静态字段：部署阶段读静态字段，不读磁盘。
            // 必须**三项都同步**——只同步护甲映射模式的话，物理模式会停在默认的「关闭」，
            // 于是设置页显示"已开启"、部署却不带物理运行时（2026-11-01 实机踩过：
            // 一局下来既没有物理，日志也没被创建）。
            Services.SettingsService.ApplyToLuaDeployment();
            // 建包用的全局几何参数（头部缩放比例）走同一套：Core 的重构建只读静态字段，
            // 启动这一次不同步，用户改过的值不会生效，而日志里看不出任何异常。
            Services.SettingsService.ApplyToVpkBuild();
            ApplyLocalization();
            DispatcherUnhandledException += (_, args) =>
            {
                args.Handled = true;
                if (_uiExceptionNotice.GetMessage(args.Exception) is not { } message)
                    return;

                RecordUnhandledException(args.Exception);
                LogService.Error($"Unhandled UI exception: {args.Exception}");
                if (args.Exception.HResult == RenderThreadFailureHResult)
                    LogRenderFailureContext();
                MessageBox.Show(message, "HD2 Mod Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            };
            // 命令行程序的位置随布局而变（开发构建在管理器旁边、发布包在 bin\ 下）。
            // 启动时记一条：VPK 导入或换甲失败时，日志里能直接看出当时找的是哪个位置。
            var cli = HD2ModCore.Infrastructure.Hd2ModCliLocator.TryResolve();
            LogService.Info(cli is null
                ? $"命令行程序未找到；已查找：{HD2ModCore.Infrastructure.Hd2ModCliLocator.DescribeSearchedLocations()}"
                : $"命令行程序：{cli}");
            UiPerformanceDiagnostics.Start();
            // App.xaml uses StartupUri, so the base implementation creates the
            // first window. Start diagnostics before it so the initial page load
            // and startup synchronization are included in the trace.
            // 采集默认关闭（HD2_UI_DIAG=1 打开），打开后写 logs/trace_*.log。
            base.OnStartup(e);
            HD2SourceModel.BlenderLocator.SteamLibraries = HD2ModCore.Infrastructure.GameDataLocator.DiscoverCandidateLibraries;
            HD2SourceModel.BlenderLocator.PickExecutable = detected => Dispatcher.Invoke(() =>
                Views.EnvironmentWindow.ConfigureBlender(MainWindow, detected));

            // 外观映射的档位在这一版变了（真映射停用，选项改成 关闭 / 独占 boot / 外置加载器兼容）。
            // 如果存档里是旧口径，告诉用户一声——他们的设置含义变了，但不应丢功能。
            // 必须等主窗口 Loaded 之后再弹：OnStartup 阶段 MainWindow 还没显示，
            // AppDialog 拿不到 owner，弹出来会被主窗口盖住。
            if (SettingsService.LastMappingModeWasMigrated)
            {
                var caption = L.T("外观映射设置已转换");
                var text =
                    L.T("游戏这一版改了护甲注册表文件的校验方式：写过的文件一进游戏就会闪退。因此「真映射」这一档已停用，外观映射改为三档：关闭 / 独占 boot / 外置加载器兼容。\n\n你原来的设置已经自动换算到新口径，当前实际生效的是：")
                    + HD2ModCore.Domain.ArmorMappingModes.DisplayName(HD2ModCore.Infrastructure.LuaDeploymentService.MappingMode)
                    + L.T("。映射内容没有丢失。\n\n如果这不是你想要的那一档，去设置页的 lua 卡片里改。");
                Dispatcher.InvokeAsync(
                    () => Views.AppDialog.Show(MainWindow, text, caption, MessageBoxButton.OK, MessageBoxImage.Information),
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            DiagnosticOperations.Journal.Record(DiagnosticAction.ManagerSession, DiagnosticResult.Completed, DiagnosticTrigger.Automatic, _diagnosticSessionOperation);
            FlushDiagnosticJournal();
            UiPerformanceDiagnostics.Stop();
            AppUpdateService.Instance?.Dispose();
            SettingsService.FlushAsync().GetAwaiter().GetResult();
            base.OnExit(e);
        }

        private void LogRenderFailureContext()
        {
            var shell = MainWindow?.DataContext as ShellViewModel;
            Window? activeWindow = null;
            foreach (Window window in Windows)
            {
                if (!window.IsActive)
                    continue;

                activeWindow = window;
                break;
            }

            var leftPage = shell?.LeftPage?.GetType().Name ?? "none";
            var rightPage = shell is { IsSplitView: true } ? shell.RightPage?.GetType().Name : null;
            var windowType = activeWindow?.GetType().Name ?? "none";
            LogService.Info($"WPF render failure context: mode={RenderOptions.ProcessRenderMode}, window={windowType}, leftPage={leftPage}, rightPage={rightPage ?? "none"}");
        }

        private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            if (e.ExceptionObject is Exception exception)
            {
                RecordUnhandledException(exception);
                LogService.Error($"Unhandled process exception: {exception}");
            }
            if (e.IsTerminating) FlushDiagnosticJournal();
        }

        private static void RecordUnhandledException(Exception exception)
            => DiagnosticOperations.Journal.Record(DiagnosticAction.ManagerException, DiagnosticResult.Failed,
                code: exception.GetType().Name, errorNumber: exception.HResult);

        private static void FlushDiagnosticJournal()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { DiagnosticOperations.Journal.FlushAsync(timeout.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }

        private static void ApplyLocalization()
        {
            var culture = new CultureInfo(L.Language);
            if (L.Language == L.English)
                CultureInfo.CurrentUICulture = CultureInfo.DefaultThreadCurrentUICulture = culture;
            FrameworkElement.LanguageProperty.OverrideMetadata(
                typeof(FrameworkElement),
                new FrameworkPropertyMetadata(
                    System.Windows.Markup.XmlLanguage.GetLanguage(culture.IetfLanguageTag)));
        }

        internal sealed class UiExceptionNotice
        {
            private bool _renderThreadFailureReported;

            internal string? GetMessage(Exception exception)
            {
                if (exception.HResult != RenderThreadFailureHResult)
                    return L.F($"管理器遇到未处理错误，详情已写入 logs：{L.Message(exception)}");

                // The native dialog pumps window messages and WPF can report the failed renderer again.
                if (_renderThreadFailureReported)
                    return null;

                _renderThreadFailureReported = true;
                return L.T("管理器的界面渲染失败，请关闭并重新打开管理器。错误代码 0x88980406，详情已写入日志。");
            }
        }
    }
}
