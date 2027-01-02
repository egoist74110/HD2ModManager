using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using System.Diagnostics;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasModelFitDialog : Window
{
    private readonly IIasModelFitService service;
    private readonly string id;
    private readonly string? armor;
    private readonly string? helmet;
    private readonly bool mergeHelmet;
    private readonly bool fullBodyOnHelmet;
    private readonly CancellationTokenSource lifetime = new();
    private IasFitSettings? settings;
    private IasFitModel? reference;
    private IasFitModel? result;
    private readonly ModelVisual3D left = new(), right = new();
    private double scale = 1;
    private double? savedScale;
    private double angle = Math.PI;
    private double zoom = 1;
    private readonly DispatcherTimer playback = new() { Interval = TimeSpan.FromMilliseconds(90) };
    private readonly Stopwatch clock = new();
    private bool drawing;
    private int frameVersion;
    private IasFitModel? posedLeft, posedRight;
    private Point? drag;
    private Vector pan;
    private bool overlay;
    private bool busy;
    private bool closed;

    internal IasModelFitDialog(IIasModelFitService service, string id, string name, string? armor, string? helmet,
        bool mergeHelmet, bool fullBodyOnHelmet)
    {
        (this.service, this.id, this.armor, this.helmet) = (service, id, armor, helmet);
        this.mergeHelmet = mergeHelmet;
        this.fullBodyOnHelmet = fullBodyOnHelmet;
        Themes.IasTools.Apply(this);
        InitializeComponent();
        IasViewportPan.Attach(Stage, () => (LeftView.Camera, LeftView.ActualWidth), delta => { pan += delta; UpdateCamera(); });
        if (Application.Current?.MainWindow is { IsLoaded: true } owner) Owner = owner;
        RoleName.Text = name;
        playback.Tick += AdvanceFrame;
        LeftView.Children.Add(left);
        RightView.Children.Add(right);
    }

    private async void OnLoaded(object sender, RoutedEventArgs args) => await RunAsync(L.T("正在读取 IAS 和原版潜兵模型…"), async ct =>
    {
        var data = await service.ReadFitAsync(id, armor, helmet, ct);
        ct.ThrowIfCancellationRequested();
        settings = data;
        savedScale = data.ScaleOverride;
        scale = savedScale ?? data.Models.RecommendedScale ?? 1;
        reference = data.Models.Reference;
        PoseChoice.SelectedIndex = data.Models.Motion is null ? 3 : 0;
        FollowGlobal.Content = L.F($"跟随全局（{data.GlobalHeadScale:0.####}）");
        FollowGlobal.IsChecked = data.HeadScale is null;
        HeadValue.Text = (data.HeadScale ?? data.GlobalHeadScale).ToString("0.####", CultureInfo.CurrentCulture);
        Update();
        await DrawFrameAsync();
    });

    private async void ToggleTextures(object sender,RoutedEventArgs args) => await DrawFrameAsync();

    internal static Model3DGroup Build(IasFitModel model, bool source, CancellationToken ct,
        IasPreviewMaterials.TextureSet? textures, Vector3D direction)
    {
        var group = new Model3DGroup();
        if (textures != null) group.Children.Add(new AmbientLight(Colors.White));
        else
        {
            group.Children.Add(new AmbientLight(Color.FromRgb(100, 105, 115)));
            group.Children.Add(new DirectionalLight(Colors.White, new Vector3D(0.45, -0.7, -0.8)));
        }
        var brush = new SolidColorBrush(source ? Color.FromRgb(75, 185, 207) : Color.FromRgb(226, 170, 98));
        IasPreviewMaterials.Draw(group,model,new DiffuseMaterial(brush),textures,direction,ct);
        group.Freeze();
        return group;
    }

    private void ToggleOverlay(object sender, RoutedEventArgs args)
    {
        overlay = !overlay;
        Grid.SetColumn(RightView, overlay ? 0 : 1);
        Grid.SetColumnSpan(RightView, overlay ? 2 : 1);
        Grid.SetColumnSpan(LeftView, overlay ? 2 : 1);
        LeftView.Opacity = overlay ? 0.55 : 1;
        Overlay.Content = overlay ? L.T("并排对比") : L.T("叠加对比");
        Update();
    }

    private void ChangeScale(double value)
    {
        scale = Math.Clamp(value, IasModelFit.MinimumScale, IasModelFit.MaximumScale);
        savedScale = scale;
        ShowSource();
        Update();
    }
    private void Smaller(object sender, RoutedEventArgs args) => ChangeScale(scale / 1.01);
    private void Larger(object sender, RoutedEventArgs args) => ChangeScale(scale * 1.01);
    private void ResetScale(object sender, RoutedEventArgs args) => ChangeScale(1);
    private void Recommend(object sender, RoutedEventArgs args)
    {
        if (settings is not null && reference is not null && new IasModelFit(settings.Models.Source, reference).RecommendedScale is { } value)
            ChangeScale(value);
    }

    private void HeadModeChanged(object sender, RoutedEventArgs args)
    {
        if (settings is null) return;
        if (FollowGlobal.IsChecked == true) HeadValue.Text = settings.GlobalHeadScale.ToString("0.####", CultureInfo.CurrentCulture);
        ShowSource();
        Update();
    }
    private void HeadChanged(object sender, TextChangedEventArgs args)
    {
        if (settings is null) return;
        ShowSource();
        Update();
    }
    private double EffectiveHead => FollowGlobal.IsChecked == true ? settings!.GlobalHeadScale :
        double.TryParse(HeadValue.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ? value : double.NaN;

    private async void PickReference(object sender, RoutedEventArgs args)
    {
        if (settings is null) return;
        var picker = new IasFilePicker(this, L.T("选择普通潜兵 Mod 的编号补丁"), [".patch_*"], settings.LibraryPath);
        if (picker.ShowDialog() != true) return;
        await RunAsync(L.T("正在读取普通 Mod 参考…"), async ct =>
        {
            if (!int.TryParse(Path.GetExtension(picker.FileName).Replace(".patch_", "", StringComparison.OrdinalIgnoreCase), out _))
                throw new InvalidDataException(L.T("请选择 .patch_0 等编号补丁。"));
            var model = await service.ReadFitReferenceAsync(picker.FileName, ct);
            ct.ThrowIfCancellationRequested();
            reference = model with { Name = Path.GetFileName(Path.GetDirectoryName(picker.FileName)) + " · " + model.Name };
            Update();
            await DrawFrameAsync();
        });
    }
    private async void UseVanilla(object sender, RoutedEventArgs args)
    {
        reference = settings?.Models.Reference;
        Update();
        await DrawFrameAsync();
    }

    private async void GenerateResult(object sender, RoutedEventArgs args)
    {
        if (settings is null) return;
        if (result is not null) { ShowSource(); Update(); return; }
        await RunAsync(L.T("正在生成普通 Mod 并读取默认外观…"), async ct =>
        {
            var model = await service.GenerateFitAsync(id, armor, helmet, mergeHelmet, fullBodyOnHelmet,
                scale, EffectiveHead, settings.TargetSlots, ct);
            ct.ThrowIfCancellationRequested();
            result = model;
            Update();
            await DrawFrameAsync();
        });
    }
    private async void ShowSource()
    {
        if (result is null) return;
        result = null;
        await DrawFrameAsync();
    }
    private async void SaveSettings(object sender, RoutedEventArgs args) => await RunAsync(L.T("正在保存…"), async ct =>
    {
        await service.SaveFitScaleAsync(id, savedScale, FollowGlobal.IsChecked == true ? null : EffectiveHead, ct);
        if (!closed) DialogResult = true;
    });

    private async Task RunAsync(string message, Func<CancellationToken, Task> action)
    {
        if (busy || closed) return;
        busy = true;
        StopPlay();
        Status.Text = message;
        EnableTools();
        try
        {
            await action(lifetime.Token);
            if (!closed && Status.Text == message) Status.Text = L.Message(settings?.Models.MotionError);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception ex) { if (!closed) Status.Text = L.Message(ex); }
        finally { busy = false; if (!closed) EnableTools(); }
    }
    private void EnableTools()
    {
        ViewTools.IsEnabled = Adjust.IsEnabled = HeadTools.IsEnabled = settings is not null && !busy;
        Save.IsEnabled = Generate.IsEnabled = HeadTools.IsEnabled && EffectiveHead is >= 0.5 and <= 2;
        HeadValue.IsEnabled = FollowGlobal.IsChecked != true;
        PoseChoice.IsEnabled = !busy && settings?.Models.Motion is not null;
        Play.IsEnabled = Phase.IsEnabled = PoseChoice.IsEnabled && PoseChoice.SelectedIndex is >= 0 and < 3;
    }
    private void Update()
    {
        if (settings is null || reference is null) return;
        var model = posedLeft ?? result ?? settings.Models.Source;
        var compared = posedRight ?? reference;
        var s = result is null ? scale : 1;
        var actualHeight = model.Height * s * 100;
        var actualWidth = model.Width * s * 100;
        ScaleText.Text = $"{scale:P1}";
        LeftLabel.Text = result is null ? L.T("IAS 原模型") : L.T("生成后的普通 Mod · 默认外观");
        RightLabel.Text = (ReferenceEquals(reference, settings.Models.Reference) ? L.T("原版潜兵 · ") : L.T("普通 Mod · ")) + L.Message(reference.Name);
        Generate.Content = result is null ? L.T("预览生成结果") : L.T("返回 IAS 原模型");
        Measurements.Text = L.F($"当前姿势　高度 {actualHeight:F1} / {compared.Height * 100:F1} cm　差 {actualHeight - compared.Height * 100:+0.0;-0.0;0.0} cm　　 宽度 {actualWidth:F1} / {compared.Width * 100:F1} cm　差 {actualWidth - compared.Width * 100:+0.0;-0.0;0.0} cm");
        var ratio = new IasModelFit(settings.Models.Source, reference).RecommendedScale;
        RecommendButton.IsEnabled = ratio.HasValue;
        RecommendButton.ToolTip = ratio is { } r ? L.F($"按绑定姿势的轮廓高度匹配到 {r:P1}") : L.T("可见轮廓高度不足或比例超出可调范围");
        left.Transform = new ScaleTransform3D(s, s, s);
        UpdateCamera();
        EnableTools();
    }
    private void UpdateCamera()
    {
        if (settings is null || reference is null || Stage.ActualHeight < 1 || Stage.ActualWidth < 1) return;
        var model = result ?? settings.Models.Source;
        var s = result is null ? scale : 1;
        var lo = Math.Min(model.Min.Z * s, reference.Min.Z);
        var hi = Math.Max(model.Max.Z * s, reference.Max.Z);
        var radius = new[] { model.Min, model.Max }.Select(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y)) * s)
            .Concat(new[] { reference.Min, reference.Max }.Select(p => Math.Max(Math.Abs(p.X), Math.Abs(p.Y)))).Max();
        var aspect = Stage.ActualWidth / (overlay ? 1 : 2) / Stage.ActualHeight;
        var width = Math.Max(0.1, Math.Max(2.84 * radius, (hi - lo) * aspect) * 1.16);
        var distance = Math.Max(width, hi - lo) * 4;
        var look = new Vector3D(-Math.Sin(angle), Math.Cos(angle), 0);
        var eye = new Point3D(0, 0, (lo + hi) * .5) - look * distance + IasViewportPan.Offset(look, pan);
        var camera = new OrthographicCamera(eye, look, new(0, 0, 1), width / zoom) { FarPlaneDistance = distance * 3 };
        LeftView.Camera = RightView.Camera = camera;
    }
    private void OnStageSize(object sender, SizeChangedEventArgs args) => UpdateCamera();
    private void ZoomView(object sender, MouseWheelEventArgs args)
    {
        zoom = Math.Clamp(zoom * Math.Pow(1.12, args.Delta / 120d), .5, 4);
        UpdateCamera();
        args.Handled = true;
    }
    private void BeginRotate(object sender, MouseButtonEventArgs args)
    {
        if (args.OriginalSource != Stage) return;
        drag = args.GetPosition(Stage);
        Stage.CaptureMouse();
    }
    private void Rotate(object sender, MouseEventArgs args)
    {
        if (drag is not { } previous || args.LeftButton != MouseButtonState.Pressed) return;
        var point = args.GetPosition(Stage);
        angle += (previous.X - point.X) * 0.012;
        drag = point;
        UpdateCamera();
        if (ShowTextures.IsChecked == true && !playback.IsEnabled) _ = DrawFrameAsync();
    }
    private void EndRotate(object sender, MouseButtonEventArgs args) { drag = null; Stage.ReleaseMouseCapture(); }
    private void Dismiss(object sender, RoutedEventArgs args) => Close();
    private void OnClosed(object? sender, EventArgs args) { closed = true; playback.Stop(); lifetime.Cancel(); lifetime.Dispose(); }

    private void TogglePlay(object sender, RoutedEventArgs args)
    {
        if (playback.IsEnabled) StopPlay();
        else { clock.Restart(); playback.Start(); Play.Content = L.T("暂停"); }
    }
    private void StopPlay() { playback.Stop(); Play.Content = L.T("播放"); }
    private void AdvanceFrame(object? sender, EventArgs args)
    {
        if (drawing || busy || settings?.Models.Motion is not { } motion) return;
        var seconds = motion.Duration((IasFitMotion.Action)PoseChoice.SelectedIndex);
        if (seconds > 0) Phase.Value = (Phase.Value + clock.Elapsed.TotalSeconds / seconds) % 1;
        clock.Restart();
    }
    private async void OnPhaseChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (!busy) await DrawFrameAsync();
    }
    private async void OnPoseChanged(object sender, SelectionChangedEventArgs args)
    {
        if (busy || settings is null) return;
        StopPlay();
        if (Phase.Value != 0) Phase.Value = 0;
        else await DrawFrameAsync();
    }
    private async Task DrawFrameAsync()
    {
        frameVersion++;
        if (drawing || closed || reference is null || settings is null) return;
        drawing = true;
        try
        {
            int version;
            do
            {
                version = frameVersion;
                var source = result ?? settings.Models.Source;
                var target = reference;
                var motion = settings.Models.Motion;
                var action = (IasFitMotion.Action)PoseChoice.SelectedIndex;
                var phase = Phase.Value;
                var ct = lifetime.Token;
                var textured = ShowTextures.IsChecked == true;
                var direction = new Vector3D(-Math.Sin(angle), Math.Cos(angle), 0);
                var frame = await Task.Run(() =>
                {
                    var a = motion?.Pose(source, action, phase, ct) ?? source;
                    var b = motion?.Pose(target, action, phase, ct) ?? target;
                    var l = textured ? IasPreviewMaterials.ForModel(source,ct) : null;
                    var r = textured ? IasPreviewMaterials.ForModel(target,ct) : null;
                    return (a, b, leftVisual: Build(a,true,ct,l,direction), rightVisual: Build(b,false,ct,r,direction));
                }, ct);
                if (closed) return;
                if (version != frameVersion) continue;
                (posedLeft, posedRight, left.Content, right.Content) = frame;
                Update();
            } while (version != frameVersion);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception ex) { StopPlay(); Status.Text = L.F($"动作显示失败。{L.Message(ex)}"); }
        finally { drawing = false; }
    }
}
