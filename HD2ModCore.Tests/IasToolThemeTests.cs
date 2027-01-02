#if WINDOWS
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using HD2ModManager.Views;
using HD2SourceMigration.IasConversion;

namespace HD2ModCore.Tests;

[Collection("WpfApplication")]
public class IasToolThemeTests
{
    [Theory]
    [InlineData(0, 1, 0)]
    [InlineData(1, 0, 0)]
    [InlineData(-1, 1, 3)]
    public void ViewportPanTracksPointerAtAnyAngle(double x, double y, double z)
    {
        var look = new System.Windows.Media.Media3D.Vector3D(x, y, z);
        var move = IasViewportPan.Delta(new Vector(30, -40), 2, 500);
        var offset = IasViewportPan.Offset(look, move);
        Assert.Equal(-.12, move.X, 8);
        Assert.Equal(-.16, move.Y, 8);
        Assert.Equal(.2, offset.Length, 8);
        Assert.Equal(0, System.Windows.Media.Media3D.Vector3D.DotProduct(look, offset), 8);
        Assert.Equal(move / 2, IasViewportPan.Delta(new Vector(30, -40), 1, 500));
        Assert.Equal(default(Vector), IasViewportPan.Delta(new Vector(30, -40), 2, 0));
    }

    [Fact]
    public void SettingsUseThemedWindowsAndDynamicControls()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { Verify(); }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(failure);
    }

    // lilToon 的默认值就是原图，显示成 1。旧版动漫材质照原数值显示。
    [Theory]
    [InlineData(true, 1d, 1d, 1.5, .57f)]
    [InlineData(false, .38, 1.15, .5, .5f)]
    public void EditorSlidersStartAtTheRendererDefault(bool toon, double brightness, double saturation, double moved, float saved)
    {
        Exception? failure = null;
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".patch_0");
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                File.WriteAllBytes(file + ".gpu_resources", LilToon.WriteTone(new AnimeTone()));
                HD2ModAdaptation.PatchReconstruction.PatchTocEntry Entry(ulong type, uint toc, uint gpu) =>
                    new(new(type, 1), file, Path.GetFileName(file), TocDataSize: toc, GpuResourceSize: gpu);
                var texture = Entry(HD2ModAdaptation.PatchReconstruction.MaterialDependencyResolver.TextureTypeId, 0, LilToon.ToneSize);
                var material = Entry(HD2ModAdaptation.PatchReconstruction.MaterialDependencyResolver.MaterialTypeId, LilToon.MaterialSize, 0);
                var service = new ToneService(new IasPreviewPart(new("", texture, []))
                    { MaterialOnly = true, Ensemble = [], ToneEntries = toon ? [texture, material] : [texture] });
                var editor = new IasEditorWindow(service, "", "编辑");
                editor.ApplyTemplate();
                var root = (FrameworkElement)VisualTreeHelper.GetChild(editor, 0);
                editor.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                var button = Find<Button>(editor).First(b => Equals(b.Content, "保存并应用"));
                Pump(() => button.IsEnabled);
                var size = new Size(editor.Width, editor.Height);
                foreach (var area in new[] { new Size(editor.MinWidth, editor.MinHeight), size })
                {
                    root.Measure(area);
                    root.Arrange(new Rect(area));
                    root.UpdateLayout();
                    Snapshot(root, $"IasEditorTone{(toon ? "" : "Legacy")}{area.Width}");
                }
                Slider After(string label) => Find<StackPanel>(editor).Select(p => (p, at: p.Children.OfType<TextBlock>()
                    .FirstOrDefault(t => t.Text.StartsWith(label + "   ", StringComparison.Ordinal)))).Where(x => x.at != null)
                    .Select(x => (Slider)x.p.Children[x.p.Children.IndexOf(x.at) + 1]).First();
                Assert.Equal(brightness, After("亮度").Value, 6);
                Assert.Equal(brightness, After("刘海亮度").Value, 6);
                Assert.Equal(brightness, After("后发亮度").Value, 6);
                Assert.Equal(saturation, After("饱和度").Value, 6);
                // 没有改动时不写入，改动后换算回保存数值。
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pump(() => true);
                Assert.Null(service.Saved);
                After("亮度").Value = moved;
                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Pump(() => service.Saved != null);
                Assert.Equal(new AnimeTone(saved, 1.15f), service.Saved);
            }
            catch (Exception e) { failure = e; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); File.Delete(file + ".gpu_resources"); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(failure);

        static void Pump(Func<bool> done)
        {
            var limit = DateTime.UtcNow.AddSeconds(10);
            do
            {
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                Thread.Sleep(5);
                Assert.True(DateTime.UtcNow < limit);
            } while (!done());
        }

        static IEnumerable<T> Find<T>(DependencyObject parent) => LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>()
            .SelectMany(c => (c is T match ? new[] { match } : []).Concat(Find<T>(c)));
    }

    private sealed class ToneService(IasPreviewPart outfit) : HD2ModManager.Services.Ias.IIasPhysicsPreviewService
    {
        public AnimeTone? Saved { get; private set; }
        public Task<IReadOnlyList<IasPreviewPart>> ReadPartsAsync(string id, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IasPreviewPart>>([outfit]);
        public Task<HD2ModManager.Services.Ias.IasOperationResult> ChangeModelAsync(IasPreviewPart part, IasModelEdit? edit, string? copyName,
            IProgress<HD2ModManager.Services.Ias.IasPageProgress> progress, CancellationToken ct)
        {
            Saved = edit?.Tone;
            throw new InvalidOperationException("测试到此为止。");
        }
    }

    private static void Verify()
    {
        var mesh = new IasFitMesh([new(0,0,0), new(1,0,0), new(0,0,1)], [0,1,2]);
        var session = new IasEquipmentSession(new([], [], ["chest"], []),
            IasFitModel.Create("测试", [mesh]), [new("默认外观", [""])], AppContext.BaseDirectory);
        var gear = new IasEquipmentWindow(session);
        var fit = new IasModelFitDialog(null!, "", "尺寸", null, null, false, false);
        var physics = new IasPhysicsPreviewDialog(null!, "", "物理");
        var editor = new IasEditorWindow(null!, "", "编辑");
        var confirm = new IasPageDialog(true);
        var picker = new IasFilePicker(null, "选择补丁", [".patch_*"]);
        var import = IasFilePicker.ForModImport(null);
        Assert.True(import.Matches("人物.BLEND"));
        Assert.True(import.Matches("人物.fbx"));
        Assert.False(import.Matches("人物.blend1"));
        Assert.False(import.Matches("人物.blend.log"));
        Assert.True(picker.Matches("mod.PATCH_12"));
        Assert.False(picker.Matches("mod.patch_12.gpu_resources"));
        Assert.False(picker.Matches("mod.patch_"));
        Assert.Equal("模型.zip", IasFilePicker.ZipName("模型"));
        Assert.Equal("模型.ZIP", IasFilePicker.ZipName("模型.ZIP"));
        Assert.Null(IasFilePicker.ZipName(@"..\模型.zip"));
        Assert.Null(IasFilePicker.ZipName("nul.zip"));
        var setup = new EnvironmentWindow(true, null);
        var detected = new EnvironmentWindow(true, @"C:\Blender 5.3\blender.exe");
        var windows = new Window[] {gear, fit, physics, editor, confirm, picker, new EnvironmentWindow(), setup, detected};
        // Layout only. Loaded starts game-data reads, so keep these windows off screen.
        foreach (var window in windows)
        {
            Assert.Equal(WindowStyle.None, window.WindowStyle);
            Assert.NotNull(WindowChrome.GetWindowChrome(window));
            window.ApplyTemplate();
            Assert.IsType<Button>(window.Template.FindName("CloseButton", window));
            var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0);
            var size = new Size(double.IsNaN(window.Width) ? 480 : window.Width, double.IsNaN(window.Height) ? 350 : window.Height);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            Snapshot(root, window.GetType().Name);
        }
        static Button[] SetupActions(Window window) =>
            ((StackPanel)((ScrollViewer)window.Content).Content).Children.OfType<WrapPanel>().Single().Children.OfType<Button>().ToArray();
        Assert.Equal(Visibility.Collapsed, SetupActions(setup)[0].Visibility);
        Assert.Equal(Visibility.Visible, SetupActions(detected)[0].Visibility);
        Assert.All(SetupActions(detected), button => Assert.NotNull(button.Style));
        foreach (Control control in new Control[] { gear.Item, gear.Single, gear.Phase, fit.PoseChoice, fit.HeadValue,
            physics.ShowTextures, physics.Timeline, confirm.LoaderMdl })
            Assert.NotNull(control.Style);
        // Editing needs a loaded character. Until then every edit control is themed but off.
        Assert.Equal("物理调整", physics.Title);
        var kinds = physics.Kinds.Children.OfType<System.Windows.Controls.Primitives.ToggleButton>().ToArray();
        Assert.Equal(Enum.GetValues<HD2SourceMigration.IasPackaging.IasPhysicsKind>().Length, kinds.Length);
        foreach (var button in kinds.Concat([physics.TurnMode, physics.PickMode, physics.BoxMode]))
        {
            Assert.False(button.IsEnabled);
            Assert.NotNull(button.Template.FindName("Tile", button));
        }
        foreach (var button in new[] { physics.Generate, physics.Apply, physics.Export, physics.Undo, physics.Restore })
        {
            Assert.False(button.IsEnabled);
            Assert.NotNull(button.Style);
        }
        Assert.NotNull(physics.Firmness.Style);
        Assert.False(physics.Loop.IsChecked);
        // At the last frame the player stops, or starts over when looping.
        var tick = typeof(IasPhysicsPreviewDialog).GetMethod("Tick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        physics.Timeline.Maximum = physics.Timeline.Value = 10;
        tick.Invoke(physics, [null, EventArgs.Empty]);
        Assert.Equal((10d, "播放"), (physics.Timeline.Value, physics.Play.Content));
        physics.Loop.IsChecked = true;
        tick.Invoke(physics, [null, EventArgs.Empty]);
        Assert.Equal((0d, "暂停"), (physics.Timeline.Value, physics.Play.Content));
        physics.Loop.IsChecked = false;
        physics.Timeline.Value = 10;
        tick.Invoke(physics, [null, EventArgs.Empty]);
        Assert.Equal("播放", physics.Play.Content);
        physics.Timeline.Value = physics.Timeline.Maximum = 0;
        Assert.NotNull(physics.Loop.Template.FindName("Tile", physics.Loop));
        Assert.Equal(Visibility.Collapsed, physics.MorePanel.Visibility);
        Assert.False(string.IsNullOrEmpty(physics.Hint.Text));
        var slider = Assert.IsType<Slider>(((DockPanel)gear.Sliders.Children[0]).Children[1]);
        var track = Assert.IsType<Track>(slider.Template.FindName("PART_Track", slider));
        slider.Value = 15;
        Assert.Equal(15, track.Value);
        Assert.Equal(-50, track.Minimum);
        Assert.Equal(50, track.Maximum);
        slider.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(
            System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });
        Assert.Equal(0, track.Value);
        foreach (var window in windows) window.Close();
    }

    private static void Snapshot(FrameworkElement root, string name)
    {
        if (Environment.GetEnvironmentVariable("HD2_TOOL_THEME_DIR") is not { } output) return;
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(output, name + ".png"));
        encoder.Save(stream);
    }

    internal static void VerifyChoiceSearch()
    {
        var category = new ComboBox();
        var item = new ComboBox();
        var search = new IasChoiceSearch();
        var catalog = GearCatalog.Data.Items["secondary"].Select(g => g with { Category = "手枪" })
            .Concat(GearCatalog.Data.Items["primary"].Select(g => g with { Category = "主武器" })).ToArray();
        search.AttachGear(category, item, catalog);
        category.SelectedIndex = 0;
        var original = item.SelectedItem;
        var selections = new List<object>();
        item.SelectionChanged += (_, e) => selections.AddRange(e.AddedItems.Cast<object>());
        var materials = new ComboBox { ItemsSource = new[] { "材质 1", "材质 2", "材质 3" }, SelectedIndex = 0 };
        var row = IasChoiceSearch.Wrap(materials, "搜索材质");
        var host = new Window
        {
            Left = -20000, Top = -20000, Width = 360, Height = 250, ShowActivated = false, ShowInTaskbar = false,
            Content = new StackPanel { Children = { category, item, search, row } }
        };
        HD2ModManager.Themes.IasTools.Apply(host);
        void Press(IasChoiceSearch picker, Key key) => picker.Query.RaiseEvent(new KeyEventArgs(
            Keyboard.PrimaryDevice, PresentationSource.FromVisual(picker.Query)!, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        try
        {
            host.Show();
            var plain = new TextBox();
            HD2ModManager.Controls.TextBoxHint.SetText(plain, "搜索外观");
            ((StackPanel)host.Content).Children.Add(plain);
            foreach (var padding in new[] { 6, 10, 2 })
            {
                plain.Padding = new Thickness(padding, 0, padding, 0);
                if (padding == 2) plain.BorderThickness = new Thickness(0);
                plain.Focus();
                VerifyHint(plain);
            }
            search.Open();
            VerifyHint(search.Query);
            Snapshot((FrameworkElement)search.Flyout.Child, "IasSearchHint");
            search.Query.Text = "ar23";
            Assert.True(search.Results.Items.Count >= 3);
            Snapshot((FrameworkElement)search.Flyout.Child, "IasChoiceSearch");
            Press(search, Key.Down);
            Assert.Equal(1, search.Results.SelectedIndex);
            search.Clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(catalog.Length, search.Results.Items.Count);
            search.Query.Text = "不存在的武器";
            Assert.Empty(search.Results.Items);
            Press(search, Key.Enter);
            Assert.True(search.Flyout.IsOpen);
            Press(search, Key.Escape);
            Assert.Same(original, item.SelectedItem);
            search.Open();
            search.Query.Text = "穿甲 23 主武器";
            Assert.Single(search.Results.Items.Cast<object>());
            Assert.Empty(selections);
            Press(search, Key.Enter);
            Assert.Equal("主武器", category.SelectedItem);
            Assert.Equal("AR-23P 穿甲解放者", Assert.IsType<IasGearItem>(Assert.Single(selections)).Label);
            var materialSearch = (IasChoiceSearch)row.Children[0];
            materialSearch.Open();
            VerifyHint(materialSearch.Query);
            materialSearch.Query.Text = "3";
            Assert.Equal(0, materials.SelectedIndex);
            Press(materialSearch, Key.Enter);
            Assert.Equal(2, materials.SelectedIndex);
        }
        finally { host.Close(); }
    }

    private static void VerifyHint(TextBox box)
    {
        box.UpdateLayout();
        var hint = Assert.IsType<TextBlock>(box.Template.FindName("Hint", box));
        Assert.False(string.IsNullOrWhiteSpace(hint.Text));
        Assert.True(hint.IsVisible);
        var x = hint.TranslatePoint(new Point(hint.Padding.Left, 0), box).X;
        var caret = box.GetRectFromCharacterIndex(0).Left;
        Assert.True(Math.Abs(caret - x) <= 1, $"Caret {caret}, hint {x}, padding {box.Padding.Left}");
        box.Text = "搜";
        box.UpdateLayout();
        Assert.False(hint.IsVisible);
        Assert.InRange(Math.Abs(box.GetRectFromCharacterIndex(0).Left - x), 0, 1);
        box.Clear();
        box.UpdateLayout();
        Assert.True(hint.IsVisible);
    }

    internal static void VerifyFileSelection()
    {
        var picker = new IasFilePicker(null, "选择文件", [".dll"], AppContext.BaseDirectory, multiple: true)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        int attempts = 0;
        timer.Tick += (_, _) =>
        {
            if (++attempts > 100) { picker.Close(); return; }
            if (!picker.Accept.IsEnabled || picker.Entries.Items.Count == 0) return;
            foreach (var entry in picker.Entries.Items.Cast<object>()
                .Where(i => i.ToString()!.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)).Take(2))
                picker.Entries.SelectedItems.Add(entry);
            picker.Accept.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        timer.Start();
        try { Assert.True(picker.ShowDialog()); }
        finally { timer.Stop(); }
        Assert.Equal(2, picker.FileNames.Length);
        Assert.All(picker.FileNames, path => Assert.True(File.Exists(path)));

        var cancel = new IasFilePicker(null, "导出", [".zip"], AppContext.BaseDirectory, saveAs: "测试.zip")
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false
        };
        cancel.Loaded += (_, _) =>
            ((Button)cancel.Template.FindName("CloseButton", cancel)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(cancel.ShowDialog());
        Assert.Empty(cancel.FileNames);

        var root = Directory.CreateTempSubdirectory("ias-folder-picker-");
        try
        {
            var child = root.CreateSubdirectory("子目录");
            File.WriteAllText(Path.Combine(root.FullName, "忽略.zip"), "data");
            foreach (var action in new[] { "current", "child", "enter", "cancel" })
            {
                var folder = new IasFilePicker(null, "选择文件夹", [".zip"], root.FullName, selectFolder: true)
                {
                    WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false
                };
                var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                int ticks = 0;
                bool entered = false;
                poll.Tick += (_, _) =>
                {
                    if (++ticks > 100) { folder.Close(); return; }
                    if (!folder.Accept.IsEnabled || folder.Entries.ItemsSource == null) return;
                    if (!entered)
                    {
                        if (folder.Entries.Items.Count != 1 || folder.Entries.Items[0]?.ToString() != child.Name)
                        {
                            folder.Close();
                            return;
                        }
                        folder.Entries.SelectedIndex = 0;
                        if (action == "enter")
                        {
                            entered = true;
                            folder.Entries.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice,
                                PresentationSource.FromVisual(folder.Entries)!, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                            return;
                        }
                    }
                    poll.Stop();
                    var button = action switch
                    {
                        "current" => folder.UseCurrent,
                        "cancel" => (Button)folder.Template.FindName("CloseButton", folder),
                        _ => folder.Accept
                    };
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                };
                poll.Start();
                try
                {
                    if (action == "cancel") Assert.False(folder.ShowDialog());
                    else Assert.True(folder.ShowDialog());
                }
                finally { poll.Stop(); }
                if (action == "cancel") Assert.Empty(folder.FileNames);
                else Assert.Equal(action == "current" ? root.FullName : child.FullName, folder.FileName);
                if (action == "enter") Assert.Equal(child.FullName, folder.Address.Text);
            }
        }
        finally { root.Delete(recursive: true); }
    }
}
#endif
