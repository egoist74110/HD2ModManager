using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using HD2ModCore.Ias;
using HD2SourceMigration.IasPackaging;
using HD2ModManager.Services;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.ViewModels;

public sealed class IasPageViewModel : FullWorkspacePageViewModel
{
    private const string InstallerDownloadKey = "ias:official-installer";
    private static string DropPrompt => L.T("把 IAS Mod、普通护甲 Mod、求生 VPK 或 GMod/PMX/GLB/FBX/VRM/Unity 包/VRChat 模型拖到窗口任意位置");
    private static readonly IasConfirmation PhysicsConfirmation = new(L.T("关掉管理器物理？"),
        L.T("IAS 接管潜兵身上的护甲，和带物理的普通 Mod 会冲突。NPC 不受影响。关闭管理器物理后，管理器物理 Mod 不再生效。以后可以在设置里重新打开。"),
        L.T("关掉物理"), CancelLabel: L.T("先不关"));
    private static readonly IasConfirmation LuaConfirmation = new(L.T("关掉管理器内置 Lua？"),
        L.T("IAS 启用时，也建议关掉管理器的内置 Lua。以后可以在设置里重新打开。"),
        L.T("关掉内置 Lua"), CancelLabel: L.T("先不关"));
    private static readonly IasConfirmation CombinedConfirmation = new(L.T("关掉管理器的物理和内置 Lua？"),
        L.T("IAS 接管潜兵身上的护甲，和带物理的普通 Mod 会冲突。NPC 不受影响。关闭管理器物理后，管理器物理 Mod 不再生效。也建议关掉管理器的内置 Lua。以后可以在设置里重新打开这两项。"),
        L.T("全部关掉"), CancelLabel: L.T("先不关"));
    private static readonly IasConfirmation GraphicsRiskConfirmation = new(L.T("打开 ReShade 滤镜？"),
        L.T("ReShade 和 DLSS 是 IAS 作者提供的可选/实验功能，会注入游戏画面；联网游戏存在被反作弊误判的可能，出问题请关闭。"),
        L.T("我知道了，打开"));
    private readonly IIasModuleService _service;
    private readonly IIasPageDialogs _dialogs;
    private readonly NotificationService _notifications;
    private readonly IasOperationQueue _queue;
    private readonly IasInstallerUpdateService? _installerUpdates;
    private readonly Func<string, string?> _findModName;
    private readonly Action<string> _openMod;
    private readonly Action<IasVpkTargets>? _saveVpkTargets;
    private readonly Action? _openSettings;
    private IasVpkTargets? _savedVpkTargets;
    private IasCharacterRow? _expandedCharacter;
    private CancellationTokenSource? _loadTargets;
    private IasCharacterRow? _armorCharacter;
    private CancellationTokenSource? _loadArmor;
    private CancellationTokenSource? _loadVpkTargets;
    private bool _vpkTargetsResolved;
    private Task _vpkCatalogTask = Task.CompletedTask;
    private string? _vpkTargetError;
    private IasPageStatus _status = new(IasStatusKind.Checking, null, null, null, null,
        IasModuleService.OfficialReleaseUrl, null, null);
    private bool _active;
    private bool _disposed;
    private IasOptionPromptViewModel? _optionPrompt;
    private IasPartMenuViewModel? _partMenu;
    private readonly SemaphoreSlim _optionGate = new(1, 1);
    private readonly SynchronizationContext? _ui = SynchronizationContext.Current;
    private bool _refreshPending;
    private bool _recoveryPending;
    private DispatcherTimer? _gameProcessTimer;
    private bool _offerConflictsAfterRefresh;
    private bool? _pendingProfileEnabled;
    private bool _isBusy;
    private BackgroundTaskItem? _observedTask;
    private bool _observedQueue;
    private bool _confirmingQueueItem;
    private string[]? _hoverPaths;
    private bool _hoverHasSupportedFile;
    private string? _windowDropHint;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _chooseLibrary;
    private CancellationTokenSource? _operation;
    private TaskCompletionSource? _operationCompletion;
    private CancellationTokenSource? _resultExpiry;
    private IasPageProgress? _progress;
    private IasOperationResult? _result;
    private bool _areWarningsExpanded;
    private IReadOnlyList<IasCharacterRow> _characters = [];
    private IReadOnlyList<IasCharacterGroup> _characterGroups = IasCharacterGroup.Create([]);
    private bool _roleScanPending;
    private bool _manualRoleScan;
    private DateTimeOffset? _lastRoleScan;
    private string? _flashRoleId;
    private readonly HashSet<string> _updatedRoles = new(StringComparer.Ordinal);

    public IasPageViewModel(IIasModuleService service, IIasPageDialogs dialogs, NotificationService notifications,
        Func<string, string?> findModName, Action<string> openMod, IasOperationQueue queue,
        IasVpkTargets? savedVpkTargets = null, Action<IasVpkTargets>? saveVpkTargets = null, Action? openSettings = null,
        Action<string>? openLibraryMod = null, IasInstallerUpdateService? installerUpdates = null)
    {
        _openSettings = openSettings;
        _service = service;
        _dialogs = dialogs;
        _notifications = notifications;
        _queue = queue;
        _installerUpdates = installerUpdates;
        _findModName = findModName;
        _openMod = openMod;
        _savedVpkTargets = savedVpkTargets;
        _saveVpkTargets = saveVpkTargets;
        VpkArmor = new(L.T("护甲"), choice => SaveVpkTarget(false, choice));
        VpkHelmet = new(L.T("头盔"), choice => SaveVpkTarget(true, choice));
        ResetVpkTargetsCommand = new(_ =>
        {
            _savedVpkTargets = new(null, null);
            _saveVpkTargets?.Invoke(_savedVpkTargets);
            Reset(VpkArmor);
            Reset(VpkHelmet);
            OnPropertyChanged(nameof(VpkTargetWarning));
            OnPropertyChanged(nameof(HasManualTargets));

            static void Reset(IasTargetPickerViewModel picker)
            {
                var choices = picker.Choices.SourceCollection.Cast<IasTargetChoice>().ToArray();
                picker.SetChoices(choices, choices.FirstOrDefault(), choices.Length == 0);
            }
        });
        Title = L.T("IAS 综合护甲系统");
        _service.OptionChooser = ChooseOptionsAsync;
        _service.PartChooser = ChoosePartsAsync;

        PrimaryCommand = new(_ => ExecutePrimaryAsync(), _ => CanWrite && PrimaryActionText is not null);
        UninstallCommand = new(_ => UninstallAsync(), _ => CanWrite && ShowUninstallIas);
        TurnOffPhysicsCommand = new(_ => ConfirmTurnOffPhysicsAsync(), _ => CanWrite && ShowTurnOffPhysics);
        TurnOffLuaCommand = new(_ => ConfirmTurnOffLuaAsync(), _ => CanWrite && ShowTurnOffLua);
        ChooseLibraryModCommand = new(_ => ChooseLibraryModAsync(), _ => CanChooseLibraryMod);
        ConvertCharacterCommand = new(character => ConvertAsync(character as IasCharacterRow), CanQueueConversion);
        CloseConversionCommand = new(_ => CloseConversion());
        StartConversionCommand = new(character => StartConversionAsync(character as IasCharacterRow), CanQueueConversion);
        ReselectPartsCommand = new(value => ReselectPartsAsync(value as IasCharacterRow),
            value => _service is IIasRebuildService && value is IasCharacterRow { CanChooseParts: true } && CanQueueConversion(value));
        RebuildCharacterCommand = new(value => RebuildAsync(value as IasCharacterRow),
            value => _service is IIasRebuildService && value is IasCharacterRow { CanRebuild: true } && CanQueueConversion(value));
        PhysicsPreviewCommand = new(value =>
        {
            if (value is IasCharacterRow row && _service is IIasPhysicsPreviewService preview)
                _dialogs.PreviewPhysics(preview, row.Id, row.Name);
        }, value => _service is IIasPhysicsPreviewService && value is IasCharacterRow { IsRegistered: true } row
            && Characters.Contains(row) && _active);
        FillSocketsCommand = new(_=>FillSocketsAsync(), _=> CanWrite && IsReady && _service is IIasPhysicsPreviewService { PreviewGameData:not null }
            && Characters.Any(r=>r.IsRegistered));
        EditModelCommand = new(value =>
        {
            if (value is IasCharacterRow row && _service is IIasPhysicsPreviewService service)
            {
                _dialogs.EditModel(service, row.Id, row.Name);
                if (_active) _ = RequestRoleScan(manual: true);
            }
        }, value => PhysicsPreviewCommand.CanExecute(value));
        RetargetCharacterCommand = new(value => ToggleArmorAsync(value as IasCharacterRow ??
            Characters.FirstOrDefault(row => row.Id == _result?.RetargetRoleId)), value =>
            value is IasCharacterRow row ? CanQueueConversion(row) && row.CanRetarget : CanRetargetResult);
        CloseArmorCommand = new(_ => CloseArmor());
        ApplyArmorCommand = new(value => ApplyArmorAsync(value as IasCharacterRow), CanQueueConversion);
        RemoveCharacterCommand = new(character => RemoveAsync(character as IasCharacterRow), CanQueueConversion);
        CancelCommand = new(_ => CancelOperation(), _ => CanCancel);
        CancelWaitingCommand = new(value =>
        {
            if (value is IasQueuedOperation { Task.Status: BackgroundTaskStatus.Queued } item) item.Task.Cancel();
        });
        DownloadInstallerCommand = new(_ => DownloadInstallerAsync(), _ => CanDownloadInstaller);
        UpdateInstallerCommand = new(_ => UpdateInstalledAsync(), _ => CanDownloadInstaller);
        ToggleVersionsCommand = new(_ => ToggleVersionsAsync(), _ => CanChooseVersion && !_loadingVersions);
        ToggleRenderSourcesCommand = new(_ =>
        {
            RenderSourcesOpen = !RenderSourcesOpen;
            OnPropertyChanged(nameof(RenderSourcesOpen));
            OnPropertyChanged(nameof(RenderSourcesLabel));
        });
        ToggleFeaturesCommand = new(_ =>
        {
            FeaturesOpen = !FeaturesOpen;
            OnPropertyChanged(nameof(FeaturesOpen));
            OnPropertyChanged(nameof(FeaturesLabel));
        });
        SwitchVersionCommand = new(_ => SwitchVersionAsync(), _ => CanSwitchVersion);
        CheckInstallerUpdateCommand = new(async _ =>
        {
            if (_installerUpdates is null) return;
            _lastManualCheck = null;
            if (await _installerUpdates.CheckAsync(manual: true) is null || !_active || _disposed) return;
            _lastManualCheck = DateTime.Now;
            NotifyState();
            _refreshPending = true;
            await RefreshPendingAsync();
        }, _ => !_disposed && _installerUpdates is { IsChecking: false });
        OpenOfficialPageCommand = new(_ => { OpenOfficialPage(); return Task.CompletedTask; }, _ => !_disposed);
        OpenCreatedModCommand = new(_ => OpenCreatedMod(), _ => CanAct && CanOpenCreatedMod);
        RefreshRolesCommand = new(_ => RequestRoleScan(manual: true), _ => _active && !IsScanningRoles && !_roleScanPending);
        SwapCharacterCommand = new(value =>
        {
            var row = value as IasCharacterRow ?? Characters.FirstOrDefault(item => item.Id == _result?.SwapRoleId);
            return row is null ? Task.CompletedTask : SetCharacterEnabledAsync(row, true);
        }, value => CanToggleCharacter && (value is IasCharacterRow { IsToggling: false } || CanSwapResult));
        OpenLibraryCharacterCommand = new(value =>
        {
            if (value is IasCharacterRow { LibraryModId: { } id }) (openLibraryMod ?? _openMod)(id);
        });
        ToggleReShadeCommand = new(_ => SetReShadeAsync(!ReShadeEnabled), _ => CanToggleReShade);
        SelectDlssCommand = new(value => SetDlssAsync((IasDlssMode)value!),
            value => value is IasDlssMode mode && CanSelectDlss(mode));
        RepairGraphicsCommand = new(_ => RunOperationAsync(_service.InstallOrUpdateAsync), _ => CanWrite && IsReady && ShowGraphicsRepair);
        RedeployLoaderCommand = new(_ => RedeployLoaderAsync(), _ => CanWrite && ShowRedeploy);
        ToggleFirstPersonCommand = new(_ => ToggleFirstPersonAsync(), _ => CanToggleFirstPerson);
        ToggleSquadCommand = new(_ => ToggleSquadAsync(), _ => CanToggleSquad);
        ToggleStockCommand = new(_ => ToggleStockAsync(), _ => CanToggleStock);
        InstallGraphicsCommand = new(_ => InstallGraphicsAsync(), _ => CanEditGraphics && (!GfxInstalled || GfxDirty));
        ToggleGfxEnabledCommand = new(_ => SetGraphicsEnabledAsync(!GfxEnabled), _ => CanEditGraphics && GfxInstalled);
        UninstallGraphicsCommand = new(_ => UninstallGraphicsAsync(), _ => CanEditGraphics && (GfxInstalled || OfficialGraphics?.PackInLibrary == true));
        CheckGraphicsCommand = new(_ => CheckGraphicsAsync(), _ => CanEditGraphics && GfxInstalled);
        ToggleGfxShaderCommand = new(_ => { _gfxShader = !GfxShader; NotifyState(); }, _ => CanEditGraphics);
        ToggleGfxFogCommand = new(_ => { _gfxFog = !GfxFog; NotifyState(); }, _ => CanEditGraphics && GfxShader);
        ToggleGfxCapeCommand = new(_ => { _gfxCape = !GfxCape; NotifyState(); }, _ => CanEditGraphics && GfxShader);
    }

