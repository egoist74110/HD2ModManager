using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasEquipmentWindow : Window
{
    private readonly IasEquipmentSession session;
    private readonly CancellationTokenSource lifetime = new();
    private readonly OrthographicCamera camera = new();
    private readonly Model3DGroup body = new(), equipment = new();
    internal Model3DGroup BodyModel => body;
    private readonly Model3DGroup others = new(), highlights = new();
    private readonly Dictionary<string,(IasGearItem Item,IasFitModel Model,Model3DGroup View)> pinned = [];
    private CancellationTokenSource? heatWork;
    private readonly Slider[] sliders = new Slider[6];
    private IasPreviewMaterials.Surfaces surfaces = new();
    private readonly IasPreviewMaterials.TextureSet? bodyTextures;
    private readonly AmbientLight ambient = new();
    private readonly DirectionalLight key = new(Colors.White,new(-.4,.7,-.8));
    private readonly DirectionalLight fill = new(Colors.White,new(.8,-.7,-.2));
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(52) };
    private readonly Stopwatch clock = new();
    private double yaw = .55, pitch = .3, startPhase;
    private Point? last;
    private Vec3 center;
    private IasFitModel? gear;
    private Mat4 baseline, placement;
    private bool silent, working;
    private IasGearItem? Selected => Item.SelectedItem as IasGearItem;
    private IasGearMotion Motion => (IasGearMotion)Math.Max(0,Action.SelectedIndex);

    internal IasEquipmentWindow(IasEquipmentSession session, int lookIndex = 0,
        IasPreviewMaterials.TextureSet? textures = null)
    {
        Themes.IasTools.Apply(this);
        InitializeComponent();
        this.session = session;
        Height = Math.Min(Height,SystemParameters.WorkArea.Height);
        Width = Math.Min(Width,SystemParameters.WorkArea.Width);
        View.Camera = camera;
        bodyTextures = textures;
        View.Children.Add(new ModelVisual3D { Content=ambient });
        View.Children.Add(new ModelVisual3D { Content=key });
        View.Children.Add(new ModelVisual3D { Content=fill });
        View.Children.Add(new ModelVisual3D { Content=body });
        View.Children.Add(new ModelVisual3D { Content=equipment });
        View.Children.Add(new ModelVisual3D { Content=others });
        View.Children.Add(new ModelVisual3D { Content=highlights });
        Appearance.ItemsSource=session.Looks;
        ScopeHint.Text=L.T("按当前外观拟合，修改会应用到共用挂点的体型。")+
            (session.PreservedSlots.Length==0 ? "" : L.T(" 已保留不兼容项 · ")+string.Join(L.T("、"),session.PreservedSlots.Select(L.Message)));
        Appearance.SelectedIndex=Math.Max(0,lookIndex);
        session.SelectLook(session.Looks[Appearance.SelectedIndex]);
        Action.ItemsSource=new[]{L.T("绑定姿势"),L.T("站立"),L.T("行走"),L.T("移动"),L.T("持枪")};
        Action.SelectedIndex=0;
        LookSearch.Attach(Appearance, L.T("搜索外观"));
        GearSearch.AttachGear(Category, Item, session.Items);
        for (int i=0;i<6;i++) AddSlider(i);
        Item.SelectionChanged+=async (_,_) =>
        {
            if (Selected is not { } item) return;
            ClearSteps();
            if(focused) RestoreCamera();
            Stop();
            gear=null;
            ClearHeat();
            others.Children.Clear();
            PinnedLabel.Text="";
            equipment.Children.Clear();
            Axes.Visibility=Visibility.Hidden;
            TitleText.Text=L.Message(item.Label);
            PrimaryMount.Visibility=item.Slot=="sling" ? Visibility.Visible : Visibility.Collapsed;
            Detail.Text="";
            await Busy(L.T("读取游戏装备…"),async ct=>
            {
                gear=await Task.Run(()=>session.LoadPreviewAsync(item,ct),ct);
                ct.ThrowIfCancellationRequested();
                UpdateLighting();
                Build(gear,equipment,Color.FromRgb(247,170,55));
                yaw=item.Slot switch { "sling"=>Math.PI-.55, "pistol"=>1.15, "target_designator"=>-1.15, _=>.55 };
                Sync();
            });
        };
        Appearance.SelectionChanged+=(_,e) =>
        {
            if (Appearance.SelectedItem is not IasAppearance look) return;
            Stop();
            try { session.SelectLook(look); SetBody(); Sync(); }
            catch (Exception ex)
            {
                Appearance.SelectedItem=e.RemovedItems.Cast<object>().FirstOrDefault();
                Note.Text=L.Message(ex);
            }
        };
        Single.Click+=(_,_)=>{ClearSteps(); Sync();};
        Action.SelectionChanged+=async (_,_) =>
        {
            if (silent) return;
            Stop();
            await Busy(L.T("读取潜兵动作…"),async ct=>
            {
                try { var action=Motion; await Task.Run(()=>session.LoadMotionAsync(action,ct),ct); }
                catch { silent=true; Action.SelectedIndex=0; silent=false; Draw(); throw; }
                Phase.Value=0;
                Draw();
            });
        };
        Phase.ValueChanged+=(_,_)=>Draw();
        timer.Tick+=(_,_)=>
        {
            if(heatWork!=null) return;
            Phase.Value=Heat.IsChecked==true ? (Phase.Value+1d/30)%1 :
                (startPhase+clock.Elapsed.TotalSeconds/Math.Max(.1,session.Duration(Motion)))%1;
        };
        WireManipulation();
        Closing+=(_,e)=>{ EndDrag(false); if (working) { e.Cancel=true; lifetime.Cancel(); } };
        Closed+=(_,_)=>{Stop(); ClearHeat(); lifetime.Cancel(); lifetime.Dispose();};
        Loaded+=(_,_)=>{SetBody(); Category.SelectedIndex=0;};
    }

    private async Task Busy(string text,Func<CancellationToken,Task> run)
    {
        if (working) return;
        working=true;
        Tools.IsEnabled=Axes.IsEnabled=Dock.IsEnabled=false;
        Note.Text=text;
        try { await run(lifetime.Token); if (Note.Text==text) Note.Text=""; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Note.Text=L.Message(ex); }
        finally
        {
            working=false;
            Tools.IsEnabled=Axes.IsEnabled=Dock.IsEnabled=true;
            Note.ToolTip=Note.Text;
            if (lifetime.IsCancellationRequested) Close();
        }
    }

    private void SetBody()
    {
        focused=false;
        FocusGear.Content=L.T("聚焦 F");
        UpdateLighting();
        surfaces=Build(session.Body,body,Color.FromRgb(169,190,213));
        center=(session.Body.Max+session.Body.Min)*.5;
        camera.Width=session.Body.Height*1.22;
        Aim();
    }

    private IasPreviewMaterials.Surfaces Build(IasFitModel model,Model3DGroup group,Color color)
    {
        group.Children.Clear();
        var paint = ShowTextures.IsChecked != true ? null :
            group == body ? bodyTextures : IasPreviewMaterials.ForModel(model,lifetime.Token);
        return IasPreviewMaterials.Draw(group,model,new DiffuseMaterial(new SolidColorBrush(color)),
            paint,camera.LookDirection,lifetime.Token);
    }

    private void UpdateLighting()
    {
        bool painted = ShowTextures.IsChecked == true &&
            (bodyTextures?.Materials.Count > 0 || gear?.PreviewTextures.Count > 0 ||
             pinned.Values.Any(p=>p.Model.PreviewTextures.Count > 0));
        ambient.Color = painted ? Color.FromRgb(203,203,203) : Color.FromRgb(119,128,146);
        key.Color = painted ? Color.FromRgb(164,164,164) : Colors.White;
        fill.Color = painted ? Color.FromRgb(122,122,122) : Color.FromRgb(160,181,209);
    }

    private void ToggleTextures(object sender,RoutedEventArgs args)
    {
        UpdateLighting();
        surfaces=Build(session.Body,body,Color.FromRgb(169,190,213));
        if (gear!=null) Build(gear,equipment,Color.FromRgb(247,170,55));
        foreach (var (_,model,view) in pinned.Values) Build(model,view,Color.FromRgb(53,211,196));
        Draw();
    }

    private void AddSlider(int i)
    {
        var row=new DockPanel { Margin=new Thickness(0,2,0,2) };
        var label=new TextBlock{Width=90,VerticalAlignment=VerticalAlignment.Center};
        var limit=i<3 ? 50 : 180;
        var slider=sliders[i]=new Slider { Minimum=-limit,Maximum=limit,SmallChange=i<3?.1:1,VerticalAlignment=VerticalAlignment.Center };
        row.Children.Add(label);
        row.Children.Add(slider);
        Sliders.Children.Add(row);
        void Update() => label.Text=$"{"XYZ"[i%3]}   {slider.Value:F1} {(i<3?"cm":"°")}";
        Update();
        slider.MouseDoubleClick+=(_,_)=>slider.Value=0;
        slider.LostMouseCapture+=(_,_)=>sliding=false;
        slider.ValueChanged+=(_,_) =>
        {
            Update();
            if (silent || Selected is not { } item || gear==null) return;
            Stop();
            if(!sliding) Remember(item);
            sliding=slider.IsMouseCaptureWithin;
            var m=new Matrix3D();
            m.Rotate(new Quaternion(new(1,0,0),sliders[3].Value));
            m.Rotate(new Quaternion(new(0,1,0),sliders[4].Value));
            m.Rotate(new Quaternion(new(0,0,1),sliders[5].Value));
            var delta=new Mat4(m.M11,m.M21,m.M31,0,m.M12,m.M22,m.M32,0,m.M13,m.M23,m.M33,0,0,0,0,1);
            var desired=Shift(new Vec3(sliders[0].Value,sliders[1].Value,sliders[2].Value)*.01)*
                Around(baseline,LocalCenter,delta);
            try { session.Place(item,desired,Single.IsChecked==true); placement=desired; Note.Text=""; Draw(false); }
            catch (Exception ex) { Note.Text=L.Message(ex); }
        };
    }

    private void Sync()
    {
        silent=true;
        foreach (var s in sliders) s.Value=0;
        silent=false;
        if (Selected is not { } item || gear==null) return;
        try { placement=baseline=session.Placement(item); Draw(); }
        catch (Exception e) { Note.Text=L.Message(e); }
    }

    private void Draw(bool updateBody=true)
    {
        if (gear==null || Selected is not { } item || lifetime.IsCancellationRequested) return;
        try
        {
            if (updateBody || posedBody==null)
            {
                posedBody=session.Pose(item,placement,Motion,Phase.Value,lifetime.Token).Character;
                surfaces.Pose(posedBody);
                if(!focused) center=(posedBody.Max+posedBody.Min)*.5;
                follow=session.Follow(item,Mat4.Identity,Motion,Phase.Value);
            }
            var posed=follow*placement;
            equipment.Transform=TransformOf(posed);
            if(focused && updateBody) center=posed.TransformPoint(LocalCenter);
            var shown=new List<GearInstance>{new(item,gear,posed)};
            others.Children.Clear();
            foreach(var (other,model,view) in pinned.Values.Where(v=>v.Item.Slot!=item.Slot))
            {
                var matrix=session.Follow(other,session.Placement(other),Motion,Phase.Value);
                view.Transform=TransformOf(matrix);
                others.Children.Add(view);
                shown.Add(new(other,model,matrix));
            }
            PinnedLabel.Text=pinned.Count==0?"":L.T("已固定 · ")+string.Join(" / ",pinned.Values.Select(v=>L.Message(v.Item.Label)));
            ClearHeat();
            if(Heat.IsChecked==true && drag==null) ShowHeat(posedBody,shown);
            Detail.Text=L.F($"{L.Message(item.Category)}   /   {L.Message(session.Origin(item))}   ·   已调整 {session.Changes.Count} 个挂点");
            if (item.Slot=="sling")
            {
                MountPrimary.IsEnabled=!session.PrimaryFollowsBody;
                MountHint.Text=session.PrimaryFollowsBody
                    ? L.T("全部主武器已跟随身体，收纳时不再原生摆动。单件偏移分别保留。")
                    : L.T("当前预览不含原生摆动。调整或固定任意主武器后，全部主武器将跟随身体，停止原生摆动。单件偏移分别保留。");
            }
            Aim();
        }
        catch (Exception e) { Stop(); Note.Text=L.Message(e); }
    }

    private static MatrixTransform3D TransformOf(Mat4 m)=>new(new Matrix3D(m.M11,m.M21,m.M31,0,m.M12,m.M22,m.M32,0,
        m.M13,m.M23,m.M33,0,m.M14,m.M24,m.M34,1));

    private void Pin(object sender,RoutedEventArgs e)
    {
        if(Selected is not { } item || gear==null) return;
        var view=new Model3DGroup();
        Build(gear,view,Color.FromRgb(53,211,196));
        pinned[item.Slot]=(item,gear,view);
        Draw();
    }

    private void Unpin(object sender,RoutedEventArgs e)
    {
        pinned.Clear();
        UpdateLighting();
        others.Children.Clear();
        PinnedLabel.Text="";
        Draw();
    }

    private void ToggleHeat(object sender,RoutedEventArgs e) { Stop(); Draw(); }
    private void ClearHeat()
    {
        heatWork?.Cancel();
        heatWork=null;
        highlights.Children.Clear();
        ContactLabel.Text="";
    }

    private async void ShowHeat(IasFitModel character,List<GearInstance> shown)
    {
        using var work=new CancellationTokenSource();
        heatWork=work;
        ContactLabel.Text=L.T("正在检查当前帧…");
        try
        {
            var result=await Task.Run(()=>IasGearHeat.Measure(character,shown,work.Token),work.Token);
            if(work.IsCancellationRequested) return;
            ContactLabel.Text=result.Faces.Count==0?L.T("当前帧未检测到相交面"):
                L.F($"{result.Faces.Count} 个相交面 · ")+string.Join(" / ",result.Contacts);
            if(result.Faces.Count==0) return;
            var mesh=new MeshGeometry3D();
            foreach(var t in result.Faces)
            {
                var normal=Vec3.Cross(t.B-t.A,t.C-t.A).Normalized()*.0008;
                foreach(var offset in new[]{normal,normal*(-1)})
                    foreach(var p in new[]{t.A+offset,t.B+offset,t.C+offset})
                        mesh.Positions.Add(new(p.X,p.Y,p.Z));
            }
            mesh.Freeze();
            var red=new EmissiveMaterial(Brushes.Red);
            highlights.Children.Add(new GeometryModel3D(mesh,red){BackMaterial=red});
        }
        catch(OperationCanceledException) when(work.IsCancellationRequested) { }
        catch(Exception ex) { if(!work.IsCancellationRequested) ContactLabel.Text=L.Message(ex); }
        finally { if(heatWork==work) heatWork=null; }
    }

    private async void FitAll(object sender,RoutedEventArgs e)
    {
        Stop();
        await Busy(L.T("准备逐件适配…"),async ct=>
        {
            var progress=new Progress<string>(s=>{if(working) Note.Text=L.Message(s);});
            var fixedItems=pinned.Values.Select(v=>new GearInstance(v.Item,v.Model,session.Placement(v.Item))).ToArray();
            var result=await Task.Run(()=>session.FitCatalogAsync(progress,ct,pinned:fixedItems),ct);
            ClearSteps();
            Sync();
            Note.Text=L.Message(result.ToString())+Environment.NewLine+string.Join(L.T("；"),result.Notes.Select(L.Message));
        });
    }


    private void MountOnBody(object sender,RoutedEventArgs e)
    {
        if (Selected is not { Slot:"sling" } item || gear==null || session.PrimaryFollowsBody) return;
        Stop();
        try
        {
            var restore=session.CaptureSlot(item);
            session.MountPrimaryOnBody(item);
            past.Push(restore);
            future.Clear();
            StepState();
            Sync();
            Note.Text=L.T("主武器已按预览固定。返回模型编辑器后保存生效。");
        }
        catch (InvalidDataException ex) { Note.Text=L.Message(ex); }
    }

    private void TogglePlay(object sender,RoutedEventArgs e)
    {
        if (Motion==IasGearMotion.Bind) { Note.Text=L.T("请先选择播放动作。"); return; }
        if (timer.IsEnabled) { Stop(); return; }
        startPhase=Phase.Value;
        clock.Restart();
        timer.Start();
        Aim();
        Play.Content=L.T("暂停");
    }

    private void Stop() { timer.Stop(); clock.Stop(); Play.Content=L.T("播放"); Aim(); }
    private void Reset(object sender,RoutedEventArgs e) { if (Selected is { } item) { Remember(item); session.Reset(item,Single.IsChecked==true); } Sync(); }
    private void Undo(object sender,RoutedEventArgs e) { if (Selected is { } item) { Remember(item); session.UndoSlot(item); } Sync(); }
    private void Finish(object sender,RoutedEventArgs e) => Close();
    private void Fit(object sender,RoutedEventArgs e) => _=Check(true);
    private void Measure(object sender,RoutedEventArgs e) => _=Check(false);
    private Task Check(bool fit) => Busy(L.T("正在计算间隙…"),async ct=>
    {
        Stop();
        if (Selected is not { } item || gear==null) throw new InvalidOperationException(L.T("请先加载装备。"));
        bool dynamic=Dynamic.IsChecked==true, hair=Hair.IsChecked==true;
        if(fit && (dynamic || item.Slot=="sling" || pinned.Count>0))
        {
            var fixedItems=pinned.Values.Select(v=>new GearInstance(v.Item,v.Model,session.Placement(v.Item))).ToArray();
            var current=new GearInstance(item,gear,placement);
            var safe=await Task.Run(()=>session.SearchAsync(current,fixedItems,ct),ct);
            ct.ThrowIfCancellationRequested();
            if(safe is not { } found)
            {
                Heat.IsChecked=true;
                Draw();
                Note.Text=L.T("未找到通过动作检测的位置，已保留原设置。可手动微调或取消固定其他装备。");
                return;
            }
            Remember(item);
            if(item.Slot=="sling") Single.IsChecked=true;
            session.Place(item,found,Single.IsChecked==true);
            Sync();
            Note.Text=L.T("当前装备已通过多姿势三角面检测。请回放检查贴合度。");
            return;
        }
        var result=await Task.Run(()=>session.FitAsync(item,gear,placement,fit,dynamic,hair,ct),ct);
        ct.ThrowIfCancellationRequested();
        if(!fit && item.Slot=="sling")
        {
            Note.Text=L.F($"{result.Poses} 个姿势 · 枪身与躯干最近采样点间距最大约 {(result.Limited?"≥":"")}{result.Gap*1000:F0} mm。全模型相交 {result.ContactCells} 个姿势。头发和装饰只参与碰撞检查。");
            return;
        }
        if (fit) { Remember(item); session.Place(item,result.Transform,Single.IsChecked==true); Sync(); }
        string hint=result.Gap<0?L.T("可能穿插"):result.Gap>.04?L.T("可能悬空"):L.T("间隙");
        Note.Text=L.F($"{result.Poses} 个姿势 · {result.Samples} 处采样 · {hint} {Math.Abs(result.Gap)*1000:F0} mm")+
            (result.Limited?L.T("，已限制位移，请手动复查。"):"")+
            (result.ContactCells>0?L.F($" 有 {result.ContactCells} 个姿势检测到三角面相交。"):"");
    });

    private async void Fill(object sender,RoutedEventArgs e)
    {
        Stop();
        await Busy(L.T("正在逐件拟合，保留已有挂点…"),async ct=>
        {
            var notes=await Task.Run(()=>session.FillMissingAsync(ct),ct);
            ClearSteps();
            ct.ThrowIfCancellationRequested();
            Sync();
            Note.Text=L.F($"待保存 {session.Changes.Count} 个挂点。")+string.Join(L.T("；"),notes);
        });
    }
}
