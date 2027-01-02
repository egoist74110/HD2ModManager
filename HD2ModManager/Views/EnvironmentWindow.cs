using HD2SourceModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

internal sealed class EnvironmentWindow : Window
{
    private readonly IasPythonInstaller installer = IasPythonInstaller.Default;
    private readonly TextBlock local = Line(), system = Line(), active = Line(), state = Line(), plan = Line();
    private readonly Button install = Action(L.T("一键安装")), remove = Action(L.T("卸载内置环境")),
        check = Action(L.T("重新检测")), import = Action(L.T("离线导入")), cancel = Action(L.T("取消"));
    private CancellationTokenSource? pending;
    private static TextBlock Line() => new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,4,0,6) };
    private static Button Action(string text) => new() { Content=text, Margin=new Thickness(0,4,8,4), Padding=new Thickness(10,5,10,5) };

    public static void Show(Window? owner) => new EnvironmentWindow { Owner=owner }.ShowDialog();

    internal static string? ConfigureBlender(Window owner, string? detected)
    {
        var window = new EnvironmentWindow(true, detected) { Owner = owner };
        return window.ShowDialog() == true ? window.selected : null;
    }

    private string? selected;
    internal EnvironmentWindow() : this(false, null) { }

    internal EnvironmentWindow(bool firstUse, string? detected)
    {
        Themes.IasTools.Apply(this);
        Title = firstUse ? L.T("设置 Blender") : L.T("环境管理");
        Width = 660;
        MinWidth = 460;
        MinHeight = firstUse ? 250 : 380;
        Height = firstUse ? 280 : 660;
        MaxHeight = SystemParameters.WorkArea.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin=new Thickness(22) };
        Content=new ScrollViewer { Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
        AddBlender(panel, firstUse, detected);
        if (firstUse) return;
        panel.Children.Add(new TextBlock { Text=L.T("Python · 模型编辑与物理工具"), FontSize=18, FontWeight=FontWeights.SemiBold, Margin=new Thickness(0,20,0,4) });
        var description = Line();
        description.Text=L.T("角色打包优先使用 IAS 自带的 Python，转换前会验证 NumPy 和打包接口。若检查失败，依次尝试内置和系统环境。模型编辑与换护甲优先使用内置环境，物理工具还需要 lupa。");
        panel.Children.Add(description);
        panel.Children.Add(local);
        panel.Children.Add(system);
        active.FontWeight=FontWeights.SemiBold;
        panel.Children.Add(active);
        panel.Children.Add(plan);
        var actions = new WrapPanel();
        foreach (var button in new[]{install,remove,check,import,cancel}) actions.Children.Add(button);
        panel.Children.Add(actions);
        panel.Children.Add(state);
        var more = new StackPanel();
        var explanation = Line();
        explanation.Text=L.T("内置环境只供管理器使用，不更改系统 PATH 和官方 IAS。安装目录为 ")+IasPreviewPython.Root+
            L.T("\n\n下载失败时可用浏览器下载下面的文件，保持原文件名，然后点「离线导入」。有兼容的 IAS Worker 时只需要 lupa，否则同时选择全部三个文件。");
        more.Children.Add(explanation);
        foreach (var asset in new[]{IasPythonInstaller.Wheel,IasPythonInstaller.Numpy,IasPythonInstaller.Embed})
        {
            var row = new WrapPanel();
            more.Children.Add(new TextBlock { Text=asset.Name, TextWrapping=TextWrapping.Wrap });
            foreach (var url in IasPythonInstaller.Sources(asset))
            {
                var link = Action(new Uri(url).Host);
                link.Click += (_,_) =>
                {
                    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute=true })?.Dispose(); }
                    catch (Exception e) { state.Text=L.Message(e); }
                };
                row.Children.Add(link);
            }
            more.Children.Add(row);
        }
        var manual=Line();
        manual.Text=L.T("也可使用自装的 64 位 Python 3.12。安装时将 Python 加入 PATH，打开终端运行下面的命令，验证通过后重启管理器。");
        more.Children.Add(manual);
        more.Children.Add(new TextBox { Height=double.NaN, IsReadOnly=true, TextWrapping=TextWrapping.Wrap,
            Text="python -m pip install --only-binary=:all: lupa==2.8 numpy\r\npython -I -c \"import numpy; from lupa.luajit21 import LuaRuntime; print(LuaRuntime().eval('6*7'))\"" });
        panel.Children.Add(new Expander { Header=L.T("离线下载和系统安装说明"),Content=more });
        Loaded += async (_,_) => await Run(null);
        check.Click += async (_,_) => await Run(null);
        install.Click += async (_,_) => await Run("install");
        remove.Click += async (_,_) =>
        {
            if (AppDialog.Show(this,L.T("卸载管理器内置的 Python 和下载缓存？系统 Python、IAS 及模型会保留。"),
                Title,MessageBoxButton.OKCancel,MessageBoxImage.Question)==MessageBoxResult.OK) await Run("remove");
        };
        import.Click += async (_,_) =>
        {
            var dialog = new IasFilePicker(this, L.T("选择 Python、NumPy 和 lupa 组件"), [".whl", ".zip"], multiple: true);
            if (dialog.ShowDialog()==true) await Run("import",dialog.FileNames);
        };
        cancel.Click += (_,_) => pending?.Cancel();
        Closing += (_,e) => { if (pending != null) { pending.Cancel(); e.Cancel=true; } };
    }

    private void AddBlender(StackPanel panel, bool firstUse, string? detected)
    {
        panel.Children.Add(new TextBlock { Text=L.T("Blender 5.3 · 工程打包"), FontSize=18, FontWeight=FontWeights.SemiBold });
        var hint = Line();
        hint.Text = L.T("仅打包 .blend 工程时需要。首次使用请确认路径，之后可在环境管理中更改。");
        panel.Children.Add(hint);
        var path = Line();
        panel.Children.Add(path);
        var actions = new WrapPanel();
        panel.Children.Add(actions);
        var choose = Action(L.T("选择 blender.exe"));
        var use = Action(firstUse ? L.T("确认并继续") : L.T("使用此路径"));
        var refresh = Action(L.T("重新检测"));
        actions.Children.Add(use);
        actions.Children.Add(choose);
        if (!firstUse) actions.Children.Add(refresh);

        void Display(string? value, BlenderLocator.Source source)
        {
            selected = value;
            path.Text = (source switch
            {
                BlenderLocator.Source.EnvironmentVariable => L.T("由 HD2_BLENDER 指定"),
                BlenderLocator.Source.Saved => L.T("已设置"),
                BlenderLocator.Source.Detected => L.T("检测到可用版本"),
                _ => L.T("尚未设置，请选择 Blender 5.3 的 blender.exe。")
            }) + (value == null ? "" : "    " + value);
            use.Visibility = source == BlenderLocator.Source.Detected ? Visibility.Visible : Visibility.Collapsed;
            choose.IsEnabled = source != BlenderLocator.Source.EnvironmentVariable;
        }
        async Task Inspect()
        {
            choose.IsEnabled = refresh.IsEnabled = false;
            use.Visibility = Visibility.Collapsed;
            path.Text = L.T("正在检测本机环境…");
            try
            {
                var result = await Task.Run(BlenderLocator.Inspect);
                Display(result.Path, result.Origin);
            }
            catch (Exception e) { path.Text = L.Message(e); choose.IsEnabled = true; }
            finally { refresh.IsEnabled = true; }
        }
        void Accept(string value)
        {
            try
            {
                if (firstUse)
                {
                    if (!BlenderLocator.IsCompatible(value)) throw new IOException(L.T("请选择 Blender 5.3 的 blender.exe。"));
                    selected = value;
                    DialogResult = true;
                    return;
                }
                BlenderLocator.Save(value);
                Display(value, BlenderLocator.Source.Saved);
            }
            catch (Exception e) { AppDialog.Show(this, L.Message(e), Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
        choose.Click += (_, _) =>
        {
            var picker = new IasFilePicker(this, L.T("选择 Blender 5.3 的 blender.exe"), [".exe"]);
            if (picker.ShowDialog() == true) Accept(picker.FileName);
        };
        use.Click += (_, _) => { if (selected != null) Accept(selected); };
        refresh.Click += async (_, _) => await Inspect();
        Display(detected, detected == null ? BlenderLocator.Source.Missing : BlenderLocator.Source.Detected);
        if (!firstUse) Loaded += async (_, _) => await Inspect();
    }

    private async Task Run(string? operation,string[]? offline=null)
    {
        if (pending != null) return;
        using var cts = new CancellationTokenSource();
        pending=cts;
        install.IsEnabled=remove.IsEnabled=check.IsEnabled=import.IsEnabled=false;
        cancel.IsEnabled=true;
        state.Text=L.T("正在检测本机环境…");
        var progress = new Progress<string>(text=> { if (pending==cts && !cts.IsCancellationRequested) state.Text=L.Message(text); });
        try
        {
            if (operation=="remove") await Task.Run(installer.Uninstall,cts.Token);
            else if (operation!=null) await Task.Run(()=>installer.InstallAsync(offline,progress,cts.Token),cts.Token);
            var status = await Task.Run(()=>IasPreviewPython.DetectAsync(true,cts.Token),cts.Token);
            string Source(bool physics) => status.Select(physics) is not { } chosen ? L.T("不可用") :
                chosen == status.Managed ? L.T("内置") : L.T("系统");
            local.Text=L.T("管理器内置    ")+L.Message(status.Managed.Status);
            system.Text=L.T("系统环境    ")+L.Message(status.SystemPython.Status);
            system.ToolTip=status.SystemPython.Path;
            local.ToolTip=IasPreviewPython.PrivateExe;
            active.Text=L.F($"模型工具  {Source(false)}    ·    物理工具  {Source(true)}");
            plan.Text=status.Managed.Lua && status.Managed.Numpy ? L.T("卸载只移除管理器内置环境及其下载缓存。") :
                (status.SystemPython.Lua ? L.T("系统环境可用于模型预览和物理调整。\n") : "") + await Task.Run(installer.Plan,cts.Token);
            install.Content=Directory.Exists(installer.Runtime) ? L.T("修复内置环境") : L.T("一键安装");
            state.Text=operation switch { "remove"=>L.T("已卸载内置环境。"),null=>L.T("检测完成。"),_=>L.T("安装完成，已验证 LuaJIT 和 NumPy。请重新打开正在使用的工具。") };
        }
        catch (OperationCanceledException) { state.Text=L.T("已取消，可重新检测或重试。"); }
        catch (Exception e) { state.Text=L.Message(e)+L.T(" 请重试或使用离线导入。"); }
        finally
        {
            pending=null;
            install.IsEnabled=check.IsEnabled=import.IsEnabled=true;
            remove.IsEnabled=Directory.Exists(installer.Runtime) || Directory.Exists(Path.Combine(IasPreviewPython.Root,"packages"));
            cancel.IsEnabled=false;
        }
    }
}
