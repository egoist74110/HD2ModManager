using System.Collections.Generic;
using System.Dynamic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using HD2ModCore.Localization;
using HD2ModManager.Controls.Lists;
using HD2ModManager.ViewModels;
using HD2ModManager.Views;

namespace UiSnapshot;

// 作用：给使用教程（docs/guide）出图。全部用示例数据，不读取任何真实库、设置或游戏目录。
internal static class TutorialScenario
{
    public static IEnumerable<string> Names => ["tut-home", "tut-settings", "tut-settings-dirs", "tut-dual", "tut-convert-bar", "tut-armor", "tut-vpk-library",
        "tut-vpk-armor", "tut-vpk-folder", "tut-materials", "tut-ias-install", "tut-ias-drop", "tut-ias-options", "tut-ias-roles"];

    // 示例数据没有词典条目，出英文图时直接给英文。
    private static string S(string zh, string en) => L.Language == L.English ? en : zh;

    public static Scenario Build(string name) => name switch
    {
        "tut-home" => Page(name, 1200, 720, new HomePageView
        {
            DataContext = O(new
            {
                HasImportantNotices = false, ShowDeploymentPermissionActions = false, HasGameDataIndexNotice = false,
                ModCount = 12, DeploymentMode = L.T("硬链接"), EnabledModCount = 5, OutdatedModSummary = L.T("尚未检测"),
                GameDataHealth = L.T("正常"),
            }),
        }),
        "tut-settings" => Page(name, 940, 2000, SettingsScenario.Build(name, assetsOpen: false).Build()),
        "tut-settings-dirs" => Scrolled(Page(name, 940, 1100, SettingsScenario.Build(name, assetsOpen: false).Build()), 820),
        "tut-dual" => Dual(name),
        "tut-convert-bar" => ConvertBar(name),
        "tut-armor" => Armor(name, S("示例护甲 sectional版", "Sample armor (sectional)")),
        "tut-vpk-armor" => Armor(name, S("示例角色（VPK 导入）", "Sample character (VPK import)")),
        "tut-vpk-library" => Page(name, 800, 420, Panel(L.T("模组库"), S("显示 3 / 3 个 Mod", "Showing 3 of 3 mods"),
        [
            Row("v1", S("示例角色（VPK 导入）", "Sample character (VPK import)"), L.T("仅存储"), S("包含 4 个选项", "4 options")),
            Row("v2", S("示例护甲 Mod A", "Sample armor mod A"), L.T("仅存储"), "armor · helmet"),
            Row("v3", S("示例音效包", "Sample audio pack"), L.T("仅存储"), "audio"),
        ], ModListRowAction.Details | ModListRowAction.AddToProfile)),
        "tut-vpk-folder" => Folder(name),
        "tut-materials" => Page(name, 1200, 340, Panel(L.T("材质选项"), S("共 4 个材质选项 · 已启用 1 个 · 越靠下越优先", "4 material options · 1 enabled · lower ones take priority"),
        [
            Material("m1", S("4K 材质包", "4K material pack"), L.T("材质"), true, 1, S("78 个材质 / 78 张贴图", "78 materials / 78 textures")),
            Material("m2", S("2K 材质包", "2K material pack"), L.T("材质"), false, 2, S("同一套材质的低清版本", "Lower-resolution version")),
            Material("m3", S("模型内置材质", "Materials from the model"), S("内置", "Built-in"), false, 3, null),
            Material("m4", S("金属高光加强", "Stronger metal shine"), L.T("材质"), false, 4, S("只改光泽贴图", "Changes gloss textures only")),
        ], ModListRowAction.None)),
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
            ActivationTone: state == L.T("已启用") ? ModListRowTone.Success : ModListRowTone.Muted,
            OrderLabel: order, Summary: summary),
    };

    private static FakeRow Material(string key, string title, string type, bool on, int order, string? summary) => new()
    {
        ListKey = key, Name = title,
        RowPresentation = new ModListRowPresentation(
            TypeLabel: type,
            ActivationLabel: on ? L.T("已启用") : L.T("未启用", "material"),
            ActivationTone: on ? ModListRowTone.Success : ModListRowTone.Muted,
            OrderLabel: S($"顺序 {order}", $"Order {order}"), Summary: summary),
    };

    // 示意图：整理好的 VPK 文件夹。文件名和路径都是编的。
    private static Scenario Folder(string name)
    {
        var grid = new Grid { Margin = new Thickness(16, 12, 16, 12) };
        foreach (var width in new[] { 5d, 4d, 1.5d })
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        (string Name, string Type, string Size)[] rows =
        [
            (S("名称", "Name"), S("类型", "Type"), S("大小", "Size")),
            ("Sample_character_model.vpk", S("VPK 文件（人物模型）", "VPK file (character model)"), "42,180 KB"),
            ("Sample_character_materials.vpk", S("VPK 文件（换色材质）", "VPK file (recolor materials)"), "18,640 KB"),
            ("Sample_shared_materials.vpk", S("VPK 文件（公共基础材质）", "VPK file (shared materials)"), "12,310 KB"),
            ("Sample_accessories_off.vpk", S("VPK 文件（可选组件开关）", "VPK file (optional part toggle)"), "24 KB"),
        ];
        for (var i = 0; i < rows.Length; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
            string[] cells = [rows[i].Name, rows[i].Type, rows[i].Size];
            for (var column = 0; column < cells.Length; column++)
            {
                var text = new TextBlock { Text = cells[column], VerticalAlignment = VerticalAlignment.Center, FontSize = 14 };
                if (i == 0 || column > 0) text.SetResourceReference(FrameworkElement.StyleProperty, "AppSupportingText");
                Grid.SetRow(text, i);
                Grid.SetColumn(text, column);
                grid.Children.Add(text);
            }
        }
        var path = new TextBlock { Text = S(@"此电脑  >  D:\Downloads\示例角色", @"This PC  >  D:\Downloads\Sample character"), FontSize = 14, Margin = new Thickness(16, 14, 16, 0) };
        var panel = new StackPanel();
        panel.Children.Add(path);
        panel.Children.Add(grid);
        return Page(name, 820, 330, new Border { Background = System.Windows.Media.Brushes.White, CornerRadius = new CornerRadius(8), Child = panel });
    }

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
        var armor = new { DisplayName = S("B-01 护甲", "B-01 Armor") };
        var helmet = new { DisplayName = S("B-01 头盔", "B-01 Helmet") };
        return Page(name, 1000, 90, new CustomModelConversionBottomBarContent
        {
            DataContext = O(new
            {
                IsMain = true, IsStatusRow = false,
                Operation = new
                {
                    CanEdit = true, Name = S("示例护甲 sectional版", "Sample armor (sectional)"),
                    ArmorSources = new[] { armor }, SelectedArmor = armor,
                    HelmetSources = new[] { helmet }, SelectedHelmet = helmet,
                },
            }),
        });
    }

    private static Scenario Dual(string name)
    {
        var profile = Panel(L.T("配置文件（放在这边的mod才会启用）"), S("显示 3 / 3 个 Mod · 正在编辑活动配置", "Showing 3 of 3 mods · Editing the active profile"),
        [
            Row("p1", S("示例武器皮肤", "Sample weapon skin"), L.T("已启用"), "material · texture", S("配置顺序 1", "Position 1")),
            Row("p2", S("示例音效包", "Sample audio pack"), L.T("已启用"), "audio", S("配置顺序 2", "Position 2")),
            Row("p3", S("示例护甲 Mod A", "Sample armor mod A"), L.T("已启用"), "armor · helmet", S("配置顺序 3", "Position 3")),
        ], ModListRowAction.Details | ModListRowAction.MoveUp | ModListRowAction.MoveDown | ModListRowAction.RemoveFromProfile);
        var library = Panel(L.T("模组库"), S("显示 3 / 6 个 Mod", "Showing 3 of 6 mods"),
        [
            Row("l1", S("示例护甲 Mod B", "Sample armor mod B"), L.T("仅存储"), "armor"),
            Row("l2", S("示例披风包", "Sample cape pack"), L.T("仅存储"), "cape"),
            Row("l3", S("示例界面汉化", "Sample UI mod"), L.T("仅存储"), L.T("界面")),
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
            StatusTitle = L.T("等待游戏启动"), StatusDetail = S("修改映射后点「应用」。", "Click \"Apply\" after changing mappings."), RevisionText = S("revision 1 · 1 条映射", "Revision 1 · 1 mapping"),
            Enabled = true, IsProviderDetailOpen = false,
            ProvidersView = new List<FakeRow>
            {
                Row("s1", source, L.T("自定义视觉来源"), S("1 个映射目标", "1 mapping target")),
                Row("s2", S("示例角色 B", "Sample character B"), L.T("自定义视觉来源"), S("尚无映射目标", "No mapping targets yet")),
            },
            ProvidersSummary = S("2 个视觉来源", "2 visual sources"), ProvidersSearchText = "", ProvidersEmptyMessage = "",
            AvailableArmorsView = new List<FakeRow>
            {
                Row("a1", S("A-9“地狱伞兵”", "A-9 “Helljumper”"), L.T("套装"), L.T("头盔+护甲")),
                Row("a2", S("AC-1“恪尽职守”", "AC-1 “Dutiful”"), L.T("套装"), L.T("头盔+护甲")),
                Row("a3", S("B-08“轻型枪手”", "B-08 “Light Gunner”"), L.T("套装"), L.T("头盔+护甲")),
                Row("a4", S("CE-27“裂地者”", "CE-27 “Ground Breaker”"), L.T("套装"), L.T("头盔+护甲")),
            },
            AvailableSummary = S("4 项", "4 items"), AvailableSearchText = "", AvailableEmptyMessage = "",
            AvailableRowActionToolTip = L.T("注册为映射目标"),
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
                new { Title = S("已启用（2）", "Enabled (2)"), Description = L.T("进游戏按 F4 在 IAS 面板里选"), EmptyText = "", IsEmpty = false,
                    Rows = new[] { Role(S("示例角色 A", "Sample character A"), S("套在 AC-2“服从指挥”", "On AC-2 “Obedient”"), "PMX", true), Role(S("示例角色 B", "Sample character B"), S("套在 B-01“战术”", "On B-01 “Tactical”"), L.T("求生 VPK"), true) } },
                new { Title = S("未启用（1）", "Not enabled (1)"), Description = L.T("打开开关就启用；和已启用的抢同一件护甲时，自动停用那个"), EmptyText = "", IsEmpty = false,
                    Rows = new[] { Role(S("示例角色 C", "Sample character C"), S("套在 CE-27“裂地者”", "On CE-27 “Ground Breaker”"), L.T("由普通 Mod 转"), false) } },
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
                    Title = L.T("选择要转换的外观"), Description = S("这个模型带有多套外观和配件。", "This model has several looks and accessories."), RoleName = S("示例角色 A", "Sample character A"),
                    ShowQuickConfirm = false, ConfirmText = L.T("开始转换"), HintText = L.T("选好了，点「开始转换」。"),
                    Groups = new[]
                    {
                        new { Title = L.T("选一个"), Options = new[] { Option(S("默认服装", "Default outfit"), true, true), Option(S("备用服装", "Alternate outfit"), false, true) } },
                        new { Title = L.T("可叠加（可多选）"), Options = new[] { Option(S("帽子", "Hat"), true, false), Option(S("眼镜", "Glasses"), false, false) } },
                    },
                },
                GameRunning = false, GameRunningNotice = "", ShowConflictWarning = false, ShowMappingWarning = false,
                ShowTurnOffLua = false, ShowTurnOffPhysics = false, ShowProgress = false,
                InstallerStatusText = installed ? L.T("IAS 已部署到当前配置") : L.T("下载官方 IAS 安装器"),
                InstallerStatusColor = installed ? "Green" : "Gray", StatusColor = "Gray",
                ShowIasToggle = installed, IasEnabled = installed, CanToggleIas = true,
                ShowRedeploy = installed, ShowInstallerAction = !installed, InstallerActionText = L.T("下载 IAS"),
                ShowUninstallIas = installed,
                VersionSummary = installed ? S("当前版本 2.2.2    ·    官方最新 2.2.2", "Installed: 2.2.2    ·    Latest: 2.2.2") : S("官方最新 2.2.2", "Latest: 2.2.2"),
                VersionButtonText = L.T("切换版本"), FeaturesLabel = L.T("功能设置 ▾"), ShowFeatures = installed, VersionsOpen = false,
                HasReleases = false, HasInstallerStatusDetail = false, ShowBootstrapWarning = false, FeaturesOpen = false,
                ShowUpdateAlongsideDeploy = false, HasStatusError = false,
                ShowFirstPerson = false, ShowAutoFitEquipment = false, ShowStock = false, UsesOfficialBootstrap = false,
                CanCancel = false, HasWaitingQueue = false, HasResult = false, HasResultWarnings = false,
                CanSwapResult = false, CanRetargetResult = false, CanOpenCreatedMod = false, HasReleaseNotes = false,
                IsReady = installed, CharacterTitle = roles ? S("IAS 角色（3）", "IAS characters (3)") : S("IAS 角色（0）", "IAS characters (0)"),
                IsScanningRoles = false, RoleScanText = S("已同步", "Synced"), DropHeight = roles ? 72d : 180d,
                IsWindowDropHighlighted = false,
                DropText = installed
                    ? L.T("把 IAS Mod、普通护甲 Mod、求生 VPK 或 GMod/PMX/GLB/FBX/VRM/Unity 包/VRChat 模型拖到窗口任意位置")
                    : L.T("先安装 IAS 才能添加角色"),
                DropHelp = L.T("IAS Mod 直接安装，普通护甲 Mod 和源模型先转成 IAS 再安装"),
                VpkArmor = Target(L.T("护甲"), S("AC-2“服从指挥”", "AC-2 “Obedient”")), VpkHelmet = Target(L.T("头盔"), S("BP-20“思想矫正官”", "BP-20 “Correct Officer”")),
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
