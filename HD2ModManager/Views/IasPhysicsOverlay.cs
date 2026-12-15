using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2ModManager.Views;

/// <summary>Orthographic overlay, drawn through the surface so the support remains visible.</summary>
public sealed class IasPhysicsOverlay : FrameworkElement
{
    private OrthographicCamera? camera;
    private IReadOnlyList<IasPhysicsLine> guides = [];
    private IasContactFrame? frame;
    private IasMeshEdge? edge;
    private IasPhysicsLine? step;
    private bool seams;

    public void Show(OrthographicCamera view, IReadOnlyList<IasPhysicsLine> lines, IasContactFrame? contacts,
        bool showSeams, IasMeshEdge? highlight, IasPhysicsLine? motion = null)
    {
        camera = view;
        guides = lines;
        frame = contacts;
        edge = highlight;
        step = motion;
        seams = showSeams;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (camera is not { Width: > 0 } view || ActualWidth < 1 || ActualHeight < 1) return;
        var right = Vector3D.CrossProduct(view.LookDirection, view.UpDirection);
        right.Normalize();
        var up = Vector3D.CrossProduct(right, view.LookDirection);
        up.Normalize();
        double pixels = ActualWidth / view.Width;
        Point Project(Vec3 p)
        {
            var d = new Point3D(p.X, p.Y, p.Z) - view.Position;
            return new(ActualWidth / 2 + Vector3D.DotProduct(d, right) * pixels,
                       ActualHeight / 2 - Vector3D.DotProduct(d, up) * pixels);
        }
        var bone = new Pen(new SolidColorBrush(Color.FromRgb(80, 207, 255)), 1.6);
        var lever = new Pen(Brushes.Plum, 1.4) { DashStyle = DashStyles.Dash };
        var joint = new Pen(new SolidColorBrush(Color.FromRgb(17, 63, 92)), 1);
        var volume = new SolidColorBrush(Color.FromArgb(62, 255, 190, 63));
        foreach (var line in guides)
        {
            var a = Project(line.A);
            var b = Project(line.B);
            if (line.Radius > 0)
            {
                var radius = Math.Max(1, line.Radius * pixels);
                var pen = new Pen(volume, 2 * radius) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                if ((a - b).Length < .1) dc.DrawEllipse(volume, null, a, radius, radius);
                else dc.DrawLine(pen, a, b);
                dc.DrawLine(new Pen(Brushes.Goldenrod, 1), a, b);
            }
            else if (line.Lever) dc.DrawLine(lever, a, b);
            else
            {
                dc.DrawLine(bone, a, b);
                dc.DrawEllipse(bone.Brush, joint, a, 2.5, 2.5);
                dc.DrawEllipse(bone.Brush, joint, b, 2.5, 2.5);
            }
        }
        if (frame != null)
        {
            if (seams) Crossings(true, Color.FromRgb(246, 182, 75));
            Crossings(false, Color.FromRgb(255, 65, 84));
        }
        if (edge != null)
        {
            var a = Project(edge.A);
            var b = Project(edge.B);
            var ink = new SolidColorBrush(Color.FromRgb(20, 33, 50));
            dc.DrawLine(new Pen(ink, 5), a, b);
            dc.DrawLine(new Pen(Brushes.White, 2.5), a, b);
            var rim = new Pen(ink, 1.5);
            dc.DrawEllipse(Brushes.White, rim, a, 4, 4);
            dc.DrawEllipse(Brushes.White, rim, b, 4, 4);
        }
        if (step != null)
        {
            var start = Project(step.A);
            var end = Project(step.B);
            var border = new SolidColorBrush(Color.FromRgb(20, 33, 50));
            dc.DrawLine(new Pen(border, 5), start, end);
            dc.DrawLine(new Pen(Brushes.Gold, 2.5), start, end);
            dc.DrawEllipse(border, new Pen(Brushes.Gold, 1.8), start, 4, 4);
            dc.DrawEllipse(Brushes.Gold, new Pen(border, 1.5), end, 5, 5);
        }
        void Crossings(bool original, Color color)
        {
            var shape = new StreamGeometry();
            using (var sink = shape.Open())
            {
                foreach (var line in frame.Lines)
                {
                    if (line.AtBind != original) continue;
                    sink.BeginFigure(Project(line.A), false, false);
                    sink.LineTo(Project(line.B), true, false);
                }
            }
            shape.Freeze();
            dc.DrawGeometry(null, new Pen(new SolidColorBrush(color), original ? 1.6 : 2.8)
                { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, shape);
        }
    }
}
