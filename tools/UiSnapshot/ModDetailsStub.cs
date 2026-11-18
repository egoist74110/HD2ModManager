using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows.Input;
using HD2ModCore.Domain;
using HD2ModManager.Controls.Cards;
using HD2ModManager.ViewModels;

namespace UiSnapshot;

// 只用于离屏渲染的替身：属性名与 ModDetailsPageView 的绑定路径一一对应。
// 真正的 ModDetailsPageViewModel 需要十几个服务，这里只提供"看起来像"的数据。
// 必须是 public：绑定发生在 HD2ModManager 程序集里，跨程序集访问 internal 会失败。
public sealed class ModDetailsStub
{
    public string ModId { get; set; } = "stub-mod-0001";
    public string Name { get; set; } = "【4.28】Chiffon-LUNALICE 替换 RE-2310";
    public string? Image { get; set; }
    public string Description { get; set; } = "替换 RE-2310 全套护甲；含头盔、披风与胸甲三件。";
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool IsDecoration { get; set; }
    public bool IsVpkMod { get; set; }
    public bool ShowPatchSettingsCard { get; set; } = true;
    public bool CanUsePatchTools { get; set; } = true;
    public bool CanShowDecorationPlan { get; set; } = true;
    public bool ShowUserStatusCard { get; set; }
    public bool ShowOutdatedCompatibility { get; set; }
    public bool IsModelOutdated { get; set; }

    public string UserStatusTitle { get; set; } = "已启用";
    public string UserStatusSummary { get; set; } = "当前活动配置已包含这个 Mod，游戏启动后会部署。";
    public string AssetTagsString { get; set; } =
        "armor 0x3f2a91c4d0b7e615\nhelmet 0x88a1c30f5b2d7e94\ncape 0x51de0c77a9f3b268";
    public string DataIndexSummary { get; set; } = "命中 12 个 Archive，Top 1：RE-2310“荣誉卫队”";
    public string UnitCompatibilitySummary { get; set; } = "模型来自 2025-11 版本，当前游戏已更新。";
    public string HelmetMergeToggleText { get; set; } = "关闭头盔合并";

    public bool ShowVpkComponentCard { get; set; }
    public bool HasVpkComponentStatus { get; set; }
    public string VpkComponentStatus { get; set; } = string.Empty;
    public bool EnableVpkComponentTree { get; set; }
    public IReadOnlyList<string> VpkTargetArmors { get; } = new[] { "RE-2310“荣誉卫队”", "CE-27 侦察兵", "FS-11 拆弹专家" };
    public object? SelectedVpkTargetArmor { get; set; }
    public VpkTreeStub VpkTree { get; } = new();

    public IReadOnlyList<object> HostDecorations { get; } = Array.Empty<object>();
    public bool HasHostDecorations => false;
    public bool CanReorderHostOptions { get; set; }

    // 材质选项：和真实 VM 一样暴露 ItemsSource + 计数 + 结果文案，
    // 这样快照验的是"这张卡长什么样"，不是另一套假的绑定。
    public IReadOnlyList<object> MaterialOptions => MaterialOptionRows;
    public List<object> MaterialOptionRows { get; } = new()
    {
        new StubMaterialRow("4k清晰度材质包", order: 0, enabled: true,
            notes: "78 个材质 / 78 张贴图", builtIn: false),
        new StubMaterialRow("2k清晰度材质包", order: 1, enabled: false,
            notes: "同一套材质的低清版本", builtIn: false),
        new StubMaterialRow("模型内置材质", order: 2, enabled: false,
            notes: null, builtIn: true),
        new StubMaterialRow("金属高光加强", order: 3, enabled: false,
            notes: "只改光泽贴图", builtIn: false),
    };

    // 卡片是否显示看"文件里有没有"，与过滤后剩几个无关——搜不到时卡片必须还在，
    // 否则搜索框和"清除搜索"会跟着一起消失，用户没有出路。
    public bool HasMaterialOptions => MaterialOptionTotal > 0;
    public int MaterialOptionTotal { get; set; } = 4;
    public string MaterialOptionSummary { get; set; } = "共 4 个材质选项 · 已启用 1 个 · 越靠下越优先";
    public string MaterialOptionQuery { get; set; } = string.Empty;
    public bool ShowMaterialOptionReorder => true;
    public HD2ModManager.Controls.Lists.ModListRowAction MaterialOptionRowActions =>
        HD2ModManager.Controls.Lists.ModListRowAction.Rename
        | HD2ModManager.Controls.Lists.ModListRowAction.ToggleEnabled
        | HD2ModManager.Controls.Lists.ModListRowAction.OpenFolder
        | HD2ModManager.Controls.Lists.ModListRowAction.MoveUp
        | HD2ModManager.Controls.Lists.ModListRowAction.MoveDown;
    public HD2ModManager.Controls.EmptyState.EmptyStatePresentation? MaterialOptionEmptyState { get; set; }


