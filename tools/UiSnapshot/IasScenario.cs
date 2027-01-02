using HD2SourceMigration.IasPackaging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HD2ModCore.Ias;
using HD2ModCore.Updates;
using HD2ModManager.Services;
using HD2ModManager.Services.Ias;
using HD2ModManager.ViewModels;
using HD2ModManager.Views;
using HD2SourceMigration.IasConversion;

namespace UiSnapshot;

// The IAS page with its real view model, and every IAS tool window, without IAS, the game or the network.
internal static class IasScenario
{
    private const string Windows = "ias-win-";
    private static readonly string[] WindowNames = ["editor", "gear", "fit", "physics", "skins", "settings", "nosettings", "picker", "modimport", "blender", "files", "python", "setup", "loader", "confirm"];

    public static IEnumerable<string> Names =>
        new[] { "ias-new", "ias-page", "ias-features", "ias-armor", "ias-update", "ias-old", "ias-options", "ias-capacity", "ias-parts" }
            .Concat(WindowNames.SelectMany(name => new[] { Windows + name, Windows + name + "-min" }));

    public static Scenario Build(string name)
    {
        if (name.StartsWith(Windows, StringComparison.Ordinal))
            return Window(name, name.EndsWith("-min", StringComparison.Ordinal));
        // Windows can't be taller than the screen, so the long page is laid out at half size. Render it with --scale 2.
        var view = new IasPageView { Margin = new Thickness(16), LayoutTransform = new ScaleTransform(.5, .5) };
        IasPageViewModel? page = null;
        if (name == "ias-parts")
            view.DataContext = new { HasOptionPrompt = false, HasPartMenu = true, PartMenu = PartMenu() };
        else if (name is "ias-options" or "ias-capacity")
            view.DataContext = new { HasOptionPrompt = true, OptionPrompt = Prompt(name == "ias-capacity") };
        else
            view.DataContext = page = Page(name);
        return new Scenario
        {
            Name = name, Width = 500, Height = 1000,
            Background = ScenarioCatalog.Resource("SurfaceCanvas"),
            Build = () => view,
            Settle = host =>
            {
                if (page is null) return;
                host.PumpFor(800);
                if (name == "ias-features") page.ToggleFeaturesCommand.Execute(null);
                if (name == "ias-update") _ = page.ToggleVersionsAsync();
                if (name == "ias-armor") page.RetargetCharacterCommand.Execute(page.Characters.First(role => role.IsChecked));
                host.PumpFor(500);
            },
        };
    }

    private static IasPageViewModel Page(string name)
    {
        var service = Stub.Create(name);
        var version = name switch { "ias-new" => null, "ias-update" => new Version(2, 0, 0), _ => new Version(2, 2, 2) };
        var updates = new IasInstallerUpdateService(new NotificationService(), Path.Combine(Path.GetTempPath(), "ui-snapshot-ias"),
            new UpdateNetwork(() => UpdateNetworkSettings.Default, Releases), () => version,
            (_, _, _) => throw new NotSupportedException(), () => name == "ias-old");
        var page = new IasPageViewModel(service, new IasPageDialogs(), new NotificationService(), _ => null, _ => { },
            new IasOperationQueue(new BackgroundTaskService(), service), installerUpdates: updates);
        _ = page.EnterAsync();
        return page;
    }

