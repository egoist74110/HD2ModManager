using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;

namespace HD2ModManager.Views;

public partial class IasPhysicsPreviewDialog : Window
{
    private readonly IIasPhysicsPreviewService service;
    private readonly string id;
    private readonly DispatcherTimer timer = new();
    private readonly ModelVisual3D left = new(), right = new();
    private readonly OrthographicCamera camera = new();
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? pending;
    private IasPhysicsScene? clip;
    private IasPhysicsScene? comparison;
    private bool viewingChecks;
    private string actionDetails = "";
    private int displayRevision;
    private Point drag, pan;
    private HD2SourceModel.Vec3? detailCenter;
    private int? focusEdge;
    private IasExtraStretch? extraMarker;
    private IasSkinStep? stepMarker;
    private bool centerOnStep;
    private double yaw, pitch, scale;
    private bool drawing;
    private readonly System.Diagnostics.Stopwatch clock = new();
    private double startFrame;
    private double playbackRate = 1;
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<int[], Int32Collection> Triangles = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<float[], PointCollection> Heat = new();
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<(float U,float V)[], PointCollection> Uvs = new();
    internal sealed record TextureSet(Dictionary<ulong,Material> Materials, HashSet<ulong> Masked);
    private TextureSet? textures;
    private IasPreviewPart? textureSubject;
    private CancellationTokenSource? textureJob;

    public IasPhysicsPreviewDialog(IIasPhysicsPreviewService service, string id, string name)
    {
        this.service = service;
        this.id = id;
        InitializeComponent();
        if (Application.Current?.MainWindow is { IsLoaded: true } owner && owner != this) Owner = owner;
        Role.Text = name;
        Motion.SelectedIndex = 1;
        Before.Camera = After.Camera = camera;
        Before.Children.Add(left);
        After.Children.Add(right);
        timer.Tick += Tick;
        Before.SizeChanged += (_, _) => UpdateCamera();
    }

    private void ShowPythonGuide(object sender, RoutedEventArgs args) => IasPythonGuide.Show(this);

    private async void LoadParts(object sender, RoutedEventArgs args) => await ReloadPartsAsync();

