using System.Windows;
using System.Windows.Controls;

namespace HD2ModManager.Views;

public partial class IasPageView : UserControl
{
    public IasPageView() => InitializeComponent();

    private void ShowPythonGuide(object sender, RoutedEventArgs args) => IasPythonGuide.Show(Window.GetWindow(this));

    private async void ImportOfflineUpdate(object sender, RoutedEventArgs args)
    {
        if (DataContext is not ViewModels.IasPageViewModel { CanUseClientTools: true } page) return;
        var picker = new IasFilePicker(Window.GetWindow(this), "选择 IAS 官方离线更新包", [".zip"]);
        if (picker.ShowDialog() == true) await page.ImportOfflineUpdateAsync(picker.FileName);
    }

    private async void OpenPanelTools(object sender, RoutedEventArgs args)
    {
        if (DataContext is ViewModels.IasPageViewModel { CanUseClientTools: true } page)
            await page.OpenPanelToolsAsync((root, game) =>
                new IasPanelSkinsWindow(root, game) { Owner = Window.GetWindow(this) }.ShowDialog());
    }

    private void OptionPromptVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) PageScroll.ScrollToTop();
    }
}
