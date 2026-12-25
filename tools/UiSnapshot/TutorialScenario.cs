using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HD2ModManager.Controls.Lists;
using HD2ModManager.ViewModels;
using HD2ModManager.Views;

namespace UiSnapshot;

// 作用：给使用教程（docs/guide）出图。全部用示例数据，不读取任何真实库、设置或游戏目录。
internal static class TutorialScenario
{
    public static IEnumerable<string> Names => ["tut-home", "tut-settings", "tut-settings-dirs", "tut-dual", "tut-convert-bar", "tut-armor", "tut-vpk-library",
        "tut-vpk-armor", "tut-ias-install", "tut-ias-drop", "tut-ias-options", "tut-ias-roles"];

    public static Scenario Build(string name) => name switch
    {
        "tut-home" => Page(name, 1200, 720, new HomePageView
        {
            DataContext = O(new
            {
                HasImportantNotices = false, ShowDeploymentPermissionActions = false, HasGameDataIndexNotice = false,
                ModCount = 12, DeploymentMode = "硬链接", EnabledModCount = 5, OutdatedModSummary = "尚未检测",
                GameDataHealth = "正常",
            }),
        }),
        "tut-settings" => Page(name, 940, 2000, SettingsScenario.Build(name, assetsOpen: false).Build()),
        "tut-settings-dirs" => Scrolled(Page(name, 940, 1100, SettingsScenario.Build(name, assetsOpen: false).Build()), 820),
        "tut-dual" => Dual(name),
        "tut-convert-bar" => ConvertBar(name),
        "tut-armor" => Armor(name, "示例护甲 sectional版"),
        "tut-vpk-armor" => Armor(name, "示例角色（VPK 导入）"),
        "tut-vpk-library" => Page(name, 800, 420, Panel("模组库", "显示 3 / 3 个 Mod",
        [
            Row("v1", "示例角色（VPK 导入）", "仅存储", "包含 4 个选项"),
            Row("v2", "示例护甲 Mod A", "仅存储", "armor · helmet"),
            Row("v3", "示例音效包", "仅存储", "audio"),
        ], ModListRowAction.Details | ModListRowAction.AddToProfile)),
        "tut-ias-install" => Ias(name, 420, installed: false, prompt: false, roles: false),
        "tut-ias-drop" => Ias(name, 780, installed: true, prompt: false, roles: false),
        "tut-ias-options" => Ias(name, 420, installed: true, prompt: true, roles: false),
        "tut-ias-roles" => Ias(name, 1000, installed: true, prompt: false, roles: true),
        _ => throw new System.ArgumentException(name),
    };

    private static Scenario Page(string name, double width, double height, FrameworkElement view) => new()
    {
        Name = name, Width = width, Height = height,
        Build = () => new Border
        {
            Background = ScenarioCatalog.Resource("SurfaceCanvas"),
            Padding = new Thickness(12),
            Child = view,
        },
    };

    private static FakeRow Row(string key, string title, string state, string summary, string? order = null) => new()
    {
        ListKey = key, Name = title,
        RowPresentation = new ModListRowPresentation(
            ActivationLabel: state,
            ActivationTone: state == "已启用" ? ModListRowTone.Success : ModListRowTone.Muted,
            OrderLabel: order, Summary: summary),
    };

    private static ModListPanel Panel(string title, string summary, List<FakeRow> rows, ModListRowAction actions) => new()
    {
        HeaderTitle = title, HeaderSummary = summary, ItemsSource = rows,
        SelectionPolicy = ModListSelectionPolicy.Multiple, RowActions = actions,
    };

    private static Scenario Scrolled(Scenario page, double offset) => new()
    {
        Name = page.Name, Width = page.Width, Height = page.Height, Build = page.Build,
        Settle = host =>
        {
            VisualTree.All<ScrollViewer>(host.Content).First().ScrollToVerticalOffset(offset);
            host.PumpFor(200);
        },
    };

    private static Scenario ConvertBar(string name)
    {
        var armor = new { DisplayName = "B-01 护甲" };
        var helmet = new { DisplayName = "B-01 头盔" };
        return Page(name, 1000, 90, new CustomModelConversionBottomBarContent
        {
            DataContext = O(new
            {
                IsMain = true, IsStatusRow = false,
                Operation = new
                {
                    CanEdit = true, Name = "示例护甲 sectional版",
                    ArmorSources = new[] { armor }, SelectedArmor = armor,
                    HelmetSources = new[] { helmet }, SelectedHelmet = helmet,
                },
            }),
        });
    }

