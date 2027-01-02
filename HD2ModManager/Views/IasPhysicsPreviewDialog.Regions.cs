using TextureSet = HD2ModManager.Views.IasPreviewMaterials.TextureSet;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2ModCore.Ias;
using HD2ModCore.Localization;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2ModManager.Views;

/// <summary>物理调整的“修改”部分：选区域、选类型、生成、应用。</summary>
public partial class IasPhysicsPreviewDialog
{
    private readonly ModelVisual3D marks = new();
    private IasRegionState regionState = new([], false, null);
    // What the picture shows. Differs from the saved regions while a candidate waits.
    private IReadOnlyList<IasPhysicsRegion> regions = [];
    private IReadOnlyList<string>? sourceFiles;
    private IasPhysicsCandidate? candidate;
    private IasPhysicsScene? generated;
    private TextureSet? trialTextures;
    private IasPhysicsSelection? selection;
    private readonly HashSet<int> selected = [];
    private IasFitModel? leftPose;
    private Point? pickStart;
    private IasPhysicsKind? kind;
    private bool idle;
    private string? said;

    private IasPhysicsScene? Shown => generated ?? clip;
    private bool CanEdit => idle && clip != null && selection != null && regionState.Reason == null;
    private bool CanPick => CanEdit && TurnMode.IsChecked != true;

    internal static string KindName(IasPhysicsKind kind) => kind switch
    {
        IasPhysicsKind.Skirt => L.T("裙子"),
        IasPhysicsKind.Hair => L.T("头发"),
        IasPhysicsKind.Ribbon => L.T("飘带"),
        IasPhysicsKind.Sleeve => L.T("袖子"),
        IasPhysicsKind.Cape => L.T("披风"),
        IasPhysicsKind.Ornament => L.T("挂件"),
        _ => L.T("去掉物理")
    };

    private static string FirmnessName(IasPhysicsFirmness firmness) => firmness switch
    {
        IasPhysicsFirmness.Softer => L.T("更软"),
        IasPhysicsFirmness.Stiffer => L.T("更硬"),
        _ => L.T("标准")
    };

    private void BuildKinds()
    {
        foreach (var value in Enum.GetValues<IasPhysicsKind>())
        {
            var button = new ToggleButton
            {
                Content = KindName(value), Tag = value, IsEnabled = false,
                Margin = new(value == IasPhysicsKind.Remove ? 10 : 0, 0, 6, 0)
            };
            button.Click += (_, _) =>
            {
                kind = button.IsChecked == true ? value : null;
                said = null;
                UpdateEdit();
            };
            Kinds.Children.Add(button);
        }
        UpdateEdit();
    }

    private void Say(string text)
    {
        said = text;
        UpdateEdit();
    }