    public AsyncRelayCommand PrimaryCommand { get; }
    public AsyncRelayCommand UninstallCommand { get; }
    public AsyncRelayCommand TurnOffPhysicsCommand { get; }
    public AsyncRelayCommand TurnOffLuaCommand { get; }
    public AsyncRelayCommand ChooseLibraryModCommand { get; }
    public AsyncRelayCommand ConvertCharacterCommand { get; }
    public RelayCommand CloseConversionCommand { get; }
    public AsyncRelayCommand StartConversionCommand { get; }
    public AsyncRelayCommand ReselectPartsCommand { get; }
    public AsyncRelayCommand RebuildCharacterCommand { get; }
    public RelayCommand EditModelCommand { get; }
    public AsyncRelayCommand FillSocketsCommand { get; }
    public RelayCommand PhysicsPreviewCommand { get; }
    public AsyncRelayCommand RetargetCharacterCommand { get; }
    public RelayCommand CloseArmorCommand { get; }
    public AsyncRelayCommand ApplyArmorCommand { get; }
    public IasTargetPickerViewModel VpkArmor { get; }
    public IasTargetPickerViewModel VpkHelmet { get; }
    public RelayCommand ResetVpkTargetsCommand { get; }
    public bool HasManualTargets => _savedVpkTargets?.Body is not null || _savedVpkTargets?.Helmet is not null;
    public string? VpkTargetWarning => _loadVpkTargets is not null && !_vpkTargetsResolved ? L.T("正在读取 IAS 底子装备…")
        : _vpkTargetError ?? (VpkArmor.NeedsSelection || VpkHelmet.NeedsSelection
            ? L.F($"底子{(VpkArmor.NeedsSelection && VpkHelmet.NeedsSelection ? L.T("护甲和头盔") : VpkArmor.NeedsSelection ? L.T("护甲") : L.T("头盔"))} 在当前 IAS 或游戏中已失效，请重选。")
            : null);
    public AsyncRelayCommand RemoveCharacterCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand CancelWaitingCommand { get; }
    public AsyncRelayCommand DownloadInstallerCommand { get; }
    public AsyncRelayCommand UpdateInstallerCommand { get; }
    public AsyncRelayCommand ToggleVersionsCommand { get; }
    public RelayCommand ToggleFeaturesCommand { get; }
    public RelayCommand ToggleRenderSourcesCommand { get; }
    public bool FeaturesOpen { get; private set; }
    public bool ShowFeatures => ShowIasToggle || UsesOfficialBootstrap || ShowIasFeatures;
    public bool ShowIasFeatures => ShowFirstPerson || ShowStock || ShowSquad;
    public string FeaturesLabel => FeaturesOpen ? L.T("收起功能设置 ▴") : L.T("功能设置 ▾");
    public bool CanSetHighQualityPhysics => ShowFeatures && CanWrite;
    public bool HighQualityPhysics
    {
        get => _service.HighQualityPhysics;
        set
        {
            if (!CanSetHighQualityPhysics) return;
            _service.HighQualityPhysics = value;
            OnPropertyChanged(nameof(HighQualityPhysics));
            OnPropertyChanged(nameof(PhysicsQualityHint));
        }
    }
    public string PhysicsQualityHint => HighQualityPhysics
        ? L.T("已开启，容易大幅掉帧，不推荐。裙子逐节碰撞身体，几乎不穿模。对新转换和用原文件重构的 MMD 模型生效。")
        : L.T("不推荐开启，容易大幅掉帧。关闭时使用轻量物理，裙子跟随大腿摆动，偶尔会轻微穿模。");
    public bool CanSetAnimeRendering => UsesOfficialBootstrap && CanWrite;
    public bool AnimeRendering
    {
        get => _service.AnimeRendering;
        set
        {
            if (!CanSetAnimeRendering) return;
            _service.AnimeRendering = value;
            OnPropertyChanged(nameof(AnimeRendering));
        }
    }
    public IReadOnlyList<IasRenderSourceRow> RenderSources => _renderSources ??=
        [.. IasRenderSources.All.Select(source => new IasRenderSourceRow(source.Key, _service, () =>
        {
            OnPropertyChanged(nameof(RenderSourcesLabel));
            OnPropertyChanged(nameof(RenderSourcesHint));
        }))];
    private IReadOnlyList<IasRenderSourceRow>? _renderSources;
    public bool RenderSourcesOpen { get; private set; }
    public string RenderSourcesLabel => RenderSourcesOpen
        ? L.F($"适用来源 · 已选 {RenderSources.Count(s => s.Enabled)} / {RenderSources.Count} ▴")
        : L.F($"适用来源 · 已选 {RenderSources.Count(s => s.Enabled)} / {RenderSources.Count} ▾");
    public string RenderSourcesHint => RenderSources.Any(s => s.Enabled)
        ? L.T("没有勾选的来源保留原来的渲染。求生之路 2、GMod 和 IAS 原包的作者可能自带渲染，默认不勾选。")
        : L.T("一个来源都没勾选，lilToon 渲染不会生效。");
    public AsyncRelayCommand SwitchVersionCommand { get; }
    public AsyncRelayCommand CheckInstallerUpdateCommand { get; }
    public AsyncRelayCommand OpenOfficialPageCommand { get; }
    public RelayCommand OpenCreatedModCommand { get; }
    public AsyncRelayCommand ToggleReShadeCommand { get; }
    public AsyncRelayCommand SelectDlssCommand { get; }
    public AsyncRelayCommand RepairGraphicsCommand { get; }
    public AsyncRelayCommand RedeployLoaderCommand { get; }
    public AsyncRelayCommand ToggleFirstPersonCommand { get; }
    public AsyncRelayCommand ToggleSquadCommand { get; }
    public AsyncRelayCommand ToggleStockCommand { get; }
    public AsyncRelayCommand InstallGraphicsCommand { get; }
    public AsyncRelayCommand ToggleGfxEnabledCommand { get; }
    public AsyncRelayCommand UninstallGraphicsCommand { get; }
    public AsyncRelayCommand CheckGraphicsCommand { get; }
    public RelayCommand ToggleGfxShaderCommand { get; }
    public RelayCommand ToggleGfxFogCommand { get; }
    public RelayCommand ToggleGfxCapeCommand { get; }
    public AsyncRelayCommand RefreshRolesCommand { get; }
    public AsyncRelayCommand SwapCharacterCommand { get; }
    public RelayCommand OpenLibraryCharacterCommand { get; }

    public IasQueuedOperation? CurrentQueueItem => _queue.Current;
    public IReadOnlyList<IasQueuedOperation> WaitingQueue => _queue.Waiting;
    private bool HasCurrentQueueItem => CurrentQueueItem is not null;
    public bool HasWaitingQueue => _queue.HasWaiting;
    public bool HasQueue => _queue.HasWork;
    public bool IsBusy => _isBusy || HasQueue || _queue.IsPaused;
    private bool CanQueue => _active && !_disposed && !_queue.IsStopping && !GameRunning && !_confirmingQueueItem;
    private bool CanAct => _active && !_disposed && !_queue.IsStopping && !IsBusy;
    private bool CanWrite => CanAct && !GameRunning;
    public bool GameRunning { get; private set; }
    public string GameRunningNotice => L.T("检测到 Helldivers 2 正在运行。请先退出游戏再部署或修改 IAS。");
    public bool ShowIasToggle => _status.UsesOfficialBootstrap || HasInstalledVersion && _status.Kind is
        IasStatusKind.Installed or IasStatusKind.UpdateAvailable or IasStatusKind.FeedUnavailable or IasStatusKind.NotInProfile;
    public bool CanToggleIas => CanWrite && ShowIasToggle;
    public bool IasEnabled
    {
        get => _pendingProfileEnabled ?? _status.EnabledInActiveProfile;
        set => _ = SetIasEnabledAsync(value);
    }
    private bool IsDisabledInProfile => ShowIasToggle && !_status.EnabledInActiveProfile;
    public bool IsReady => ShowIasToggle && _status.EnabledInActiveProfile;
    // 角色开关走 IAS 队列：队列里有操作在跑时照样能拨，排在后面执行；
    // 但总开关/画面/卸载 IAS 这类独占操作进行中仍锁住（它们可能改变 IAS 是否可用）。
    public bool CanToggleCharacter => CanQueue && _operation is null && IsReady;
    public bool CanAcceptDrop => CanQueue && IsReady;
    public bool UsesOfficialBootstrap => _status.UsesOfficialBootstrap;
    public string? BootstrapWarning => _status.OfficialComponents?.BootstrapWarning;
    public bool ShowBootstrapWarning => BootstrapWarning is not null;
    public bool ShowAutoFitEquipment => UsesOfficialBootstrap && !ShowBootstrapWarning &&
        _status.OfficialComponents?.EquipmentSocketsAvailable == true;
    public bool CanAutoFitEquipment => ShowAutoFitEquipment && CanWrite && IsReady;
    public bool AutoFitEquipment
    {
        get => ShowAutoFitEquipment && _service.AutoFitEquipment;
        set
        {
            if (value && !CanAutoFitEquipment) return;
            _service.AutoFitEquipment = value;
            OnPropertyChanged(nameof(AutoFitEquipment));
        }
    }
    public bool FirstPersonEnabled => _status.OfficialComponents?.FirstPersonEnabled == true;
    public bool ShowFirstPerson => _status.OfficialComponents?.FirstPersonAvailable == true;
    private bool CanToggleFirstPerson => CanWrite && ShowFirstPerson &&
        (FirstPersonEnabled || (IsReady && !ShowBootstrapWarning));

    public bool StockEnabled => _status.OfficialComponents?.StockEnabled == true;
    public bool ShowStock => _status.OfficialComponents?.StockAvailable == true;
    private bool CanToggleStock => CanWrite && ShowStock && (StockEnabled || (IsReady && !ShowBootstrapWarning));

    public bool SquadEnabled => _status.OfficialComponents?.SquadEnabled == true;
    public bool ShowSquad => SquadEnabled || _status.OfficialComponents?.SquadAvailable == true;
    public string SquadHint => _status.OfficialComponents?.SquadWarning ??
        L.T("F10 给队友换装，仅自己可见。F4 可改键，队友物理默认关闭。");
    private bool CanToggleSquad => CanWrite && ShowSquad && (SquadEnabled || (IsReady && !ShowBootstrapWarning));

    public bool ShowClientTools => UsesOfficialBootstrap || HasOfficialClient;
    public bool CanUseClientTools => ShowClientTools && CanWrite;
    internal Task OpenPanelToolsAsync(Action<string, string?> show) => RunExclusiveAsync(() =>
    {
        var root = _service.OfficialRoot;
        if (!Directory.Exists(root)) throw new InvalidOperationException(L.T("找不到 IAS 安装目录，请检查官方客户端。"));
        show(root, _service.GameRoot);
        _refreshPending = true;
        return Task.CompletedTask;
    });

