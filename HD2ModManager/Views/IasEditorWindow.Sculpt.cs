using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2ModManager.Views;

internal sealed partial class IasEditorWindow
{
    private readonly ToggleButton pick = new() { Content = "在模型上选点" };
    private readonly CheckBox mirror = new() { Content = "左右对称", IsChecked = true };
    private readonly CheckBox nearby = new() { Content = "影响附近其他分件和差分", IsChecked = true };
    private readonly CheckBox heat = new() { Content = "高亮影响范围", IsChecked = true };
    private readonly Slider radius = new() { Minimum = 1, Maximum = 35, Value = 10 };
    private readonly Slider inset = new() { Minimum = 0, Maximum = .8, Value = .35 };
    private readonly Slider strength = new() { Minimum = -1, Maximum = 1 };
    private readonly TextBlock coverageText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Material heatMaterial = new DiffuseMaterial(new LinearGradientBrush(
        new GradientStopCollection { new(Colors.LightSteelBlue,0), new(Colors.Gold,.30), new(Colors.OrangeRed,1) },
        new Point(0,0),new Point(1,0)));
    private (Vec3 Point, Vec3 Normal, string[] Units)? anchor;

    private Expander SculptControls()
    {
        var panel = new StackPanel { Margin = new Thickness(6) };
        panel.Children.Add(new TextBlock
        {
            Text = "点击表面后调节大小。黄红色标出影响范围。默认连同附近衣物和配饰一起调整。取消跨分件后，分开的左右肢体需分别处理。",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(pick);
        foreach (var (slider,title) in new[] { (radius,"半径"),(inset,"中心内移"),(strength,"局部缩放") })
        {
            var label = new TextBlock();
            void Update() => label.Text = title + "   " +
                (slider == radius ? $"{slider.Value:F1} 厘米" : $"{slider.Value:P0}");
            Update();
            panel.Children.Add(label);
            panel.Children.Add(slider);
            slider.ValueChanged += (_,_) => { Update(); Schedule(); };
        }
        foreach (var check in new[] { mirror, nearby, heat })
        {
            check.Margin = new Thickness(0,3,0,3);
            check.Click += (_,_) => Schedule();
            panel.Children.Add(check);
        }
        pick.Checked += (_,_) => pick.Content = "点击目标表面，或再次点击取消";
        pick.Unchecked += (_,_) => pick.Content = anchor == null ? "在模型上选点" : "重新选点";
        panel.Children.Add(coverageText);
        var clear = new Button { Content = "清除局部塑形" };
        clear.Click += (_,_) => ClearSculpt();
        panel.Children.Add(clear);
        return new Expander { Header = "局部塑形（手动）", Content = panel, Margin = new Thickness(0,4,0,10) };
    }

    private void ClearSculpt()
    {
        anchor = null;
        pick.IsChecked = false;
        pick.Content = "在模型上选点";
        strength.Value = 0;
        radius.Value = 10;
        inset.Value = .35;
        nearby.IsChecked = mirror.IsChecked = heat.IsChecked = true;
        Schedule();
    }

    private void PickSurface(RayMeshGeometry3DHitTestResult? hit)
    {
        if (pick.IsChecked != true) { SelectPart(hit?.ModelHit); return; }
        if (hit == null || source == null) return;
        int i = rows.FindIndex(r=>r.Model == hit.ModelHit);
        if (i < 0) return;
        // Interpolate the original triangle even when the viewport is already deformed.
        var row = rows[i];
        var p = row.Mesh.Points;
        var a = p[hit.VertexIndex1];
        var b = p[hit.VertexIndex2];
        var c = p[hit.VertexIndex3];
        var n = Vec3.Cross(b-a,c-a);
        if (n.Length < 1e-12) return;
        n = n.Normalized();
        var d = camera.LookDirection;
        if (Vec3.Dot(n,new(d.X,d.Y,d.Z)) > 0) n *= -1;
        anchor = (a*hit.VertexWeight1+b*hit.VertexWeight2+c*hit.VertexWeight3,n,
            source.LinkedPieces(row.Index).Select(j=>source.Meshes[j].UnitId).Distinct().ToArray());
        pick.IsChecked = false;
        SelectPart(null);
        Schedule();
    }

    private IasLocalSculpt? CurrentSculpt()
    {
        if (anchor is not { } hit) return null;
        var r = radius.Value/100;
        return new(hit.Point-hit.Normal*(inset.Value*r), r, strength.Value,
            mirror.IsChecked == true, nearby.IsChecked == true ? null : hit.Units);
    }
}