    /// <summary>材质选项的桩行：只实现面板要的接口和行模板读的成员。</summary>
    public sealed class StubMaterialRow : HD2ModManager.ViewModels.IModListKeyed,
        HD2ModManager.ViewModels.IModListInternalReorderable,
        HD2ModManager.Controls.Lists.IModListRowActionFilter
    {
        public StubMaterialRow(string name, int order, bool enabled, string? notes, bool builtIn)
        {
            Name = name;
            Order = order;
            IsEnabled = enabled;
            Notes = notes;
            BuiltIn = builtIn;
            ListKey = name;
        }

        public string Name { get; }
        public int Order { get; }
        public string? Notes { get; }
        public bool BuiltIn { get; }
        public string? ImagePath => null;
        public string ListKey { get; }
        public bool IsEnabled { get; set; }
        public bool CanToggle => true;
        public bool CanInternalReorder => true;

        public HD2ModManager.Controls.Lists.ModListRowAction HiddenActions =>
            HD2ModManager.Controls.Lists.ModListRowAction.DeleteFromLibrary
            | HD2ModManager.Controls.Lists.ModListRowAction.RemoveFromProfile
            | HD2ModManager.Controls.Lists.ModListRowAction.AddToProfile
            | HD2ModManager.Controls.Lists.ModListRowAction.ToggleDecoration
            | HD2ModManager.Controls.Lists.ModListRowAction.ExportMod;

        public HD2ModManager.ViewModels.ModListRowPresentation RowPresentation => new(
            TypeLabel: BuiltIn ? "内置" : "材质",
            ActivationLabel: IsEnabled ? "已启用" : "未启用",
            ActivationTone: IsEnabled
                ? HD2ModManager.ViewModels.ModListRowTone.Success
                : HD2ModManager.ViewModels.ModListRowTone.Muted,
            OrderLabel: $"顺序 {Order + 1}",
            Summary: Notes);
    }

    // 与真实 VM 使用同一份卡片声明，保证 before/after 对比的是外观而不是数据。
    private ObservableCollection<CardDescriptor>? _cards;

    public ObservableCollection<CardDescriptor> Cards
    {
        get
        {
            if (_cards is not null) return _cards;

            _cards = new ObservableCollection<CardDescriptor>(
                ModDetailsCardLayout.Create(this, ApplyVpkComponentsCommand, CopyProvenanceCreditsCommand));
            ModDetailsCardLayout.Sync(_cards, new ModDetailsCardState(
                HasDescription: HasDescription,
                CanUsePatchTools: CanUsePatchTools,
                IsDecoration: IsDecoration,
                CanShowDecorationPlan: CanShowDecorationPlan,
                IsVpkMod: IsVpkMod,
                ShowVpkComponentCard: ShowVpkComponentCard,
                ShowUserStatusCard: ShowUserStatusCard,
                ShowOutdatedCompatibility: ShowOutdatedCompatibility,
                ShowProvenance: ShowProvenanceCard));
            return _cards;
        }
    }