    internal Task ImportOfflineUpdateAsync(string file) => RunExclusiveAsync(async () =>
    {
        if (!ShowClientTools) return;
        await ExecuteOperationAsync(async (progress, ct) =>
        {
            progress.Report(new(L.T("正在校验 IAS 离线包"), null, null, true));
            var info = await _service.InspectUpdateAsync(file, ct);
            ct.ThrowIfCancellationRequested();
            if (!_active || !_dialogs.Confirm(new(L.F($"更新到 IAS {info.Version}？"),
                L.T("请先退出官方 IAS 客户端。官方更新助手将更新客户端文件。完成后，请重新部署 IAS 引导包并重启游戏。"), L.T("启动更新"))).HasValue)
                return new(true, L.T("已取消离线更新。"), []);
            progress.Report(new(L.T("正在准备官方更新助手"), null, null, false));
            await _service.StartUpdateAsync(file, info);
            return new(true, L.T("已启动官方更新助手。请等待更新完成，再检查版本并重新部署 IAS。"), []);
        });
    });

    internal Task ToggleSquadAsync()
    {
        if (!CanToggleSquad) return Task.CompletedTask;
        var enable = !SquadEnabled;
        return RunExclusiveAsync(async () =>
        {
            if (enable && !_dialogs.Confirm(new(L.T("启用队友幻化？"),
                L.T("将导入本机 IAS 队友幻化组件并部署到当前配置。请同时启用 IAS 角色。重启游戏后按 F10 给队友换装，效果仅自己可见。"), L.T("启用并部署"))).HasValue) return;
            if (_active) await ExecuteOperationAsync((progress, ct) => _service.SetSquadAsync(enable, progress, ct));
        });
    }

    internal Task ToggleStockAsync()
    {
        if (!CanToggleStock) return Task.CompletedTask;
        var enable = !StockEnabled;
        return RunExclusiveAsync(async () =>
        {
            if (enable && !_dialogs.Confirm(new(L.T("启用老 Mod 免转换幻化？"),
                L.T("官方警告：此组件采用注入方式，可能导致游戏账号被封禁。\n\n将调用本机 IAS 客户端生成组件并部署到当前配置。普通护甲原包改在模组库启用，不再转换成 IAS 角色。已有角色保持不变。"), L.T("了解风险并启用"))).HasValue) return;
            if (_active) await ExecuteOperationAsync((progress, ct) => _service.SetStockAsync(enable, progress, ct));
        });
    }

    internal Task ToggleFirstPersonAsync()
    {
        if (!CanToggleFirstPerson) return Task.CompletedTask;
        var enable = !FirstPersonEnabled;
        return RunExclusiveAsync(async () =>
        {
            if (enable && !_dialogs.Confirm(new(L.T("启用手动第一人称？"),
                L.T("将导入本机 IAS 的第一人称组件并部署到当前配置。请先停用其他第一人称 Mod。进游戏按 F9 切换，可在 F4 面板改键。"), L.T("启用并部署"))).HasValue) return;
            if (_active) await ExecuteOperationAsync((progress, ct) => _service.SetFirstPersonAsync(enable, progress, ct));
        });
    }
    private bool CanChooseLibraryMod => CanQueue && IsReady && _chooseLibrary is null;
    public bool ReShadeEnabled => _status.Graphics?.ReShadeEnabled == true;
    public IasDlssMode DlssMode => _status.Graphics?.Dlss ?? IasDlssMode.Off;
    public bool DlssOff => DlssMode == IasDlssMode.Off;
    public bool DlssFrameGeneration => DlssMode == IasDlssMode.FrameGeneration;
    public bool DlssNeuralRendering => DlssMode == IasDlssMode.NeuralRendering;
    public bool CanToggleReShade => CanWrite && IsReady && _status.Graphics is not null && (_status.HasGraphicsPackages || ReShadeEnabled);
    public bool CanToggleDlss => CanWrite && IsReady && ReShadeEnabled;
    // ---- IAS 2.0 画面增强：官方客户端的画面组件 + DLSS 启动包 ----
    private static readonly IasConfirmation OfficialGraphicsRiskConfirmation = new(L.T("安装画面组件？"),
        L.T("ReShade 和 DLSS 会注入游戏画面；联网游戏存在被反作弊误判的可能，出问题请卸载。确认后才会写入文件。"), L.T("我了解，继续"));
    private bool? _gfxShader, _gfxFog, _gfxCape;   // 还没应用的开关改动；null 表示跟随官方状态
    private string? _gfxCheckText;

    public IasOfficialGraphicsStatus? OfficialGraphics => _status.OfficialGraphics;
    public bool ShowOfficialGraphics => UsesOfficialBootstrap;
    public bool ShowLegacyGraphics => !UsesOfficialBootstrap;
    private bool CanEditGraphics => CanWrite && OfficialGraphics is not null;
    public bool GfxEditable => CanEditGraphics;
    public bool GfxInstalled => OfficialGraphics?.Installed == true;
    public bool GfxShader => _gfxShader ?? OfficialGraphics?.Components.Shader ?? true;
    public bool GfxFog => GfxShader && (_gfxFog ?? OfficialGraphics?.Components.Fog ?? true);
    public bool GfxCape => GfxShader && (_gfxCape ?? OfficialGraphics?.Components.Cape ?? false);
    public bool GfxFogEditable => CanEditGraphics && GfxShader;
    public bool GfxDirty => OfficialGraphics is { Installed: true } graphics && (GfxShader != graphics.Components.Shader ||
        GfxFog != graphics.Components.Fog || GfxCape != graphics.Components.Cape);
    public bool GfxPackDeployed => OfficialGraphics?.PackDeployed == true;
    /// <summary>画面增强是否开着：组件已装且启动包在当前配置里。</summary>
    public bool GfxEnabled => GfxInstalled && GfxPackDeployed;

    public Task SetGraphicsEnabledAsync(bool enabled) => !CanEditGraphics || !GfxInstalled || enabled == GfxEnabled
        ? Task.CompletedTask
        : RunOperationAsync((progress, ct) => _service.SetOfficialGraphicsEnabledAsync(enabled, progress, ct));
    public bool ShowGfxError => OfficialGraphics is null && GraphicsError is not null;
    public string? GfxCheckText => _gfxCheckText;
    public bool HasGfxCheckText => _gfxCheckText is not null;
    public string GfxInstallLabel => GfxInstalled ? L.T("应用更改") : L.T("安装组件");
    public string GfxComponentText => OfficialGraphics is not { } graphics ? L.T("正在读取…") : graphics.Components.Variant switch
    {
        null => L.T("未安装"),
        "NeuralRendering" => L.T("已安装 · DLSS5 神经渲染"),
        "EffectsOnly" => L.T("已安装 · 仅 ReShade 效果"),
        _ => L.T("已安装 · 旧版帧生成组件（点「应用更改」换成 DLSS5）")
    };
    public string GfxPackText => OfficialGraphics is null ? "—" : GfxPackDeployed ? L.T("已部署（画面增强已打开）") :
        GfxInstalled ? L.T("已关闭（组件仍保留）") : L.T("等待组件");
    public bool GfxLoaderIsMdl => OfficialGraphics?.Components.Loader == "Mdl";
    public string GfxLoaderText => OfficialGraphics?.Components.Loader switch
    {
        "Mdl" => L.T("当前生效：MDL3 前置"),
        "IasGraphics" => L.T("当前生效：支持 DLSS5 的 IAS 自带前置"),
        "Ias" => L.T("当前生效：IAS 自带前置"),
        null => "—",
        _ => L.T("当前生效：未识别的前置")
    };
    public bool ShowGfxLoaderWarning => GfxInstalled && !GfxLoaderIsMdl &&
        (OfficialGraphics?.Components.Loader != "IasGraphics" || GfxPackNeedsUpdate);
    private bool GfxPackNeedsUpdate => OfficialGraphics?.Components.Package is "Different" or "SettingsOnly";
    public string GfxLoaderWarningText => OfficialGraphics?.Components.Loader switch
    {
        "IasGraphics" => L.T("请用本机 IAS 重新生成并部署 DLSS5 启动包。"),
        "Ias" => L.T("检测到旧版 IAS 前置。请重新部署新版「不用 MDL」引导包，并用本机 IAS 重新生成 DLSS5 启动包。"),
        _ => L.T("未检测到支持画面增强的前置。请部署新版 IAS 自带前置或 MDL3 前置。")
    };
    private bool Mdl3Enabled => _status.Mdl3Enabled;

    public Task RedeployLoaderAsync()
    {
        if (!CanWrite || !UsesOfficialBootstrap) return Task.CompletedTask;
        return RunExclusiveAsync(async () =>
        {
            if (_dialogs.ChooseBootstrapLoader(Mdl3Enabled) is not bool useMdl || !_active) return;
            await ExecuteOperationAsync((progress, ct) => _service.RedeployBootstrapAsync(useMdl, progress, ct));
        });
    }

    private async Task InstallGraphicsAsync()
    {
        if (!CanEditGraphics) return;
        var firstInstall = !GfxInstalled;
        await RunExclusiveAsync(async () =>
        {
            if (firstInstall && !_dialogs.Confirm(OfficialGraphicsRiskConfirmation).HasValue) return;
            var (shader, fog, cape) = (GfxShader, GfxFog, GfxCape);
            if (!_active) return;
            if (await ExecuteOperationAsync((progress, ct) => _service.InstallOfficialGraphicsAsync(shader, fog, cape, progress, ct)))
                (_gfxShader, _gfxFog, _gfxCape, _gfxCheckText) = (null, null, null, null);
        });
    }

    private Task UninstallGraphicsAsync() => !CanEditGraphics ? Task.CompletedTask : ConfirmAndRunAsync(
        new(L.T("卸载画面组件"), L.T("将卸载 ReShade、DLSS 组件，并把 DLSS 启动包从模组库和配置里移除。"), L.T("卸载")),
        async (_, progress, ct) =>
        {
            var result = await _service.UninstallOfficialGraphicsAsync(progress, ct);
            if (result.Success) (_gfxShader, _gfxFog, _gfxCape, _gfxCheckText) = (null, null, null, null);
            return result;
        });

    private Task CheckGraphicsAsync() => !CanEditGraphics ? Task.CompletedTask : RunExclusiveAsync(async () =>
    {
        if (!_active) return;
        await ExecuteOperationAsync(async (progress, ct) =>
        {
            var result = await _service.CheckOfficialGraphicsAsync(progress, ct);
            if (!result.Success) return result;
            _gfxCheckText = result.Message;
            return new(true, L.T("检查完成。"), []);
        });
    });

