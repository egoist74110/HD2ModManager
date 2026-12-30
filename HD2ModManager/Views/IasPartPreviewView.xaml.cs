using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2ModManager.Controls.Scrolling;
using HD2ModManager.ViewModels;

namespace HD2ModManager.Views;

/// <summary>部位菜单里的实时预览：沿用模型预览的贴图渲染和视角操作。</summary>
public partial class IasPartPreviewView : UserControl
{
    private IasPartMenuViewModel? menu;
    private double angle = Math.PI, zoom = 1;
    private Point? drag;
    private bool panning;
    private Vector3D pan;

    public IasPartPreviewView()
    {
        InitializeComponent();
        WheelScroll.Claim(Stage);
        DataContextChanged += (_, _) => Attach(DataContext as IasPartMenuViewModel);
    }

    private void Attach(IasPartMenuViewModel? next)
    {
        if (menu is not null) menu.PreviewChanged -= Redraw;
        menu = next;
        if (menu is not null) menu.PreviewChanged += Redraw;
        angle = Math.PI;
        zoom = 1;
        pan = default;
        Draw();
    }

    private void Redraw(object? sender, EventArgs args) => Draw();

    private void ShowRow(object sender, MouseButtonEventArgs args)
    {
        if (menu is not null && sender is FrameworkElement { DataContext: IasMenuRowViewModel row })
            menu.ShowCommand.Execute(row.Preset);
    }

    private Vector3D Direction => new(-Math.Sin(angle), Math.Cos(angle), 0);

    private void Draw()
    {
        View.Children.Clear();
        if (menu is not { Preview: { } preview }) return;
        ShowTextures.IsChecked = menu.Textured;
        var model = preview.Model with
        {
            Meshes = preview.Model.Meshes.Where((_, i) => menu.Shows(preview.Pieces[i])).ToArray()
        };
        // 贴图材质按完整模型缓存，换一套只重建几何。
        var textures = menu.Textured ? IasPreviewMaterials.ForModel(preview.Model, default) : null;
        var group = new Model3DGroup();
        if (textures != null) group.Children.Add(new AmbientLight(Colors.White));
        else
        {
            group.Children.Add(new AmbientLight(Color.FromRgb(100, 105, 115)));
            group.Children.Add(new DirectionalLight(Colors.White, new Vector3D(0.45, -0.7, -0.8)));
        }
        var plain = new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(226, 170, 98)));
        IasPreviewMaterials.Draw(group, model, plain, textures, Direction, default);
        group.Freeze();
        View.Children.Add(new ModelVisual3D { Content = group });
        UpdateCamera();
    }

    private void UpdateCamera()
    {
        if (menu is not { Preview: { } preview } || Stage.ActualWidth < 1 || Stage.ActualHeight < 1) return;
        var model = preview.Model;
        var radius = new[] { model.Min, model.Max }.Max(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y)));
        var height = model.Max.Z - model.Min.Z;
        var width = Math.Max(0.1, Math.Max(2 * radius, height * Stage.ActualWidth / Stage.ActualHeight) * 1.1);
        var distance = Math.Max(width, height) * 4;
        var eye = new Point3D(0, 0, (model.Min.Z + model.Max.Z) * .5) + pan - Direction * distance;
        View.Camera = new OrthographicCamera(eye, Direction, new(0, 0, 1), width / zoom) { FarPlaneDistance = distance * 3 };
    }

    private void OnStageSize(object sender, SizeChangedEventArgs args) => UpdateCamera();

    private void Face(object sender, RoutedEventArgs args)
    {
        angle = (string)((Button)sender).Tag switch { "1" => Math.PI * 1.5, "2" => 0, _ => Math.PI };
        zoom = 1;
        pan = default;
        Draw();
    }

    private void ToggleTextures(object sender, RoutedEventArgs args)
    {
        if (menu is null) return;
        (ShowTextures.IsChecked == true ? menu.TexturedCommand : menu.PlainCommand).Execute(null);
    }

    private void ZoomView(object sender, MouseWheelEventArgs args)
    {
        zoom = Math.Clamp(zoom * Math.Pow(1.15, args.Delta / 120d), .35, 10);
        UpdateCamera();
        args.Handled = true;
    }

    private void BeginDrag(object sender, MouseButtonEventArgs args)
    {
        if (drag is not null || args.ChangedButton == MouseButton.XButton1 || args.ChangedButton == MouseButton.XButton2) return;
        panning = args.ChangedButton != MouseButton.Left;
        drag = args.GetPosition(Stage);
        Stage.CaptureMouse();
    }

    private void Drag(object sender, MouseEventArgs args)
    {
        if (drag is not { } previous) return;
        var point = args.GetPosition(Stage);
        if (!panning) angle += (previous.X - point.X) * 0.012;
        else if (View.Camera is OrthographicCamera camera && Stage.ActualWidth >= 1)
        {
            // 按住模型拖着走：相机往反方向移。
            var unit = camera.Width / Stage.ActualWidth;
            var right = new Vector3D(Math.Cos(angle), Math.Sin(angle), 0);
            pan += (new Vector3D(0, 0, point.Y - previous.Y) - right * (point.X - previous.X)) * unit;
        }
        drag = point;
        UpdateCamera();
    }

    private void CancelDrag(object sender, MouseEventArgs args) => drag = null;

    // 镂空面按视线排序，转完再排一次。
    private void EndDrag(object sender, MouseButtonEventArgs args)
    {
        if (drag is null || panning == (args.ChangedButton == MouseButton.Left)) return;
        drag = null;
        Stage.ReleaseMouseCapture();
        Draw();
    }
}