    private async Task ReloadPartsAsync()
    {
        var token = lifetime.Token;
        comparison = clip = null;
        ClearTextures();
        Parts.IsEnabled = false;
        Parts.ItemsSource = null;
        Activity.Visibility = MessageBox.Visibility = Visibility.Visible;
        Message.Text = "正在读取角色和物理备份…";
        SetActions(false);
        try
        {
            var parts = await service.ReadPartsAsync(id, token);
            if (token.IsCancellationRequested) return;
            if (parts.Count == 0) throw new InvalidDataException("默认外观没有可供预览的分件。");
            Parts.ItemsSource = parts;
            Parts.IsEnabled = true;
            Parts.SelectedIndex = 0;
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { Message.Text = ex.Message; Activity.Visibility = Visibility.Collapsed; }
        catch (Exception) when (token.IsCancellationRequested) { }
    }

    private async void ChangeTest(object sender, SelectionChangedEventArgs args)
    {
        if (sender == Parts) comparison = null;
        await RunTestAsync();
    }
    private async void Retest(object sender, RoutedEventArgs args) => await RunTestAsync();

    private async void OptimizeTest(object sender, RoutedEventArgs args) => await RunTestAsync(true);
    private void CancelTest(object sender, RoutedEventArgs args) => pending?.Cancel();

    private void SetActions(bool ready)
    {
        Motion.IsEnabled = Run.IsEnabled = Optimize.IsEnabled = Fill.IsEnabled = ready;
        Transport.IsEnabled = DisplayOptions.IsEnabled = ready && clip != null;
        Apply.IsEnabled = ready && clip?.CanApply == true;
        Export.IsEnabled = ready && clip?.Improved == true;
        CrossingPeak.IsEnabled = ready && clip?.CrossingFrame != null;
        StretchPeak.IsEnabled = ready && clip?.StretchFrame != null;
        ExtraPeak.IsEnabled = ready && clip?.ExtraStretch != null;
        JumpPeak.IsEnabled = ready && clip?.JumpFrame != null;
        SkinPeak.IsEnabled = ready && clip?.SkinStep is { Mm: >= .05 };
        ShowReview.IsEnabled = ready && clip?.Reviews.Count > 0;
        var history = clip?.Subject is { IsOutfit: true } part ? service.PhysicsHistory(part) : default;
        Undo.IsEnabled = ready && history.CanUndo;
        Restore.IsEnabled = ready && history.CanRestore;
    }

    private async void ApplyTest(object sender, RoutedEventArgs args) => await ChangeAsync(IasPhysicsEdit.Apply);
    private async void UndoTest(object sender, RoutedEventArgs args) => await ChangeAsync(IasPhysicsEdit.Undo);
    private async void RestoreTest(object sender, RoutedEventArgs args) => await ChangeAsync(IasPhysicsEdit.Restore);

    private async Task ChangeAsync(IasPhysicsEdit edit)
    {
        if (clip is not { IsOutfit: true } current || pending != null || lifetime.IsCancellationRequested) return;
        Stop();
        string action = edit switch
        {
            IasPhysicsEdit.Apply => "应用这组物理参数并备份当前配置",
            IasPhysicsEdit.Undo => "撤销上一次应用",
            _ => "恢复本次重构或首次优化前的物理配置"
        };
        if (System.Windows.MessageBox.Show(this, $"为『{Role.Text}』{action}？\n已启用的角色会重新部署。保留原骨架、蒙皮和启停状态。",
            "确认角色物理变更", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = job;
        Parts.IsEnabled = false;
        SetActions(false);
        CancelJob.Visibility = Visibility.Visible;
        bool refresh = false;
        try
        {
            var progress = new Progress<IasPageProgress>(p => { if (pending == job) Status.Text = p.Title; });
            var result = await service.ChangePhysicsAsync(id, current, edit, progress, job.Token);
            Status.Text = result.Message;
            Status.ToolTip = string.Join("\n", result.Warnings.Prepend(result.Message));
            refresh = result.Success;
            if (!refresh) Details.Text = result.Message;
        }
        catch (OperationCanceledException) { Status.Text = "已取消物理变更。"; }
        catch (Exception ex) { Details.Text = ex.Message; Status.Text = "物理变更失败"; }
        finally
        {
            pending = null;
            Parts.IsEnabled = true;
            CancelJob.Visibility = Visibility.Collapsed;
            SetActions(!refresh);
        }
        if (refresh && !lifetime.IsCancellationRequested) await ReloadPartsAsync();
    }

    private async void ExportTest(object sender, RoutedEventArgs args)
    {
        if (clip is not { Improved: true } current || pending != null) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = "IAS-物理候选.zip", Filter = "IAS 角色包|*.zip", DefaultExt = ".zip"
        };
        if (dialog.ShowDialog(this) != true) return;
        Stop();
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = job;
        Parts.IsEnabled = false;
        SetActions(false);
        CancelJob.Visibility = Visibility.Visible;
        Details.Text = "正在写入副本并回读物理资源…";
        try
        {
            await service.ExportPhysicsAsync(id, current, dialog.FileName, job.Token);
            Details.Text = $"已回读候选包 · {dialog.FileName}。原角色未更改。";
        }
        catch (OperationCanceledException) { Details.Text = "已取消导出。"; }
        catch (Exception ex) { Details.Text = ex.Message; }
        finally
        {
            pending = null;
            Parts.IsEnabled = true;
            SetActions(true);
            CancelJob.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RunTestAsync(bool optimize = false)
    {
        if (Parts.SelectedItem is not IasPreviewPart part || lifetime.IsCancellationRequested) return;
        Stop();
        pending?.Cancel();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = work;
        var ct = work.Token;
        var sameSubject = clip?.Subject == part;
        if (textureSubject != part) ClearTextures();
        focusEdge = null;
        extraMarker = null;
        stepMarker = null;
        clip = null;
        lastBind = null;
        left.Content = right.Content = null;
        SetActions(false);
        ShowReview.Visibility = Visibility.Collapsed;
        Status.ToolTip = null;
        Status.Text = optimize ? "正在试算 · 不会改动原件" : "离线试算 · 应用前不会改动原件";
        CancelJob.Visibility = Visibility.Visible;
        Scope.Text = Details.Text = "";
        Activity.Visibility = MessageBox.Visibility = Visibility.Visible;
        Message.Text = "正在读取蒙皮并计算物理动作…";
        Metrics.Text = TimeLabel.Text = LeftContact.Text = RightContact.Text = "";
        Timeline.Value = 0;
        try
        {
            var client = IasOfficialClient.Find();
            var game = client?.Directory is { } directory ? IasOfficialClient.GamePackage(directory) : null;
            if (client is null || game is null || !File.Exists(game))
                throw new InvalidOperationException("没有找到本机 IAS 客户端的 Game.zip，无法启动离线测试。");
            var motion = Motion.SelectedIndex;
            var fill = optimize && Fill.IsChecked == true;
            var gameData = service.PreviewGameData;
            var previousComparison = optimize ? null : comparison;
            var progress = new Progress<string>(text => { if (pending == work && !ct.IsCancellationRequested) Message.Text = text; });
            var result = await Task.Run(() => IasStandardConverter.TestPhysicsAsync(part, motion, game, ct,
                optimize, fill, gameData, progress, previousComparison), ct);
            ct.ThrowIfCancellationRequested();
            if (pending != work) return;
            clip = result;
            (comparison, var attemptedComparison) = UpdateComparison(result, previousComparison, optimize);
            if (sameSubject) UpdateCamera();
            else ResetCamera();
            Timeline.Maximum = result.Count - 1;
            timer.Interval = TimeSpan.FromSeconds(result.Interval);
            LeftLabel.Text = result.HasComparison ? "原版回放" : result.HasWalkReference ? "仅步行动作" : "绑定姿势";
            RightLabel.Text = result.PreviewOnlyReason != null ? "补链试算 · 只读" : result.Improved ? "候选回放" : "物理回放";
            Metrics.Text = $"IAS {client.Version}   ·   {result.Chains} 条链   ·   {result.Bones} 个骨槽   ·   {result.Colliders} 个碰撞体";
            if (result.Actions > 1)
                Metrics.Text += $"   ·   {result.Actions} 个动作   ·   {result.Rounds} 轮 / {result.Trials} 组试算   ·   {result.Reviewed} 组网格复检";
            var review = result.Reviews.FirstOrDefault(r => r.Motion == motion);
            actionDetails = (result.PreviewOnlyReason == null ? "" : result.PreviewOnlyReason + "\n")
                + result.Assessment() + "\n"
                + (result.HasComparison ? $"原版  {result.Summary(false)}\n试算  {result.Summary(true)}" : result.Summary(false))
                + (review != null ? "\n" + review.Describe() : result.OriginalSurface is { } surface ? "\n" + surface.Describe() : "")
                + (result.Details.Length > 0 ? "\n" + result.Details : "");
            ShowReview.Visibility = result.Reviews.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ExtraPeak.Visibility = result.ExtraStretch == null ? Visibility.Collapsed : Visibility.Visible;
            ExtraPeak.ToolTip = result.ExtraStretch is { } extra
                ? $"定位第 {extra.Frame} 帧同一条边。右侧比左侧多拉长 {extra.Mm:0.0} mm。相对绑定姿势计算，缩短部分不计入拉伸。"
                : null;
            DisplayDetails(false);
            CrossingPeak.ToolTip = result.CrossingFrame is { } peak
                ? $"暂停在抽查中新增交线最长的第 {peak} 帧，显示红色交线。" : "没有测到新增交线。";
            StretchPeak.ToolTip = result.StretchFrame is { } edge
                ? $"暂停在抽查中边长变化最大的第 {edge} 帧并放大该处，双击复位。" : "未测到明显的动态网格形变。";
            JumpPeak.ToolTip = result.JumpFrame is { } jump
                ? $"暂停在{(motion == 3 ? "步行全段" : "1.5 秒后")}{(result.HasWeightedMotion ? "带权" : "全部")}关节变化最大的第 {jump} 帧，显示骨链。" : "未测到关节跳变。";
            SkinPeak.ToolTip = result.SkinStep is { Mm: >= .05 } step
                ? $"每 1/15 秒比较各链驱动的表面。定位第 {step.Frame-2}–{step.Frame} 帧，黄线标记峰值区域内位移最大的同一顶点，实心点为终点。"
                : "未测到明显的蒙皮跳变。";
            Scope.Text = (part.LayoutIssue ?? (part.IsOutfit ? part.Label + "，分件同步离线求解。" : "单件测试。"))
                + (motion == 3 ? "步行关节已扣除主动动作，蒙皮包含主动动作。" : "关节跳变从 1.5 秒起算，蒙皮跳变覆盖全段。")
                + " 交线包含背面及透明区域，长度不代表穿入深度。";
            if (result.PreviewOnlyReason != null)
                Status.Text = "补链未通过复检 · 仅供对照，保留原版";
            else if (result.Improved)
                Status.Text = result.CanApply ? "候选已通过全身复检 · 切换动作可继续对照"
                    : part.IsOutfit ? "未核验步行 · 可另存，暂不能应用" : "单件试算 · 请选择完整角色复检后再应用";
            else if (attemptedComparison) Status.Text = "保留原版 · 未找到通过检查的候选";
            MessageBox.Visibility = Visibility.Collapsed;
            if (textureSubject != part) LoadTextures(part,result.Model,gameData);
            DrawFrame();
            Start();
        }
        catch (Exception ex)
        {
            if (pending == work)
            {
                Status.Text = ct.IsCancellationRequested ? "已取消 · 原件保持不变" : "本次测试未完成";
                Message.Text = ct.IsCancellationRequested ? "已取消测试，可重新测试或切换动作。" : ex.Message;
            }
        }
        finally
        {
            if (pending == work)
            {
                pending = null;
                SetActions(true);
                Activity.Visibility = CancelJob.Visibility = Visibility.Collapsed;
            }
        }
    }

    internal static (IasPhysicsScene? Comparison, bool Attempted) UpdateComparison(
        IasPhysicsScene result, IasPhysicsScene? previous, bool optimize)
    {
        var attempted = optimize || previous != null;
        var next = result.HasComparison ? (optimize ? result : previous) : null;
        return (next, attempted);
    }

    private void DisplayDetails(bool checks)
    {
        viewingChecks = checks;
        ShowReview.Content = checks ? "当前动作" : "各动作对照";
        Details.Text = checks && clip != null
            ? string.Join("\n", clip.Reviews.Select(r => r.Describe())) : actionDetails;
        DetailScroll.ScrollToHome();
    }

    private void ToggleReview(object sender, RoutedEventArgs args) => DisplayDetails(!viewingChecks);

    private void FocusCrossing(object sender, RoutedEventArgs args)
    {
        if (clip?.CrossingFrame is not { } frame) return;
        Stop();
        ShowContacts.IsChecked = true;
        UpdateOverlay(ShowContacts, frame);
    }

    private void FocusJump(object sender, RoutedEventArgs args)
    {
        if (clip?.JumpFrame is not { } frame) return;
        Stop();
        ShowBones.IsChecked = true;
        ShowLevers.IsChecked = !clip.HasWeightedMotion;
        UpdateOverlay(ShowBones, frame);
    }

    private void FocusStretch(object sender, RoutedEventArgs args)
    {
        if (clip?.StretchFrame is not { } frame) return;
        Stop();
        focusEdge = frame;
        ShowStretch.IsChecked = true;
        UpdateOverlay(ShowStretch, frame);
    }

    private void FocusExtra(object sender, RoutedEventArgs args)
    {
        if (clip?.ExtraStretch is not { } extra) return;
        Stop();
        focusEdge = extra.Frame;
        extraMarker = extra;
        ShowStretch.IsChecked = true;
        UpdateOverlay(ExtraPeak, extra.Frame);
    }

    private void FocusSkin(object sender, RoutedEventArgs args)
    {
        if (clip?.SkinStep is not { } step) return;
        Stop();
        focusEdge = null;
        stepMarker = step;
        centerOnStep = true;
        UpdateOverlay(SkinPeak, step.Frame);
    }

    private void ClearTextures()
    {
        textureJob?.Cancel();
        textureSubject = null;
        textures = null;
        ShowTextures.Content = "底色贴图";
    }

    private async void LoadTextures(IasPreviewPart part, IasFitModel model, string? gameData)
    {
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        textureJob = job;
        textureSubject = part;
        ShowTextures.ToolTip = "两侧使用相同的底色贴图。显示物理权重时临时隐藏底色。";
        ShowTextures.Content = "底色贴图（读取中）";
        var ct = job.Token;
        try
        {
            var loaded = await Task.Run(async () =>
            {
                var maps = await IasStandardConverter.ReadPreviewTexturesAsync(part,model,gameData,ct);
                AnimeTone? tone = null;
                try { tone = AnimeTone.Read(part,ct); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    System.Diagnostics.Trace.TraceWarning($"物理预览使用未调色底图：{ex.Message}");
                }
                return new TextureSet(IasPreviewMaterials.Create(maps,tone,part.Hair,ct),
                    maps.Where(p=>!p.Value.Flat).Select(p=>p.Key).ToHashSet());
            },ct);
            if (ct.IsCancellationRequested || textureJob != job) return;
            textures = loaded.Materials.Count == 0 ? null : loaded;
            ShowTextures.Content = textures == null ? "底色贴图（无可用贴图）" : $"底色贴图（{loaded.Materials.Count} 组）";
            displayRevision++;
            DrawFrame();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || textureJob != job) return;
            ShowTextures.Content = "底色贴图（读取失败）";
            ShowTextures.ToolTip = ex.Message;
            textureSubject = null;
        }
        finally { if (textureJob == job) textureJob = null; }
    }

    internal static Model3DGroup Draw(IasFitModel model, bool dynamicView, CancellationToken ct, IReadOnlyList<float[]>? weights,
        TextureSet? textures, Vector3D direction)
    {
        var group = new Model3DGroup();
        if (weights != null) textures = null;
        if (textures != null) group.Children.Add(new AmbientLight(Colors.White));
        else
        {
            group.Children.Add(new AmbientLight(Color.FromRgb(94, 105, 122)));
            group.Children.Add(new DirectionalLight(Colors.White, new(0.5, -0.7, -0.8)));
            group.Children.Add(new DirectionalLight(Color.FromRgb(136, 162, 193), new(-0.5, 0.8, -0.25)));
        }
        var transparent = new List<(double Depth,GeometryModel3D Surface)>();
        var material = new DiffuseMaterial(new SolidColorBrush(dynamicView ? Color.FromRgb(106, 222, 205) : Color.FromRgb(180, 199, 222)));
        var gradient = new LinearGradientBrush { StartPoint = new(0,0), EndPoint = new(1,0), MappingMode = BrushMappingMode.Absolute };
        gradient.GradientStops.Add(new(Color.FromRgb(45, 67, 110), 0));
        gradient.GradientStops.Add(new(Color.FromRgb(54, 214, 200), .5));
        gradient.GradientStops.Add(new(Color.FromRgb(255, 211, 88), 1));
        var heatMaterial = new DiffuseMaterial(gradient);
        for (var i = 0; i < model.Meshes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var mesh = model.Meshes[i];
            var positions = new Point3DCollection(mesh.Points.Select(p => new Point3D(p.X, p.Y, p.Z)));
            static Int32Collection Faces(int[] triangles) => Triangles.GetValue(triangles, indices =>
            {
                var faces = new Int32Collection(indices);
                faces.Freeze();
                return faces;
            });
            if (textures != null && mesh.PreviewSections.Length > 0 && mesh.TextureCoordinates.Length == mesh.Points.Length)
            {
                var uv = Uvs.GetValue(mesh.TextureCoordinates,IasPreviewMaterials.Coordinates);
                foreach (var section in mesh.PreviewSections)
                {
                    var paint = textures.Materials.GetValueOrDefault(section.MaterialId) ?? material;
                    var piece = new MeshGeometry3D { Positions=positions, TriangleIndices=Faces(section.Indices), TextureCoordinates=uv };
                    var surfaceModel = new GeometryModel3D(piece,paint) { BackMaterial=paint };
                    if (!textures.Masked.Contains(section.MaterialId)) group.Children.Add(surfaceModel);
                    else
                    {
                        double depth = 0;
                        foreach (int vertex in section.Indices)
                            depth += Vector3D.DotProduct(direction,(Vector3D)positions[vertex]);
                        transparent.Add((depth/section.Indices.Length,surfaceModel));
                    }
                }
                continue;
            }
            var geometry = new MeshGeometry3D { Positions=positions, TriangleIndices=Faces(mesh.Indices) };
            if (weights != null) geometry.TextureCoordinates = Heat.GetValue(weights[i], channels =>
            {
                var coordinates = new PointCollection(channels.Select(w => new Point(w, .5)));
                coordinates.Freeze();
                return coordinates;
            });
            var surface = weights == null ? material : heatMaterial;
            group.Children.Add(new GeometryModel3D(geometry, surface) { BackMaterial = surface });
        }
        foreach (var item in transparent.OrderByDescending(x=>x.Depth)) group.Children.Add(item.Surface);
        group.Freeze();
        return group;
    }

    private void ToggleOverlay(object sender, RoutedEventArgs args) => UpdateOverlay(sender);

    private void UpdateOverlay(object sender, int? frame = null)
    {
        if (frame.HasValue && sender != SkinPeak) stepMarker = null;
        if ((frame.HasValue && sender != ExtraPeak) || ShowStretch.IsChecked != true) extraMarker = null;
        if (sender == ShowSeams && ShowSeams.IsChecked == true) ShowContacts.IsChecked = true;
        if (ShowContacts.IsChecked != true) ShowSeams.IsChecked = false;
        Legend.Text = ShowWeights.IsChecked == true ? "深蓝 0%  ·  青色 50%  ·  黄色 100%" :
            ShowContacts.IsChecked == true ? "红色为新增交线，橙色为已有接缝" : "";
        displayRevision++;
        if (frame.HasValue && (int)Timeline.Value != frame) Timeline.Value = frame.Value;
        else DrawFrame();
    }

    private sealed record Rendered(Model3D Model, IReadOnlyList<IasPhysicsLine> Lines, IasContactFrame? Frame,
        IasFitModel Pose, IasPhysicsLine? Step = null);
    private int lastDisplay = -1;
    private IasPhysicsScene? lastBind;

    private async void DrawFrame()
    {
        if (drawing || clip is null || lifetime.IsCancellationRequested) return;
        drawing = true;
        var current = clip;
        var index = (int)Timeline.Value;
        var token = lifetime.Token;
        var revision = displayRevision;
        bool contacts = ShowContacts.IsChecked == true, seams = ShowSeams.IsChecked == true, stretch = ShowStretch.IsChecked == true;
        bool bones = ShowBones.IsChecked == true, capsules = ShowColliders.IsChecked == true;
        bool levers = ShowLevers.IsChecked == true;
        var weights = ShowWeights.IsChecked == true ? current.Weights : null;
        var originalWeights = weights == null ? null : current.OriginalWeights;
        var paint = ShowTextures.IsChecked == true ? textures : null;
        var direction = camera.LookDirection;
        var marker = stepMarker?.Frame == index ? stepMarker : null;
        Rendered Render(bool candidate, bool walkOnly = false)
        {
            IasFitModel Pose(int t) => walkOnly ? current.WalkFrame(t, token) : current.Frame(t, token, candidate);
            var pose = Pose(index);
            var intersections = contacts || stretch ? current.Contacts(pose, token) : null;
            var guides = !walkOnly && (bones || capsules || levers)
                ? current.Lines(index, candidate).Where(l => l.Radius > 0 ? capsules : l.Lever ? levers : bones).ToArray() : [];
            IasPhysicsLine? step = null;
            if (marker != null)
            {
                var prior = Pose(index-2);
                step = new(prior.Meshes[marker.Mesh].Points[marker.Vertex],
                    pose.Meshes[marker.Mesh].Points[marker.Vertex], 0);
            }
            return new(Draw(pose, candidate, token, candidate ? weights : originalWeights, paint, direction), guides, intersections, pose, step);
        }
        string ContactLabel(IasContactFrame? frame, IasMeshEdge? edge)
        {
            if (frame == null) return "";
            string label = !contacts ? "" : frame.Complete ? $"新增交线 {frame.NewMm:0.0} mm" : "交线检查未完成";
            if (edge != null)
                label += (label == "" ? "" : "  ·  ") + $"边长 {edge.ChangeMm:+0.0;-0.0;0.0} mm";
            return label;
        }
        try
        {
            bool renderBind = lastBind != current || lastDisplay != revision;
            var (scene, baseline) = await Task.Run(() =>
            {
                var reference = current.HasComparison ? Render(false) : current.HasWalkReference ? Render(false, walkOnly: true) : renderBind
                    ? new Rendered(Draw(current.Model, false, token, originalWeights, paint, direction), [], null, current.Model) : null;
                return (Render(true), reference);
            }, token);
            if (!token.IsCancellationRequested && clip == current && revision == displayRevision)
            {
                // The maximum in the proposed frame may occur on a different
                // triangle. Compare the very same vertices in both viewports.
                var edge = !stretch ? null : extraMarker?.Frame == index ? extraMarker.Edge
                    : (baseline?.Frame?.StretchMm ?? 0) > (scene.Frame?.StretchMm ?? 0)
                        ? baseline?.Frame?.WorstEdge : scene.Frame?.WorstEdge;
                var leftEdge = edge?.At((baseline?.Pose ?? current.Model).Meshes);
                var rightEdge = edge?.At(scene.Pose.Meshes);
                if (focusEdge == index && leftEdge != null && rightEdge != null)
                {
                    detailCenter = (leftEdge.A + leftEdge.B + rightEdge.A + rightEdge.B) * .25;
                    var diagonal = Math.Max(.01, (current.Model.Max - current.Model.Min).Length);
                    var radius = new[] { leftEdge.A, leftEdge.B, rightEdge.A, rightEdge.B }
                        .Max(p => (p - detailCenter.Value).Length);
                    scale = Math.Clamp((radius * 3 + .18) / diagonal, .12, 1.2);
                    pan = default;
                    UpdateCamera();
                }
                if (centerOnStep && scene.Step is { } movement)
                {
                    var other = baseline?.Step ?? movement;
                    detailCenter = (movement.A + movement.B + other.A + other.B) * .25;
                    var diagonal = Math.Max(.01, (current.Model.Max - current.Model.Min).Length);
                    var radius = new[] { movement.A, movement.B, other.A, other.B }
                        .Max(p => (p - detailCenter.Value).Length);
                    scale = Math.Clamp((radius * 3 + .25) / diagonal, .15, 1.2);
                    pan = default;
                    UpdateCamera();
                    centerOnStep = false;
                }
                focusEdge = null;
                if (baseline != null)
                {
                    left.Content = baseline.Model;
                    LeftOverlay.Show(camera, baseline.Lines, contacts ? baseline.Frame : null, seams, leftEdge, baseline.Step);
                    LeftContact.Text = ContactLabel(baseline.Frame, leftEdge);
                    lastBind = current;
                    lastDisplay = revision;
                }
                if (baseline == null && stretch) LeftOverlay.Show(camera, [], null, false, leftEdge);
                right.Content = scene.Model;
                RightOverlay.Show(camera, scene.Lines, contacts ? scene.Frame : null, seams, rightEdge, scene.Step);
                RightContact.Text = ContactLabel(scene.Frame, rightEdge);
                TimeLabel.Text = $"{index} / {current.Count-1}    {index * current.Interval:0.00} s";
            }
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && clip == current)
            {
                Stop();
                MessageBox.Visibility = Visibility.Visible;
                Message.Text = ex.Message;
                clip = null;
                SetActions(true);
            }
        }
        finally
        {
            drawing = false;
            if (clip != current || (int)Timeline.Value != index || displayRevision != revision) DrawFrame();
        }
    }

    private void Tick(object? sender, EventArgs args)
    {
        if (drawing) return;
        if (Timeline.Value >= Timeline.Maximum) Stop();
        else Timeline.Value = Math.Min(Timeline.Maximum, Math.Round(startFrame + clock.Elapsed.TotalSeconds * playbackRate / clip!.Interval));
    }

    private void CycleRate(object sender, RoutedEventArgs args)
    {
        playbackRate = playbackRate switch { 1 => .5, .5 => .25, _ => 1 };
        Rate.Content = $"{playbackRate:0.##}×";
        startFrame = Timeline.Value;
        clock.Restart();
    }

    private void Start()
    {
        if (Timeline.Value >= Timeline.Maximum) Timeline.Value = 0;
        startFrame = Timeline.Value;
        clock.Restart();
        Play.Content = "暂停";
        timer.Start();
    }

    private void Stop() { timer.Stop(); Play.Content = "播放"; }
    private void Toggle(object sender, RoutedEventArgs args) { if (timer.IsEnabled) Stop(); else Start(); }
    private void Pause(object sender, MouseButtonEventArgs args) => Stop();
    private void PreviousFrame(object sender, RoutedEventArgs args) { Stop(); Timeline.Value = Math.Max(0, Timeline.Value-1); }
    private void NextFrame(object sender, RoutedEventArgs args) { Stop(); Timeline.Value = Math.Min(Timeline.Maximum, Timeline.Value+1); }
    private void Seek(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        if (stepMarker?.Frame != (int)args.NewValue) stepMarker = null;
        if (extraMarker?.Frame != (int)args.NewValue) extraMarker = null;
        DrawFrame();
    }

    private void ResetCamera()
    {
        detailCenter = null;
        centerOnStep = false;
        focusEdge = null;
        yaw = Math.PI - 0.32;
        pitch = 0.08;
        scale = 0.78;
        pan = default;
        UpdateCamera();
    }
    private void UpdateCamera()
    {
        if (clip is null || Before.ActualHeight < 1) return;
        var model = clip.Model;
        var center = detailCenter ?? (model.Min + model.Max) * 0.5;
        var radius = Math.Max(0.01, (model.Max - model.Min).Length);
        var direction = new Vector3D(Math.Cos(pitch) * Math.Sin(yaw), Math.Cos(pitch) * Math.Cos(yaw), -Math.Sin(pitch));
        camera.Position = new Point3D(center.X, center.Y, center.Z) - direction * (radius * 3 + 1);
        camera.Position += new Vector3D(Math.Cos(yaw)*pan.X, -Math.Sin(yaw)*pan.X, pan.Y);
        bool rotated = camera.LookDirection != direction;
        camera.LookDirection = direction;
        camera.UpDirection = new(0, 0, 1);
        camera.Width = radius * 1.1 * scale * Math.Max(1, Before.ActualWidth / Before.ActualHeight);
        LeftOverlay.InvalidateVisual();
        RightOverlay.InvalidateVisual();
        if (rotated && textures?.Masked.Count > 0 && ShowTextures.IsChecked == true && ShowWeights.IsChecked != true)
        {
            displayRevision++;
            DrawFrame();
        }
    }

    private void BeginDrag(object sender, MouseButtonEventArgs args)
    {
        if (args.ClickCount == 2) { ResetCamera(); return; }
        drag = args.GetPosition(Stage);
        Stage.CaptureMouse();
    }
    private void EndDrag(object sender, MouseButtonEventArgs args) => Stage.ReleaseMouseCapture();
    private void Rotate(object sender, MouseEventArgs args)
    {
        if (!Stage.IsMouseCaptured) return;
        var p = args.GetPosition(Stage);
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            var factor = camera.Width / Before.ActualWidth;
            pan += new Vector((drag.X - p.X)*factor, (p.Y - drag.Y)*factor);
        }
        else
        {
            yaw += (p.X - drag.X) * 0.012;
            pitch = Math.Clamp(pitch + (p.Y - drag.Y) * 0.012, -1.5, 1.5);
        }
        drag = p;
        UpdateCamera();
    }
    private void Zoom(object sender, MouseWheelEventArgs args)
    {
        scale = Math.Clamp(scale * Math.Pow(0.88, args.Delta / 120.0), 0.1, 5);
        UpdateCamera();
    }
    private void OnClosed(object? sender, EventArgs args)
    {
        timer.Stop();
        timer.Tick -= Tick;
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