    private static Task<HttpResponseMessage> Releases(string url, IReadOnlyDictionary<string, string>? headers, CancellationToken token)
    {
        static object Release(string version)
        {
            var file = $"HD2-IAS_{version}_Setup_x64.exe";
            return new
            {
                tag_name = "V" + version, draft = false, prerelease = false,
                assets = new[] { new { name = file, size = 4, digest = "sha256:" + new string('0', 64),
                    browser_download_url = $"https://github.com/Estecsky/HD2-Integrated-Armor-System/releases/download/V{version}/{file}" } }
            };
        }
        object body = url.EndsWith("/latest", StringComparison.Ordinal) ? Release("2.2.2")
            : new[] { Release("2.2.2"), Release("2.1.0"), Release("2.0.0") };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body)) });
    }

    private static IasPartMenuViewModel PartMenu()
    {
        IasPart Part(string region, string label, int copies, params string[] names) => new(region, label, copies,
            Enumerable.Range(0, names.Length + 6).ToArray(), [],
            names.Select((name, i) => new IasPartItem(i, name, i == names.Length - 1 && region != "Hips", [i])).ToArray());
        var menu = new IasPartMenuViewModel(new("达妮娅", new([
            Part("Head", "头部", 0, "垂耳头饰", "骨头发夹"),
            Part("Chest", "上身", 10, "繩子1+", "乳貼+", "项链"),
            Part("Hips", "腰胯", 10, "繩子1+", "繩子4+", "肛鉤+", "胖次1+", "胖次2+", "振動器1+", "長襪+"),
            Part("LeftArm", "左臂", 10), Part("RightArm", "右臂", 10),
            Part("LeftLeg", "左腿", 6, "腿環+", "蝴蝶结袜套"), Part("RightLeg", "右腿", 6, "腿環+", "蝴蝶结袜套")
        ], 360, 1024), [new("Hips", null, [2]), new("Hips", "绳缚", [0, 1])], null));
        menu.SelectCommand.Execute(menu.Parts.Single(part => part.Label == "腰胯"));
        return menu;
    }

    private static IasOptionPromptViewModel Prompt(bool capacity) => capacity
        ? new(new("Sample A", HD2ModCore.Localization.L.F($"预览容量超限，几何记录 {2060}/{1024} 条，大小 {4984800}/{16777216} 字节"),
            [new("base", HD2ModCore.Localization.L.T("默认外观")) { Required = true, ParentKey = "base", GroupTitle = HD2ModCore.Localization.L.T("主体") },
             new("6", "Coat") { ParentKey = "v", GroupTitle = HD2ModCore.Localization.L.T("保留的 F4 差分"), Notes = HD2ModCore.Localization.L.F($"{84} 条 · {223200} 字节") },
             new("20", "Gauntlets") { ParentKey = "v", GroupTitle = HD2ModCore.Localization.L.T("保留的 F4 差分") }],
            true, ["base", "6", "20"]), 1, 2)
        : new(new("Sample B", HD2ModCore.Localization.L.T("选择要转换的外观"),
            [new("m", "Main") { Required = true, ParentKey = "root" },
             new("x", "Extra") { Unavailable = HD2ModCore.Localization.L.T("含 IAS 不支持的非护甲资源"), ParentKey = "root" },
             .. new[] { "White", "Black" }.Select(color => new IasConversionOption(color, color) { GroupTitle = "Color", ParentKey = "c", Exclusive = true })],
            false, ["m", "White"]), 1, 2);

    // Lays the window out off screen. Loaded handlers read game data, so the window itself is never shown.
    private static Scenario Window(string name, bool minimum)
    {
        var kind = name[Windows.Length..].Replace("-min", "");
        var folder = Path.Combine(Path.GetTempPath(), "ui-snapshot-ias", "panel");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "IAS_Patch_Appearance.cfg"),
            "panelKey=f4\nviewKey=f9\nsquadKey=f10\npanelSkin=ocean\npanelLayout=100-50-120\ndeathHold=1\ndeathCleanup=0\ndeathLimit=5\npanelCameraLock=1\nsquadHz=30\nsquadPhysics=0\nsquadSimple=1\nrandomEnabled=1\nrandomMission=1\nrandomRespawn=0\n@random.a=Sample A\n@random.b=Sample B\n");
        Window window = kind switch
        {
            "editor" => new IasEditorWindow(null!, "", "Sample A"),
            "gear" => new IasEquipmentWindow(new IasEquipmentSession(new([], [], ["chest"], []),
                IasFitModel.Create("A", [new([new(0, 0, 0), new(1, 0, 0), new(0, 0, 1)], [0, 1, 2])]), [new("Default", [""])], AppContext.BaseDirectory)),
            "fit" => new IasModelFitDialog(null!, "", "Sample A", null, null, false, false),
            "physics" => new IasPhysicsPreviewDialog(null!, "", "Sample A"),
            "skins" => new IasPanelSkinsWindow(folder, folder),
            "settings" => new IasPanelSkinsWindow(folder, folder, showSettings: true),
            "nosettings" => new IasPanelSkinsWindow(folder, Path.Combine(folder, "none"), showSettings: true),
            "picker" => new IasLibraryPickerDialog(FakeIasModuleService.Candidates),
            "modimport" => IasFilePicker.ForModImport(null, folder),
            "blender" => new IasFilePicker(null, HD2ModCore.Localization.L.T("选择 Blender 5.3 的 blender.exe"), [".exe"], start: folder),
            "files" => new IasFilePicker(null, HD2ModCore.Localization.L.T("选择 IAS 官方离线更新包"), [".zip"], start: folder),
            "python" => new EnvironmentWindow(),
            "setup" => new EnvironmentWindow(true, @"C:\Blender Foundation\Blender 5.3\blender.exe"),
            "loader" => new IasPageDialog(false),
            _ => new IasPageDialog(new IasConfirmation(HD2ModCore.Localization.L.T("关掉管理器的物理和内置 Lua？"),
                HD2ModCore.Localization.L.T("IAS 接管潜兵身上的护甲，和带物理的普通 Mod 会冲突。NPC 不受影响。关闭管理器物理后，管理器物理 Mod 不再生效。也建议关掉管理器的内置 Lua。以后可以在设置里重新打开这两项。"),
                HD2ModCore.Localization.L.T("全部关掉"), HD2ModCore.Localization.L.T("先不关"))),
        };
        static double Side(double size, double least, double fallback, bool min) => min && least > 0 ? least : double.IsNaN(size) ? fallback : size;
        var width = Side(window.Width, window.MinWidth, 480, minimum);
        var automatic = double.IsNaN(window.Height) || window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight;
        window.ApplyTemplate();
        var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        root.Measure(new Size(width, double.PositiveInfinity));
        var height = automatic ? Math.Min(1000, root.DesiredSize.Height) : Side(window.Height, window.MinHeight, 400, minimum);
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        RenderHost.DoEvents(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        root.UpdateLayout();
        ClippedText.Report(name, root);
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        return new Scenario { Name = name, Width = width, Height = height, Build = () => new Image { Source = bitmap, Stretch = Stretch.None } };
    }

    // Answers the page's reads and hands everything else to the demo service.
    public class Stub : DispatchProxy
    {
        private string _name = "";
        private FakeIasModuleService _demo = null!;

        internal static IIasModuleService Create(string name)
        {
            var service = Create<IIasModuleService, Stub>();
            var stub = (Stub)(object)service;
            stub._name = name;
            stub._demo = new FakeIasModuleService(name == "ias-new" ? null : "Installed");
            return service;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            nameof(IIasModuleService.IsGameRunning) => _name == "ias-old",
            nameof(IIasModuleService.GetStatusAsync) => Task.FromResult(Status()),
            nameof(IIasModuleService.GetCharactersAsync) => Task.FromResult(Roles()),
            nameof(IIasModuleService.GetRetargetChoicesAsync) => Task.FromResult(new IasRetargetAnalysis("sr64", "Sample author",
            [
                new("ad49", "AD-49 Apollonian", "AD-49"),
                new("sr64", "SR-64 Cinderblock", "SR-64", Occupants: ["Sample B"], Original: true),
                new("rs40", "RS-40 Beast of Prey", "RS-40", HD2ModCore.Localization.L.T("缺少部件槽位")),
            ])),
            _ => method.Invoke(_demo, args),
        };

        private IasPageStatus Status() => new(_name switch
        {
            "ias-new" => IasStatusKind.NotInstalled, "ias-old" => IasStatusKind.GameMismatch, _ => IasStatusKind.Installed
        }, _name == "ias-old" ? "1.6.4" : null, null, null, null, IasModuleService.OfficialReleaseUrl, null, null)
        {
            UsesOfficialBootstrap = _name is not ("ias-new" or "ias-old"), EnabledInActiveProfile = _name != "ias-new",
            PhysicsOn = _name == "ias-page", BuiltInLuaOn = _name == "ias-page", MappingInUse = _name == "ias-page",
            Graphics = _name == "ias-old" ? new(true, IasDlssMode.Off) : null, HasGraphicsPackages = _name == "ias-old",
            OfficialComponents = new(null, true, false)
                { StockAvailable = true, StockEnabled = true, SquadAvailable = true, EquipmentSocketsAvailable = true },
            OfficialGraphics = new(new(null, true, false, false, "", ""), false, false),
        };

        private IReadOnlyList<IasCharacterInfo> Roles()
        {
            if (_name == "ias-new") return [];
            IasCharacterInfo Role(string id, string title, bool on) =>
                new(id, title, null, IasCharacterSource.IasPackage, DateTimeOffset.UnixEpoch, on) { Equipment = "SR-64 Cinderblock" };
            return
            [
                Role("a", "Sample A", true) with { Armor = new("sr64", "ad49", "SR-64 Cinderblock", "AD-49 Apollonian", "Sample author") },
                Role("b", "Sample B", false) with { Conflict = HD2ModCore.Localization.L.F($"和{"\"Sample A\""}占同一件护甲（{"SR-64 Cinderblock"}）") },
                Role("library:c", "Sample C", false) with
                    { LibraryModId = "c", LibraryOrigin = HD2ModCore.Localization.L.T("以前当普通 Mod 导入进库的 IAS 包") },
            ];
        }
    }
}

