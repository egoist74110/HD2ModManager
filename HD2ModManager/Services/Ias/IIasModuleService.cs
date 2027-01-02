using HD2ModCore.Ias;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

public sealed record IasFitSettings(IasModelFit Models, double? ScaleOverride, double? HeadScale, double GlobalHeadScale,
    string LibraryPath, IReadOnlySet<ulong> TargetSlots);

/// <param name="Previous">角色上次记下的预设，用来预填。</param>
/// <param name="Problem">上次的预设打包放不下时的原因。</param>
public sealed record IasPartMenuPrompt(string RoleName, IasPartMenuRequest Request,
    IReadOnlyList<IasPartPreset>? Previous, string? Problem)
{
    public IasPartPreview? Preview { get; init; }
}

/// <summary>返回用户配好的预设；跳过时返回空列表。</summary>
public delegate Task<IReadOnlyList<IasPartPreset>> IasPartMenuAsk(IasPartMenuPrompt prompt, CancellationToken token);

public interface IIasRebuildService
{
    Task<IasOperationResult> RebuildAsync(string characterId, Guid product, IProgress<IasPageProgress> progress, CancellationToken ct,
        IReadOnlyList<string>? inputs = null);
    /// <summary>用记下的原始模型重新配部位菜单并应用。</summary>
    Task<IasOperationResult> ReselectPartsAsync(string characterId, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        throw new NotSupportedException();
}

public interface IIasPhysicsPreviewService
{
    Task<IReadOnlyList<IasPreviewPart>> ReadEditorPartsAsync(string id, CancellationToken ct) => ReadPartsAsync(id, ct);
    Task<IReadOnlyList<IasPreviewPart>> ReadPartsAsync(string id, CancellationToken ct);
    bool CanRestoreModel(IasPreviewPart part) => false;
    Task<IasOperationResult> ChangeModelAsync(IasPreviewPart part, IasModelEdit? edit, string? copyName,
        IProgress<IasPageProgress> progress, CancellationToken ct) => throw new NotSupportedException();
    string? PreviewGameData => null;
    (bool CanUndo, bool CanRestore) PhysicsHistory(IasPreviewPart part) => default;
    Task<IasOperationResult> ChangePhysicsAsync(string id, IasPhysicsScene scene, IasPhysicsEdit edit,
        IProgress<IasPageProgress> progress, CancellationToken ct) => throw new NotSupportedException();
    Task ExportPhysicsAsync(string id, IasPhysicsScene scene, string path, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IasRegionState> ReadRegionsAsync(string id, CancellationToken ct) => Task.FromResult(new IasRegionState([], false, null));
    Task<(IasOperationResult Result, IasPhysicsCandidate? Candidate)> GeneratePhysicsAsync(IasPreviewPart part,
        IReadOnlyList<IasPhysicsRegion> regions, IReadOnlyList<string>? inputs, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IasOperationResult> ApplyCandidateAsync(IasPhysicsCandidate candidate, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        throw new NotSupportedException();
    Task ExportCandidateAsync(IasPhysicsCandidate candidate, string path, CancellationToken ct) => throw new NotSupportedException();
}

public interface IIasModelFitService
{
    Task<IasFitSettings> ReadFitAsync(string characterId, string? armor, string? helmet, CancellationToken ct);
    Task<IasFitModel> ReadFitReferenceAsync(string patch, CancellationToken ct);
    Task SaveFitScaleAsync(string characterId, double? scale, double? headScale, CancellationToken ct);
    Task<IasFitModel> GenerateFitAsync(string characterId, string? armor, string? helmet, bool mergeHelmet, bool fullBodyOnHelmet,
        double scale, double headScale, IReadOnlySet<ulong> slots, CancellationToken ct);
}

public interface IIasModuleService
{
    bool AutoFitEquipment { get => false; set { } }
    bool AnimeRendering { get => false; set { } }
    /// <summary>用户改过的渲染来源，键见 IasRenderSources。</summary>
    IReadOnlyDictionary<string, bool> RenderSources { get => new Dictionary<string, bool>(); set { } }
    bool HighQualityPhysics { get => false; set { } }
    /// <summary>转换前官方要求用户选外观时的回调（页面设置）；默认实现忽略。</summary>
    IasOptionChooser? OptionChooser { get => null; set { } }
    /// <summary>自带开关的角色模型打包时配部位菜单（页面设置）。</summary>
    IasPartMenuAsk? PartChooser { get => null; set { } }
    bool IsGameRunning();
    Task<bool> RecoverPendingAsync(CancellationToken ct);
    Task<IasOperationResult> SetStockAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IasPageStatus> GetStatusAsync(CancellationToken ct);
    string? OfficialRoot => null;
    string? GameRoot => null;
    Task<IasOfflineUpdate> InspectUpdateAsync(string file, CancellationToken token) => throw new NotSupportedException();
    Task StartUpdateAsync(string file, IasOfflineUpdate confirmed) => throw new NotSupportedException();
    Task<IasOperationResult> SetFirstPersonAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IasOperationResult> SetSquadAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IReadOnlyList<IasCharacterInfo>> GetCharactersAsync(CancellationToken ct);
    Task<IReadOnlyList<IasLibraryCandidate>> GetConvertibleLibraryModsAsync(CancellationToken ct);
    Task<IasVpkTargetCatalog> GetVpkTargetCatalogAsync(CancellationToken ct);
    Task<IasStandardTargetCatalog> GetStandardTargetCatalogAsync(string characterId, CancellationToken ct);
    Task<IasRetargetAnalysis> GetRetargetChoicesAsync(string characterId, CancellationToken ct) =>
        Task.FromResult(new IasRetargetAnalysis(null, null, [], L.T("当前没有可读取的护甲选项。")));
    Task<IasOperationResult> RetargetAsync(string characterId, IasRetargetChoice choice, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        Task.FromResult(new IasOperationResult(false, L.T("当前无法换护甲。"), []));
    IasDropClassification Classify(IReadOnlyList<string> paths);

    Task<IasOperationResult> InstallOrUpdateAsync(IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> UninstallAsync(bool removeCharacters, IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> SetEnabledInActiveProfileAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> SetCharacterEnabledAsync(string characterId, bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> AdoptLibraryRoleAsync(string modId, IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> SetReShadeAsync(bool enabled, bool acknowledgeRisk, IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> SetDlssAsync(IasDlssMode mode, IProgress<IasPageProgress> progress, CancellationToken ct);
    /// <summary>IAS 2.0 的画面增强（官方客户端的画面组件 + DLSS 启动包）。1.x 与测试替身不支持。</summary>
    Task<IasOperationResult> InstallOfficialGraphicsAsync(bool shader, bool fog, bool cape, IProgress<IasPageProgress> progress,
        CancellationToken ct) => Task.FromResult(new IasOperationResult(false, L.T("当前不支持安装画面组件。"), []));
    /// <summary>只开关画面增强（撤下或加回 DLSS 启动包），不动已装的组件。</summary>
    Task<IasOperationResult> SetOfficialGraphicsEnabledAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        Task.FromResult(new IasOperationResult(false, L.T("当前不支持开关画面增强。"), []));
    Task<IasOperationResult> UninstallOfficialGraphicsAsync(IProgress<IasPageProgress> progress, CancellationToken ct) =>
        Task.FromResult(new IasOperationResult(false, L.T("当前不支持卸载画面组件。"), []));
    /// <summary>用选定的前置（MDL3 或 IAS 自带）重新部署 IAS 官方引导包。</summary>
    Task<IasOperationResult> RedeployBootstrapAsync(bool useMdl, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        Task.FromResult(new IasOperationResult(false, L.T("当前不支持重新部署 IAS。"), []));
    /// <summary>成功时 Message 是官方逐项检查的结果（多行）。</summary>
    Task<IasOperationResult> CheckOfficialGraphicsAsync(IProgress<IasPageProgress> progress, CancellationToken ct) =>
        Task.FromResult(new IasOperationResult(false, L.T("当前不支持检查画面组件。"), []));
    Task<IasOperationResult> TurnOffManagerFeaturesAsync(bool physics, bool builtInLua, CancellationToken ct);
    Task<IasOperationResult> AddAsync(IReadOnlyList<string> paths, IProgress<IasPageProgress> progress, CancellationToken ct,
        IasVpkTargets? vpkTargets = null);
    Task<IasOperationResult> AddFromLibraryAsync(IasLibraryCandidate selected, IProgress<IasPageProgress> progress, CancellationToken ct,
        IasVpkTargets? vpkTargets = null);
    Task<IasOperationResult> RemoveCharacterAsync(string characterId, IProgress<IasPageProgress> progress, CancellationToken ct);
    Task<IasOperationResult> ConvertToStandardModAsync(string characterId, IProgress<IasPageProgress> progress, CancellationToken ct,
        string? targetArmor = null, string? targetHelmet = null, bool mergeHelmet = false, bool fullBodyOnHelmet = false);
}

public enum IasStatusKind { Checking, NotInstalled, Installed, UpdateAvailable, GameMismatch, MissingMdl3, NotInProfile, FeedUnavailable, Error }

public sealed record IasPageStatus(
    IasStatusKind Kind,
    string? InstalledVersion,
    string? LatestVersion,
    long? DownloadBytes,        // NotInstalled / UpdateAvailable 时的下载大小
    string? ReleaseNotes,
    string ReleaseUrl,
    string? Message,            // FeedUnavailable / Error 的原因
    string? Detail)             // GameMismatch 的细节
{
    public bool UsesOfficialBootstrap { get; init; }
    public IasOfficialComponents? OfficialComponents { get; init; }
    public bool EnabledInActiveProfile { get; init; }
    public bool PhysicsOn { get; init; }
    public bool BuiltInLuaOn { get; init; }
    public bool MappingInUse { get; init; }
    public IasGraphicsState? Graphics { get; init; }
    public bool HasGraphicsPackages { get; init; }
    public bool GraphicsRiskAcknowledged { get; init; }
    public string? GraphicsError { get; init; }
    /// <summary>IAS 2.0（官方引导）模式下官方客户端读出的画面组件状态；读不到为 null。</summary>
    public IasOfficialGraphicsStatus? OfficialGraphics { get; init; }
    /// <summary>当前配置里是否启用了 MDL3 前置（官方引导模式下判断）。</summary>
    public bool Mdl3Enabled { get; init; }
}

public enum IasCharacterSource { IasPackage, PatchMod, L4d2Vpk }

public sealed record IasCharacterInfo(string Id, string Name, string? IconPath, IasCharacterSource Source, DateTimeOffset AddedAt, bool? Enabled)
{
    public string? SourceBadge { get; init; }
    public string? LibraryModId { get; init; }
    public string? RebuildSource { get; init; }
    public string? RegisteredModId { get; init; }
    public string? LibraryOrigin { get; init; }
    public bool MissingFromLibrary { get; init; }
    public string? Equipment { get; init; }
    public string? Conflict { get; init; }
    public string Revision { get; init; } = "";
    public string? RegisteredRevision { get; init; }
    public IasRoleArmor? Armor { get; init; }
    /// <summary>能换护甲。2.0 角色没有原始主包和配套包（直接导入的成品）时为 false。</summary>
    public bool CanRetarget { get; init; } = true;
}

/// <summary>库里 Mod 的来源：决定转换走哪条路。</summary>
/// <remarks>L4d2Vpk 只有求生 VPK；SourceModel 是根上有 GMod / PMX / GLB / FBX / VRM / Unity 包 / VRChat 等源文件，具体格式见 <see cref="IasLibraryCandidate.SourceFormat"/>。</remarks>
public enum IasLibrarySource { Standard, L4d2Vpk, CustomModel, SourceModel }

/// <summary>
/// 「从库里选 Mod 转 IAS」对话框的一张卡片。除四个位置参数外，其余字段都只在能从数据里读到时才填。
/// </summary>
public sealed record IasLibraryCandidate(string ModId, string Name, string? ThumbnailPath, string KindText)
{
    public IasLibrarySource Source { get; init; } = IasLibrarySource.Standard;
    /// <summary>Source 为 SourceModel 时的具体格式名（GMod / PMX / GLB …）。</summary>
    public string? SourceFormat { get; init; }
    /// <summary>是否在当前配置里启用。</summary>
    public bool InActiveProfile { get; init; }
    /// <summary>套在哪件护甲上（护甲目录里的名字）。</summary>
    public string? ArmorName { get; init; }
    public int? MaterialPackCount { get; init; }
    public int? OptionCount { get; init; }
    /// <summary>Mod 库里记录的编号（创意工坊 ID 等）；读不到为 null。</summary>
    public string? Number { get; init; }
    /// <summary>不为 null 表示不能转换；文字就是给用户看的原因。</summary>
    public string? UnavailableReason { get; init; }

    internal IasLibraryInput? Input { get; init; }
    public bool IsConvertible => UnavailableReason is null;
    public bool IsBody => Input?.IsBody ?? Source == IasLibrarySource.CustomModel;
    public bool HasOriginal => Source is IasLibrarySource.L4d2Vpk or IasLibrarySource.SourceModel;
    public bool MissingOriginal => Input?.MissingOriginal == true;
    public string ActionText => UnavailableReason ?? (MissingOriginal ? L.T("未找到原件，使用补丁") :
        HasOriginal ? L.F($"使用 {(Source == IasLibrarySource.L4d2Vpk ? "VPK" : SourceText)} 原件转换") : L.T("使用普通 Mod 补丁"));

    public string ConfirmationText => Input is not { Files.Count: > 0 } ? ActionText :
        $"{ActionText}\n{string.Join(L.T("、"), Input.Files.Select(System.IO.Path.GetFileName))}";

    public string SourceText => Source switch
    {
        IasLibrarySource.L4d2Vpk => "求生 VPK",
        IasLibrarySource.SourceModel => SourceFormat is { Length: > 0 } format ? format : L.T("源模型"),
        IasLibrarySource.CustomModel => L.T("素体"),
        _ => "普通 Mod",
    };

    /// <summary>卡片第二行：套在哪件护甲、材质包数、选项数；一项都没有时为空。</summary>
    public string MetaText => string.Join(" · ", new[]
    {
        ArmorName is { Length: > 0 } armor ? L.F($"套在 {armor}") : null,
        MaterialPackCount is > 0 ? L.F($"{MaterialPackCount} 个材质包") : null,
        OptionCount is > 0 ? L.F($"{OptionCount} 个选项") : null,
    }.Where(part => part is not null));

    public bool HasMeta => MetaText.Length != 0;

    /// <summary>搜索只匹配名字和编号。</summary>
    public bool Matches(string query) => string.IsNullOrWhiteSpace(query) ||
        Name.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) ||
        Number?.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase) == true;
}

public enum IasDropItemKind { IasPackage, PatchMod, L4d2Vpk, Unsupported, Archive, SourceModel }
public sealed record IasDropClassification(IReadOnlyList<(string Path, IasDropItemKind Kind)> Items)
{
    public int PairedItems { get; init; }
    public int Supported => Items.Count(i => i.Kind != IasDropItemKind.Unsupported) - Math.Max(0, PairedItems - 1);
    public int Unsupported => Items.Count(i => i.Kind == IasDropItemKind.Unsupported);
    public bool NeedsConversion => Items.Any(i => i.Kind is IasDropItemKind.PatchMod or IasDropItemKind.L4d2Vpk or IasDropItemKind.SourceModel);
}

public sealed record IasPageProgress(string Title, double? Percent, string? Detail, bool CanCancel)
{
    internal bool StageChange { get; init; }
}

public sealed record IasOperationResult(bool Success, string Message, IReadOnlyList<string> Warnings, string? CreatedModId = null)
{
    public string? ReportPath { get; init; }
    public string? FailureStage { get; init; }
    /// <summary>失败原因是下载连不上（换下载来源可能解决）。</summary>
    public bool DownloadFailed { get; init; }
    public bool Warning { get; init; }
    public string? SwapRoleId { get; init; }
    public string? RetargetRoleId { get; init; }
    public string? FlashRoleId { get; init; }
    public string? UpdatedRoleId { get; init; }
    public bool SkipLibraryReload { get; init; }
    /// <summary>整体成功，但有来源没能添加；仍要生成失败报告。</summary>
    public bool HasAddFailure { get; init; }
}
