using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasFilePicker : Window
{
    private sealed record Entry(string Name, string Path, bool Folder)
    {
        public string Kind => Folder ? L.T("文件夹") : System.IO.Path.GetExtension(Name).TrimStart('.');
        public override string ToString() => Name;
    }

    private readonly string[] extensions;
    private readonly bool saving;
    private readonly bool selectFolder;
    private readonly string instruction;
    private string directory;
    private int request;
    internal string[] FileNames { get; private set; } = [];
    internal string FileName => FileNames[0];

    internal static IasFilePicker ForModImport(Window? owner, string? start = null) =>
        new(owner, L.T("选择要导入的 Mod 文件"),
            [".zip", ".rar", ".7z", ".pmx", ".vpk", ".gma", ".blend", ".glb", ".fbx", ".vrm", ".unitypackage"],
            start, multiple: true);

    internal IasFilePicker(Window? owner, string title, string[] extensions, string? start = null,
        bool multiple = false, string? saveAs = null, bool selectFolder = false)
    {
        Themes.IasTools.Apply(this);
        InitializeComponent();
        Title = title;
        if (owner is { IsLoaded: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        this.extensions = extensions;
        this.selectFolder = selectFolder;
        saving = !selectFolder && saveAs != null;
        OutputName.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        OutputName.Text = saveAs ?? "";
        Accept.Content = selectFolder ? L.T("选当前目录") : saving ? L.T("保存") : L.T("打开");
        Entries.SelectionMode = !selectFolder && multiple ? SelectionMode.Extended : SelectionMode.Single;
        instruction = selectFolder ? L.T("双击或按 Enter 进入目录，Ctrl + Enter 确认选择。") :
            string.Join(L.T("、"), extensions) + (multiple ? L.T("  ·  按 Ctrl 或 Shift 多选") : "");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        directory = !string.IsNullOrWhiteSpace(start) && Directory.Exists(start) ? Path.GetFullPath(start) : home;
        Address.Text = directory;
        Hint.Text = instruction;
        Places.Items.Add(new Entry(L.T("常用位置"), "", true));
        Places.Items.Add(new Entry(L.T("桌面"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), true));
        Places.Items.Add(new Entry(L.T("下载"), Path.Combine(home, "Downloads"), true));
        Places.Items.Add(new Entry(L.T("个人目录"), home, true));
        foreach (var drive in Directory.GetLogicalDrives()) Places.Items.Add(new Entry(drive, drive, true));
        Places.SelectedIndex = 0;
        Loaded += (_, _) => Navigate(directory);
        Closed += (_, _) => request++;
    }

    internal bool Matches(string path)
    {
        var ext = Path.GetExtension(path);
        return extensions.Any(value => value == ".patch_*"
            ? ext.StartsWith(".patch_", StringComparison.OrdinalIgnoreCase) && ext.Length > 7 && ext[7..].All(char.IsAsciiDigit)
            : ext.Equals(value, StringComparison.OrdinalIgnoreCase));
    }

    private async void Navigate(string path)
    {
        int current = ++request;
        Accept.IsEnabled = Entries.IsEnabled = false;
        Hint.Text = L.T("正在读取目录…");
        try
        {
            var target = Path.GetFullPath(path.Trim().Trim('"'), directory);
            var files = await Task.Run(() =>
            {
                var folder = !selectFolder && File.Exists(target) ? Path.GetDirectoryName(target)! : target;
                var items = new DirectoryInfo(folder).EnumerateFileSystemInfos()
                    .Where(item => item is DirectoryInfo || (!selectFolder && Matches(item.Name)))
                    .Select(item => new Entry(item.Name, item.FullName, item is DirectoryInfo))
                    .OrderByDescending(item => item.Folder).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                return (folder, items);
            });
            if (current != request) return;
            Address.Text = directory = files.folder;
            Entries.ItemsSource = files.items;
            Entries.SelectedItem = files.items.FirstOrDefault(item => item.Path.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (files.items.Count > 0) Entries.ScrollIntoView(Entries.SelectedItem ?? files.items[0]);
            Hint.Text = instruction;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            if (current == request) { Hint.Text = L.Message(ex); Address.Text = directory; }
        }
        finally
        {
            if (current == request) Accept.IsEnabled = Entries.IsEnabled = true;
        }
    }

    private void Jump(object sender, SelectionChangedEventArgs e)
    {
        if (Places.SelectedIndex <= 0 || Places.SelectedItem is not Entry item) return;
        Places.SelectedIndex = 0;
        Navigate(item.Path);
    }

    private void ParentFolder(object sender, RoutedEventArgs e) => Navigate(Path.GetDirectoryName(directory) ?? directory);

    private void GoToPath(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Navigate(Address.Text);
    }

    private void SelectEntry(object sender, SelectionChangedEventArgs e)
    {
        if (selectFolder)
        {
            var selected = Entries.SelectedItem is Entry;
            UseCurrent.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            Accept.Content = selected ? L.T("选中此文件夹") : L.T("选当前目录");
        }
        if (saving && Entries.SelectedItem is Entry { Folder: false } item) OutputName.Text = item.Name;
        Hint.Text = Entries.SelectedItems.Count > 1 ? L.F($"已选择 {Entries.SelectedItems.Count} 项") : instruction;
    }

    private void ConfirmOnEnter(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || !Accept.IsEnabled) return;
        e.Handled = true;
        Choose(selectFolder && Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? Accept : sender, e);
    }

    private void OpenEntry(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Entries, e.OriginalSource as DependencyObject) is ListBoxItem)
            Choose(sender, e);
    }

    internal static string? ZipName(string input)
    {
        var name = input.Trim();
        if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
            stem.Length == 4 && stem[..3] is "COM" or "LPT" && stem[3] is >= '1' and <= '9') return null;
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? name : name + ".zip";
    }

    private void Choose(object sender, RoutedEventArgs e)
    {
        if (Address.Text != directory) { Navigate(Address.Text); return; }
        var selected = Entries.SelectedItems.Cast<Entry>().ToArray();
        if (selectFolder && (sender == Accept || sender == UseCurrent || selected.Length == 0))
        {
            var path = sender == UseCurrent || selected.Length == 0 ? directory : selected[0].Path;
            if (!Directory.Exists(path)) { Hint.Text = L.T("请选择有效文件夹。"); return; }
            FileNames = [path];
            DialogResult = true;
            return;
        }
        if (selected is [{ Folder: true } folder] && sender != OutputName) { Navigate(folder.Path); return; }
        if (saving)
        {
            var name = ZipName(OutputName.Text);
            if (name == null || !Directory.Exists(directory)) { Hint.Text = L.T("请检查目录和文件名。"); return; }
            var path = Path.Combine(directory, name);
            if (Directory.Exists(path)) { Hint.Text = L.T("已存在同名文件夹，请更换文件名。"); return; }
            if (File.Exists(path) && AppDialog.Show(this, L.F($"覆盖已有文件「{name}」？"), L.T("确认覆盖"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            FileNames = [path];
        }
        else
        {
            if (selected.Length == 0 || selected.Any(item => item.Folder || !File.Exists(item.Path)))
            {
                Hint.Text = L.T("请选择有效文件。  ") + instruction;
                return;
            }
            FileNames = selected.Select(item => item.Path).ToArray();
        }
        DialogResult = true;
    }
}
