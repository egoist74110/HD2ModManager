using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

internal sealed partial class IasEditorWindow : Window
{
    private readonly Viewport3D view = new();
    private readonly OrthographicCamera camera = new();
    private readonly StackPanel layers = new();
    private readonly TextBlock status = new() { Text = L.T("正在读取 F4 外观和材质…"), TextWrapping = TextWrapping.Wrap };
    private readonly Slider thigh = ControlSlider(), round = ControlSlider(), chest = ControlSlider();
    private readonly Slider[] tuning = Enumerable.Range(0,6).Select(_=>ControlSlider()).ToArray();
    private ChestTuning Tuning => new(tuning[0].Value,tuning[1].Value,tuning[2].Value,tuning[3].Value,tuning[4].Value,tuning[5].Value);
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<(GeometryModel3D Model, MeshGeometry3D Geometry, IasFitMesh Mesh, int Index)> rows = [];
    private readonly HashSet<int> hidden = [];
    private readonly ComboBox materials = new();
    private readonly ComboBox pieces = new();
    private readonly Button pieceAction = new() { Margin = new Thickness(0,5,0,5) };
    private readonly Model3DGroup scene = new();
    private int[][] groups = [];
    private int current = -1;
    private readonly Material normal = new DiffuseMaterial(Brushes.LightSteelBlue);
    private readonly Material focus = new DiffuseMaterial(Brushes.Orange);
    private IasFitModel? source;
    private double angle = Math.PI;
    private double elevation;
    private Point? last;
    private Vector pan;
    private bool pending;
    private IasModelEdit previewed = new(0,0,0,[]);

    private static Slider ControlSlider() => new() { Minimum = -1, Maximum = 1, Value = 0, Margin = new Thickness(0,5,0,14) };