    private void UpdateEdit()
    {
        bool edit = CanEdit;
        TurnMode.IsEnabled = PickMode.IsEnabled = BoxMode.IsEnabled = Firmness.IsEnabled = edit;
        ClearPick.IsEnabled = edit && selected.Count > 0;
        foreach (ToggleButton button in Kinds.Children)
        {
            button.IsEnabled = edit;
            button.IsChecked = Equals(button.Tag, kind);
        }
        Generate.IsEnabled = edit && selected.Count > 0 && kind != null;
        PickCount.Text = selection == null || selected.Count == 0 ? L.T("还没选区域")
            : L.F($"已选 {selected.Select(selection.PieceOf).Distinct().Count()} 块布料");
        Gesture.Text = !edit || TurnMode.IsChecked == true ? L.T("拖动旋转    ·    中键或 Shift 拖动平移    ·    滚轮缩放    ·    双击复位")
            : PickMode.IsChecked == true ? L.T("点一下选中整块    ·    Shift 点加选    ·    Alt 点去掉    ·    拖动旋转")
            : L.T("拖出方框选中框内布料    ·    Shift 加选    ·    Alt 去掉");
        Stage.Cursor = CanPick ? Cursors.Cross : null;
        Hint.Text = said ?? regionState.Reason ?? (clip is { IsOutfit: false } ? L.T("请在“分件”里选完整角色，再选区域。")
            : selected.Count == 0 ? L.T("选“点选布料”点一下裙子，或用“框选”拉一个框。")
            : kind is not { } chosen ? L.T("再选一种物理类型。")
            : chosen == IasPhysicsKind.Remove ? L.T("选中的部位会固定在身上，不再摆动。")
            : L.F($"可以生成{KindName(chosen)}物理了。"));

        Made.Children.Clear();
        foreach (var region in regions)
        {
            var label = region.Kind == IasPhysicsKind.Remove ? KindName(region.Kind) : $"{KindName(region.Kind)} · {FirmnessName(region.Firmness)}";
            var chip = new Button
            {
                Content = label + "  ×", IsEnabled = edit, Margin = new(0, 0, 6, 4), ToolTip = L.T("删除这一处，按其余选区重新生成。"),
                Style = (Style)FindResource("AppTagChipButton")
            };
            chip.Click += async (_, _) => await RegenerateAsync(regions.Where(r => !ReferenceEquals(r, region)).ToArray(), null);
            Made.Children.Add(chip);
        }
        MadeScroll.Visibility = regions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void NameSides()
    {
        if (clip is not { } scene) return;
        LeftLabel.Text = generated != null ? L.T("原来") : scene.HasComparison ? L.T("原来的物理") : scene.HasWalkReference ? L.T("仅步行动作") : L.T("绑定姿势");
        if (selection != null) LeftLabel.Text += L.T(" · 在这里选区域");
        RightLabel.Text = generated != null ? L.T("调整后") : scene.PreviewOnlyReason != null ? L.T("补链试算 · 只读")
            : scene.Improved ? L.T("调整后") : L.T("现在的物理");
    }

    private void ToggleMore(object sender, RoutedEventArgs args) =>
        MorePanel.Visibility = More.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void ChangeMode(object sender, RoutedEventArgs args)
    {
        foreach (var mode in new[] { TurnMode, PickMode, BoxMode }) mode.IsChecked = mode == sender;
        // Cloth that swings away from the cursor cannot be picked.
        if (sender != TurnMode) Stop();
        said = null;
        UpdateEdit();
    }

    private void ClearSelection(object sender, RoutedEventArgs args)
    {
        ForgetSelection();
        UpdateEdit();
    }

    private void ForgetSelection()
    {
        selected.Clear();
        said = null;
        DrawMarks();
    }

    private void ShowBand(Point a, Point b)
    {
        double x0 = Math.Clamp(Math.Min(a.X, b.X), 0, Before.ActualWidth), x1 = Math.Clamp(Math.Max(a.X, b.X), 0, Before.ActualWidth);
        double y0 = Math.Clamp(Math.Min(a.Y, b.Y), 0, Before.ActualHeight), y1 = Math.Clamp(Math.Max(a.Y, b.Y), 0, Before.ActualHeight);
        Band.Margin = new(Before.Margin.Left + x0, Before.Margin.Top + y0, 0, 0);
        Band.Width = x1 - x0;
        Band.Height = y1 - y0;
        Band.Visibility = Visibility.Visible;
    }

    private Func<Vec3, (double X, double Y, double Depth)> Projection()
    {
        var look = camera.LookDirection;
        look.Normalize();
        var across = Vector3D.CrossProduct(look, camera.UpDirection);
        across.Normalize();
        var up = Vector3D.CrossProduct(across, look);
        var eye = camera.Position;
        double width = Before.ActualWidth, height = Before.ActualHeight, pixels = width / camera.Width;
        return p =>
        {
            var d = new Point3D(p.X, p.Y, p.Z) - eye;
            return (width / 2 + Vector3D.DotProduct(d, across) * pixels, height / 2 - Vector3D.DotProduct(d, up) * pixels, Vector3D.DotProduct(d, look));
        };
    }

    private int[] View(IasPhysicsSelection cloth, IasFitModel pose, out int width, out int height)
    {
        width = Math.Max(1, (int)Before.ActualWidth);
        height = Math.Max(1, (int)Before.ActualHeight);
        return cloth.Rasterize(pose, width, height, Projection(), lifetime.Token);
    }

    internal void SelectAt(Point at, ModifierKeys keys)
    {
        if (!CanPick || selection is not { } cloth || leftPose is not { } pose) return;
        var view = View(cloth, pose, out int width, out int height);
        int x = (int)at.X, y = (int)at.Y;
        int face = x >= 0 && y >= 0 && x < width && y < height ? view[y * width + x] : -1;
        if (face < 0) return;
        if (cloth.IsBody(face)) { Say(L.T("这里是身体，不能当布料。请选衣服、头发或饰品。")); return; }
        Choose(cloth.Faces(cloth.PieceOf(face)), keys);
    }

    internal void SelectBox(Point a, Point b, ModifierKeys keys)
    {
        // A click without a drag means the piece under it.
        if ((a - b).Length < 5) { SelectAt(a, keys); return; }
        if (!CanPick || selection is not { } cloth || leftPose is not { } pose) return;
        var view = View(cloth, pose, out int width, out int height);
        var faces = cloth.Box(pose, view, width, height, Projection(),
            (Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)), out bool body);
        if (faces.Count == 0)
        {
            if (body) Say(L.T("这里是身体，不能当布料。请选衣服、头发或饰品。"));
            return;
        }
        Choose(faces, keys);
    }