    private static Scenario Dual(string name)
    {
        var profile = Panel("配置文件（放在这边的mod才会启用）", "显示 3 / 3 个 Mod · 正在编辑活动配置",
        [
            Row("p1", "示例武器皮肤", "已启用", "material · texture", "配置顺序 1"),
            Row("p2", "示例音效包", "已启用", "audio", "配置顺序 2"),
            Row("p3", "示例护甲 Mod A", "已启用", "armor · helmet", "配置顺序 3"),
        ], ModListRowAction.Details | ModListRowAction.MoveUp | ModListRowAction.MoveDown | ModListRowAction.RemoveFromProfile);
        var library = Panel("模组库", "显示 3 / 6 个 Mod",
        [
            Row("l1", "示例护甲 Mod B", "仅存储", "armor"),
            Row("l2", "示例披风包", "仅存储", "cape"),
            Row("l3", "示例界面汉化", "仅存储", "界面"),
        ], ModListRowAction.Details | ModListRowAction.AddToProfile | ModListRowAction.DeleteFromLibrary);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        profile.Margin = new Thickness(0, 0, 6, 0);
        library.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(library, 1);
        grid.Children.Add(profile);
        grid.Children.Add(library);
        return Page(name, 1200, 500, grid);
    }

    private static Scenario Armor(string name, string source) => Page(name, 1200, 560, new ArmorRegistryPageView
    {
        DataContext = O(new
        {
            StatusTitle = "等待游戏启动", StatusDetail = "修改映射后点「应用」。", RevisionText = "revision 1 · 1 条映射",
            Enabled = true, IsProviderDetailOpen = false,
            ProvidersView = new List<FakeRow>
            {
                Row("s1", source, "自定义视觉来源", "1 个映射目标"),
                Row("s2", "示例角色 B", "自定义视觉来源", "尚无映射目标"),
            },
            ProvidersSummary = "2 个视觉来源", ProvidersSearchText = "", ProvidersEmptyMessage = "",
            AvailableArmorsView = new List<FakeRow>
            {
                Row("a1", "A-9“地狱伞兵”", "套装", "头盔+护甲"),
                Row("a2", "AC-1“恪尽职守”", "套装", "头盔+护甲"),
                Row("a3", "B-08“轻型枪手”", "套装", "头盔+护甲"),
                Row("a4", "CE-27“裂地者”", "套装", "头盔+护甲"),
            },
            AvailableSummary = "4 项", AvailableSearchText = "", AvailableEmptyMessage = "",
            AvailableRowActionToolTip = "注册为映射目标",
        }),
    });