    public bool ShowGraphicsRepair =>HasInstalledVersion && !_status.HasGraphicsPackages && _status.Graphics is not null;
    public string? GraphicsError => _status.GraphicsError is { } error ? L.Message(error) : null;
    public bool HasGraphicsError => GraphicsError is not null;
    private bool CanSelectDlss(IasDlssMode mode) => CanToggleDlss &&
        (mode == IasDlssMode.Off || _status.HasGraphicsPackages && Enum.IsDefined(mode));
    public bool HasInstalledVersion => !string.IsNullOrWhiteSpace(_status.InstalledVersion);
    public string InstalledCompatibility => IasModuleState.IsVerifiedVersion(_status.InstalledVersion)
        ? L.F($"IAS {_status.InstalledVersion} · 已验证") : L.F($"IAS {_status.InstalledVersion} · 未经验证的新版本");
    public bool ShowConflictWarning => HasInstalledVersion && _status.EnabledInActiveProfile;
    public bool ShowTurnOffPhysics => ShowConflictWarning && _status.PhysicsOn;
    public bool ShowTurnOffLua => ShowConflictWarning && _status.BuiltInLuaOn;
    public bool ShowMappingWarning => ShowConflictWarning && _status.MappingInUse;
    public IReadOnlyList<IasCharacterRow> Characters => _characters;
    public IReadOnlyList<IasCharacterGroup> CharacterGroups => _characterGroups;
    public string CharacterTitle => L.F($"IAS 角色（{Characters.Count}）");
    public bool IsScanningRoles { get; private set; }
    public string RoleScanText => IsScanningRoles ? L.T("正在扫描 Mod 库…") :
        _lastRoleScan is { } timestamp ? L.F($"已同步 · {timestamp:HH:mm:ss}") : L.T("等待同步");
    public double DropHeight => Characters.Count == 0 ? 180 : 72;
    public bool IsWindowDropHighlighted => _windowDropHint is not null;
    public string DropText => _windowDropHint ?? DropStatusText;
    public string DropHelp => StockEnabled && ShowStock
        ? L.T("在模组库启用原包并部署，重启游戏后按 F4 选择。切换到不支持幻化的版本后，原包保留，F4 外观不可用。")
        : L.T("IAS Mod 直接安装，普通护甲 Mod 和源模型先转成 IAS 再安装");
    private string DropStatusText => _status.Kind == IasStatusKind.Checking ? L.T("正在检查 IAS 状态…")
        : GameRunning ? GameRunningNotice
        : IsReady ? IsBusy ? L.T("IAS 正在处理，可以继续拖入排队") : StockEnabled && ShowStock
            ? L.T("普通护甲拖入后只导入模组库，IAS 包和源模型照常处理")
            : DropPrompt
        : IsDisabledInProfile ? L.T("先打开 IAS")
        : ShouldDeployInstalled && _status.Kind != IasStatusKind.Error ? L.T("点上面的「部署 IAS」后就能添加角色")
        : _status.Kind switch
    {
        IasStatusKind.GameMismatch => L.T("旧版 IAS 与当前游戏不兼容，无法添加旧版角色"),
        IasStatusKind.MissingMdl3 => L.T("先把 MDL3 加进当前配置"),
        IasStatusKind.Error => L.T("先重试检查 IAS 状态"),
        _ => L.T("先安装 IAS 才能添加角色")
    };
    public string? ReleaseNotes => _installerUpdates?.LatestNotes ?? _status.ReleaseNotes;
    public bool HasReleaseNotes => !string.IsNullOrWhiteSpace(ReleaseNotes);
    public bool ShowDownloadSource => !ShowProgress && _status.Kind is IasStatusKind.NotInstalled or IasStatusKind.UpdateAvailable;
    private double? CurrentPercent => CurrentQueueItem?.Task.Progress * 100 ?? _progress?.Percent;
    public bool ShowProgress => _progress is not null || HasCurrentQueueItem;
    public bool CanCancel => CurrentQueueItem?.Task.CanCancel ??
        (_progress?.CanCancel == true && _operation?.IsCancellationRequested == false);
    public bool IsIndeterminate => CurrentPercent is null;
    public double ProgressValue => CurrentPercent is double value && double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0;
    public string? ProgressText => IsIndeterminate ? null : $"{ProgressValue:0}%";
    public string? ProgressDetail => CurrentQueueItem?.Task.Stage ?? (_progress?.Detail is { } detail ? L.Message(detail) : null);
    public bool HasResult => _result is not null && !ShowProgress;
    public bool ResultSuccess => _result?.Success == true;
    public bool ResultWarning => _result?.Warning == true;
    public bool CanSwapResult => _result?.SwapRoleId is { } id && Characters.Any(row => row.Id == id && row.Enabled == false);
    public bool CanRetargetResult => _result?.RetargetRoleId is { } id &&
        Characters.Any(row => row.Id == id && row.CanRetarget && CanQueueConversion(row));
    public bool ResultRetargeted => _result is { Success: true, RetargetRoleId: not null };
    public IReadOnlyList<string> ResultWarnings => _result?.Warnings ?? [];
    public bool HasResultWarnings => ResultWarnings.Count > 0;
    public bool AreWarningsExpanded { get => _areWarningsExpanded; set => SetField(ref _areWarningsExpanded, value); }
    public string? ResultText => HasResultWarnings ? L.F($"{_result?.Message}（{ResultWarnings.Count} 条提示）") : _result?.Message;
    public bool CanOpenCreatedMod => _result is { Success: true, CreatedModId: { } id } && _findModName(id) is not null;

    public string StatusColor => ShowProgress ? "Blue" : IsDisabledInProfile ? "Gray" : _status.Kind switch
    {
        IasStatusKind.Installed => "Green",
        IasStatusKind.UpdateAvailable => "Blue",
        IasStatusKind.GameMismatch or IasStatusKind.MissingMdl3 or IasStatusKind.NotInProfile => "Yellow",
        IasStatusKind.Error => "Red",
        _ => "Gray",
    };

    public string StatusText => CurrentQueueItem?.Task.Name ?? (_progress is { } running ? L.Message(running.Title) : null) ?? (IsDisabledInProfile ? L.T("IAS 已停用（当前配置）") : _status.Kind switch
    {
        IasStatusKind.Checking => L.T("正在检查…"),
        IasStatusKind.NotInstalled => L.T("旧版 IAS 未安装"),
        IasStatusKind.Installed => L.F($"已安装 {_status.InstalledVersion}"),
        IasStatusKind.UpdateAvailable => L.F($"旧版组件可更新至 {_status.LatestVersion}"),
        IasStatusKind.GameMismatch => L.T("旧版 IAS 与当前游戏不兼容"),
        IasStatusKind.MissingMdl3 => L.T("缺少前置 MDL3"),
        IasStatusKind.FeedUnavailable => HasInstalledVersion ? L.F($"已安装 {_status.InstalledVersion}") : L.T("旧版 IAS 未安装"),
        _ => L.T("出错了"),
    });

    public string? StatusDetail => ShowProgress ? null : IsDisabledInProfile
        ? L.T("IAS 和角色都已从当前配置撤下，部件和角色都还在，打开开关即可恢复。") : _status.Kind switch
    {
        IasStatusKind.NotInstalled => L.F($"安装旧版时会下载约 {FormatSize(_status.DownloadBytes)}，默认仅启用护甲部件。"),
        IasStatusKind.UpdateAvailable => L.F($"当前 {_status.InstalledVersion}。"),
        IasStatusKind.GameMismatch => L.Message(_status.Detail),
        IasStatusKind.MissingMdl3 => L.T("先在首页把 MDL3 加进当前配置。"),
        IasStatusKind.FeedUnavailable => L.F($"暂时连不上 IAS 旧版更新源：{L.Message(_status.Message)}"),
        IasStatusKind.Error => L.Message(_status.Message),
        _ => null,
    };
    public bool HasStatusDetail => !string.IsNullOrWhiteSpace(StatusDetail);

    public string? PrimaryActionText => ShowProgress ? null : _status.Kind switch
    {
        IasStatusKind.NotInstalled => L.T("安装旧版 IAS"),
        IasStatusKind.UpdateAvailable => L.T("更新旧版 IAS"),
        IasStatusKind.FeedUnavailable or IasStatusKind.Error => L.T("重试"),
        _ => null,
    };
    public bool HasPrimaryAction => PrimaryActionText is not null;

    private bool HasOfficialClient => _installerUpdates?.InstalledVersion is { Major: >= 2 };
    public bool ShowRedeploy => HasOfficialClient && UsesOfficialBootstrap;
    private bool ShouldDeployInstalled => HasOfficialClient && !UsesOfficialBootstrap;
    public bool ShowUpdateAlongsideDeploy => ShouldDeployInstalled && _installerUpdates?.HasUpdate == true;
    public string UpdateAlongsideText => L.F($"更新到 {_installerUpdates?.LatestVersion}");
    public string? StatusErrorText => !ShowProgress && _status is { Kind: IasStatusKind.Error, Message: { } message } ? L.Message(message) : null;
    public bool HasStatusError => StatusErrorText is not null;
    public bool ShowInstallerAction => !HasOfficialClient || !UsesOfficialBootstrap || _installerUpdates?.HasUpdate == true;
    public bool ShowUninstallIas => HasOfficialClient || HasInstalledVersion || UsesOfficialBootstrap;
    private bool CanDownloadInstaller => !_disposed && !_queue.IsStopping && _installerUpdates is not null && ShowInstallerAction &&
        !_queue.Contains([InstallerDownloadKey]);
    public string InstallerActionText => ShouldDeployInstalled ? L.T("部署 IAS") : _installerUpdates?.HasUpdate == true ||
        (_installerUpdates?.InstalledVersion is null && HasInstalledVersion) ? L.T("更新 IAS") : L.T("下载 IAS");
    public string InstallerStatusColor => ShowProgress ? "Blue" : ShowBootstrapWarning ? "Yellow"
        : _status.Kind == IasStatusKind.Error || ShouldDeployInstalled ? "Yellow"
        : _installerUpdates?.HasUpdate == true ? "Blue"
        : _installerUpdates?.Error is not null ? "Yellow"
        : _installerUpdates?.InstalledVersion is not null ? "Green" : "Gray";
    public string InstallerStatusText => ShowProgress ? StatusText : _installerUpdates switch
    {
        { IsChecking: true } => L.T("正在检查 IAS 更新…"),
        _ when ShowBootstrapWarning => L.T("IAS 引导包待核对"),
        _ when _status.Kind == IasStatusKind.Error => L.T("读取 IAS 状态失败"),
        { InstalledVersion: { } version } when ShouldDeployInstalled => L.F($"IAS {version} 已安装，还没部署"),
        { HasUpdate: true, LatestVersion: { } version } => L.F($"可更新至 IAS {version}"),
        _ when UsesOfficialBootstrap && IasEnabled => L.T("IAS 已部署到当前配置"),
        _ when UsesOfficialBootstrap => L.T("IAS 已在当前配置停用"),
        _ => L.T("下载官方 IAS 安装器")
    };
    private DateTime? _lastManualCheck;
    public string? InstallerStatusDetail => ShowProgress ? null : _installerUpdates switch
    {
        { Error: { } error } => L.F($"检查更新失败：{error}"),
        { IsChecking: false, LatestVersion: { } latest } updates when _lastManualCheck is { } time =>
            updates.IsInstalled(latest) ? L.F($"{time:HH:mm:ss} 检查完成，IAS {latest} 已是最新版本。") :
                L.F($"{time:HH:mm:ss} 检查完成，官方最新版本为 IAS {latest}。"),
        _ => null
    };
    public bool HasInstallerStatusDetail => InstallerStatusDetail is not null;

    private bool _loadingVersions;
    private IasInstallerRelease? _selectedRelease;
    public string VersionSummary =>
        (_installerUpdates?.InstalledVersion is { } installed ? L.F($"当前版本 {installed}") : L.T("未检测到官方客户端")) +
        (_installerUpdates?.LatestVersion is { } latest ? L.F($"    ·    官方最新 {latest}") : "") +
        L.F($"    ·    管理器适配版本 {IasInstallerUpdateService.ReferenceVersion}");
    public bool VersionsOpen { get; private set; }
    public string VersionButtonText => VersionsOpen ? L.T("收起") : L.T("切换版本");
    public string? VersionMessage { get; private set; }
    public IasInstallerRelease[] Releases { get; private set; } = [];
    public bool HasReleases => Releases.Length > 0;
    public IasInstallerRelease? SelectedRelease
    {
        get => _selectedRelease;
        set
        {
            if (_selectedRelease == value) return;
            _selectedRelease = value;
            OnPropertyChanged(nameof(SelectedRelease));
            OnPropertyChanged(nameof(VersionActionText));
            SwitchVersionCommand.RaiseCanExecuteChanged();
        }
    }
    private bool CanChooseVersion => !_disposed && !_queue.IsStopping && _installerUpdates is not null &&
        !_queue.Contains([InstallerDownloadKey]);
    private bool SelectedInstalled => SelectedRelease is { } release && _installerUpdates?.IsInstalled(release.Version) == true;
    public string VersionActionText => SelectedInstalled ? (UsesOfficialBootstrap ? L.T("重新部署") : L.T("部署 IAS")) : L.T("安装并部署");
    private bool CanSwitchVersion => CanChooseVersion && VersionsOpen && !_loadingVersions && !GameRunning &&
        SelectedRelease is { } release && Releases.Contains(release) && (!SelectedInstalled || CanWrite);

    internal async Task ToggleVersionsAsync()
    {
        if (!CanChooseVersion || _loadingVersions) return;
        VersionsOpen = !VersionsOpen;
        Releases = [];
        SelectedRelease = null;
        if (!VersionsOpen) { NotifyState(); return; }
        _loadingVersions = true;
        VersionMessage = L.T("正在读取 IAS 官方稳定版…");
        NotifyState();
        try
        {
            Releases = await _installerUpdates!.ListVersionsAsync();
            SelectedRelease = Releases.FirstOrDefault(r => _installerUpdates.IsInstalled(r.Version))
                ?? Releases.FirstOrDefault(r => r.Version == IasInstallerUpdateService.ReferenceVersion)
                ?? Releases.First();
            VersionMessage = L.T("切换前请退出游戏和 IAS 客户端。");
        }
        catch (Exception e) { VersionMessage = L.F($"获取版本失败，收起后可重试。{L.Message(e)}"); }
        finally { _loadingVersions = false; if (!_disposed) NotifyState(); }
    }

