using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using HD2ModManager.ViewModels;

namespace HD2ModManager.Views;

public partial class IasPartMenuCard : UserControl
{
    public IasPartMenuCard() => InitializeComponent();

    private void ShowPreset(object sender, MouseButtonEventArgs args)
    {
        if (DataContext is IasPartMenuViewModel menu && sender is FrameworkElement { DataContext: IasPresetViewModel preset })
            menu.ShowCommand.Execute(preset);
    }
}
