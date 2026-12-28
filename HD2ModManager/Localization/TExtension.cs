using System.Windows.Markup;
using HD2ModCore.Localization;

namespace HD2ModManager.Localization;

// 作用：在 XAML 里翻译固定文字，例如 Text="{l:T 通用}"；文字含英文逗号、引号或花括号时写成 {l:T '…'}。
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension(string text) : MarkupExtension
{
    [ConstructorArgument("text")]
    public string Text { get; set; } = text;

    /// <summary>同一中文需要不同译法时填写，对应词典里的「Context|中文」。</summary>
    public string? Context { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text, Context);
}
