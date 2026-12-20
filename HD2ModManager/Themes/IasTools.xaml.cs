using System.Windows;
using System.Windows.Shell;

namespace HD2ModManager.Themes;

public partial class IasTools : ResourceDictionary
{
    public IasTools()
    {
        // Standalone preview hosts may have no App.xaml. In the manager keep the shared style instances.
        if (Application.Current?.TryFindResource("AppComboBox") is null)
            MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/HD2ModManager;component/Themes/Controls.xaml", UriKind.Relative)
            });
        InitializeComponent();
    }

    internal static void Apply(Window window)
    {
        var theme = new IasTools();
        window.Resources.MergedDictionaries.Add(theme);
        window.Style = (Style)theme["ToolWindow"];
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = 40,
            ResizeBorderThickness = new Thickness(window.ResizeMode == ResizeMode.NoResize ? 0 : 5),
            GlassFrameThickness = new Thickness(0),
            UseAeroCaptionButtons = false
        });
    }

    private void Close(object sender, RoutedEventArgs e) => Window.GetWindow((DependencyObject)sender).Close();

    private void Minimize(object sender, RoutedEventArgs e) =>
        Window.GetWindow((DependencyObject)sender).WindowState = WindowState.Minimized;

    private void Maximize(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow((DependencyObject)sender);
        window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }
}
