using System.Globalization;
using System.Windows.Data;
using HD2ModCore.Localization;

namespace HD2ModManager.Localization;

// 作用：列表直接绑定底层对象时，只翻译显示的文字，对象里的中文保持不变。
public sealed class MessageConverter : IValueConverter
{
    public static MessageConverter Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => L.Message(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
