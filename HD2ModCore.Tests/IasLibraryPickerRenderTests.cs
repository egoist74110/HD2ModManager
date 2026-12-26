using System.IO;
using System.Windows.Controls;
using System.Windows.Shell;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HD2ModManager.Services.Ias;
using HD2ModManager.Views;

namespace HD2ModCore.Tests;

/// <summary>
/// 只渲染「从库里选 Mod 转 IAS」对话框（假数据）并输出 PNG 到 tmp/w30/screens/，不启动管理器。
/// 临时建一个没有 StartupUri 的 Application 来装主题资源，渲染完立即关掉，免得影响别的测试。
/// </summary>
[Collection("WpfApplication")]
public sealed class IasLibraryPickerRenderTests
{
    private static string Repo()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "WpfApp1.sln"))) dir = Path.GetDirectoryName(dir);
        return dir ?? Path.GetTempPath();
    }

    [Fact]
    public void RendersPickerStatesToPng()
    {
        var isolated = Environment.GetEnvironmentVariable("HD2_IAS_SNAPSHOT_DIR");
        var root = isolated ?? Path.Combine(Repo(), "tmp");
        var output = Path.Combine(root, "w30", "screens");
        Directory.CreateDirectory(output);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Render(output, root, isolated is null ? Path.Combine(root, "w53", "screens") : Path.Combine(root, "screens")); }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "渲染超时");
        if (failure is not null) throw new InvalidOperationException(failure.ToString());
        Assert.Null(System.Windows.Application.Current);
        foreach (var name in new[] { "picker-default.png", "picker-filtered-vpk.png", "picker-empty.png", "picker-loading.png" })
            Assert.True(new FileInfo(Path.Combine(output, name)).Length > 5000, name);
    }

    private static void Render(string output, string root, string retargetOutput)
    {
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (var file in new[] { "Controls.xaml", "DataTables.xaml", "CardTemplates.xaml" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/HD2ModManager;component/Themes/{file}")
            });
        var covers = MakeCovers(output);
        var candidates = Candidates(covers);

        var dialog = new IasLibraryPickerDialog(candidates);
        var model = dialog.Model;
        model.Toggle(model.CurrentItems[0]);
        model.Toggle(model.CurrentItems[1]);
        model.Toggle(model.OtherItems[0]);
        Save(dialog, Path.Combine(output, "picker-default.png"));

        model.Filter = HD2ModManager.ViewModels.IasLibraryFilter.Vpk;
        Save(dialog, Path.Combine(output, "picker-filtered-vpk.png"));

        model.Filter = HD2ModManager.ViewModels.IasLibraryFilter.All;
        model.SearchText = "没有这个名字";
        Save(dialog, Path.Combine(output, "picker-empty.png"));

        var loading = new IasLibraryPickerDialog(null, CancellationToken.None);
        Save(loading, Path.Combine(output, "picker-loading.png"));

        try
        {
            // Modal interaction needs a live Application, before the shared host shuts down.
            VerifyPanelTools(output);
            IasToolThemeTests.VerifyFileSelection();
            IasToolThemeTests.VerifyChoiceSearch();
            // WPF 每个 AppDomain 只允许一个 Application；两页共用同一次离屏宿主。
            IasPageViewModelTests.RenderRoleStates(app, Path.Combine(root, "w52", "screens"), retargetOutput);
        }
        finally
        {
            app.Shutdown();
            Dispatcher.CurrentDispatcher.InvokeShutdown();
            // 没有 Run 过的 Application 不会自己清掉静态引用。
            typeof(System.Windows.Application).GetField("_appInstance",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)?.SetValue(null, null);
        }
    }

    private static void VerifyPanelTools(string output)
    {
        using var fixture = new PanelFixture();
        var window = new IasPanelSkinsWindow(fixture.Root, fixture.Root);
        Assert.Equal(WindowStyle.None, window.WindowStyle);
        Assert.NotNull(WindowChrome.GetWindowChrome(window));
        window.ApplyTemplate();
        Assert.IsType<Button>(window.Template.FindName("CloseButton", window));
        var surface = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
        void Capture(string name, double width, double height)
        {
            var size = new Size(width, height);
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(output, name + ".png"));
            png.Save(stream);
        }
        try
        {
            Capture("ias-skins", window.Width, window.Height);
            Assert.Equal("ocean", window.SkinList.SelectedValue);
            Assert.NotNull(window.SkinList.ItemContainerStyle);
            Assert.True(window.ApplyButton.IsEnabled);
            Assert.True(window.ImportButton.IsEnabled);
            window.SkinList.SelectedValue = "default";
            Capture("ias-skins-small", window.MinWidth, window.MinHeight);
            window.Tabs.SelectedIndex = 1;
            Capture("ias-settings", window.Width, window.Height);
            Assert.True(window.SaveButton.IsEnabled);
            Assert.NotEmpty(window.Pool.Children);
            Assert.All(Descendants(surface).Where(c => c is ComboBox or CheckBox or Button), c =>
                Assert.True(c.Style != null, $"缺少主题样式 {c.GetType().Name} {c.Name}"));
            Assert.Contains(Descendants(surface), c => c is ComboBox { Tag: "panelKey" });
            Assert.Contains(Descendants(surface), c => c is CheckBox { Tag: "deathHold" });
            window.SettingsScroll.ScrollToBottom();
            Capture("ias-settings-pool", window.Width, window.Height);
            window.SettingsScroll.ScrollToTop();
            Capture("ias-settings-small", window.MinWidth, window.MinHeight);
        }
        finally { window.Close(); }

        var fresh = new IasPanelSkinsWindow(fixture.Root, Path.Combine(fixture.Root, "empty"), showSettings: true);
        try
        {
            Assert.False(fresh.SaveButton.IsEnabled);
            Assert.False(fresh.ApplyButton.IsEnabled);
            Assert.Equal(Visibility.Visible, fresh.Unavailable.Visibility);
            Assert.Equal(Visibility.Collapsed, fresh.SettingsContent.Visibility);
            Assert.Contains("F4", fresh.SetupHint.Text);
        }
        finally { fresh.Close(); }

        static IEnumerable<Control> Descendants(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is Control control) yield return control;
                foreach (var nested in Descendants(child)) yield return nested;
            }
        }
    }

    private sealed class PanelFixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("ias-panel-ui-").FullName;
        public PanelFixture() => File.WriteAllText(Path.Combine(Root, "IAS_Patch_Appearance.cfg"), """
            panelKey=f4
            viewKey=f9
            squadKey=f10
            panelSkin=ocean
            panelLayout=100-50-120
            deathHold=1
            deathCleanup=0
            deathLimit=5
            panelCameraLock=1
            squadHz=30
            squadPhysics=0
            squadSimple=1
            randomEnabled=1
            randomMission=1
            randomRespawn=0
            @random.a=标准护甲
            @random.b=侦察兵
            """);
        public void Dispose() => Directory.Delete(Root, true);
    }

    private static void Save(Window window, string path)
    {
        var root = (FrameworkElement)window.Content;
        var size = new Size(window.Width, window.Height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        // 再来一轮：容器第一次生成后尺寸才稳定。
        root.Measure(size);
        root.Arrange(new Rect(size));
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        var white = new DrawingVisual();
        using (var context = white.RenderOpen()) context.DrawRectangle(Brushes.White, null, new Rect(size));
        bitmap.Render(white);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static string[] MakeCovers(string output)
    {
        var colors = new[] { "#C9D8F5", "#F5D0D7", "#CFEBD9", "#F3E2B6", "#D9CCF0", "#BFE3EA" };
        var paths = new List<string>();
        var dir = Path.Combine(output, "covers");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < colors.Length; i++)
        {
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
            {
                var color = (Color)ColorConverter.ConvertFromString(colors[i]);
                context.DrawRectangle(new LinearGradientBrush(color, Colors.White, 60), null, new Rect(0, 0, 112, 144));
                context.DrawEllipse(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), null, new Point(56, 52), 22, 22);
                context.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), null, new Rect(24, 78, 64, 52), 14, 14);
            }
            var bitmap = new RenderTargetBitmap(112, 144, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var path = Path.Combine(dir, $"cover{i}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = File.Create(path)) encoder.Save(stream);
            paths.Add(path);
        }
        return [.. paths];
    }

    private static IasLibraryCandidate[] Candidates(string[] covers) =>
    [
        new("a", "Milfy SR-64", covers[0], "普通 Mod") { ArmorName = "SR-64", OptionCount = 3, InActiveProfile = true },
        new("b", "少前2可露凯婚纱（抖动版，原版礼服配色与很长的名字用来测试两行省略）", covers[1], "求生 VPK")
            { Source = IasLibrarySource.L4d2Vpk, MaterialPackCount = 2, Number = "2606520120", InActiveProfile = true },
        new("c", "Eku", covers[2], "普通 Mod")
            { ArmorName = "DP-8", InActiveProfile = true, UnavailableReason = IasLibraryCandidateReader.AlreadyRoleReason },
        new("d", "尘白-胧嫣原皮换 O-3 甲", covers[3], "普通 Mod") { Input = new(IasLibrarySource.Standard, false, true, null, ["armor.patch_0"]), ArmorName = "O-3", OptionCount = 3, Number = "AR479939" },
        new("e", "泳装", covers[4], "PMX") { Source = IasLibrarySource.SourceModel, SourceFormat = "PMX",
            Input = new(IasLibrarySource.SourceModel, true, false, "PMX", ["角色.zip"]) },
        new("f", "自定义素体", covers[5], "素体")
            { Source = IasLibrarySource.CustomModel, UnavailableReason = IasLibraryCandidateReader.CustomModelReason },
        new("g", "布莱默顿", null, "GMod") { Source = IasLibrarySource.SourceModel, SourceFormat = "GMod" },
    ];
}
