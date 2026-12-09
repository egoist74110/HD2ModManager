using System.Windows;
using System.Windows.Controls;

namespace HD2ModManager.Views;

public partial class IasPageView : UserControl
{
    public IasPageView() => InitializeComponent();

    private void OptionPromptVisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is true) PageScroll.ScrollToTop();
    }
}
