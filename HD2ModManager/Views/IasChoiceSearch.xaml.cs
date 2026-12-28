using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using HD2SourceMigration.IasConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasChoiceSearch : UserControl
{
    private sealed record Choice(object Value, string Label, string Group, string Key);
    private Choice[] choices = [];
    private Func<IEnumerable<object>> source = () => [];
    private Action<object> select = _ => { };

    public IasChoiceSearch() => InitializeComponent();

    internal static DockPanel Wrap(ComboBox combo, string prompt)
    {
        var row = new DockPanel();
        var search = new IasChoiceSearch();
        DockPanel.SetDock(search, Dock.Right);
        row.Children.Add(search);
        row.Children.Add(combo);
        search.Attach(combo, prompt);
        return row;
    }

    internal void AttachGear(ComboBox category, ComboBox item, IasGearItem[] catalog)
    {
        var groups = catalog.ToLookup(g => g.Category);
        category.ItemsSource = groups.Select(group => group.Key).ToArray();
        // A cross-category choice must not start a preview for the first item in the new category.
        IasGearItem? requested = null;
        category.SelectionChanged += (_, _) =>
        {
            item.ItemsSource = groups[(string)category.SelectedItem].ToArray();
            if (requested != null) item.SelectedItem = requested;
            else item.SelectedIndex = 0;
        };
        Attach(item, L.T("搜索全部装备 · 名称、型号或类别  Ctrl+F"), () => catalog, value =>
        {
            var gear = (IasGearItem)value;
            if (Equals(gear.Category, category.SelectedItem)) item.SelectedItem = gear;
            else
            {
                requested = gear;
                try { category.SelectedItem = gear.Category; }
                finally { requested = null; }
            }
        });
    }

    internal void Attach(ComboBox combo, string prompt, Func<IEnumerable<object>>? all = null, Action<object>? choose = null)
    {
        Flyout.PlacementTarget = combo;
        SearchButton.ToolTip = prompt;
        Controls.TextBoxHint.SetText(Query, prompt);
        AutomationProperties.SetName(SearchButton, prompt);
        AutomationProperties.SetName(Query, prompt);
        SetBinding(IsEnabledProperty, new Binding(nameof(IsEnabled)) { Source = combo });
        source = all ?? (() => combo.Items.Cast<object>());
        select = choose ?? (item => combo.SelectedItem = item);
    }

    private static string Normalize(string text) =>
        new(text.Where(c => !char.IsWhiteSpace(c) && c is not ('-' or '_' or '－' or ',' or '·')).ToArray());

    private static Choice Describe(object item)
    {
        var (label, group) = item switch
        {
            IasGearItem gear => (gear.Label, gear.Category),
            IasAppearance look => (look.Label, ""),
            IasPreviewPart part => (part.Label, part.Id),
            _ => (item.ToString() ?? "", "")
        };
        // 中文名和显示名都能搜到。
        var (shown, shownGroup) = (L.Message(label), L.Message(group));
        return new(item, shown, shownGroup, Normalize($"{shown} {shownGroup} {label} {group}"));
    }

    private void OpenSearch(object sender, RoutedEventArgs e) => Open();

    internal void Open()
    {
        if (!IsEnabled) return;
        choices = source().Select(Describe).ToArray();
        Query.Clear();
        Refresh();
        Flyout.IsOpen = true;
    }

    private void FocusQuery(object? sender, EventArgs e) => Query.Focus();

    private void ResetSearch(object? sender, EventArgs e)
    {
        choices = [];
        Results.ItemsSource = null;
    }

    private void ClearQuery(object sender, RoutedEventArgs e)
    {
        Query.Clear();
        Query.Focus();
    }

    private void Filter(object sender, TextChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        var terms = Query.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Normalize).ToArray();
        var matches = choices.Where(c => terms.All(t => c.Key.Contains(t, StringComparison.OrdinalIgnoreCase))).ToArray();
        Clear.Visibility = Query.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Count.Text = matches.Length == 0 ? L.T("没有匹配项，试试其他关键词") : L.F($"{matches.Length} 项   ·   ↑ ↓ 选择，回车确认");
        Results.ItemsSource = matches;
        if (matches.Length > 0)
        {
            Results.SelectedIndex = 0;
            Results.ScrollIntoView(matches[0]);
        }
    }

    private void ChooseRow(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Results, e.OriginalSource as DependencyObject) is ListBoxItem { Content: Choice row })
        {
            e.Handled = true;
            Commit(row);
        }
    }

    private void Commit(Choice choice)
    {
        Flyout.IsOpen = false;
        SearchButton.Focus();
        if (IsEnabled) select(choice.Value);
    }

    private void Navigate(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Flyout.IsOpen = false;
                SearchButton.Focus();
                break;
            case Key.Enter:
                if (Results.SelectedItem is Choice row) Commit(row);
                break;
            case Key.Down:
            case Key.Up:
                if (Results.Items.Count > 0)
                {
                    Results.SelectedIndex = Math.Clamp(Results.SelectedIndex + (e.Key == Key.Down ? 1 : -1), 0, Results.Items.Count - 1);
                    Results.ScrollIntoView(Results.SelectedItem);
                }
                break;
            default: return;
        }
        e.Handled = true;
    }
}