    internal async Task SwitchVersionAsync()
    {
        if (!CanSwitchVersion || SelectedRelease is not { } release) return;
        if (SelectedInstalled)
        {
            if (UsesOfficialBootstrap) await RedeployLoaderAsync();
            else await _queue.EnqueueInstallerDownload(InstallerDownloadKey, _installerUpdates!.DeployInstalledAsync);
            return;
        }
        var warning = release.Version == IasInstallerUpdateService.ReferenceVersion ? "" :
            L.F($"管理器按 IAS {IasInstallerUpdateService.ReferenceVersion} 适配，所选版本的角色转换和游戏内表现可能有差异。");
        if (!_dialogs.Confirm(new(L.F($"切换至 IAS {release.Version}？"),
            L.F($"将安装官方客户端并替换共用引导包。各配置中不兼容的第一人称和老 Mod 幻化组件将停用。普通护甲原包仍在模组库，幻化停用后 F4 不再显示这些外观。{warning}"), L.T("安装并部署"))).HasValue ||
            !CanSwitchVersion || SelectedRelease != release) return;
        VersionsOpen = false;
        NotifyState();
        await _queue.Enqueue(L.T("切换 IAS 版本"), release.Version, [InstallerDownloadKey],
            (progress, token) => _installerUpdates!.InstallReleaseAsync(release, progress, token));
    }

    private Task UpdateInstalledAsync() => CanDownloadInstaller
        ? _queue.EnqueueInstallerDownload(InstallerDownloadKey, _installerUpdates!.DownloadAndInstallAsync)
        : Task.CompletedTask;

    internal Task DownloadInstallerAsync() => CanDownloadInstaller
        ? _queue.EnqueueInstallerDownload(InstallerDownloadKey,
            ShouldDeployInstalled ? _installerUpdates!.DeployInstalledAsync : _installerUpdates!.DownloadAndInstallAsync)
        : Task.CompletedTask;

    public Task EnterAsync()
    {
        if (_active || _disposed) return Task.CompletedTask;
        _active = true;
        _queue.Changed += OnQueueChanged;
        _queue.ResultPublished += OnQueueResult;
        if (_installerUpdates is not null)
        {
            _installerUpdates.Changed += NotifyState;
            _ = _installerUpdates.CheckAsync();
        }
        GameRunning = _service.IsGameRunning();
        if (Dispatcher.FromThread(Thread.CurrentThread) is { } dispatcher)
            _gameProcessTimer = new(TimeSpan.FromSeconds(3), DispatcherPriority.Background, OnGameProcessTick, dispatcher);
        _recoveryPending = true;
        _refreshPending = true;
        ObserveQueue();
        NotifyState();
        return RefreshPendingAsync();
    }

    public void Leave()
    {
        if (!_active) return;
        _active = false;
        _lastManualCheck = null;
        _queue.Changed -= OnQueueChanged;
        _queue.ResultPublished -= OnQueueResult;
        if (_installerUpdates is not null) _installerUpdates.Changed -= NotifyState;
        ObserveTask(null);
        _gameProcessTimer?.Stop();
        _gameProcessTimer = null;
        ClearWindowDrop();
        _refreshPending = false;
        _roleScanPending = false;
        _manualRoleScan = false;
        _flashRoleId = null;
        _updatedRoles.Clear();
        _refresh?.Cancel();
        _chooseLibrary?.Cancel();
        _loadVpkTargets?.Cancel();
        CloseConversion();
        CloseArmor();
        NotifyState();
    }

    private async void OnGameProcessTick(object? sender, EventArgs e)
    {
        var running = _service.IsGameRunning();
        if (running == GameRunning) return;
        GameRunning = running;
        ClearWindowDrop();
        NotifyState();
        if (!running && _recoveryPending)
        {
            _refreshPending = true;
            await RefreshPendingAsync();
        }
    }

    /// <summary>转换前需要用户选外观时显示的卡片；没有要选的时候为 null。</summary>
    public IasOptionPromptViewModel? OptionPrompt
    {
        get => _optionPrompt;
        private set { if (SetField(ref _optionPrompt, value)) OnPropertyChanged(nameof(HasOptionPrompt)); }
    }

    public bool HasOptionPrompt => _optionPrompt is not null;

