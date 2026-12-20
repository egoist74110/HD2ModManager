using System.Windows;
using System.Windows.Media;

namespace HD2ModManager.Controls;

public static class TextBoxHint
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(TextBoxHint), new PropertyMetadata(""));

    public static string GetText(DependencyObject element) => (string)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string value) => element.SetValue(TextProperty, value);

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.RegisterAttached(
        "Foreground", typeof(Brush), typeof(TextBoxHint));

    public static Brush? GetForeground(DependencyObject element) => (Brush?)element.GetValue(ForegroundProperty);
    public static void SetForeground(DependencyObject element, Brush? value) => element.SetValue(ForegroundProperty, value);
}
