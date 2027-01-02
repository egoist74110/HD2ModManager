using TextureSet = HD2ModManager.Views.IasPreviewMaterials.TextureSet;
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
using HD2ModCore.Localization;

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
    private Point drag;
    private Vector pan;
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
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<float[], PointCollection> Heat = new();
    private TextureSet? textures;
    private IasPreviewPart? textureSubject;
    private CancellationTokenSource? textureJob;

    public IasPhysicsPreviewDialog(IIasPhysicsPreviewService service, string id, string name)
    {
        this.service = service;
        this.id = id;
        Themes.IasTools.Apply(this);
        InitializeComponent();
        BuildKinds();
        PartSearch.Attach(Parts, L.T("搜索分件名称或 ID"));
        if (Application.Current?.MainWindow is { IsLoaded: true } owner && owner != this) Owner = owner;
        Role.Text = name;
        Motion.SelectedIndex = 1;
        Before.Camera = After.Camera = camera;
        IasViewportPan.Attach(Stage, () => (Before.Camera, Before.ActualWidth), delta => { pan += delta; UpdateCamera(); });
        Before.Children.Add(left);
        After.Children.Add(right);
        Before.Children.Add(marks);
        timer.Tick += Tick;
        Before.SizeChanged += (_, _) => UpdateCamera();
    }

    private void ShowEnvironment(object sender, RoutedEventArgs args) => EnvironmentWindow.Show(this);

    private async void LoadParts(object sender, RoutedEventArgs args) => await ReloadPartsAsync();

    private async Task ReloadPartsAsync()
    {
        var token = lifetime.Token;
        comparison = clip = null;
        DropCandidate();
        ClearTextures();
        Parts.IsEnabled = false;
        Parts.ItemsSource = null;
        Activity.Visibility = MessageBox.Visibility = Visibility.Visible;
        Message.Text = L.T("正在读取角色和物理备份…");
        SetActions(false);
        try
        {
            var parts = await service.ReadPartsAsync(id, token);
            if (token.IsCancellationRequested) return;
            regionState = await service.ReadRegionsAsync(id, token);
            regions = regionState.Regions;
            if (token.IsCancellationRequested) return;
            if (parts.Count == 0) throw new InvalidDataException(L.T("默认外观没有可供预览的分件。"));
            Parts.ItemsSource = parts;
            Parts.IsEnabled = true;
            Parts.SelectedIndex = 0;
        }
        catch (Exception ex) when (!token.IsCancellationRequested) { Message.Text = L.Message(ex); Activity.Visibility = Visibility.Collapsed; }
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
        Motion.IsEnabled = Run.IsEnabled = ready;
        Optimize.IsEnabled = ready && candidate == null;
        Transport.IsEnabled = DisplayOptions.IsEnabled = MoreOptions.IsEnabled = ready && this.clip != null;
        Apply.IsEnabled = ready && (generated != null || candidate == null && this.clip?.CanApply == true);
        Export.IsEnabled = ready && (generated != null || candidate == null && this.clip?.Improved == true);
        var clip = Shown;
        CrossingPeak.IsEnabled = ready && clip?.CrossingFrame != null;
        StretchPeak.IsEnabled = ready && clip?.StretchFrame != null;
        ExtraPeak.IsEnabled = ready && clip?.ExtraStretch != null;
        JumpPeak.IsEnabled = ready && clip?.JumpFrame != null;
        SkinPeak.IsEnabled = ready && clip?.SkinStep is { Mm: >= .05 };
        ShowReview.IsEnabled = ready && clip?.Reviews.Count > 0;
        var history = this.clip?.Subject is { IsOutfit: true } part ? service.PhysicsHistory(part) : default;
        Undo.IsEnabled = ready && history.CanUndo;
        Restore.IsEnabled = ready && history.CanRestore;
        idle = ready;
        UpdateEdit();
    }

    private async void ApplyTest(object sender, RoutedEventArgs args) =>
        await (candidate != null ? ApplyCandidateAsync() : ChangeAsync(IasPhysicsEdit.Apply));
    private async void UndoTest(object sender, RoutedEventArgs args) => await ChangeAsync(IasPhysicsEdit.Undo);
    private async void RestoreTest(object sender, RoutedEventArgs args) => await ChangeAsync(IasPhysicsEdit.Restore);

    private async Task ChangeAsync(IasPhysicsEdit edit)
    {
        if (clip is not { IsOutfit: true } current || pending != null || lifetime.IsCancellationRequested) return;
        Stop();
        string action = edit switch
        {
            IasPhysicsEdit.Apply => L.T("应用这组物理参数并备份当前配置"),
            IasPhysicsEdit.Undo => L.T("撤销上一次应用"),
            _ => L.T("恢复首次调整前的物理")
        };
        if (AppDialog.Show(this, L.F($"为『{Role.Text}』{action}？\n已启用的角色会重新部署。保留原骨架、蒙皮和启停状态。"),
            L.T("确认角色物理变更"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = job;
        Parts.IsEnabled = false;
        SetActions(false);
        CancelJob.Visibility = Visibility.Visible;
        bool refresh = false;
        try
        {
            var progress = new Progress<IasPageProgress>(p => { if (pending == job) Status.Text = L.Message(p.Title); });
            var result = await service.ChangePhysicsAsync(id, current, edit, progress, job.Token);
            Status.Text = L.Message(result.Message);
            Status.ToolTip = string.Join("\n", result.Warnings.Prepend(result.Message).Select(L.Message));
            refresh = result.Success;
            if (!refresh) Say(L.Message(result.Message));
        }
        catch (OperationCanceledException) { Status.Text = L.T("已取消物理变更。"); }
        catch (Exception ex) { Say(L.Message(ex)); Status.Text = L.T("物理变更失败"); }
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
        var made = generated == null ? null : candidate;
        if (clip is not { } current || made == null && !current.Improved || pending != null) return;
        var dialog = new IasFilePicker(this, L.T("另存为新包"), [".zip"], saveAs: L.T("IAS-物理调整.zip"));
        if (dialog.ShowDialog() != true) return;
        Stop();
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = job;
        Parts.IsEnabled = false;
        SetActions(false);
        CancelJob.Visibility = Visibility.Visible;
        Say(L.T("正在写入副本并回读物理资源…"));
        try
        {
            if (made != null) await service.ExportCandidateAsync(made, dialog.FileName, job.Token);
            else await service.ExportPhysicsAsync(id, current, dialog.FileName, job.Token);
            said = L.F($"已另存为 {dialog.FileName}。原角色未更改。");
        }
        catch (OperationCanceledException) { said = L.T("已取消导出。"); }
        catch (Exception ex) { said = L.Message(ex); }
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
        if (!sameSubject) ForgetSelection();
        generated = null;
        said = null;
        focusEdge = null;
        extraMarker = null;
        stepMarker = null;
        clip = null;
        lastBind = null;
        left.Content = right.Content = null;
        SetActions(false);
        ShowReview.Visibility = Visibility.Collapsed;
        Status.ToolTip = null;
        Status.Text = optimize ? L.T("正在试算 · 不会改动原件") : L.T("离线试算 · 应用前不会改动原件");
        CancelJob.Visibility = Visibility.Visible;
        Scope.Text = Details.Text = "";
        Activity.Visibility = MessageBox.Visibility = Visibility.Visible;
        Message.Text = L.T("正在读取蒙皮并计算物理动作…");
        Metrics.Text = TimeLabel.Text = LeftContact.Text = RightContact.Text = "";
        Timeline.Value = 0;
        try
        {
            var (version, game) = FindGame();
            var motion = Motion.SelectedIndex;
            var gameData = service.PreviewGameData;
            var previousComparison = optimize ? null : comparison;
            var progress = new Progress<string>(text => { if (pending == work && !ct.IsCancellationRequested) Message.Text = L.Message(text); });
            var result = await Task.Run(() => IasStandardConverter.TestPhysicsAsync(part, motion, game, ct,
                optimize, optimize, gameData, progress, previousComparison), ct);
            ct.ThrowIfCancellationRequested();
            if (pending != work) return;
            IasPhysicsScene? trial = null;
            if (candidate is { } waiting && part.IsOutfit)
                trial = await Task.Run(() => IasStandardConverter.TestPhysicsAsync(waiting.Outfit, motion, game, ct, false, false, gameData, progress), ct);
            var regionPicker = part.IsOutfit && regionState.Reason == null
                ? selection is { } known && sameSubject ? known : await Task.Run(() => new IasPhysicsSelection(result.Model, ct), ct) : null;
            ct.ThrowIfCancellationRequested();
            if (pending != work) return;
            clip = result;
            generated = trial;
            selection = regionPicker;
            (comparison, var attemptedComparison) = UpdateComparison(result, previousComparison, optimize);
            if (sameSubject) UpdateCamera();
            else ResetCamera();
            Timeline.Maximum = result.Count - 1;
            timer.Interval = TimeSpan.FromSeconds(result.Interval);
            NameSides();
            Metrics.Text = L.F($"IAS {version}   ·   {result.Chains} 条链   ·   {result.Bones} 个骨槽   ·   {result.Colliders} 个碰撞体");
            if (result.Actions > 1)
                Metrics.Text += L.F($"   ·   {result.Actions} 个动作   ·   {result.Rounds} 轮 / {result.Trials} 组试算   ·   {result.Reviewed} 组网格复检");
            var review = result.Reviews.FirstOrDefault(r => r.Motion == motion);
            actionDetails = (result.PreviewOnlyReason == null ? "" : L.Message(result.PreviewOnlyReason) + "\n")
                + L.Message(result.Assessment()) + "\n"
                + (result.HasComparison ? L.F($"原版  {L.Message(result.Summary(false))}\n试算  {L.Message(result.Summary(true))}") : L.Message(result.Summary(false)))
                + (review != null ? "\n" + L.Message(review.Describe()) : result.OriginalSurface is { } surface ? "\n" + L.Message(surface.Describe()) : "")
                + (result.Details.Length > 0 ? "\n" + L.Message(result.Details) : "");
            ShowReview.Visibility = result.Reviews.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ExtraPeak.Visibility = result.ExtraStretch == null ? Visibility.Collapsed : Visibility.Visible;
            ExtraPeak.ToolTip = result.ExtraStretch is { } extra
                ? L.F($"定位第 {extra.Frame} 帧同一条边。右侧比左侧多拉长 {extra.Mm:0.0} mm。相对绑定姿势计算，缩短部分不计入拉伸。")
                : null;
            DisplayDetails(false);
            CrossingPeak.ToolTip = result.CrossingFrame is { } peak
                ? L.F($"暂停在抽查中新增交线最长的第 {peak} 帧，显示红色交线。") : L.T("没有测到新增交线。");
            StretchPeak.ToolTip = result.StretchFrame is { } edge
                ? L.F($"暂停在抽查中边长变化最大的第 {edge} 帧并放大该处，双击复位。") : L.T("未测到明显的动态网格形变。");
            JumpPeak.ToolTip = result.JumpFrame is { } jump
                ? L.F($"暂停在{(motion == 3 ? L.T("步行全段") : L.T("1.5 秒后"))}{(result.HasWeightedMotion ? L.T("带权") : L.T("全部"))}关节变化最大的第 {jump} 帧，显示骨链。") : L.T("未测到关节跳变。");
            SkinPeak.ToolTip = result.SkinStep is { Mm: >= .05 } step
                ? L.F($"每 1/15 秒比较各链驱动的表面。定位第 {step.Frame-2}–{step.Frame} 帧，黄线标记峰值区域内位移最大的同一顶点，实心点为终点。")
                : L.T("未测到明显的蒙皮跳变。");
            Scope.Text = (part.LayoutIssue is { } issue ? L.Message(issue) : (part.IsOutfit ? L.Message(part.Label) + L.T("，分件同步离线求解。") : L.T("单件测试。")))
                + (motion == 3 ? L.T("步行关节已扣除主动动作，蒙皮包含主动动作。") : L.T("关节跳变从 1.5 秒起算，蒙皮跳变覆盖全段。"))
                + L.T(" 交线包含背面及透明区域，长度不代表穿入深度。");
            if (result.PreviewOnlyReason != null)
                Status.Text = L.T("补链未通过复检 · 仅供对照，保留原版");
            else if (result.Improved)
                Status.Text = result.CanApply ? L.T("候选已通过全身复检 · 切换动作可继续对照")
                    : part.IsOutfit ? L.T("未核验步行 · 可另存，暂不能应用") : L.T("单件试算 · 请选择完整角色复检后再应用");
            else if (attemptedComparison) Status.Text = L.T("保留原版 · 未找到通过检查的候选");
            MessageBox.Visibility = Visibility.Collapsed;
            if (textureSubject != part) LoadTextures(part,result.Model,gameData);
            if (trial != null && trialTextures == null) LoadTrialTextures(trial, gameData);
            DrawFrame();
            Start();
        }
        catch (Exception ex)
        {
            if (pending == work)
            {
                Status.Text = ct.IsCancellationRequested ? L.T("已取消 · 原件保持不变") : L.T("本次测试未完成");
                Message.Text = ct.IsCancellationRequested ? L.T("已取消测试，可重新测试或切换动作。") : L.Message(ex);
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
        ShowReview.Content = checks ? L.T("当前动作") : L.T("各动作对照");
        Details.Text = checks && clip != null
            ? string.Join("\n", clip.Reviews.Select(r => L.Message(r.Describe()))) : actionDetails;
        DetailScroll.ScrollToHome();
    }

    private void ToggleReview(object sender, RoutedEventArgs args) => DisplayDetails(!viewingChecks);

    private void FocusCrossing(object sender, RoutedEventArgs args)
    {
        if (Shown?.CrossingFrame is not { } frame) return;
        Stop();
        ShowContacts.IsChecked = true;
        UpdateOverlay(ShowContacts, frame);
    }

    private void FocusJump(object sender, RoutedEventArgs args)
    {
        if (Shown?.JumpFrame is not { } frame) return;
        Stop();
        ShowBones.IsChecked = true;
        ShowLevers.IsChecked = !Shown.HasWeightedMotion;
        UpdateOverlay(ShowBones, frame);
    }

    private void FocusStretch(object sender, RoutedEventArgs args)
    {
        if (Shown?.StretchFrame is not { } frame) return;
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
        if (Shown?.SkinStep is not { } step) return;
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
        ShowTextures.ToolTip = null;
    }

    private async void LoadTextures(IasPreviewPart part, IasFitModel model, string? gameData)
    {
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        textureJob = job;
        textureSubject = part;
        ShowTextures.ToolTip = L.T("正在读取底色贴图…");
        var ct = job.Token;
        try
        {
            var loaded = await ReadTexturesAsync(part,model,gameData,ct);
            if (ct.IsCancellationRequested || textureJob != job) return;
            textures = loaded.Materials.Count == 0 ? null : loaded;
            ShowTextures.ToolTip = textures == null ? L.T("没有可用的底色贴图，显示素模。") : L.F($"已读取 {loaded.Materials.Count} 组底色贴图。显示会动的部位时临时隐藏。");
            displayRevision++;
            DrawFrame();
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || textureJob != job) return;
            ShowTextures.ToolTip = L.T("底色贴图读取失败，显示素模。") + "\n" + L.Message(ex);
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
        var material = new DiffuseMaterial(new SolidColorBrush(dynamicView ? Color.FromRgb(106, 222, 205) : Color.FromRgb(180, 199, 222)));
        var gradient = new LinearGradientBrush { StartPoint = new(0,0), EndPoint = new(1,0), MappingMode = BrushMappingMode.Absolute };
        gradient.GradientStops.Add(new(Color.FromRgb(45, 67, 110), 0));
        gradient.GradientStops.Add(new(Color.FromRgb(54, 214, 200), .5));
        gradient.GradientStops.Add(new(Color.FromRgb(255, 211, 88), 1));
        var heatMaterial = new DiffuseMaterial(gradient);
        IasPreviewMaterials.Draw(group,model,weights == null ? material : heatMaterial,textures,direction,ct,
            weights == null ? null : i => Heat.GetValue(weights[i], channels =>
            {
                var coordinates = new PointCollection(channels.Select(w => new Point(w, .5)));
                coordinates.Freeze();
                return coordinates;
            }));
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
        Legend.Text = ShowWeights.IsChecked == true ? L.T("深蓝 0%  ·  青色 50%  ·  黄色 100%") :
            ShowContacts.IsChecked == true ? L.T("红色为新增交线，橙色为已有接缝") : "";
        Legend.Visibility = Legend.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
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
        var trial = generated;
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
        var trialPaint = ShowTextures.IsChecked == true ? trialTextures : null;
        var marker = stepMarker?.Frame == index ? stepMarker : null;
        // The generated character has its own mesh, so faces are compared by view and not by number.
        Rendered RenderTrial(IasPhysicsScene scene)
        {
            int at = Math.Min(index, scene.Count - 1);
            var pose = scene.Frame(at, token);
            var intersections = contacts || stretch ? scene.Contacts(pose, token) : null;
            var guides = bones || capsules || levers
                ? scene.Lines(at, true).Where(l => l.Radius > 0 ? capsules : l.Lever ? levers : bones).ToArray() : [];
            IasPhysicsLine? step = null;
            if (marker != null)
                step = new(scene.Frame(Math.Max(0, at - 2), token).Meshes[marker.Mesh].Points[marker.Vertex],
                    pose.Meshes[marker.Mesh].Points[marker.Vertex], 0);
            return new(Draw(pose, true, token, weights == null ? null : scene.Weights, trialPaint, direction), guides, intersections, pose, step);
        }
        Rendered Render(bool candidate, bool walkOnly = false)
        {
            IasFitModel Pose(int t) => walkOnly ? current.WalkFrame(t, token) : current.Frame(t, token, candidate);
            var pose = Pose(index);
            var intersections = contacts || stretch ? current.Contacts(pose, token) : null;
            var guides = !walkOnly && (bones || capsules || levers)
                ? current.Lines(index, candidate).Where(l => l.Radius > 0 ? capsules : l.Lever ? levers : bones).ToArray() : [];
            IasPhysicsLine? step = null;
            if (marker != null && trial == null)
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
            string label = !contacts ? "" : frame.Complete ? L.F($"新增交线 {frame.NewMm:0.0} mm") : L.T("交线检查未完成");
            if (edge != null)
                label += (label == "" ? "" : "  ·  ") + L.F($"边长 {edge.ChangeMm:+0.0;-0.0;0.0} mm");
            return label;
        }
        try
        {
            bool renderBind = lastBind != current || lastDisplay != revision;
            var (scene, baseline) = await Task.Run(() =>
            {
                var reference = trial != null || current.HasComparison ? Render(false) : current.HasWalkReference ? Render(false, walkOnly: true) : renderBind
                    ? new Rendered(Draw(current.Model, false, token, originalWeights, paint, direction), [], null, current.Model) : null;
                return (trial != null ? RenderTrial(trial) : Render(true), reference);
            }, token);
            if (!token.IsCancellationRequested && clip == current && generated == trial && revision == displayRevision)
            {
                // The maximum in the proposed frame may occur on a different
                // triangle. Compare the very same vertices in both viewports.
                var edge = !stretch ? null : extraMarker?.Frame == index ? extraMarker.Edge
                    : (baseline?.Frame?.StretchMm ?? 0) > (scene.Frame?.StretchMm ?? 0)
                        ? baseline?.Frame?.WorstEdge : scene.Frame?.WorstEdge;
                var leftEdge = (trial != null && stretch ? baseline?.Frame?.WorstEdge : edge)?.At((baseline?.Pose ?? current.Model).Meshes);
                var rightEdge = (trial != null && stretch ? scene.Frame?.WorstEdge : edge)?.At(scene.Pose.Meshes);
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
                    leftPose = baseline.Pose;
                    DrawMarks();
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
                Message.Text = L.Message(ex);
                clip = null;
                SetActions(true);
            }
        }
        finally
        {
            drawing = false;
            if (clip != current || generated != trial || (int)Timeline.Value != index || displayRevision != revision) DrawFrame();
        }
    }

    private void Tick(object? sender, EventArgs args)
    {
        if (drawing) return;
        if (Timeline.Value >= Timeline.Maximum && Loop.IsChecked == true) Start();
        else if (Timeline.Value >= Timeline.Maximum) Stop();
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
        Play.Content = L.T("暂停");
        timer.Start();
    }

    private void Stop() { timer.Stop(); Play.Content = L.T("播放"); }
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
        camera.Position += IasViewportPan.Offset(direction, pan);
        bool rotated = camera.LookDirection != direction;
        camera.LookDirection = direction;
        camera.UpDirection = new(0, 0, 1);
        camera.Width = radius * 1.1 * scale * Math.Max(1, Before.ActualWidth / Before.ActualHeight);
        LeftOverlay.InvalidateVisual();
        RightOverlay.InvalidateVisual();
        if (rotated) DrawMarks();
        if (rotated && textures?.Masked.Count > 0 && ShowTextures.IsChecked == true && ShowWeights.IsChecked != true)
        {
            displayRevision++;
            DrawFrame();
        }
    }

    private void BeginDrag(object sender, MouseButtonEventArgs args)
    {
        drag = args.GetPosition(Stage);
        if (CanPick && args.GetPosition(Before) is var start && start.X >= 0 && start.X < Before.ActualWidth)
        {
            pickStart = start;
            Stop();
            Stage.CaptureMouse();
            return;
        }
        if (args.ClickCount == 2) { ResetCamera(); return; }
        Stage.CaptureMouse();
    }
    private void EndDrag(object sender, MouseButtonEventArgs args)
    {
        if (!Stage.IsMouseCaptured) return;
        Stage.ReleaseMouseCapture();
        Band.Visibility = Visibility.Collapsed;
        if (pickStart is not { } start) return;
        pickStart = null;
        if (BoxMode.IsChecked == true) SelectBox(start, args.GetPosition(Before), Keyboard.Modifiers);
        else SelectAt(start, Keyboard.Modifiers);
    }
    private void Rotate(object sender, MouseEventArgs args)
    {
        if (!Stage.IsMouseCaptured) return;
        var p = args.GetPosition(Stage);
        if (pickStart is { } start)
        {
            if (BoxMode.IsChecked == true) { ShowBand(start, args.GetPosition(Before)); return; }
            // A press that moves turns the view, so picking never needs a mode change.
            if ((p - drag).Length < 5) return;
            pickStart = null;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            pan += IasViewportPan.Delta(p - drag, camera.Width, Before.ActualWidth);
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
        DropCandidate();
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