    internal IasEditorWindow(IIasPhysicsPreviewService service, string id, string name)
    {
        Themes.IasTools.Apply(this);
        Title = L.F($"模型编辑 · {name}");
        Width = 1080;
        Height = Math.Min(780, SystemParameters.WorkArea.Height);
        MinWidth = 620;
        MinHeight = 520;
        if (Application.Current?.MainWindow is { IsLoaded: true } owner && owner != this) Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new DockPanel();
        Content = panel;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(12) };
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        Button ActionButton(string label)
        {
            var button = new Button { Content = label, Padding = new Thickness(14,7,14,7),
                Margin = new Thickness(6,0,0,0), IsEnabled = false };
            actions.Children.Add(button);
            return button;
        }
        var restore = ActionButton(L.T("恢复原版"));
        var copy = ActionButton(L.T("另存为新角色"));
        var apply = ActionButton(L.T("保存并应用"));
        apply.SetResourceReference(StyleProperty, "AppPrimaryButton");
        var side = new DockPanel { Width = 288, Margin = new Thickness(18) };
        DockPanel.SetDock(side, Dock.Right);
        panel.Children.Add(side);
        var top = new StackPanel { Margin = new Thickness(0,0,8,0) };
        side.Children.Add(new ScrollViewer { Content = top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        top.Children.Add(status);
        var appearance = new ComboBox { ToolTip = L.T("切换预览不会更改游戏中的 F4 默认选择"), Margin = new Thickness(0,6,0,6), DisplayMemberPath = "Label" };
        top.Children.Add(IasChoiceSearch.Wrap(appearance, L.T("搜索外观")));
        var sockets = new Button { Content=L.T("装备挂点…"), IsEnabled=false, Margin=new Thickness(0,2,0,8), Padding=new Thickness(6) };
        top.Children.Add(sockets);
        var showColor = new CheckBox { Content=L.T("显示底色贴图"), IsChecked=true, IsEnabled=false };
        var colorStatus = new TextBlock { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,4,0,6) };
        top.Children.Add(showColor);
        top.Children.Add(colorStatus);
        AnimeTone? initialTone = null;
        var scale = ToneScale.Raw;
        var tones = new StackPanel { Visibility = Visibility.Collapsed };
        top.Children.Add(tones);
        var toneTitle = new TextBlock { Text = L.T("lilToon 渲染"), Margin = new Thickness(0,8,0,6) };
        tones.Children.Add(toneTitle);
        Slider Parameter(string label, double min, double max, StackPanel? parent=null)
        {
            var caption = new TextBlock();
            var slider = new Slider { Minimum=min, Maximum=max, TickFrequency=.01,
                IsSnapToTickEnabled=true, Margin=new Thickness(0,3,0,6) };
            void Refresh() => caption.Text = $"{label}   {slider.Value:F2}";
            slider.ValueChanged += (_,_) => Refresh();
            Refresh();
            (parent ?? tones).Children.Add(caption);
            (parent ?? tones).Children.Add(slider);
            return slider;
        }
        var gain = Parameter(L.T("亮度"),.05,1);
        var chroma = Parameter(L.T("饱和度"),0,2);
        var hairPanel = new StackPanel { Margin=new Thickness(0,6,0,0) };
        var hairSection = new Expander { Header=L.T("头发亮度"), Content=hairPanel, IsEnabled=false };
        tones.Children.Add(hairSection);
        var assign = new ComboBox { ItemsSource=new[]{L.T("普通选区"),L.T("点选刘海"),L.T("点选后发"),L.T("点选移出分组")},SelectedIndex=0 };
        hairPanel.Children.Add(assign);
        hairPanel.Children.Add(new TextBlock { Text=L.T("选择分组后左键点发束，共用底图的部件一起调整。右键旋转查看背面。"),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,6) });
        var front=Parameter(L.T("刘海亮度"),.05,1,hairPanel);
        var back=Parameter(L.T("后发亮度"),.05,1,hairPanel);
        var frontIds=new HashSet<ulong>();
        var backIds=new HashSet<ulong>();
        var clearHair=new Button { Content=L.T("清空分组，跟随整体亮度") };
        hairPanel.Children.Add(clearHair);
        var palette = new MaterialPalette(Parameter);
        tones.Children.Add(palette.Section);
        HairTone Hair() => new(scale.ReadBrightness(front.Value),scale.ReadBrightness(back.Value),frontIds.ToHashSet(),backIds.ToHashSet())
            { Colors=palette.Snapshot() };
        void UpdateHair()
        {
            hairSection.Header=L.F($"头发亮度 · 刘海 {frontIds.Count} / 后发 {backIds.Count}");
            front.IsEnabled=frontIds.Count!=0;
            back.IsEnabled=backIds.Count!=0;
            Recolor();
        }
        void ClearHair()
        {
            frontIds.Clear();
            backIds.Clear();
            assign.SelectedIndex=0;
            UpdateHair();
        }
        clearHair.Click+=(_,_)=>ClearHair();
        hairSection.Collapsed+=(_,_)=>assign.SelectedIndex=0;
        assign.SelectionChanged+=(_,_)=> { if (assign.SelectedIndex>0) SelectPart(null); };
        var exposure = new CheckBox { Content=L.T("自动曝光补偿") };
        tones.Children.Add(exposure);
        void SetTone(AnimeTone tone)
        {
            gain.Value = scale.ShowBrightness(tone.Brightness);
            chroma.Value = scale.ShowSaturation(tone.Saturation);
            exposure.IsChecked = tone.AutoExposure;
        }
        var defaults = new Button { Content=L.T("恢复 lilToon 默认值"), Margin=new Thickness(0,6,0,0) };
        defaults.Click += (_,_) => { palette.ResetAll(); SetTone(new AnimeTone()); ClearHair(); };
        tones.Children.Add(defaults);
        void Recolor() => RefreshTexturesAsync(showColor.IsChecked == true,
            initialTone == null ? null : new AnimeTone(scale.ReadBrightness(gain.Value),scale.ReadSaturation(chroma.Value)), colorStatus, Hair());
        front.ValueChanged += (_,_) => Recolor();
        back.ValueChanged += (_,_) => Recolor();
        gain.ValueChanged += (_,_) => Recolor();
        chroma.ValueChanged += (_,_) => Recolor();
        showColor.Checked += (_,_) => Recolor();
        showColor.Unchecked += (_,_) => Recolor();
        palette.Changed += Recolor;
        palette.Section.Expanded += (_,_) =>
        {
            hairSection.IsExpanded=false;
            SelectPart(null);
            showColor.IsChecked=true;
        };
        hairSection.Expanded += (_,_) => palette.Section.IsExpanded=false;
        void UpdateChoices() => palette.Load(groups.Select((group,i) =>
            (i+1,rows[group[0]].Mesh.MaterialId,rows[group[0]].Mesh.MaterialSlot)),maps);
        top.Children.Add(new TextBlock { Text = L.T("左键选区 · 右键旋转 · 中键平移 · 滚轮缩放\n同款体型匹配成功时联动隐藏"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,12,0,10) });
#if DEBUG || HD2_DEVELOPMENT
        top.Children.Add(new TextBlock { Text = L.T("自动身材调整 · 应用到所有差分"), Margin = new Thickness(0,0,0,8) });
        foreach (var (label, slider) in new[] { (L.T("大腿丰满度"), thigh), (L.T("大腿圆润度"), round), (L.T("胸部大小"), chest) })
        {
            var valueLabel = new TextBlock { Text = $"{label}   0%" };
            top.Children.Add(valueLabel);
            slider.ValueChanged += (_, _) => valueLabel.Text = $"{label}   {slider.Value:+0.0%;-0.0%;0%}";
            top.Children.Add(slider);
            slider.ValueChanged += (_, _) => Schedule();
            slider.MouseDoubleClick += (_, _) => slider.Value = 0;
        }
        chest.TickFrequency = .25;
        chest.TickPlacement = System.Windows.Controls.Primitives.TickPlacement.BottomRight;
        chest.SmallChange = .05;
        chest.LargeChange = .25;
        chest.ToolTip = L.T("从中点向右依次为 25%、50%、75%、100%。双击恢复原始大小。");
        var fine = new StackPanel { Margin = new Thickness(6) };
        var details = new Expander { Header = L.T("胸部微调"), Content = fine, Margin = new Thickness(0,0,0,10) };
        top.Children.Add(details);
        foreach (var (slider,label) in tuning.Zip(new[]{L.T("圆润度"),L.T("上缘丰满度"),L.T("自然下垂"),L.T("左右间距"),L.T("高度"),L.T("前凸程度")}))
        {
            fine.Children.Add(new TextBlock { Text = label });
            fine.Children.Add(slider);
            slider.ValueChanged += (_, _) => Schedule();
            slider.MouseDoubleClick += (_, _) => slider.Value = 0;
        }
#endif
        top.Children.Add(SculptControls());
        var help = new Button { Content = L.T("环境管理"), Margin = new Thickness(0,0,0,8) };
        help.Click += (_,_) => EnvironmentWindow.Show(this);
        top.Children.Add(help);
        var reset = new Button { Content = L.T("重置本次调整"), Margin = new Thickness(0,0,0,12) };
        top.Children.Add(reset);
        top.Children.Add(layers);
        layers.Children.Add(new TextBlock { Text = L.T("材质槽与独立小件") });
        materials.ToolTip = L.T("材质槽按分件分组，可在下方选择独立小件");
        layers.Children.Add(IasChoiceSearch.Wrap(materials, L.T("搜索材质编号或槽位")));
        layers.Children.Add(IasChoiceSearch.Wrap(pieces, L.T("搜索小件编号或面数")));
        layers.Children.Add(pieceAction);
        var batch = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        layers.Children.Add(batch);
        foreach (var hide in new[] { true, false })
        {
            var action = new Button { Content = hide ? L.T("隐藏该材质") : L.T("显示该材质") };
            action.Click += (_, _) =>
            {
                if (materials.SelectedIndex < 0) return;
                foreach (var i in groups[materials.SelectedIndex]) SetHidden(i, hide);
                UpdateAction();
            };
            batch.Children.Add(action);
        }
        int marked = -1;
        materials.SelectionChanged += (_, _) =>
        {
            if (marked >= 0) foreach (int i in groups[marked]) Paint(i,normal);
            marked = materials.SelectedIndex;
            pieces.ItemsSource = materials.SelectedIndex < 0 ? null :
                groups[materials.SelectedIndex].Select((i,n) => L.F($"小件 {n+1}  ·  {rows[i].Mesh.Indices.Length/3:N0} 面")).ToArray();
            pieces.SelectedIndex = -1;
            if (marked >= 0) foreach (int i in groups[marked]) Paint(i,focus);
        };
        pieces.SelectionChanged += (_, _) =>
        {
            if (current >= 0) Paint(current, normal);
            else if (marked >= 0) foreach (int i in groups[marked]) Paint(i,normal);
            current = pieces.SelectedIndex < 0 || materials.SelectedIndex < 0 ? -1 :
                groups[materials.SelectedIndex][pieces.SelectedIndex];
            if (current >= 0) Paint(current, focus);
            UpdateAction();
        };
        pieceAction.Click += (_, _) =>
        {
            if (current < 0) return;
            SetHidden(current, !hidden.Contains(rows[current].Index));
            UpdateAction();
        };
        UpdateAction();
        view.Children.Add(new ModelVisual3D { Content = scene });
        reset.Click += (_, _) =>
        {
            thigh.Value = round.Value = chest.Value = 0;
            foreach (var slider in tuning) slider.Value = 0;
            ClearSculpt();
            hidden.Clear();
            scene.Children = new Model3DCollection(rows.Select(r=>r.Model));
            QueueDrawOrder();
            SelectPart(null);
        };
        var background = new Border { Background = new SolidColorBrush(Color.FromRgb(34,42,54)), Child = view };
        panel.Children.Add(background);
        view.Camera = camera;
        IasViewportPan.Attach(background, () => (view.Camera, view.ActualWidth), delta => { pan += delta; Aim(); });
        foreach (var light in new Light[] { ambient,keyLight,fillLight })
            view.Children.Add(new ModelVisual3D { Content = light });
        background.MouseRightButtonDown += (_, e) => { last = e.GetPosition(background); background.CaptureMouse(); };
        background.MouseRightButtonUp += (_, _) => background.ReleaseMouseCapture();
        background.LostMouseCapture += (_, _) => last = null;
        background.MouseMove += (_, e) =>
        {
            if (last is not Point start) return;
            var point = e.GetPosition(background);
            angle += (point.X - start.X) * .01;
            elevation = Math.Clamp(elevation + (point.Y - start.Y) * .01, -1.4, 1.4);
            last = point;
            Aim();
        };
        background.MouseWheel += (_, e) => camera.Width = Math.Clamp(camera.Width * Math.Pow(.85,e.Delta / 120d), .25, 8);
        background.MouseLeftButtonDown += (_, e) =>
        {
            var hit=VisualTreeHelper.HitTest(view,e.GetPosition(view)) as RayMeshGeometry3DHitTestResult;
            if (palette.Section.IsExpanded && pick.IsChecked!=true)
            {
                var target=rows.FindIndex(r=>r.Model==hit?.ModelHit);
                if (target>=0) palette.Pick(Array.FindIndex(groups,g=>Array.IndexOf(g,target)>=0)+1);
                return;
            }
            if (assign.SelectedIndex<=0 || pick.IsChecked==true) { PickSurface(hit); return; }
            int index=rows.FindIndex(r=>r.Model==hit?.ModelHit);
            if (index<0 || !maps.TryGetValue(rows[index].Mesh.MaterialId,out var map)) return;
            if (assign.SelectedIndex==1 && frontIds.Count==0) front.Value=gain.Value;
            if (assign.SelectedIndex==2 && backIds.Count==0) back.Value=gain.Value;
            frontIds.Remove(map.ColorId);
            backIds.Remove(map.ColorId);
            if (assign.SelectedIndex==1) frontIds.Add(map.ColorId);
            if (assign.SelectedIndex==2) backIds.Add(map.ColorId);
            UpdateHair();
        };
        IasPreviewPart? selected = null;
        IasEquipmentSession? equipment = null;
        Task? loadingMaps = null;
        sockets.Click += async (_,_) =>
        {
            if (source == null || selected == null || service.PreviewGameData is not { } game) return;
            panel.IsEnabled=false;
            var token=lifetime.Token;
            try
            {
                status.Text=L.T("正在读取装备挂点…");
                equipment ??= await Task.Run(()=>IasStandardConverter.OpenEquipmentAsync(selected,source,game,token),token);
                token.ThrowIfCancellationRequested();
                if (pending) RenderPreview();
                equipment.PreviewEdits(previewed with { Hidden=hidden.ToArray() });
                var tone = initialTone == null ? null : new AnimeTone(scale.ReadBrightness(gain.Value),scale.ReadSaturation(chroma.Value));
                var hair = Hair();
                if (loadingMaps != null) await loadingMaps;
                var textures = painted.Count > 0 && repaint == null
                    ? IasPreviewMaterials.FromMaterials(maps,painted)
                    : await Task.Run(()=>IasPreviewMaterials.Prepare(maps,tone,hair,token),token);
                token.ThrowIfCancellationRequested();
                new IasEquipmentWindow(equipment,appearance.SelectedIndex,textures) { Owner=this }.ShowDialog();
                sockets.Content=equipment.Changes.Count==0 ? L.T("装备挂点…") : L.F($"装备挂点 · {equipment.Changes.Count} 处待保存");
                status.Text=equipment.Changes.Count==0 ? L.T("装备挂点未修改。") : L.T("挂点已暂存，可保存或另存为新角色。");
            }
            catch (Exception ex) { status.Text=L.Message(ex); }
            finally { panel.IsEnabled=true; }
        };
        bool saving = false;
        Closing += (_, e) => e.Cancel = saving;
        Closed += (_, _) => lifetime.Cancel();
        restore.Click += async (_, _) => await SaveAsync(true, null);
        apply.Click += async (_, _) => await SaveAsync(false, null);
        copy.Click += async (_, _) =>
        {
            var copyName = Microsoft.VisualBasic.Interaction.InputBox(L.T("新角色名称（副本默认停用）"), L.T("另存为新角色"), name + L.T(" · 自定义")).Trim();
            if (copyName.Length > 0) await SaveAsync(false, copyName);
        };
        async Task SaveAsync(bool revert, string? copyName)
        {
            if (selected is null || saving) return;
            // Commit the slider snapshot used to render the viewport, including a
            // last drag event that may still be queued at Render priority.
            if (!revert && pending) RenderPreview();
            var edit = previewed with { Hidden = hidden.Order().ToArray(), Sockets=equipment?.Changes };
            var tone = new AnimeTone(scale.ReadBrightness(gain.Value),scale.ReadSaturation(chroma.Value),exposure.IsChecked == true);
            var hair=Hair();
            bool changed=selected.Hair is { } old
                ? !frontIds.SetEquals(old.FrontTextures) || !backIds.SetEquals(old.BackTextures) ||
                  (frontIds.Count>0 && hair.Front!=old.Front) || (backIds.Count>0 && hair.Back!=old.Back)
                : frontIds.Count+backIds.Count>0;
            if (initialTone != null && (changed || palette.IsChanged || tone != initialTone || (!edit.HasChanges && tone != new AnimeTone())))
                edit = edit with { Tone = tone, Hair=hair };
            if (!revert && !edit.HasChanges) { status.Text = L.T("请先调整滑块或隐藏分区。"); return; }
            if (revert && AppDialog.Show(this, L.T("恢复首次编辑前的模型？本次调整将丢弃。"), L.T("恢复原版"),
                MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            saving = true;
            panel.IsEnabled = false;
            bool done = false;
            try
            {
                status.Text = edit.Tone != null && !revert ? L.T("正在从原始底图重新调色并压缩，请稍候…") : L.T("正在处理角色，请稍候…");
                var progress = new Progress<IasPageProgress>(p => { if (saving) status.Text = L.Message(p.Title) + "…"; });
                var result = await service.ChangeModelAsync(selected, revert ? null : edit, copyName, progress, lifetime.Token);
                done = result.Success;
                var summary = result.Message;
#if DEBUG || HD2_DEVELOPMENT
                if (done && !revert)
                    summary += L.F($"\n本次调整  胸部 {edit.Chest:P1} · 大腿丰满 {edit.Thigh:P1} · 圆润 {edit.Round:P1}");
#endif
                if (done && !revert && edit.Hidden.Length > 0)
                    summary += L.F($"\n隐藏 {edit.Hidden.Length} 个小件（含联动体型）");
                if (done && !revert && edit.Sculpt is { Strength: not 0 } field)
                    summary += L.F($"\n局部缩放 {field.Strength:P0} · 半径 {field.Radius*100:F1} 厘米");
                AppDialog.Show(this, string.Join("\n", result.Warnings.Prepend(summary)), L.T("模型编辑"),
                    MessageBoxButton.OK, done ? MessageBoxImage.Information : MessageBoxImage.Warning);
                status.Text = L.Message(result.Message);
            }
            catch (Exception error) { status.Text = L.Message(error); }
            finally { saving = false; panel.IsEnabled = true; }
            if (done) Close();
        }
        Loaded += async (_, _) =>
        {
            var token = lifetime.Token;
            try
            {
                var parts = await service.ReadEditorPartsAsync(id, token);
                var outfit = parts.FirstOrDefault(p => p.IsOutfit) ?? throw new InvalidOperationException(parts.FirstOrDefault()?.LayoutIssue ?? L.T("无法确认默认外观"));
                selected = outfit;
                initialTone = await Task.Run(() => AnimeTone.Read(outfit, token), token);
                if (initialTone != null)
                {
                    if (!AnimeTone.HasExposure(outfit))
                    {
                        scale = ToneScale.Relative;
                        foreach (var slider in new[]{gain,front,back}) (slider.Minimum,slider.Maximum) = scale.BrightnessRange;
                        chroma.Maximum = scale.SaturationMax;
                    }
                    SetTone(initialTone);
                    if (!AnimeTone.HasExposure(outfit)) exposure.Visibility = Visibility.Collapsed;
                    else
                    {
                        // 换成 lilToon 之前转换、还没重构的角色。
                        toneTitle.Text = L.T("旧版动漫材质");
                        defaults.Content = L.T("恢复旧版动漫材质默认值");
                    }
                    front.Value=scale.ShowBrightness(outfit.Hair?.Front ?? initialTone.Brightness);
                    back.Value=scale.ShowBrightness(outfit.Hair?.Back ?? initialTone.Brightness);
                    if (outfit.Hair is { } hair)
                    {
                        palette.Restore(hair.Colors);
                        frontIds.UnionWith(hair.FrontTextures);
                        backIds.UnionWith(hair.BackTextures);
                    }
                    UpdateHair();
                    tones.Visibility = Visibility.Visible;
                }
                restore.IsEnabled = service.CanRestoreModel(outfit);
                if (outfit.MaterialOnly)
                {
                    status.Text = L.T("无法读取完整外观，仅可调整渲染材质。");
                    apply.IsEnabled = true;
                    foreach (UIElement element in top.Children)
                        if (element != tones && element != status) element.Visibility = Visibility.Collapsed;
                    return;
                }
                source = await Task.Run(() => IasStandardConverter.ReadEditorModelAsync(outfit, token), token);
                token.ThrowIfCancellationRequested();
#if DEBUG || HD2_DEVELOPMENT
                details.IsEnabled = chest.IsEnabled = source.Meshes.Any(m=>m.Region.Depth > 0);
                if (!chest.IsEnabled) chest.ToolTip = L.T("未识别到左右胸部蒙皮，可使用局部塑形手动选点");
#endif
                pan = default;
                camera.Width = source.Height * 1.25;
                Aim();
                appearance.SelectionChanged += (_, _) =>
                {
                    if (appearance.SelectedItem is not IasAppearance option) return;
                    ShowAppearance(option);
                    UpdateChoices();
                    status.Text = L.F($"F4 外观切换 · {groups.Length} 个材质槽 · {rows.Count} 个小件");
                };
                appearance.ItemsSource = outfit.Appearances;
                appearance.SelectedIndex = 0;
                apply.IsEnabled = copy.IsEnabled = true;
                sockets.IsEnabled = service.PreviewGameData != null;
                Schedule();
                var game = service.PreviewGameData;
                colorStatus.Text = L.T("正在读取底色贴图…");
                loadingMaps = LoadMapsAsync();
                await loadingMaps;

                async Task LoadMapsAsync()
                {
                    try
                    {
                        var loaded = source;
                        maps = await Task.Run(() => IasStandardConverter.ReadEditorTexturesAsync(outfit,loaded,game,token),token);
                        token.ThrowIfCancellationRequested();
                        showColor.IsEnabled = maps.Count > 0;
                        UpdateChoices();
                        hairSection.IsEnabled = maps.Count > 0;
                        if (maps.Count > 0) Recolor();
                        else colorStatus.Text = L.T("未找到支持的底色贴图，显示素模。");
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        colorStatus.Text = L.F($"底色读取失败，保留素模。{L.Message(ex)}");
                    }
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { status.Text = L.Message(ex); }
            catch (OperationCanceledException) { }
        };
    }

    private void Aim()
    {
        if (source is null) return;
        var direction = new Vector3D(-Math.Sin(angle), Math.Cos(angle), Math.Tan(elevation));
        camera.Position = new Point3D(0,0,(source.Min.Z + source.Max.Z)/2) - direction * 4 + IasViewportPan.Offset(direction, pan);
        camera.LookDirection = direction;
        camera.UpDirection = new Vector3D(0,0,1);
        QueueDrawOrder();
    }

    private void ShowAppearance(IasAppearance option)
    {
        if (source is null) return;
        SelectPart(null);
        var visible = new Model3DCollection();
        rows.Clear();
        var active = option.Units.ToHashSet();
        for (int index=0; index<source.Meshes.Count; index++)
        {
            var mesh = source.Meshes[index];
            if (!active.Contains(mesh.UnitId)) continue;
            var geometry = new MeshGeometry3D { TriangleIndices = new Int32Collection(mesh.Indices) };
            var model = new GeometryModel3D(geometry, normal) { BackMaterial = normal };
            rows.Add((model, geometry, mesh, index));
            RestoreTexture(rows.Count-1);
            if (!hidden.Contains(index)) visible.Add(model);
        }
        scene.Children = visible;
        var slots = Enumerable.Range(0, rows.Count)
            .GroupBy(i => (rows[i].Mesh.UnitId, rows[i].Mesh.MaterialSlot)).ToArray();
        groups = slots.Select(g => g.ToArray()).ToArray();
        materials.ItemsSource = slots.Select((g,i) => L.F($"材质 {i+1} · {g.Key.MaterialSlot:x8} · {g.Count()} 件")).ToArray();
        Schedule();
    }

    private void Paint(int i, Material material)
    {
        if (material == normal) RestoreTexture(i);
        else rows[i].Model.Material = rows[i].Model.BackMaterial = material;
    }

    private void UpdateAction()
    {
        pieceAction.IsEnabled = current >= 0;
        if (current < 0) { pieceAction.Content = L.T("点击模型选择小件"); return; }
        var index = rows[current].Index;
        var count = source!.LinkedPieces(index).Count();
        pieceAction.Content = (hidden.Contains(index) ? L.T("显示选中小件") : L.T("隐藏选中小件"))
            + (count > 1 ? L.F($"（联动 {count} 套体型）") : "");
    }

    private void SetHidden(int i, bool hide)
    {
        var row = rows[i];
        if (source is null) return;
        foreach (var linked in source.LinkedPieces(row.Index))
        {
            if (hide) hidden.Add(linked);
            else hidden.Remove(linked);
        }
        if (hide) scene.Children.Remove(row.Model);
        else if (!scene.Children.Contains(row.Model)) scene.Children.Add(row.Model);
        QueueDrawOrder();
        if (anchor != null) Schedule();
    }

    private void SelectPart(Model3D? selected)
    {
        int i = rows.FindIndex(r => r.Model == selected);
        int group = i < 0 ? -1 : Array.FindIndex(groups, g => Array.IndexOf(g,i) >= 0);
        materials.SelectedIndex = group;
        pieces.SelectedIndex = group < 0 ? -1 : Array.IndexOf(groups[group],i);
        if (group >= 0) layers.BringIntoView();
    }

    private void Schedule()
    {
        if (pending || source is null) return;
        pending = true;
        Dispatcher.InvokeAsync(RenderPreview, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void RenderPreview()
    {
        if (!pending || lifetime.IsCancellationRequested) return;
        pending = false;
        var edit = new IasModelEdit(thigh.Value, round.Value, chest.Value, [], Tuning, CurrentSculpt());
        int affected = 0;
        bool tint = edit.Sculpt != null && heat.IsChecked == true;
        for (int rowIndex=0;rowIndex<rows.Count;rowIndex++)
        {
            var row = rows[rowIndex];
            var points = new Point3DCollection(row.Mesh.Points.Length);
            var colors = tint ? new PointCollection(row.Mesh.Points.Length) : null;
            for (int i=0;i<row.Mesh.Points.Length;i++)
            {
                var v = edit.Transform(row.Mesh.Points[i], row.Mesh.ChestInfluence(i), row.Mesh, out var weight);
                if (weight > 0 && !hidden.Contains(row.Index)) affected++;
                colors?.Add(new Point(weight,.5));
                points.Add(new Point3D(v.X,v.Y,v.Z));
            }
            points.Freeze();
            row.Geometry.Positions = points;
            if (colors != null)
            {
                colors.Freeze();
                row.Geometry.TextureCoordinates = colors;
                row.Model.Material = row.Model.BackMaterial = heatMaterial;
            }
            else if (row.Model.Material == heatMaterial)
            {
                RestoreTexture(rowIndex);
            }
        }
        coverageText.Text = edit.Sculpt == null ? L.T("尚未选点") : L.F($"当前外观范围内有 {affected:N0} 个可见顶点");
        previewed = edit;
        QueueDrawOrder();
    }
}