    private void Choose(IEnumerable<int> faces, ModifierKeys keys)
    {
        if ((keys & ModifierKeys.Alt) != 0) selected.ExceptWith(faces);
        else
        {
            if ((keys & ModifierKeys.Shift) == 0) selected.Clear();
            selected.UnionWith(faces);
        }
        said = null;
        DrawMarks();
        UpdateEdit();
    }

    /// <summary>选中的面盖一层绿色。它是另一层画面，不碰底色贴图。</summary>
    private void DrawMarks()
    {
        if (selected.Count == 0 || selection is not { } cloth || leftPose is not { } pose) { marks.Content = null; return; }
        var toward = camera.LookDirection * -.002;
        var paint = new MaterialGroup();
        paint.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(150, 40, 220, 130))));
        paint.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromArgb(70, 40, 220, 130))));
        var group = new Model3DGroup();
        foreach (var (mesh, indices) in cloth.Group(selected))
        {
            var points = pose.Meshes[mesh].Points;
            group.Children.Add(new GeometryModel3D(new MeshGeometry3D
            {
                Positions = new(points.Select(p => new Point3D(p.X, p.Y, p.Z) + toward)),
                TriangleIndices = new(indices)
            }, paint) { BackMaterial = paint });
        }
        group.Freeze();
        marks.Content = group;
    }

    private void DropCandidate()
    {
        candidate?.Dispose();
        candidate = null;
        generated = null;
        trialTextures = null;
    }

    private static (string Version, string Game) FindGame()
    {
        var client = IasOfficialClient.Find();
        var game = client?.Directory is { } directory ? IasOfficialClient.GamePackage(directory) : null;
        if (client is null || game is null || !File.Exists(game))
            throw new InvalidOperationException(L.T("没有找到本机 IAS 客户端的 Game.zip，无法启动离线测试。"));
        return ($"{client.Version}", game);
    }

    private static Task<TextureSet> ReadTexturesAsync(IasPreviewPart part, IasFitModel model, string? gameData, CancellationToken ct) => Task.Run(async () =>
    {
        var maps = await IasStandardConverter.ReadPreviewTexturesAsync(part, model, gameData, ct);
        AnimeTone? tone = null;
        try { tone = AnimeTone.Read(part, ct); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning($"物理调整使用未调色底图：{ex.Message}");
        }
        return IasPreviewMaterials.Prepare(maps, tone, part.Hair, ct);
    }, ct);

    private async void LoadTrialTextures(IasPhysicsScene scene, string? gameData)
    {
        try
        {
            var loaded = await ReadTexturesAsync(scene.Subject!, scene.Model, gameData, lifetime.Token);
            if (lifetime.IsCancellationRequested || candidate?.Outfit != scene.Subject) return;
            trialTextures = loaded.Materials.Count == 0 ? null : loaded;
            displayRevision++;
            DrawFrame();
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning($"物理调整读取候选贴图失败：{ex.Message}"); }
    }

    private async void GenerateRegion(object sender, RoutedEventArgs args)
    {
        if (!CanEdit || selected.Count == 0 || kind is not { } chosen) return;
        IasPhysicsRegion region;
        try { region = selection!.ToRegion(selected, chosen, (IasPhysicsFirmness)Math.Max(0, Firmness.SelectedIndex)); }
        catch (InvalidDataException ex) { Say(L.Message(ex)); return; }
        await RegenerateAsync([.. regions.Where(r => !region.Covers(r)), region], chosen);
    }

    /// <summary>按这组选区从原始模型重转一份候选，自动试跑，放在右边。库里的角色不动。</summary>
    private async Task RegenerateAsync(IReadOnlyList<IasPhysicsRegion> next, IasPhysicsKind? made)
    {
        if (!CanEdit || pending != null || clip?.Subject is not { } part) return;
        if (next.SequenceEqual(regionState.Regions))
        {
            // Back at what the character already has.
            DropCandidate();
            regions = regionState.Regions;
            await RunTestAsync();
            return;
        }
        if (regionState.NeedsSource && sourceFiles == null)
        {
            var picker = new IasFilePicker(this, L.T("选择这个角色的原始模型包"), [".zip", ".unitypackage", ".fbx", ".vrm", ".glb", ".blend"]);
            if (picker.ShowDialog() != true) return;
            sourceFiles = picker.FileNames;
        }
        Stop();
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = job;
        var ct = job.Token;
        Parts.IsEnabled = false;
        SetActions(false);
        CancelJob.Visibility = Visibility.Visible;
        Grid.SetColumn(MessageBox, 1);
        Grid.SetColumnSpan(MessageBox, 1);
        MessageBox.Visibility = Activity.Visibility = Visibility.Visible;
        Message.Text = L.T("正在从原始模型重新生成…");
        Say(made is { } name && name != IasPhysicsKind.Remove ? L.F($"正在生成{KindName(name)}，并试跑急转、急停和走路…") : L.T("正在按选区重新生成，并试跑急转、急停和走路…"));
        IasPhysicsCandidate? fresh = null;
        string outcome;
        try
        {
            var (_, game) = FindGame();
            var progress = new Progress<IasPageProgress>(p => { if (pending == job) Message.Text = L.Message(p.Title); });
            (var result, fresh) = await service.GeneratePhysicsAsync(part, next, sourceFiles, progress, ct);
            ct.ThrowIfCancellationRequested();
            if (fresh == null) throw new InvalidDataException(result.Message);
            var motion = Motion.SelectedIndex;
            var gameData = service.PreviewGameData;
            var text = new Progress<string>(p => { if (pending == job) Message.Text = L.Message(p); });
            var subject = fresh.Outfit;
            var trial = await Task.Run(() => IasStandardConverter.TestPhysicsAsync(subject, motion, game, ct, false, false, gameData, text), ct);
            ct.ThrowIfCancellationRequested();
            DropCandidate();
            (candidate, fresh) = (fresh, null);
            generated = trial;
            regions = next;
            comparison = null;
            kind = null;
            ForgetSelection();
            Timeline.Maximum = Math.Min(clip.Count, trial.Count) - 1;
            Timeline.Value = 0;
            displayRevision++;
            NameSides();
            LoadTrialTextures(trial, gameData);
            Status.Text = L.T("还没应用 · 角色保持原样");
            Status.ToolTip = result.Warnings.Count > 0 ? string.Join("\n", result.Warnings.Select(L.Message)) : null;
            outcome = candidate!.Warnings.FirstOrDefault(w => w.EndsWith(IasPhysicsRegion.MissedNote, StringComparison.Ordinal)) is { } missed ? L.Message(missed)
                : made is null ? L.T("已重新生成并试跑。右边播放看效果，满意再点“应用到角色”。")
                : made == IasPhysicsKind.Remove ? L.T("选中的部位已固定。右边播放看效果，满意再点“应用到角色”。")
                : L.F($"{KindName(made.Value)}已生成并试跑。右边播放看效果，满意再点“应用到角色”。");
        }
        catch (Exception) when (ct.IsCancellationRequested) { outcome = L.T("已取消生成，角色保持原样。"); }
        catch (Exception ex) { outcome = L.Message(ex); }
        finally
        {
            fresh?.Dispose();
            pending = null;
        }
        if (lifetime.IsCancellationRequested) return;
        CancelJob.Visibility = MessageBox.Visibility = Activity.Visibility = Visibility.Collapsed;
        Grid.SetColumn(MessageBox, 0);
        Grid.SetColumnSpan(MessageBox, 2);
        Parts.IsEnabled = true;
        said = outcome;
        SetActions(true);
        DrawFrame();
        if (generated != null) Start();
    }

    private async Task ApplyCandidateAsync()
    {
        if (candidate is not { } chosen || generated == null || pending != null || clip?.Subject is not { } part) return;
        Stop();
        var text = L.F($"把调整后的物理应用到『{Role.Text}』？\n角色会换成从原始模型重新转换的版本，原来的会先备份，可以随时撤销。");
        if (service.CanRestoreModel(part)) text += "\n" + L.T("在模型编辑器里做过的修改不会带过来，撤销后可以找回。");
        if (AppDialog.Show(this, text, L.T("应用到角色"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        using var job = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = job;
        Parts.IsEnabled = false;
        SetActions(false);
        CancelJob.Visibility = Visibility.Visible;
        bool refresh = false;
        try
        {
            var progress = new Progress<IasPageProgress>(p => { if (pending == job) Status.Text = L.Message(p.Title); });
            var result = await service.ApplyCandidateAsync(chosen, progress, job.Token);
            refresh = result.Success;
            Status.Text = L.Message(result.Message);
            Status.ToolTip = string.Join("\n", result.Warnings.Prepend(result.Message).Select(L.Message));
            if (!refresh) said = L.Message(result.Message);
        }
        catch (OperationCanceledException) { said = L.T("已取消物理变更。"); }
        catch (Exception ex) { said = L.Message(ex); }
        finally { pending = null; }
        if (lifetime.IsCancellationRequested) return;
        Parts.IsEnabled = true;
        CancelJob.Visibility = Visibility.Collapsed;
        SetActions(!refresh);
        if (refresh) await ReloadPartsAsync();
    }
}