    private async Task<string[]?> ChooseOptionsAsync(IasOptionPrompt prompt, CancellationToken token)
    {
        await _optionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var card = new IasOptionPromptViewModel(prompt, 1, 1);
            PostToUi(() => OptionPrompt = card);
            using var cancel = token.Register(card.Cancel);
            var picked = await card.Result.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return picked;
        }
        finally
        {
            PostToUi(() => OptionPrompt = null);
            _optionGate.Release();
        }
    }

    /// <summary>打包途中要配部位菜单时显示的卡片。</summary>
    public IasPartMenuViewModel? PartMenu
    {
        get => _partMenu;
        private set { if (SetField(ref _partMenu, value)) OnPropertyChanged(nameof(HasPartMenu)); }
    }

    public bool HasPartMenu => _partMenu is not null;

    private async Task<IReadOnlyList<IasPartPreset>> ChoosePartsAsync(IasPartMenuPrompt prompt, CancellationToken token)
    {
        await _optionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var card = new IasPartMenuViewModel(prompt);
            PostToUi(() => PartMenu = card);
            using var cancel = token.Register(card.Cancel);
            return await card.Result.ConfigureAwait(false);
        }
        finally
        {
            PostToUi(() => PartMenu = null);
            _optionGate.Release();
        }
    }

    private void PostToUi(Action action)
    {
        if (_ui is null) action();
        else _ui.Post(_ => action(), null);
    }

    public override void Dispose()
    {
        _disposed = true;
        _optionPrompt?.Cancel();
        Leave();
        _operation?.Cancel();
        ClearResult();
    }

    public Task StopPageOperationForCloseAsync()
    {
        var current = _operationCompletion?.Task ?? Task.CompletedTask;
        var catalog = _vpkCatalogTask;
        Dispose();
        return Task.WhenAll(current, catalog);
    }

    public bool UpdateWindowDrop(string[] paths)
    {
        if (_hoverPaths is null || !_hoverPaths.SequenceEqual(paths, StringComparer.Ordinal))
        {
            _hoverPaths = paths;
            _hoverHasSupportedFile = paths.Any(IasPackageDetector.MayAccept);
        }
        var accept = CanAcceptDrop && _hoverHasSupportedFile;
        SetWindowDropHint(!CanAcceptDrop ? DropStatusText
            : !accept ? L.T("不支持这些文件") : StockEnabled && ShowStock
                ? L.T("松开后识别文件。普通护甲只导入模组库，不转为 IAS 角色。")
                : L.T("松开后加入 IAS 队列"));
        return accept;
    }

    public void ClearWindowDrop()
    {
        _hoverPaths = null;
        SetWindowDropHint(null);
    }

    private void SetWindowDropHint(string? hint)
    {
        if (_windowDropHint == hint) return;
        _windowDropHint = hint;
        OnPropertyChanged(nameof(DropText));
        OnPropertyChanged(nameof(IsWindowDropHighlighted));
    }

    public Task HandleWindowDropAsync(string[] paths)
    {
        var accept = UpdateWindowDrop(paths);
        ClearWindowDrop();
        if (!accept) return Task.CompletedTask;
        var inputs = paths.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var name = string.Join(L.T("、"), inputs.Select(path => Path.GetFileName(path) is { Length: > 0 } leaf ? leaf : path));
        var service = _service;
        var targets = RequestedTargets();
        return QueueAsync(L.T("添加 IAS 角色"), name, inputs.Select(path => "file:" + path).ToArray(),
            // 拖入直接排队，不弹确认；有问题由识别/转换/安装结果在消息中心报告。
            null,
            (progress, ct) => service.AddAsync(inputs, progress, ct, targets));
    }

    public Task ExecutePrimaryAsync()
    {
        if (!CanWrite) return Task.CompletedTask;
        return _status.Kind switch
        {
            IasStatusKind.NotInstalled or IasStatusKind.UpdateAvailable => RunOperationAsync(_service.InstallOrUpdateAsync, offerConflicts: true),
            IasStatusKind.FeedUnavailable or IasStatusKind.Error => RetryAsync(),
            _ => Task.CompletedTask,
        };
    }

    public async Task SetIasEnabledAsync(bool enabled)
    {
        if (!CanToggleIas || enabled == IasEnabled) return;
        _pendingProfileEnabled = enabled;
        try
        {
            await RunOperationAsync((progress, ct) => _service.SetEnabledInActiveProfileAsync(enabled, progress, ct),
                offerConflicts: enabled);
        }
        finally
        {
            _pendingProfileEnabled = null;
            NotifyState();
        }
    }

    public async Task SetCharacterEnabledAsync(IasCharacterRow character, bool enabled)
    {
        if (!CanToggleCharacter || !Characters.Contains(character) || character.IsToggling ||
            character.Enabled is null || character.Enabled == enabled) return;
        var id = character.Id;
        var service = _service;
        // 排队期间开关先显示目标位置；成功后保持到列表刷新换上新行，失败/取消/没排上才弹回。
        character.ShowPendingEnabled(enabled);
        try
        {
            await QueueAsync(character.IsLibraryOnly ? L.T("登记 IAS 角色") : enabled ? L.T("启用 IAS 角色") : L.T("停用 IAS 角色"),
                character.Name, ["role:" + id], null, (progress, ct) => character.LibraryModId is { } modId
                    ? service.AdoptLibraryRoleAsync(modId, progress, ct)
                    : service.SetCharacterEnabledAsync(id, enabled, progress, ct));
        }
        finally
        {
            character.ShowPendingEnabled(null);
            NotifyState();
        }
    }

    public Task SetReShadeAsync(bool enabled)
        => CanToggleReShade && enabled != ReShadeEnabled ? RunExclusiveAsync(async () =>
        {
            var acknowledgeRisk = enabled && !_status.GraphicsRiskAcknowledged;
            if (acknowledgeRisk && !_dialogs.Confirm(GraphicsRiskConfirmation).HasValue) return;
            if (_active)
                await ExecuteOperationAsync((progress, ct) => _service.SetReShadeAsync(enabled, acknowledgeRisk, progress, ct));
        }) : Task.CompletedTask;

    public Task SetDlssAsync(IasDlssMode mode)
        => CanSelectDlss(mode) && mode != DlssMode
            ? RunOperationAsync((progress, ct) => _service.SetDlssAsync(mode, progress, ct))
            : Task.CompletedTask;

    public Task UninstallAsync()
    {
        if (!CanWrite || !ShowUninstallIas) return Task.CompletedTask;
        if (HasOfficialClient || UsesOfficialBootstrap)
        {
            return ConfirmAndRunAsync(new(L.T("卸载 IAS"), L.T("将卸载 IAS 客户端、撤下引导包和角色的配置项。库里的角色文件会保留。"), L.T("卸载")),
                async (_, progress, ct) =>
                {
                    if (UsesOfficialBootstrap)
                    {
                        var result = await _service.UninstallAsync(false, progress, ct);
                        if (!result.Success) return result;
                    }
                    return _installerUpdates is null ? new(true, L.T("IAS 引导包已移除。"), []) :
                        await _installerUpdates.UninstallClientAsync(ct);
                });
        }
        return ConfirmAndRunAsync(new(L.T("卸载 IAS"), L.T("将移除 IAS 部件，并从所有配置撤下 IAS 和它的角色。角色文件默认保留，重装 IAS 后可恢复。"), L.T("卸载"),
            L.F($"同时删除已导入的 {Characters.Count} 个角色")), _service.UninstallAsync);
    }

    public Task ConfirmTurnOffPhysicsAsync()
        => ShowTurnOffPhysics ? RunExclusiveAsync(() => OfferTurnOffFeaturesAsync(true, false)) : Task.CompletedTask;

    public Task ConfirmTurnOffLuaAsync()
        => ShowTurnOffLua ? RunExclusiveAsync(() => OfferTurnOffFeaturesAsync(false, true)) : Task.CompletedTask;

    private async Task OfferTurnOffFeaturesAsync(bool physics, bool lua)
    {
        if (!_active || GameRunning || (!physics && !lua)) return;
        var confirmation = physics && lua ? CombinedConfirmation : physics ? PhysicsConfirmation : LuaConfirmation;
        if (_dialogs.Confirm(confirmation).HasValue && _active)
            await ExecuteOperationAsync((_, ct) => _service.TurnOffManagerFeaturesAsync(physics, lua, ct));
    }

    private Task RebuildAsync(IasCharacterRow? row)
    {
        if (row is not { CanRebuild: true } || !CanQueueConversion(row) || _service is not IIasRebuildService rebuild ||
            !Guid.TryParseExact(row.Info.RegisteredModId, "N", out var product)) return Task.CompletedTask;
        string[] keys = ["role:" + row.Id];
        if (_queue.Contains(keys)) return Task.CompletedTask;
        var format = row.Info.SourceBadge;
        var raw = format is "PMX" or "求生 VPK";
        var choice = _dialogs.Confirm(new(L.F($"重构『{row.Name}』？"),
            (raw ? L.F($"选择原始 {IasDeploymentService.OriginText(format!)} 和配套材质，重新计算骨链与物理。成功后替换库中的源模型和成品。") :
                L.F($"使用{row.Info.RebuildSource}重新生成 IAS 成品。成功后替换当前成品。")) +
            (HighQualityPhysics && format == "PMX" ? L.T("选择原文件时使用高质量物理。") : "") +
            (AnimeRendering && IasRenderSources.Applies(_service.RenderSources, format) ? L.T("本次将为支持的材质应用 lilToon 渲染。") : "") +
            (AutoFitEquipment ? L.T("将自动适配支持的装备挂点。") : "") +
            L.T("自动对照四种动作，只应用通过全身复检的物理参数。保留启停状态，已启用的角色会重新部署。失败或取消会保留原件。"),
            raw ? L.T("继续") : L.T("重构"), raw ? L.T("使用库中的 IAS 包重新转换和调参，保留原骨链与蒙皮") : null));
        if (choice is null) return Task.CompletedTask;
        string[]? files = null;
        if (raw && !choice.Value)
        {
            files = _dialogs.ChooseRebuildFiles(format!);
            if (files is not { Length: > 0 }) return Task.CompletedTask;
        }
        CloseArmor();
        CloseConversion();
        return _queue.Enqueue(L.T("重构"), row.Name, keys, (progress, ct) => rebuild.RebuildAsync(row.Id, product, progress, ct, files));
    }

    private Task ReselectPartsAsync(IasCharacterRow? row)
    {
        if (row is not { CanChooseParts: true } || !CanQueueConversion(row) || _service is not IIasRebuildService rebuild)
            return Task.CompletedTask;
        string[] keys = ["role:" + row.Id];
        if (_queue.Contains(keys)) return Task.CompletedTask;
        CloseArmor();
        CloseConversion();
        return _queue.Enqueue(L.T("重新选差分"), row.Name, keys, (progress, ct) => rebuild.ReselectPartsAsync(row.Id, progress, ct));
    }

    private async Task ConvertAsync(IasCharacterRow? character)
    {
        if (character is null || !CanQueueConversion(character)) return;
        CloseArmor();
        var wasOpen = ReferenceEquals(character, _expandedCharacter);
        CloseConversion();
        if (wasOpen) return;
        _expandedCharacter = character;
        var panel = new IasConversionPanelViewModel { Message = L.T("正在读取包里的原套和可用装备…") };
        character.Conversion = panel;
        using var cancellation = new CancellationTokenSource();
        _loadTargets = cancellation;
        try
        {
            var catalog = await _service.GetStandardTargetCatalogAsync(character.Id, cancellation.Token);
            if (!cancellation.IsCancellationRequested) panel.ShowCatalog(catalog);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { panel.Message = L.F($"无法读取转换目标：{L.Message(error)}"); }
        finally
        {
            if (ReferenceEquals(_loadTargets, cancellation)) _loadTargets = null;
        }
    }

    private void CloseConversion()
    {
        _loadTargets?.Cancel();
        if (_expandedCharacter is not null) _expandedCharacter.Conversion = null;
        _expandedCharacter = null;
    }

    private async Task ToggleArmorAsync(IasCharacterRow? character)
    {
        if (character is null || !character.CanRetarget || !CanQueueConversion(character)) return;
        var wasOpen = ReferenceEquals(character, _armorCharacter);
        CloseArmor();
        CloseConversion();
        if (wasOpen) return;
        _armorCharacter = character;
        var panel = new IasArmorPanelViewModel(character.Enabled == true);
        character.ArmorPanel = panel;
        using var cancellation = new CancellationTokenSource();
        _loadArmor = cancellation;
        try
        {
            var choices = await _service.GetRetargetChoicesAsync(character.Id, cancellation.Token);
            if (!cancellation.IsCancellationRequested) panel.Show(choices);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) { panel.Message = L.F($"无法读取护甲选项：{L.Message(error)}"); }
        finally { if (ReferenceEquals(_loadArmor, cancellation)) _loadArmor = null; }
    }

    private void CloseArmor()
    {
        _loadArmor?.Cancel();
        if (_armorCharacter is not null) _armorCharacter.ArmorPanel = null;
        _armorCharacter = null;
    }

    private Task ApplyArmorAsync(IasCharacterRow? character)
    {
        if (character?.ArmorPanel is not { Selected: { } option } panel || !CanQueueConversion(character))
            return Task.CompletedTask;
        string[] keys = ["role:" + character.Id];
        if (_queue.Contains(keys))
        {
            panel.Message = L.T("这个角色已在队列中。");
            return Task.CompletedTask;
        }
        CloseArmor();
        return _queue.Enqueue(L.T("换护甲"), character.Name, keys,
            (progress, ct) => _service.RetargetAsync(character.Id, option.Choice, progress, ct));
    }

    private Task StartConversionAsync(IasCharacterRow? character)
    {
        if (character?.Conversion is not { } panel || !CanQueueConversion(character) ||
            !panel.TryGetTargets(out var armor, out var helmet)) return Task.CompletedTask;
        var id = character.Id;
        string[] keys = ["role:" + id];
        if (_queue.Contains(keys))
        {
            panel.Message = L.T("这个角色已在队列中。");
            return Task.CompletedTask;
        }
        var merge = panel.MergeHelmet;
        var fullBodyOnHelmet = panel.FullBodyOnHelmet;
        CloseConversion();
        return _queue.Enqueue(L.T("转为普通 Mod"), character.Name, keys,
            (progress, ct) => _service.ConvertToStandardModAsync(id, progress, ct, armor, helmet, merge, fullBodyOnHelmet));
    }

    private void ShowVpkTargets(IasVpkTargetCatalog catalog)
    {
        _vpkTargetError = null;
        _vpkTargetsResolved = true;
        Bind(VpkArmor, catalog.Armor, _savedVpkTargets?.Body);
        Bind(VpkHelmet, catalog.Helmet, _savedVpkTargets?.Helmet);
        if (catalog.Armor.Count == 0 || catalog.Helmet.Count == 0)
            _vpkTargetError = L.T("当前 IAS 绑定目录与游戏护甲目录没有可用的底子护甲或头盔。");
        OnPropertyChanged(nameof(VpkTargetWarning));

        static void Bind(IasTargetPickerViewModel picker, IReadOnlyList<IasTargetChoice> choices, string? saved)
        {
            var selected = saved is null ? choices.FirstOrDefault() : choices.FirstOrDefault(choice =>
                choice.Members.Any(member => string.Equals(member.ArchiveId, saved, StringComparison.OrdinalIgnoreCase)));
            picker.SetChoices(choices, selected, selected is null);
        }
    }

    // The first displayed row is an automatic preference until the user actually picks a slot.
    private IasVpkTargets RequestedTargets() => (_savedVpkTargets ?? new IasVpkTargets(null, null))
        with { Error = _vpkTargetsResolved ? VpkTargetWarning : null };

    private void SaveVpkTarget(bool helmet, IasTargetChoice choice)
    {
        if (choice.Primary is not { } selected) return;
        var saved = _savedVpkTargets ?? new IasVpkTargets(null, null);
        _savedVpkTargets = helmet ? saved with { Helmet = selected.ArchiveId } : saved with { Body = selected.ArchiveId };
        _saveVpkTargets?.Invoke(_savedVpkTargets);
        OnPropertyChanged(nameof(HasManualTargets));
        OnPropertyChanged(nameof(VpkTargetWarning));
    }

    private async Task RefreshVpkTargetsAsync()
    {
        _loadVpkTargets?.Cancel();
        using var cancellation = new CancellationTokenSource();
        _loadVpkTargets = cancellation;
        OnPropertyChanged(nameof(VpkTargetWarning));
        try
        {
            if (HasInstalledVersion || UsesOfficialBootstrap)
            {
                var catalog = await _service.GetVpkTargetCatalogAsync(cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                ShowVpkTargets(catalog);
            }
            else
            {
                ShowVpkTargets(new([], []));
                _vpkTargetError = ShouldDeployInstalled ? L.T("部署 IAS 后可为源模型选择装备。") : L.T("安装 IAS 后可为源模型选择装备。");
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (cancellation.IsCancellationRequested) return;
            ShowVpkTargets(new([], []));
            _vpkTargetError = L.Message(error);
        }
        finally
        {
            if (ReferenceEquals(_loadVpkTargets, cancellation))
            {
                _loadVpkTargets = null;
                OnPropertyChanged(nameof(VpkTargetWarning));
            }
        }
    }

    // 卸载角色也走 IAS 队列：别的操作在跑时照样能点，排在后面依次执行。
    private Task RemoveAsync(IasCharacterRow? character)
    {
        if (character is null || !CanQueueConversion(character)) return Task.CompletedTask;
        var id = character.Id;
        var service = _service;
        return QueueAsync(L.T("卸载 IAS 角色"), character.Name, ["role:" + id],
            new(L.T("卸载角色"), L.F($"卸载角色 {character.Name}？会从 IAS 和当前配置里移除。"), L.T("卸载")),
            (progress, ct) => service.RemoveCharacterAsync(id, progress, ct));
    }

    private bool CanQueueConversion(object? character) => CanQueue && ShowIasToggle &&
        character is IasCharacterRow { IsLibraryOnly: false } row && Characters.Contains(row);

    private Task ConfirmAndRunAsync(IasConfirmation confirmation,
        Func<bool, IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute)
        => RunExclusiveAsync(async () =>
        {
            if (_dialogs.Confirm(confirmation) is bool answer && _active)
                await ExecuteOperationAsync((progress, ct) => execute(answer, progress, ct));
        });

    private Task FillSocketsAsync()
    {
        if (_service is not IIasPhysicsPreviewService service || service.PreviewGameData is not { } game)
            return Task.CompletedTask;
        var roles=Characters.Where(r=>r.IsRegistered).DistinctBy(r=>r.Id).ToArray();
        return ConfirmAndRunAsync(new(L.T("批量补齐装备挂点"),
            L.F($"检查 {roles.Length} 个角色，逐件适配缺失槽位的装备，可能需要几分钟。仅为有变化的角色创建停用副本，保留原角色和作者设置。取消时已完成的副本会保留。"),
            L.T("生成副本")),async (_,progress,ct)=>
        {
            var notes=new List<string>();
            int created=0;
            foreach (var role in roles)
            {
                ct.ThrowIfCancellationRequested();
                progress.Report(new(L.T("拟合装备挂点"),null,role.Name,true));
                try
                {
                    var outfit=(await service.ReadEditorPartsAsync(role.Id,ct)).FirstOrDefault(p=>p.IsOutfit)
                        ?? throw new InvalidDataException(L.T("缺少可编辑的角色外观"));
                    var session=await Task.Run(async ()=>
                    {
                        var body=await IasStandardConverter.ReadEditorModelAsync(outfit,ct);
                        var editor=await IasStandardConverter.OpenEquipmentAsync(outfit,body,game,ct);
                        var skipped=await editor.FillMissingAsync(ct);
                        if (skipped.Count>0) notes.Add(role.Name+" · "+string.Join(L.T("；"),skipped));
                        return editor;
                    },ct);
                    if (session.Changes.Count==0) continue;
                    var result=await service.ChangeModelAsync(outfit,new(0,0,0,[]) { Sockets=session.Changes },
                        role.Name+L.T(" · 装备挂点"),progress,ct);
                    if (result.Success) created++;
                    else notes.Add(role.Name+" · "+result.Message);
                    notes.AddRange(result.Warnings);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { notes.Add(role.Name+" · "+L.Message(ex)); }
            }
            return new(created>0 || notes.Count==0,L.F($"已检查 {roles.Length} 个角色，生成 {created} 个停用副本。"),notes);
        });
    }

    private async Task ChooseLibraryModAsync()
    {
        if (!CanChooseLibraryMod) return;
        var cancellation = new CancellationTokenSource();
        _chooseLibrary = cancellation;
        ChooseLibraryModCommand.RaiseCanExecuteChanged();
        IReadOnlyList<IasLibraryCandidate>? selected;
        try
        {
            // 对话框先打开，候选在对话框里异步加载（显示加载中），不占着界面线程。
            selected = CanQueue && IsReady
                ? _dialogs.ChooseLibraryMods(_service.GetConvertibleLibraryModsAsync, cancellation.Token) : null;
            cancellation.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
        catch (Exception exception)
        {
            PublishResult(new(false, L.Message(exception), []));
            return;
        }
        finally
        {
            _chooseLibrary = null;
            cancellation.Dispose();
            ChooseLibraryModCommand.RaiseCanExecuteChanged();
        }
        if (selected is not { Count: > 0 } || !CanQueue || !IsReady) return;
        var service = _service;
        var targets = RequestedTargets();
        await QueueManyAsync(selected.Where(item => item.IsConvertible).DistinctBy(item => item.ModId)
            .Select(item => new QueuedWork(L.T("从 Mod 库添加 IAS 角色"), item.Name, ["library:" + item.ModId],
                (progress, ct) => service.AddFromLibraryAsync(item, progress, ct, targets), item)).ToArray(),
            work => new(L.T("转为 IAS 并安装"), work.Count == 1
                ? L.F($"把「{work[0].Name}」加入队列，转换为 IAS 角色并安装？\n{work[0].LibraryItem!.ConfirmationText}")
                : L.F($"把 {work.Count} 个 Mod 加入队列，转换为 IAS 角色并安装？\n") +
                  string.Join("\n", work.OrderByDescending(w => w.LibraryItem!.MissingOriginal)
                      .Select(w => $"{w.Name} · {w.LibraryItem!.ConfirmationText}")), L.T("加入队列")));
    }

    private readonly record struct QueuedWork(string Operation, string Name, string[] Keys,
        Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> Execute, IasLibraryCandidate? LibraryItem = null);

    private Task QueueAsync(string operation, string name, string[] keys,
        IasConfirmation? confirmation, Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute)
        => QueueManyAsync([new(operation, name, keys, execute)], _ => confirmation);

    // 一次确认、逐项各排一个队列项（每项一条消息中心记录）；已在队列里的项跳过并提示。
    private Task QueueManyAsync(IReadOnlyList<QueuedWork> requested, Func<IReadOnlyList<QueuedWork>, IasConfirmation?> confirmationFor)
    {
        if (!CanQueue) return Task.CompletedTask;
        var work = new List<QueuedWork>();
        foreach (var item in requested)
        {
            if (_queue.Contains(item.Keys))
                _notifications.Show(L.F($"「{item.Name}」包含正在处理或等待的输入。"), NotificationLevel.Info, TimeSpan.FromSeconds(6), "IAS");
            else
                work.Add(item);
        }
        if (work.Count == 0) return Task.CompletedTask;

        Task EnqueueAll() => Task.WhenAll(work.Select(item => _queue.Enqueue(item.Operation, item.Name, item.Keys, item.Execute)));
        var confirmation = confirmationFor(work);
        if (confirmation is null) return EnqueueAll();

        _confirmingQueueItem = true;
        _queue.Pause();
        try
        {
            if (!_dialogs.Confirm(confirmation).HasValue || !_active || _disposed) return Task.CompletedTask;
            return EnqueueAll();
        }
        catch (Exception exception)
        {
            PublishResult(new(false, L.Message(exception), []));
            return Task.CompletedTask;
        }
        finally
        {
            _confirmingQueueItem = false;
            _queue.Resume();
        }
    }

    private void OnQueueChanged(object? sender, EventArgs e)
    {
        ObserveQueue();
        NotifyState();
        _ = RefreshPendingAsync();
    }

    private void ObserveQueue()
    {
        if (_observedQueue && !HasQueue) _refreshPending = true;
        _observedQueue = HasQueue;
        ObserveTask(CurrentQueueItem?.Task);
    }

    private void ObserveTask(BackgroundTaskItem? task)
    {
        if (ReferenceEquals(_observedTask, task)) return;
        if (_observedTask is not null) _observedTask.PropertyChanged -= OnQueueTaskChanged;
        _observedTask = task;
        if (task is null) return;
        ClearResult();
        task.PropertyChanged += OnQueueTaskChanged;
    }

    private void OnQueueTaskChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(BackgroundTaskItem.Stage)) OnPropertyChanged(nameof(ProgressDetail));
        if (e.PropertyName == nameof(BackgroundTaskItem.Progress))
        {
            OnPropertyChanged(nameof(IsIndeterminate));
            OnPropertyChanged(nameof(ProgressValue));
            OnPropertyChanged(nameof(ProgressText));
        }
        if (e.PropertyName == nameof(BackgroundTaskItem.CanCancel)) NotifyCancel();
    }

    private void OnQueueResult(IasOperationResult result)
    {
        _flashRoleId = result.FlashRoleId;
        if (result.UpdatedRoleId is { } id) _updatedRoles.Add(id);
        PublishResult(result, notify: false);
    }

    private Task RunOperationAsync(Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute,
        bool offerConflicts = false)
        => RunExclusiveAsync(async () =>
        {
            if (await ExecuteOperationAsync(execute) && offerConflicts)
                _offerConflictsAfterRefresh = true;
        });

    private async Task RunExclusiveAsync(Func<Task> action)
    {
        if (!CanWrite) return;
        _queue.Pause();
        _isBusy = true;
        NotifyState();
        try { await action(); }
        catch (Exception exception) { PublishResult(new(false, L.Message(exception), [])); }
        finally
        {
            _isBusy = false;
            try { await RefreshPendingAsync(allowPaused: true); }
            finally { _queue.Resume(); }
        }
    }

    private async Task<bool> ExecuteOperationAsync(Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute)
    {
        using var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _operationCompletion = completion;
        _operation = cancellation;
        ClearResult();
        _progress = new(L.T("正在处理…"), null, null, false);
        NotifyState();
        var dispatchProgress = (IProgress<IasPageProgress>)new Progress<IasPageProgress>(value =>
        {
            if (!ReferenceEquals(_operation, cancellation)) return;
            var oldCanCancel = CanCancel;
            _progress = value;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsIndeterminate));
            OnPropertyChanged(nameof(ProgressValue));
            OnPropertyChanged(nameof(ProgressText));
            OnPropertyChanged(nameof(ProgressDetail));
            if (CanCancel != oldCanCancel) NotifyCancel();
        });
        var progress = new IasOperationProgress(dispatchProgress.Report);
        try
        {
            var result = await execute(progress, cancellation.Token);
            PublishResult(result);
            return result.Success;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            _operation = null;
            _operationCompletion = null;
            _progress = null;
            _refreshPending = _active;
            NotifyState();
            completion.TrySetResult();
        }
    }

    private void CancelOperation()
    {
        if (!CanCancel) return;
        if (CurrentQueueItem is { } item) item.Task.Cancel();
        else _operation?.Cancel();
        NotifyCancel();
    }

    private void NotifyCancel()
    {
        OnPropertyChanged(nameof(CanCancel));
        CancelCommand.RaiseCanExecuteChanged();
    }

    private Task RetryAsync()
    {
        ClearResult();
        _recoveryPending = true;
        _refreshPending = true;
        return RefreshPendingAsync();
    }

    public void OnLibrarySnapshotChanged()
    {
        if (_active && !_queue.HasWork) _ = RequestRoleScan(manual: false);
    }

    private Task RequestRoleScan(bool manual)
    {
        _roleScanPending = true;
        _manualRoleScan |= manual;
        return RefreshPendingAsync();
    }

    private async Task RefreshPendingAsync(bool allowPaused = false)
    {
        if (!_active || _isBusy || (!_refreshPending && !_roleScanPending) || HasCurrentQueueItem || _queue.IsStopping ||
            (_queue.IsPaused && !allowPaused)) return;
        _queue.Pause();
        _isBusy = true;
        try
        {
            // 快速离开再返回时，等上一轮刷新退出后再开始下一轮。
            while (_active && (_refreshPending || _roleScanPending))
            {
                var readStatus = _refreshPending;
                var reportScan = _manualRoleScan;
                var requestedScan = _roleScanPending;
                _refreshPending = false;
                _roleScanPending = false;
                _manualRoleScan = false;
                using var cancellation = new CancellationTokenSource();
                _refresh = cancellation;
                NotifyState();
                try
                {
                    if (readStatus && _recoveryPending && !GameRunning)
                    {
                        await _service.RecoverPendingAsync(cancellation.Token);
                        cancellation.Token.ThrowIfCancellationRequested();
                        _recoveryPending = false;
                    }
                    if (readStatus)
                    {
                        var status = await _service.GetStatusAsync(cancellation.Token);
                        cancellation.Token.ThrowIfCancellationRequested();
                        _status = status;
                        if (!ShowAutoFitEquipment) _service.AutoFitEquipment = false;
                    }
                    await ScanCharactersAsync(reportScan, requestedScan, cancellation.Token);
                    if (readStatus)
                    {
                        var previousCatalog = _vpkCatalogTask;
                        var currentCatalog = RefreshVpkTargetsAsync();
                        _vpkCatalogTask = previousCatalog.IsCompletedSuccessfully ? currentCatalog : Task.WhenAll(previousCatalog, currentCatalog);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { continue; }
                catch (Exception exception)
                {
                    if (!cancellation.IsCancellationRequested)
                    {
                        if (readStatus && _status.Kind == IasStatusKind.Checking)
                            _status = _status with { Kind = IasStatusKind.Error, Message = L.Message(exception) };
                        PublishResult(new(false, L.F($"刷新 IAS 角色失败：{L.Message(exception)}"), []));
                    }
                    continue;
                }
                finally { _refresh = null; }

                if (_offerConflictsAfterRefresh && _active)
                {
                    _offerConflictsAfterRefresh = false;
                    NotifyState();
                    try { await OfferTurnOffFeaturesAsync(ShowTurnOffPhysics, ShowTurnOffLua); }
                    catch (Exception exception) { PublishResult(new(false, L.Message(exception), [])); }
                }
            }
        }
        finally
        {
            _isBusy = false;
            _queue.Resume();
        }
    }

    private async Task ScanCharactersAsync(bool reportScan, bool requestedScan, CancellationToken token)
    {
        IsScanningRoles = true;
        NotifyState();
        try
        {
            var characters = await _service.GetCharactersAsync(token);
            token.ThrowIfCancellationRequested();
            var diff = IasCharacterScanDiff.Compare(_characters.Select(row => row.Info), characters);
            var oldRows = _characters.ToDictionary(row => row.Info);
            _characters = characters.Select(item => oldRows.GetValueOrDefault(item) ??
                new IasCharacterRow(item, SetCharacterEnabledAsync)).ToArray();
            foreach (var row in _characters)
            {
                row.ShowUpdated(_updatedRoles.Contains(row.Id));
                row.ShowFlash(row.Id == _flashRoleId);
            }
            _flashRoleId = null;
            _characterGroups = IasCharacterGroup.Create(_characters);
            if (_expandedCharacter is not null && !_characters.Contains(_expandedCharacter)) CloseConversion();
            if (_armorCharacter is not null && !_characters.Contains(_armorCharacter)) CloseArmor();
            _lastRoleScan = DateTimeOffset.Now;
            if (reportScan || (diff.HasChanges && (requestedScan || _result is null)))
                PublishResult(new(true, diff.Message, []), notify: diff.HasChanges);
        }
        finally
        {
            IsScanningRoles = false;
            NotifyState();
        }
    }

    private void PublishResult(IasOperationResult result, bool notify = true)
    {
        if (result is { Success: true, CreatedModId: { } id } && _findModName(id) is { } name)
            result = result with { Message = L.F($"已放进 Mod 库：{name}") };
        if (notify)
            _notifications.Show(result.Message, result.Warning ? NotificationLevel.Warning :
                result.Success ? NotificationLevel.Info : NotificationLevel.Error,
                TimeSpan.FromSeconds(6), "IAS");
        if (_disposed) return;
        ClearResult();
        _result = result with { Message = L.Message(result.Message), Warnings = result.Warnings.Select(L.Message).ToArray() };
        if (result is { Success: false, DownloadFailed: true }) OfferChangeDownloadSource(result.Message);
        if (result.Success)
        {
            _resultExpiry = new CancellationTokenSource();
            _ = ExpireResultAsync(_resultExpiry);
        }
        NotifyState();
    }

    // 下载连不上时直接弹窗，让用户去设置里换下载来源（IAS 本体、官方清单、微软运行库都走这里）。
    private void OfferChangeDownloadSource(string message)
    {
        var confirmation = new IasConfirmation(L.T("下载失败"),
            $"{message}\n\n{IasDownloadFailure.Hint}",
            _openSettings is null ? L.T("知道了") : L.T("去设置"), CancelLabel: L.T("关闭"));
        if (_dialogs.Confirm(confirmation).HasValue) _openSettings?.Invoke();
    }

    private async Task ExpireResultAsync(CancellationTokenSource expiry)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(6), expiry.Token);
            if (!ReferenceEquals(_resultExpiry, expiry)) return;
            _resultExpiry = null;
            _result = null;
            NotifyState();
        }
        catch (OperationCanceledException) when (expiry.IsCancellationRequested) { }
        finally { expiry.Dispose(); }
    }

    private void ClearResult()
    {
        var expiry = _resultExpiry;
        _resultExpiry = null;
        expiry?.Cancel();
        _result = null;
        AreWarningsExpanded = false;
    }

    private void OpenCreatedMod()
    {
        if (CanAct && CanOpenCreatedMod && _result?.CreatedModId is { } id) _openMod(id);
    }

    private void OpenOfficialPage()
    {
        // 官方页面只是浏览器链接，游戏运行中也能开。
        try { Process.Start(new ProcessStartInfo(IasModuleService.OfficialReleaseUrl) { UseShellExecute = true })?.Dispose(); }
        catch (Exception exception) { PublishResult(new(false, L.Message(exception), [])); }
    }

    private void NotifyState()
    {
        OnPropertyChanged(string.Empty);
        PrimaryCommand.RaiseCanExecuteChanged();
        UninstallCommand.RaiseCanExecuteChanged();
        TurnOffPhysicsCommand.RaiseCanExecuteChanged();
        TurnOffLuaCommand.RaiseCanExecuteChanged();
        ChooseLibraryModCommand.RaiseCanExecuteChanged();
        ConvertCharacterCommand.RaiseCanExecuteChanged();
        RetargetCharacterCommand.RaiseCanExecuteChanged();
        ApplyArmorCommand.RaiseCanExecuteChanged();
        StartConversionCommand.RaiseCanExecuteChanged();
        PhysicsPreviewCommand.RaiseCanExecuteChanged();
        EditModelCommand.RaiseCanExecuteChanged();
        FillSocketsCommand.RaiseCanExecuteChanged();
        ReselectPartsCommand.RaiseCanExecuteChanged();
        RebuildCharacterCommand.RaiseCanExecuteChanged();
        RemoveCharacterCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        DownloadInstallerCommand.RaiseCanExecuteChanged();
        UpdateInstallerCommand.RaiseCanExecuteChanged();
        ToggleVersionsCommand.RaiseCanExecuteChanged();
        SwitchVersionCommand.RaiseCanExecuteChanged();
        CheckInstallerUpdateCommand.RaiseCanExecuteChanged();
        OpenCreatedModCommand.RaiseCanExecuteChanged();
        ToggleReShadeCommand.RaiseCanExecuteChanged();
        SelectDlssCommand.RaiseCanExecuteChanged();
        RepairGraphicsCommand.RaiseCanExecuteChanged();
        RedeployLoaderCommand.RaiseCanExecuteChanged();
        ToggleFirstPersonCommand.RaiseCanExecuteChanged();
        ToggleSquadCommand.RaiseCanExecuteChanged();
        ToggleStockCommand.RaiseCanExecuteChanged();
        InstallGraphicsCommand.RaiseCanExecuteChanged();
        ToggleGfxEnabledCommand.RaiseCanExecuteChanged();
        UninstallGraphicsCommand.RaiseCanExecuteChanged();
        CheckGraphicsCommand.RaiseCanExecuteChanged();
        ToggleGfxShaderCommand.RaiseCanExecuteChanged();
        ToggleGfxFogCommand.RaiseCanExecuteChanged();
        ToggleGfxCapeCommand.RaiseCanExecuteChanged();
        RefreshRolesCommand.RaiseCanExecuteChanged();
        SwapCharacterCommand.RaiseCanExecuteChanged();
    }

    private static string FormatSize(long? bytes) => bytes is { } value ? $"{value / (1024d * 1024):0.##} MB" : L.T("未知大小");

}

