using System.Windows;
using System.Windows.Controls;
using HD2ModManager.Services.Ias;
using HD2ModCore.Ias;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasPageDialog : Window
{
    internal IasPageDialog(IasConfirmation confirmation) : this()
    {
        Title = confirmation.Title;
        ConfirmationPanel.Visibility = Visibility.Visible;
        ConfirmationText.Text = confirmation.Message;
        ConfirmationOption.Content = confirmation.CheckBoxLabel;
        ConfirmationOption.Visibility = confirmation.CheckBoxLabel is null ? Visibility.Collapsed : Visibility.Visible;
        ConfirmButton.Content = confirmation.ConfirmLabel;
        DismissButton.Content = confirmation.CancelLabel;
    }

    internal IasPageDialog(bool mdl3Detected) : this()
    {
        Title = L.T("重新部署 IAS");
        LoaderPanel.Visibility = Visibility.Visible;
        LoaderText.Text = L.T("选择 IAS 引导包使用的前置。游戏里只会有一个前置生效，编号大的会盖掉编号小的。");
        LoaderMdlHint.Text = mdl3Detected ? L.T("用 MDL3 加载。DLSS 和 ReShade 需要选这个。")
            : L.T("没有在当前配置里检测到 MDL3。选它之前请先在模组库里启用 MDL3，否则游戏里没有前置。");
        LoaderMdl.IsChecked = mdl3Detected;
        LoaderIas.IsChecked = !LoaderMdl.IsChecked;
        ConfirmButton.Content = L.T("重新部署");
    }

    internal bool UseMdl => LoaderMdl.IsChecked == true;

    private IasPageDialog()
    {
        ResizeMode = ResizeMode.NoResize;
        Themes.IasTools.Apply(this);
        InitializeComponent();
        if (Application.Current?.MainWindow is { IsLoaded: true } owner) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    internal bool IsOptionChecked => ConfirmationOption.IsChecked == true;
    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
}

internal sealed class IasPageDialogs : IIasPageDialogs
{
    public void EditModel(IIasPhysicsPreviewService service, string id, string name) =>
        new IasEditorWindow(service, id, name).ShowDialog();

    public void PreviewPhysics(IIasPhysicsPreviewService service, string id, string name) =>
        new IasPhysicsPreviewDialog(service, id, name).ShowDialog();

    public string[]? ChooseRebuildFiles(string format)
    {
        var dialog = new IasFilePicker(Application.Current?.MainWindow, L.F($"选择原始 {IasDeploymentService.OriginText(format)} 包和配套材质"),
            format == "PMX" ? [".zip"] : [".vpk", ".zip", ".7z", ".rar"], multiple: format == "求生 VPK");
        return dialog.ShowDialog() == true ? dialog.FileNames : null;
    }

    public bool? Confirm(IasConfirmation confirmation)
    {
        var dialog = new IasPageDialog(confirmation);
        return dialog.ShowDialog() == true ? dialog.IsOptionChecked : null;
    }

    public bool? ChooseBootstrapLoader(bool mdl3Detected)
    {
        var dialog = new IasPageDialog(mdl3Detected);
        return dialog.ShowDialog() == true ? dialog.UseMdl : null;
    }

    public IReadOnlyList<IasLibraryCandidate>? ChooseLibraryMods(
        Func<CancellationToken, Task<IReadOnlyList<IasLibraryCandidate>>> loadCandidates, CancellationToken ct)
    {
        var dialog = new IasLibraryPickerDialog(loadCandidates, ct);
        return dialog.ShowDialog() == true ? dialog.Result : null;
    }
}