    private static Scenario Ias(string name, double height, bool installed, bool prompt, bool roles)
    {
        object Role(string title, string meta, string badge, bool on) => new
        {
            Name = title, MetaText = meta, SourceText = badge, IconPath = (string?)null, IsChecked = on, Enabled = on,
            IsDisabled = false, IsUpdated = false, IsLibraryOnly = false, MissingFromLibrary = false, HasConflict = false,
            Conflict = "", IsToggling = false, IsRegistered = true, CanRetarget = true, CanRebuild = true,
            IsArmorOpen = false, IsFlashing = false, ToggleHint = "", RebuildHint = "",
        };
        var groups = roles
            ? new object[]
            {
                new { Title = "已启用（2）", Description = "进游戏按 F4 在 IAS 面板里选", EmptyText = "", IsEmpty = false,
                    Rows = new[] { Role("示例角色 A", "套在 AC-2“服从指挥”", "PMX", true), Role("示例角色 B", "套在 B-01“战术”", "求生 VPK", true) } },
                new { Title = "未启用（1）", Description = "打开开关就启用；和已启用的抢同一件护甲时，自动停用那个", EmptyText = "", IsEmpty = false,
                    Rows = new[] { Role("示例角色 C", "套在 CE-27“裂地者”", "由普通 Mod 转", false) } },
            }
            : [];
        object Option(string title, bool selected, bool exclusive) => new
        {
            Name = title, IsSelected = selected, IsExclusive = exclusive, HasPreview = false, HasNotes = false,
            IsBlocked = false, PreviewPath = (string?)null, Notes = "", BlockedText = "",
        };
        object Target(string label, string text) => new
        {
            Label = label, SelectionText = text, SelectionIconPath = (string?)null, NeedsSelection = false, IsOpen = false,
        };

        return Page(name, 1100, height, new IasPageView
        {
            DataContext = O(new
            {
                HasOptionPrompt = prompt,
                OptionPrompt = new
                {
                    Title = "选择要转换的外观", Description = "这个模型带有多套外观和配件。", RoleName = "示例角色 A",
                    ShowQuickConfirm = false, ConfirmText = "开始转换", HintText = "选好了，点「开始转换」。",
                    Groups = new[]
                    {
                        new { Title = "选一个", Options = new[] { Option("默认服装", true, true), Option("备用服装", false, true) } },
                        new { Title = "可叠加（可多选）", Options = new[] { Option("帽子", true, false), Option("眼镜", false, false) } },
                    },
                },
                GameRunning = false, GameRunningNotice = "", ShowConflictWarning = false, ShowMappingWarning = false,
                ShowTurnOffLua = false, ShowTurnOffPhysics = false, ShowProgress = false,
                InstallerStatusText = installed ? "IAS 已部署到当前配置" : "下载官方 IAS 安装器",
                InstallerStatusColor = installed ? "Green" : "Gray", StatusColor = "Gray",
                ShowIasToggle = installed, IasEnabled = installed, CanToggleIas = true,
                ShowRedeploy = installed, ShowInstallerAction = !installed, InstallerActionText = "下载 IAS",
                ShowUninstallIas = installed,
                VersionSummary = installed ? "当前版本 2.2.2    ·    官方最新 2.2.2" : "官方最新 2.2.2",
                VersionButtonText = "切换版本", FeaturesLabel = "功能设置 ▾", ShowFeatures = installed, VersionsOpen = false,
                HasReleases = false, HasInstallerStatusDetail = false, ShowBootstrapWarning = false, FeaturesOpen = false,
                ShowUpdateAlongsideDeploy = false, HasStatusError = false,
                ShowFirstPerson = false, ShowAutoFitEquipment = false, ShowStock = false, UsesOfficialBootstrap = false,
                CanCancel = false, HasWaitingQueue = false, HasResult = false, HasResultWarnings = false,
                CanSwapResult = false, CanRetargetResult = false, CanOpenCreatedMod = false, HasReleaseNotes = false,
                IsReady = installed, CharacterTitle = roles ? "IAS 角色（3）" : "IAS 角色（0）",
                IsScanningRoles = false, RoleScanText = "已同步", DropHeight = roles ? 72d : 180d,
                IsWindowDropHighlighted = false,
                DropText = installed
                    ? "把 IAS Mod、普通护甲 Mod、求生 VPK 或 GMod/PMX/GLB/FBX/VRM/Unity 包/VRChat 模型拖到窗口任意位置"
                    : "先安装 IAS 才能添加角色",
                DropHelp = "IAS Mod 直接安装，普通护甲 Mod 和源模型先转成 IAS 再安装",
                VpkArmor = Target("护甲", "AC-2“服从指挥”"), VpkHelmet = Target("头盔", "BP-20“思想矫正官”"),
                HasManualTargets = false, VpkTargetWarning = "",
                CharacterGroups = groups,
                ShowOfficialGraphics = false, ShowLegacyGraphics = false,
            }),
        });
    }

    // WPF 的双向绑定不能写匿名类型的只读属性，转成可写的 ExpandoObject。
    // 按引用缓存：下拉框的 SelectedItem 必须和 ItemsSource 里的是同一个对象。
    private static readonly Dictionary<object, object> Converted = new(ReferenceEqualityComparer.Instance);

    private static object? O(object? value)
    {
        if (value is null || value is string || value.GetType().IsValueType || value is FakeRow) return value;
        if (value is System.Collections.IEnumerable items) return items.Cast<object?>().Select(O).ToList();
        if (Converted.TryGetValue(value, out var done)) return done;
        IDictionary<string, object?> target = new ExpandoObject();
        Converted[value] = target;
        foreach (var property in value.GetType().GetProperties()) target[property.Name] = O(property.GetValue(value));
        return target;
    }
}