// Lists text that doesn't fit: trimmed with an ellipsis, or cut off by its container.
internal static class ClippedText
{
    public static void Report(string name, DependencyObject root)
    {
        foreach (var block in VisualTree.All<TextBlock>(root))
        {
            if (!Shown(block) || block.ActualWidth <= 0 || string.IsNullOrWhiteSpace(block.Text)) continue;
            var needed = new FormattedText(block.Text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch), block.FontSize, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
            var cut = block.TextWrapping == TextWrapping.NoWrap && needed > block.ActualWidth - block.Padding.Left - block.Padding.Right + 1;
            for (FrameworkElement? element = block; !cut && element is not null and not ScrollContentPresenter; element = VisualTreeHelper.GetParent(element) as FrameworkElement)
                cut = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(element) is { } clip
                    && clip.Bounds is { IsEmpty: false } bounds
                    && !bounds.Contains(Rect.Inflate(block.TransformToAncestor(element).TransformBounds(new Rect(block.RenderSize)), -1.5, -1.5));
            if (cut) Console.WriteLine($"CUT {name}: {block.Text.Replace("\n", " / ")}");
        }

        static bool Shown(DependencyObject? node)
        {
            for (; node is not null; node = VisualTreeHelper.GetParent(node))
                if (node is not Window and UIElement { Visibility: not Visibility.Visible }) return false;
            return true;
        }
    }
}