public sealed record IasCharacterGroup(string Title, string Description, string EmptyText, IReadOnlyList<IasCharacterRow> Rows)
{
    public bool IsEmpty => Rows.Count == 0;

    internal static IasCharacterGroup[] Create(IReadOnlyList<IasCharacterRow> rows)
    {
        var enabled = rows.Where(row => row.Enabled == true).ToArray();
        var disabled = rows.Where(row => row.Enabled != true).OrderBy(row => row.IsLibraryOnly).ToArray();
        return
        [
            new(L.F($"已启用（{enabled.Length}）"), L.T("进游戏按 F4 在 IAS 面板里选"), L.T("还没有启用的角色"), enabled),
            new(L.F($"未启用（{disabled.Length}）"), L.T("打开开关就启用；和已启用的抢同一件护甲时，自动停用那个"),
                L.T("没有未启用的角色"), disabled)
        ];
    }
}

internal sealed record IasCharacterScanDiff(int Discovered, int Changed, int Missing, int Restored, int Removed)
{
    internal bool HasChanges => Discovered + Changed + Missing + Restored + Removed > 0;
    internal string Message
    {
        get
        {
            if (!HasChanges) return L.T("刷新完成：Mod 库和 IAS 一致，没有变化。");
            var details = new List<string>();
            if (Discovered > 0) details.Add(L.F($"发现 {Discovered} 个库里的 IAS Mod"));
            if (Changed > 0) details.Add(L.F($"发现 {Changed} 个角色的库内文件有变化"));
            if (Missing > 0) details.Add(L.F($"{Missing} 个角色的库内文件已删除"));
            if (Restored > 0) details.Add(L.F($"{Restored} 个角色的库内文件已恢复"));
            if (Removed > 0) details.Add(L.F($"库里移除了 {Removed} 个未登记的 IAS Mod"));
            return L.F($"刷新完成：{string.Join(L.T("，"), details)}。");
        }
    }

