using System;
using System.Linq;
using System.Windows.Controls;
using HD2ModManager.Views;

namespace UiSnapshot;

// Renders a page without a view model: enough to check static text, layout and clipping in either language.
internal static class PageScenario
{
    public static Scenario Build(string name, Func<UserControl> create, double height) => new()
    {
        Name = name,
        Width = 1200,
        Height = height,
        Background = ScenarioCatalog.Resource("SurfaceCanvas"),
        Build = () => create()
    };

    // The verdict text is translated while its color still follows the original value.
    public static UserControl CrossArmor() => new CrossArmorPlanPageView
    {
        DataContext = new
        {
            FilteredTargetMappings = new[] { "命中", "强制命中", "强制隐藏", "隐藏", "广播", "改挂", "合并" }
                .Select(reason => new { Reason = reason }).ToArray()
        }
    };

    public static UserControl ToolBars()
    {
        // These bars switch between rows; without a data context every row would be drawn on top of the others.
        static object row(bool options) => new { IsOutput = !options, IsOptions = options, IsCandidates = false, IsProgressRow = false };
        var panel = new StackPanel();
        foreach (UserControl bar in new UserControl[]
        {
            new MaterialPackagingBottomBarContent { DataContext = row(false) }, new MaterialPackagingBottomBarContent { DataContext = row(true) },
            new SameKeyRebuildBottomBarContent { DataContext = row(false) }, new SameKeyRebuildBottomBarContent { DataContext = row(true) },
            new VpkRebuildBottomBarContent { DataContext = row(true) }, new CustomModelConversionBottomBarContent()
        })
        {
            bar.Margin = new System.Windows.Thickness(0, 0, 0, 12);
            panel.Children.Add(bar);
        }
        return new UserControl { Content = panel };
    }
}