    public bool ShowProvenanceCard { get; set; }
    public ObservableCollection<ProvenanceSourceItemViewModel> ActiveProvenanceSources { get; } = new()
    {
        new ProvenanceSourceItemViewModel(new ProvenanceSourceRecord(
            SourceId: "sha256:9f86d081884c7d65",
            SourceGame: ModProvenanceGame.L4d2,
            SourceKind: ModProvenanceSourceKind.L4d2Vpk,
            Role: ModProvenanceRole.Model,
            OriginalFileName: "chiffon_model.vpk",
            Sha256: "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
            OriginalTitle: "Chiffon - LUNALICE [Rochelle]",
            TitleEvidence: ModProvenanceEvidence.FileDeclared,
            OriginalAuthor: "ExampleCreator",
            AuthorRole: ModProvenanceAuthorRole.AuthorDeclared,
            AuthorEvidence: ModProvenanceEvidence.FileDeclared,
            OriginalVersion: "1.2",
            WorkshopId: "2876543210",
            WorkshopEvidence: ModProvenanceEvidence.WorkshopPath,
            SourceUrl: "https://steamcommunity.com/sharedfiles/filedetails/?id=2876543210",
            UrlEvidence: ModProvenanceEvidence.WorkshopPath,
            LicenseNotes: "Original character by LUNALICE. Ported to L4D2 by ExampleCreator. Please credit original authors when sharing.")),
        new ProvenanceSourceItemViewModel(new ProvenanceSourceRecord(
            SourceId: "sha256:a1b2c3d4e5f60718",
            SourceGame: ModProvenanceGame.L4d2,
            SourceKind: ModProvenanceSourceKind.L4d2Vpk,
            Role: ModProvenanceRole.Material,
            OriginalFileName: "2899999999.vpk",
            Sha256: "a1b2c3d4e5f607189a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
            CandidateWorkshopId: "2899999999",
            WorkshopEvidence: ModProvenanceEvidence.UnverifiedFilenameCandidate)),
    };
    public ObservableCollection<ProvenanceSourceItemViewModel> HistoricalProvenanceSources { get; } = new()
    {
        new ProvenanceSourceItemViewModel(new ProvenanceSourceRecord(
            SourceId: "sha256:deadbeef00112233",
            Participation: ModProvenanceParticipation.Historical,
            DeactivatedReason: "重构建时该来源文件已不在输入集中",
            SourceGame: ModProvenanceGame.L4d2,
            SourceKind: ModProvenanceSourceKind.L4d2Vpk,
            Role: ModProvenanceRole.Material,
            OriginalFileName: "old_2k_textures.vpk",
            OriginalAuthor: "OldTexturePacker",
            AuthorEvidence: ModProvenanceEvidence.FileDeclared)),
    };
    public ObservableCollection<ProvenanceStepItemViewModel> ProvenanceSteps { get; } = new()
    {
        new ProvenanceStepItemViewModel(new ProvenanceStepRecord(
            1, ModProvenanceOperation.L4d2VpkImport, "HD2ModManager", "1.5.19", null,
            "从 2 个 L4D2 VPK 导入并转换为自定义素体（1 个模型包、1 个材质包）",
            [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1)),
        new ProvenanceStepItemViewModel(new ProvenanceStepRecord(
            2, ModProvenanceOperation.VpkRebuild, "HD2ModManager", "1.5.19", "潜兵转换员",
            "使用 2 个有效来源 VPK 重构建产物",
            [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3)),
    };
    public bool HasActiveProvenanceSources => ActiveProvenanceSources.Count > 0;
    public bool ShowEmptyActiveSourcesHint => !HasActiveProvenanceSources;
    public bool HasProvenanceSteps => ProvenanceSteps.Count > 0;
    public bool HasHistoricalProvenanceSources => HistoricalProvenanceSources.Count > 0;
    public string HistoricalProvenanceHeader => $"曾参与但已移出当前产物的历史来源（{HistoricalProvenanceSources.Count} 项）";
    public ICommand CopyProvenanceCreditsCommand => Noop;

    public ICommand Noop { get; } = new AlwaysCommand();

    public ICommand ApplyVpkComponentsCommand => Noop;
    public ICommand ApplyVpkTargetArmorCommand => Noop;
    public ICommand ConvertToCustomModelCommand => Noop;
    public ICommand NormalizeArmorCommand => Noop;
    public ICommand OpenAdvancedDetailsCommand => Noop;
    public ICommand OpenFolderCommand => Noop;
    public ICommand PatchResourceRepackagingCommand => Noop;
    public ICommand PlanBatchDecorationCommand => Noop;
    public ICommand PlanCrossArmorTransferCommand => Noop;
    public ICommand PlanDecorationCommand => Noop;
    public ICommand PlanHelmetToArmorMergeCommand => Noop;
    public ICommand RebuildSameKeyCommand => Noop;
    public ICommand ToggleHelmetToArmorMergeCommand => Noop;

    public sealed class VpkTreeStub
    {
        public VpkTreeStub() => Roots = new[] { BuildArmour() };

        public IEnumerable Roots { get; }

        private static StubTreeRow BuildArmour()
        {
            var helmet = new StubTreeRow("头盔", "slot", "helmet")
                .Add(
                    new StubTreeRow("helmet_01", "6 section", "unit").Add(
                        new StubTreeRow("section 0"),
                        new StubTreeRow("section 1"),
                        new StubTreeRow("section 2")),
                    new StubTreeRow("helmet_02", "4 section", "unit"));
            var chest = new StubTreeRow("胸部", "slot", "chest")
                .Add(new StubTreeRow("chest_01", "9 section", "unit"));
            var sturdy = new StubTreeRow("健壮", "bodyType").Add(helmet, chest);
            var root = new StubTreeRow("RE-2310 护甲", "armour").Add(sturdy);
            root.IsExpanded = true;
            sturdy.IsExpanded = true;
            helmet.IsExpanded = true;
            ((StubTreeRow)helmet.Children[0]).IsExpanded = true;
            return root;
        }
    }

    /// <summary>桩行：只实现树控件要求的契约 + 默认行模板会读的展示属性。</summary>
    public sealed class StubTreeRow : HD2ModManager.Controls.Trees.ITreeSurfaceNode
    {
        private readonly List<StubTreeRow> kids = new();
        private static int counter;

        public StubTreeRow(string label, string? subtitle = null, string? pieceType = null)
        {
            Label = label;
            Subtitle = subtitle;
            PieceTypeLabel = pieceType;
            ListKey = $"stub-{++counter}";
        }

        public string Label { get; }
        public string? Subtitle { get; }
        public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);
        public string? PieceTypeLabel { get; }
        public bool HasPieceTypeLabel => !string.IsNullOrEmpty(PieceTypeLabel);
        public bool IsMixed { get; set; }
        public bool SharedAcrossBodies { get; set; }
        public bool IsChecked { get; set; }
        public bool IsSelected { get; set; }

        public StubTreeRow Add(params StubTreeRow[] children)
        {
            kids.AddRange(children);
            return this;
        }

        public IReadOnlyList<HD2ModManager.Controls.Trees.ITreeSurfaceNode> Children => kids;
        public bool IsExpanded { get; set; }
        public int Depth { get; set; }
        public bool IsAlternateRow { get; set; }
        public int ZIndex { get; set; }
        public string ListKey { get; }
    }
}

internal sealed class AlwaysCommand : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) { }
}