    internal static IasCharacterScanDiff Compare(IEnumerable<IasCharacterInfo> before, IReadOnlyList<IasCharacterInfo> after)
    {
        var old = before.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var discovered = 0;
        var changed = 0;
        var missing = 0;
        var restored = 0;
        foreach (var item in after)
        {
            var previous = old.GetValueOrDefault(item.Id);
            if (item.LibraryModId is not null && previous is null) discovered++;
            if (item.MissingFromLibrary && previous?.MissingFromLibrary != true) missing++;
            if (previous?.MissingFromLibrary == true && !item.MissingFromLibrary) restored++;
            var previousRevision = previous?.Revision ?? item.RegisteredRevision;
            if (previous?.MissingFromLibrary != true && !item.MissingFromLibrary && previousRevision is not null &&
                item.Revision != previousRevision) changed++;
        }
        var ids = after.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var registeredMods = after.Select(item => item.RegisteredModId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(discovered, changed, missing, restored,
            old.Values.Count(item => item.LibraryModId is { } mod && !registeredMods.Contains(mod) && !ids.Contains(item.Id)));
    }
}

public sealed class IasCharacterRow(IasCharacterInfo character, Func<IasCharacterRow, bool, Task> setEnabled) : INotifyPropertyChanged
{
    private bool? _pendingEnabled;
    private IasConversionPanelViewModel? _conversion;
    private IasArmorPanelViewModel? _armorPanel;
    internal IasCharacterInfo Info => character;
    public IasConversionPanelViewModel? Conversion
    {
        get => _conversion;
        set
        {
            _conversion = value;
            PropertyChanged?.Invoke(this, new(nameof(Conversion)));
            PropertyChanged?.Invoke(this, new(nameof(IsConversionOpen)));
        }
    }
    public bool IsConversionOpen => Conversion is not null;
    public IasArmorPanelViewModel? ArmorPanel
    {
        get => _armorPanel;
        set
        {
            _armorPanel = value;
            PropertyChanged?.Invoke(this, new(nameof(ArmorPanel)));
            PropertyChanged?.Invoke(this, new(nameof(IsArmorOpen)));
        }
    }
    public bool IsArmorOpen => ArmorPanel is not null;
    public bool CanChooseParts => IsRegistered && IasDeploymentService.TunesPhysics(character.SourceBadge);
    public bool CanRebuild => IsRegistered && character.RebuildSource != null && Guid.TryParseExact(character.RegisteredModId, "N", out _);
    public string RebuildHint => !CanRebuild ? L.T("没有独立的来源和成品，无法重构。请先导入原包并完成转换。") :
        character.SourceBadge is "求生 VPK" or "PMX" ? L.F($"选择原始 {IasDeploymentService.OriginText(character.SourceBadge)} 包重建骨链与蒙皮，回放后自动调参") :
        L.F($"从{character.RebuildSource}重新转换，回放后自动调参");
    public bool CanRetarget => IsRegistered && character.CanRetarget &&
        (character.Source == IasCharacterSource.IasPackage || Id.StartsWith("official:", StringComparison.Ordinal));

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Id => character.Id;
    public string Name => character.Name;
    public string? IconPath => character.IconPath;
    public bool? Enabled => character.Enabled;
    public string? LibraryModId => character.LibraryModId;
    public bool IsLibraryOnly => LibraryModId is not null;
    public bool IsRegistered => !IsLibraryOnly;
    public bool IsDisabled => Enabled == false && IsRegistered;
    public bool IsToggling => _pendingEnabled is not null;
    public bool MissingFromLibrary => character.MissingFromLibrary;
    public bool IsUpdated { get; private set; }
    public bool IsFlashing { get; private set; }
    public bool HasConflict => character.Conflict is not null;
    public string? Conflict => character.Conflict;
    public string? MetaText => string.Join(" · ", new[] { character.LibraryOrigin, ArmorText,
        character.Armor?.Author is { Length: > 0 } author ? L.F($"原作者 {author}") : null }.OfType<string>());
    private string? ArmorText => character.Armor is { } armor
        ? armor.CurrentArchive == armor.OriginalArchive ? L.F($"套在 {armor.CurrentName}") : L.F($"套在 {armor.CurrentName}（原本 {armor.OriginalName}）")
        : character.Equipment is { } equipment ? L.F($"套在 {equipment}") : null;
    public bool IsChecked
    {
        get => IsLibraryOnly ? false : _pendingEnabled ?? Enabled ?? false;
        set => _ = setEnabled(this, value);
    }
    public string ToggleHint => IsToggling ? IsLibraryOnly ? L.T("正在登记…") : L.T("正在切换…") :
        IsLibraryOnly ? L.T("登记进 IAS 并启用") : IsChecked ? L.T("停用这个角色") : L.T("启用这个角色");

    internal void ShowUpdated(bool updated)
    {
        if (IsUpdated == updated) return;
        IsUpdated = updated;
        PropertyChanged?.Invoke(this, new(nameof(IsUpdated)));
    }

    internal void ShowFlash(bool flash)
    {
        if (IsFlashing)
        {
            IsFlashing = false;
            PropertyChanged?.Invoke(this, new(nameof(IsFlashing)));
        }
        if (flash)
        {
            IsFlashing = true;
            PropertyChanged?.Invoke(this, new(nameof(IsFlashing)));
        }
    }

    internal void ShowPendingEnabled(bool? enabled)
    {
        _pendingEnabled = enabled;
        PropertyChanged?.Invoke(this, new(string.Empty));
    }

    public string SourceText => character.SourceBadge is { } badge ? IasDeploymentService.OriginText(badge) : character.Source switch
    {
        IasCharacterSource.IasPackage => "IAS Mod",
        IasCharacterSource.PatchMod => L.T("由普通 Mod 转"),
        IasCharacterSource.L4d2Vpk => L.T("由源模型转"),
        _ => string.Empty,
    };
}
