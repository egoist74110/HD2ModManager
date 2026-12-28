using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HD2ModCore.Ias;
using HD2ModManager.Services;
using HD2ModManager.Services.Ias;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasPanelSkinsWindow : Window
{
    private readonly string installRoot;
    private readonly IasAppearanceSettings? settings;
    private readonly Dictionary<string, Func<string>> inputs = new();

    public IasPanelSkinsWindow(string installRoot, string? gameRoot = null, bool showSettings = false)
    {
        Themes.IasTools.Apply(this);
        InitializeComponent();
        this.installRoot = installRoot;
        Tabs.SelectedIndex = showSettings ? 1 : 0;
        try
        {
            if (string.IsNullOrWhiteSpace(gameRoot)) throw new InvalidOperationException(L.T("未设置游戏目录。"));
            settings = new(gameRoot, GameProcessProbe.IsGameRunning);
            BuildFields();
        }
        catch (Exception e)
        {
            settings = null;
            SettingsContent.Visibility = Visibility.Collapsed;
            Unavailable.Visibility = Visibility.Visible;
            SetupHint.Text = L.Message(e);
            Status.Text = L.T("可预览和管理皮肤。请在「运行时设置」查看配置要求。");
        }
        SaveButton.IsEnabled = settings != null;
        ImportButton.IsEnabled = Directory.Exists(installRoot);
        MoveOutButton.IsEnabled = ImportButton.IsEnabled;
        RefreshCatalog(settings?.Values.GetValueOrDefault("panelSkin") ?? "default");
        Closing += (_, e) =>
        {
            if (!Tabs.IsEnabled) e.Cancel = true;
        };
        Closed += (_, _) => Movie.Close();
    }

    private void BackToSkins(object sender, RoutedEventArgs args) => Tabs.SelectedIndex = 0;

    private void ChangeSection(object sender, SelectionChangedEventArgs args)
    {
        if (args.OriginalSource != Tabs || Movie?.Source == null) return;
        if (Tabs.SelectedIndex == 0) Movie.Play();
        else Movie.Pause();
    }

    private void UpdateCurrentSkin()
    {
        var id = settings?.Values.GetValueOrDefault("panelSkin");
        var skin = SkinList.Items.OfType<IasPanelSkin>().FirstOrDefault(item => item.Id == id);
        CurrentSkin.Text = id == null ? L.T("仅预览") : L.F($"已保存 · {skin?.Name ?? id}");
    }

    private void RefreshCatalog(string selected)
    {
        var entries = new List<IasPanelSkin>
        {
            new("default", L.T("原版"), "", null, new Dictionary<string, string>()),
            new("ocean", L.T("深海"), "", null, new Dictionary<string, string>
            {
                ["background"] = "#10283CF4", ["accent"] = "#5DDAE6", ["button"] = "#203E53",
                ["text"] = "#ECF7FA", ["selectedText"] = "#102530"
            })
        };
        string? error = null;
        try
        {
            if (Directory.Exists(installRoot)) entries.AddRange(IasPanelSkins.ReadAll(installRoot));
            else error = L.T("未找到官方客户端，无法导入皮肤。");
        }
        catch (Exception e) { error = L.Message(e); }
        SkinList.ItemsSource = entries;
        SkinList.SelectedValue = selected;
        UpdateCurrentSkin();
        ApplyButton.IsEnabled = settings?.Values.ContainsKey("panelSkin") == true && SkinList.SelectedIndex >= 0;
        if (error != null) SkinStatus.Text = error;
        else if (SkinList.SelectedIndex < 0) SkinStatus.Text = L.F($"本地未找到当前皮肤 {selected}。");
    }

    private void PreviewSkin(object sender, SelectionChangedEventArgs args)
    {
        Movie.Close();
        Movie.Source = null;
        Picture.Source = null;
        ApplyButton.IsEnabled = settings?.Values.ContainsKey("panelSkin") == true && SkinList.SelectedIndex >= 0;
        CanvasPreview.Visibility = SkinList.SelectedIndex >= 0 ? Visibility.Visible : Visibility.Hidden;
        SkinTitle.Text = "";
        if (SkinList.SelectedItem is not IasPanelSkin skin) return;
        Brush ColorFor(string key, string fallback)
        {
            var hex = skin.Colors.GetValueOrDefault(key) ?? fallback;
            if (hex.Length == 9) hex = "#" + hex[7..] + hex[1..7];
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        }
        CanvasPreview.Background = ColorFor("background", "#10171FF4");
        Sample.Background = ColorFor("button", "#2C363F");
        Heading.Foreground = Sample.Foreground = ColorFor("text", "#ECF0F4");
        SelectedSample.Background = ColorFor("selected", skin.Colors.GetValueOrDefault("accent") ?? "#CFB84A");
        SelectedSample.Foreground = ColorFor("selectedText", "#15191C");
        SkinTitle.Text = skin.Name;
        SkinStatus.Text = L.T("选择皮肤后点击「使用所选皮肤」保存。游戏内也可在面板中打开「面板皮肤」切换。");
        if (skin.BackgroundPath is not { } file) return;
        try
        {
            var tint = skin.Colors.GetValueOrDefault("imageTint");
            Picture.Opacity = Movie.Opacity = tint?.Length == 9 ? Convert.ToByte(tint[7..], 16) / 255d : 1;
            if (!file.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                Movie.Source = new Uri(file);
                if (Tabs.SelectedIndex == 0) Movie.Play();
            }
            else
            {
                using var stream = File.OpenRead(file);
                var image = new BitmapImage();
                image.BeginInit();
                image.StreamSource = stream;
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.DecodePixelWidth = 650;
                image.EndInit();
                Picture.Source = image;
            }
        }
        catch (Exception e) { SkinStatus.Text = L.F($"背景预览失败。{L.Message(e)}"); }
    }

    private void RepeatVideo(object sender, RoutedEventArgs args)
    {
        Movie.Position = TimeSpan.Zero;
        Movie.Play();
    }

    private void VideoFailed(object sender, ExceptionRoutedEventArgs args) =>
        SkinStatus.Text = L.T("无法播放背景，请确认视频可由 Windows 解码。");

    private async void Import(object sender, RoutedEventArgs args)
    {
        try
        {
            var dialog = new IasFilePicker(this, L.T("选择包含 skin.json 的文件夹"), [], selectFolder: true);
            if (dialog.ShowDialog() != true) return;
            var directory = dialog.FileName;
            Tabs.IsEnabled = ApplyButton.IsEnabled = RestoreButton.IsEnabled = false;
            SkinStatus.Text = L.T("正在导入皮肤…");
            var skin = await Task.Run(() => IasPanelSkins.Import(installRoot, directory));
            if (!IsLoaded) return;
            RefreshCatalog(skin.Id);
            SkinStatus.Text = L.T("已导入，请重新生成并部署引导包。");
        }
        catch (Exception e) { SkinStatus.Text = L.Message(e); }
        finally
        {
            Tabs.IsEnabled = true;
            ApplyButton.IsEnabled = settings?.Values.ContainsKey("panelSkin") == true && SkinList.SelectedIndex >= 0;
            RestoreButton.IsEnabled = settings?.LastBackup != null;
        }
    }

    private void MoveOut(object sender, RoutedEventArgs args)
    {
        try
        {
            var folder = IasPanelSkins.Folder(installRoot);
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException(L.T("尚未导入皮肤。"));
            var dialog = new IasFilePicker(this, L.T("选择要移出的皮肤目录"), [], start: folder, selectFolder: true);
            if (dialog.ShowDialog() != true) return;
            var confirm = new IasPageDialog(new IasConfirmation(L.T("移出皮肤"),
                L.F($"将下列文件夹整体移至 ManagerData 下的 PanelSkins-Disabled？重新导入即可恢复。\n\n{dialog.FileName}"),
                L.T("移出皮肤"))) { Owner = this };
            if (confirm.ShowDialog() != true) return;
            Movie.Close();
            var target = IasPanelSkins.MoveOut(installRoot, dialog.FileName);
            RefreshCatalog("default");
            SkinStatus.Text = L.F($"已移至 {target}。重新导入可恢复。");
        }
        catch (Exception e) { SkinStatus.Text = L.Message(e); }
    }

    private void BuildFields()
    {
        if (settings == null) return;
        Fields.Children.Clear();
        Pool.Children.Clear();
        inputs.Clear();
        var groups = new Dictionary<WrapPanel, Border>();
        WrapPanel Group(string title)
        {
            var rows = new WrapPanel();
            var content = new StackPanel();
            content.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("AppCardTitle"), Margin = new Thickness(0, 0, 0, 6) });
            content.Children.Add(rows);
            var card = new Border
            {
                Child = content, Style = (Style)FindResource("AppCard"),
                Margin = new Thickness(0, 0, 0, 12), Visibility = Visibility.Collapsed
            };
            groups.Add(rows, card);
            Fields.Children.Add(card);
            return rows;
        }

        void Add(WrapPanel group, string key, string label, string[]? choices = null)
        {
            if (!settings.Values.TryGetValue(key, out var value)) return;
            var row = new StackPanel { Width = 214, Margin = new Thickness(0, 6, 12, 6), VerticalAlignment = VerticalAlignment.Center };
            group.Children.Add(row);
            groups[group].Visibility = Visibility.Visible;
            if (choices == null)
            {
                var toggle = new CheckBox { Tag = key, Content = label, IsChecked = value == "1", Style = (Style)FindResource("AppToggleSwitch") };
                row.Children.Add(toggle);
                inputs[key] = () => toggle.IsChecked == true ? "1" : "0";
            }
            else
            {
                row.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 4), Style = (Style)FindResource("AppSupportingText") });
                var box = new ComboBox
                {
                    Tag = key, ItemsSource = choices, Style = (Style)FindResource("AppComboBox"),
                    SelectedItem = key == "panelLayout" ? value.Split('-')[0] : value
                };
                System.Windows.Automation.AutomationProperties.SetName(box, label);
                row.Children.Add(box);
                inputs[key] = () => (string)box.SelectedItem;
            }
        }

        var keys = Enumerable.Range(1, 12).Select(n => "f" + n).ToArray();
        var shortcuts = Group(L.T("快捷键"));
        Add(shortcuts, "panelKey", L.T("幻化面板"), keys);
        Add(shortcuts, "viewKey", L.T("第一人称"), keys);
        Add(shortcuts, "squadKey", L.T("队友幻化"), keys);

        var panel = Group(L.T("面板与视角"));
        if (settings.Values.TryGetValue("panelLayout", out var layout))
        {
            var position = layout[layout.Split('-')[0].Length..];
            Add(panel, "panelLayout", L.T("面板缩放（%）"), Enumerable.Range(7, 9).Select(n => (n * 10).ToString()).ToArray());
            var zoom = inputs["panelLayout"];
            var reset = new CheckBox
            {
                Content = L.T("重置面板位置"), Tag = "resetPosition", Width = 214, Margin = new Thickness(0, 6, 12, 6),
                Style = (Style)FindResource("AppCheckBox"), VerticalAlignment = VerticalAlignment.Center
            };
            panel.Children.Add(reset);
            inputs["panelLayout"] = () => zoom() + (reset.IsChecked == true ? "" : position);
        }
        Add(panel, "panelCameraLock", L.T("打开面板时锁定视角"));
        var death = Group(L.T("死亡与复活"));
        Add(death, "deathLimit", L.T("尸体幻化保留数"), Enumerable.Range(1, 30).Select(n => n.ToString()).ToArray());
        Add(death, "deathHold", L.T("死亡保留幻化"));
        Add(death, "deathCleanup", L.T("复活清理"));
        var squad = Group(L.T("队友幻化"));
        Add(squad, "squadHz", L.T("姿态修正频率 Hz（0 为每帧）"), ["0", "15", "30", "60"]);
        Add(squad, "squadPhysics", L.T("队友物理"));
        Add(squad, "squadSimple", L.T("简化队友物理"));
        var random = Group(L.T("随机幻化"));
        Add(random, "randomEnabled", L.T("启用随机幻化"));
        Add(random, "randomMission", L.T("进入任务时随机"));
        Add(random, "randomRespawn", L.T("死亡复活时随机"));
        foreach (var (id, name) in settings.Pool)
            Pool.Children.Add(new CheckBox
            {
                Tag = id, Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap },
                ToolTip = id, IsChecked = true, Style = (Style)FindResource("AppCheckBox"), Margin = new Thickness(0, 4, 0, 4)
            });
        if (settings.Pool.Count == 0) Pool.Children.Add(new TextBlock { Text = L.T("尚未加入角色"), Style = (Style)FindResource("AppSupportingText") });
        Status.Text = L.T("退出游戏后保存，下次进入游戏时生效。");
        RestoreButton.IsEnabled = settings.LastBackup != null;
    }

    private void ApplySkin(object sender, RoutedEventArgs args)
    {
        if (SkinList.SelectedItem is not IasPanelSkin skin || settings == null) return;
        try
        {
            settings.Save(new Dictionary<string, string> { ["panelSkin"] = skin.Id });
            UpdateCurrentSkin();
            RestoreButton.IsEnabled = settings.LastBackup != null;
            Status.Text = L.F($"已选择 {skin.Name}。自定义皮肤需要包含在已部署的引导包中。");
        }
        catch (Exception e) { Status.Text = L.Message(e); }
    }

    private void Save(object sender, RoutedEventArgs args)
    {
        if (settings == null) return;
        try
        {
            var removed = Pool.Children.OfType<CheckBox>().Where(x => x.IsChecked == false)
                .Select(x => (string)x.Tag).ToHashSet();
            settings.Save(inputs.ToDictionary(x => x.Key, x => x.Value()), removed);
            BuildFields();
            Status.Text = L.T("已保存运行时设置。");
        }
        catch (Exception e) { Status.Text = L.Message(e); }
    }

    private void Restore(object sender, RoutedEventArgs args)
    {
        if (settings == null) return;
        try
        {
            settings.Undo();
            BuildFields();
            SkinList.SelectedValue = settings.Values.GetValueOrDefault("panelSkin");
            UpdateCurrentSkin();
            Status.Text = L.T("已恢复到上一次保存前的设置。");
        }
        catch (Exception e) { Status.Text = L.Message(e); }
    }
}
