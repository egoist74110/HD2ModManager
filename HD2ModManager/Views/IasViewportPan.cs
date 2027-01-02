using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Media3D;

namespace HD2ModManager.Views;

internal static class IasViewportPan
{
    // Store camera offsets in screen axes so a subsequent orbit keeps the framing.
    internal static Vector3D Offset(Vector3D look, Vector pan)
    {
        var right = Vector3D.CrossProduct(look, new Vector3D(0, 0, 1));
        right.Normalize();
        var up = Vector3D.CrossProduct(right, look);
        up.Normalize();
        return right * pan.X + up * pan.Y;
    }

    internal static Vector Delta(Vector travel, double width, double viewportWidth) =>
        viewportWidth < 1 ? default : new Vector(-travel.X, travel.Y) * (width / viewportWidth);

    internal static void Attach(FrameworkElement stage, Func<(Camera? Camera, double Width)> viewport, Action<Vector> move)
    {
        Point? last = null;
        stage.PreviewMouseDown += (_, e) =>
        {
            if (last.HasValue) { e.Handled = true; return; }
            if (e.ChangedButton != MouseButton.Middle || Mouse.Captured != null ||
                viewport().Camera is not OrthographicCamera || !stage.CaptureMouse()) return;
            last = e.GetPosition(stage);
            e.Handled = true;
        };
        stage.PreviewMouseMove += (_, e) =>
        {
            if (last is not Point start) return;
            e.Handled = true;
            if (e.MiddleButton != MouseButtonState.Pressed)
            {
                stage.ReleaseMouseCapture();
                return;
            }
            var point = e.GetPosition(stage);
            last = point;
            var view = viewport();
            if (view.Camera is OrthographicCamera camera)
                move(Delta(point - start, camera.Width, view.Width));
        };
        stage.PreviewMouseUp += (_, e) =>
        {
            if (!last.HasValue) return;
            e.Handled = true;
            if (e.ChangedButton == MouseButton.Middle) stage.ReleaseMouseCapture();
        };
        stage.LostMouseCapture += (_, _) => last = null;
    }
}
