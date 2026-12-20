#if WINDOWS
using System.IO;
using System.Windows.Media.Media3D;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HD2ModManager.Views;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2ModCore.Tests;

[Collection("WpfApplication")]
public sealed class IasEquipmentGizmoTests
{
    [Fact]
    public void PaletteTracksSharedMapsAndRestoresSavedColors()=>Sta(()=>
    {
        var sliders=new List<Slider>();
        var palette=new IasEditorWindow.MaterialPalette((_,min,max,parent)=>
        {
            var slider=new Slider { Minimum=min, Maximum=max };
            parent.Children.Add(slider);
            sliders.Add(slider);
            return slider;
        });
        var map=new IasPreviewTexture(1,1,[10,20,30,255],true){ColorId=17,Editable=true};
        palette.Load([(1,41,1),(2,42,2),(3,43,3),(4,44,4)],new Dictionary<ulong,IasPreviewTexture>
            { [41]=map,[42]=map,[43]=map with {ColorId=18},[44]=map with {Editable=false} });
        palette.Pick(1);
        sliders[0].Value=.5;
        palette.Pick(2);
        Assert.Equal(.5,sliders[0].Value);
        palette.Pick(3);
        Assert.Equal(0,sliders[0].Value);
        Assert.Equal(1,sliders[2].Value);
        palette.Pick(4);
        Assert.False(sliders[0].IsEnabled);
        Assert.True(palette.IsChanged);
        var state=new HD2ModCore.Ias.IasHairSettings(1,1,[],[],palette.Snapshot());
        var json=System.Text.Json.JsonSerializer.Serialize(state);
        palette.Restore(System.Text.Json.JsonSerializer.Deserialize<HD2ModCore.Ias.IasHairSettings>(json)!.Colors!);
        Assert.False(palette.IsChanged);
        Assert.Equal(new MaterialColor(.5f),Assert.Single(palette.Snapshot()).Value);
        palette.ResetAll();
        Assert.True(palette.IsChanged);
        Assert.Empty(palette.Snapshot());
    });

    [Fact]
    public void RotationKeepsAsymmetricEquipmentCentered()
    {
        var center=new Vec3(.5,.3,-.1);
        var first=IasEquipmentWindow.Shift(new(.2,.3,.1));
        var rotation=IasEquipmentWindow.Rotation(new(0,0,1),Math.PI/2);
        var second=IasEquipmentWindow.Around(first,center,rotation);
        Assert.True(Vec3.Distance(first.TransformPoint(center),second.TransformPoint(center))<1e-9);
        Assert.True(Vec3.Distance(first.TransformPoint(center)+new Vec3(0,1,0),
            second.TransformPoint(center+new Vec3(1,0,0)))<1e-9);
    }

    [Fact]
    public void HandlesProjectAndUnwrapAcrossHalfTurn()=>Sta(()=>
    {
        var gizmo=new EquipmentGizmo { Pivot=new(100,100), Basis=[new(.8,.1),new(.6,-.2),new(0,-.95)] };
        Assert.Equal(3,gizmo.Pick(gizmo.Pivot).Axis);
        Assert.Equal(2,gizmo.Pick(new(100,40)).Axis);
        gizmo.Rotate=true;
        for(int i=0;i<4;i++)
        {
            var initial=gizmo.Ring(i,.3);
            var motion=gizmo.Ring(i,.3+Math.PI*1.25)-initial;
            Assert.Equal(Math.PI*1.25,gizmo.Turn(i,.3,motion,Math.PI),7);
        }
        Assert.Equal(3,gizmo.Pick(gizmo.Pivot+new Vector(99,0)).Axis);
    });

    private static void Sta(System.Action run)
    {
        Exception? error=null;
        var t=new Thread(()=>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try { run(); } catch(Exception e) { error=e; }
        }) { IsBackground=true };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        Assert.True(t.Join(TimeSpan.FromSeconds(100)));
        if(error!=null) throw new InvalidOperationException(error.ToString(),error);
    }

    [Fact]
    public Task InstalledGearManualRoundTrip() => ExerciseWindow("HD2_GIZMO_OUT",false);

    [Fact]
    public Task InstalledGearBodyTextures() => ExerciseWindow("HD2_GEAR_TEXTURE_OUT",true);

    private static async Task ExerciseWindow(string outputVariable,bool checkTextures)
    {
        if(Environment.GetEnvironmentVariable(outputVariable) is not { } root) return;
        var dir=Environment.GetEnvironmentVariable("HD2_GEAR_ROLE")!;
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var files=new[]{dir,Environment.GetEnvironmentVariable("HD2_GEAR_MATERIALS")}
            .OfType<string>().SelectMany(d=>Directory.GetFiles(d))
            .Where(p=>System.Text.RegularExpressions.Regex.IsMatch(p,@"\.patch_\d+$")).ToArray();
        var outfit=(await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
        var model=await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var session=await IasStandardConverter.OpenEquipmentAsync(outfit,model,game,default);
        var maps=await IasStandardConverter.ReadPreviewTexturesAsync(outfit,model,game,default);
        var textures=IasPreviewMaterials.Prepare(maps,AnimeTone.Read(outfit,default),outfit.Hair,default);
        IasGearItem? selected=null;
        Sta(()=>
        {
            var w=new IasEquipmentWindow(session,textures:textures) { WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-5000,Top=-5000,ShowActivated=false };
            void Pump()
            {
                var frame=new DispatcherFrame();
                var timeout=new DispatcherTimer { Interval=TimeSpan.FromSeconds(45) };
                timeout.Tick+=(_,_)=>frame.Continue=false;
                timeout.Start();
                void Ready(object? s,EventArgs e)
                {
                    if(w.Tools.IsEnabled && w.Item.SelectedItem!=null) frame.Continue=false;
                }
                var timer=new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(60) };
                timer.Tick+=Ready;
                timer.Start();
                Dispatcher.PushFrame(frame);
                timer.Stop();
                timeout.Stop();
                w.UpdateLayout();
                Assert.True(w.Tools.IsEnabled && w.Axes.IsVisible,w.Note.Text);
            }
            static void Click(Button b)=>b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            void Save(string file)
            {
                w.UpdateLayout();
                var bmp=new RenderTargetBitmap((int)w.ActualWidth,(int)w.ActualHeight,96,96,PixelFormats.Pbgra32);
                bmp.Render(w);
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bmp));
                using var output=File.Create(Path.Combine(root,file+".png"));
                encoder.Save(output);
            }
            try
            {
                w.Show();
                Pump();
                Save("move");
                if (checkTextures)
                {
                    var body=w.BodyModel;
                    bool Painted() => body.Children.OfType<GeometryModel3D>()
                        .All(g=>g.Material is DiffuseMaterial { Brush: ImageBrush });
                    Assert.NotEmpty(body.Children);
                    Assert.True(Painted(),"角色未完整显示底色");
                    w.ShowTextures.IsChecked=false;
                    w.ShowTextures.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Assert.False(Painted());
                    w.ShowTextures.IsChecked=true;
                    w.ShowTextures.RaiseEvent(new RoutedEventArgs(CheckBox.ClickEvent));
                    Assert.True(Painted());
                    Assert.True(w.BeginDrag(w.Axes.Pivot));
                    w.EndDrag(false);
                    return;
                }
                Click(w.FocusGear);
                var direct=Enumerable.Range(-5,11).SelectMany(x=>Enumerable.Range(-4,9)
                    .Select(y=>w.Axes.Pivot+new Vector(x*20,y*20)))
                    .First(p=>w.Axes.Pick(p).Axis<0 && w.HitEquipment(p));
                Assert.True(w.BeginDrag(direct));
                w.PreviewDrag(direct+new Vector(20,0),ModifierKeys.None);
                w.EndDrag(false);
                var item=selected=(IasGearItem)w.Item.SelectedItem;
                var original=session.Placement(item);
                var origin=w.Axes.Pivot;
                Assert.True(w.BeginDrag(origin));
                w.PreviewDrag(origin+new Vector(50,25),ModifierKeys.None);
                Assert.True((w.Axes.Pivot-origin-new Vector(50,25)).Length<.01);
                w.PreviewDrag(origin+new Vector(60,25),ModifierKeys.Shift);
                Assert.True((w.Axes.Pivot-origin-new Vector(52,25)).Length<.01);
                w.EndDrag(false);
                Assert.Empty(session.Changes);
                Assert.True(w.BeginDrag(origin));
                w.PreviewDrag(origin+new Vector(50,25),ModifierKeys.None);
                w.EndDrag(true);
                Assert.Equal("单件偏移",session.Origin(item));
                var changed=session.Placement(item);
                Assert.True(Vec3.Distance(original.Origin,changed.Origin)>.01);
                Click(w.BackStep);
                Assert.Empty(session.Changes);
                Click(w.NextStep);
                Assert.Equal(changed,session.Placement(item));
                Click(w.RotateMode);
                Save("rotate");
                var pivot=w.Axes.Pivot;
                Assert.True(w.BeginDrag(pivot+new Vector(99,0)));
                w.PreviewDrag(pivot+new Vector(0,99),ModifierKeys.Control);
                Assert.True((w.Axes.Pivot-pivot).Length<.01);
                Save("turn");
                w.EndDrag(true);
                Assert.NotEqual(changed,session.Placement(item));
                w.Action.SelectedIndex=1;
                Pump();
                Click(w.MoveMode);
                var start=w.Axes.Pivot;
                Assert.True(w.BeginDrag(start));
                w.PreviewDrag(start+new Vector(45,15),ModifierKeys.Shift);
                Assert.True((w.Axes.Pivot-start-new Vector(9,3)).Length<.01);
                w.EndDrag(true);
                Save("stand");
                w.Single.IsChecked=false;
                var from=w.Axes.Pivot;
                Assert.True(w.BeginDrag(from));
                w.PreviewDrag(from+new Vector(10,-8),ModifierKeys.None);
                w.EndDrag(true);
                Assert.NotNull(session.Changes[item.Slot]?.Pose);
                Click(w.BackStep);
                Assert.Null(session.Changes[item.Slot]?.Pose);
                w.Category.SelectedItem=session.Items.First(i=>i.Slot=="sling").Category;
                Pump();
                Assert.True(w.PrimaryMount.IsVisible);
                if (!session.PrimaryFollowsBody)
                {
                    var primary=(IasGearItem)w.Item.SelectedItem;
                    var preview=session.Placement(primary);
                    Click(w.MountPrimary);
                    Assert.True(session.PrimaryFollowsBody,w.Note.Text);
                    Assert.False(w.MountPrimary.IsEnabled);
                    Assert.True(Vec3.Distance(preview.Origin,session.Placement(primary).Origin)<1e-6);
                    Click(w.BackStep);
                    Assert.False(session.PrimaryFollowsBody);
                    Click(w.NextStep);
                    Assert.True(session.PrimaryFollowsBody);
                }
                Click(w.FocusGear);
                Click(w.RotateMode);
                Save("primary");
            }
            finally { w.Close(); }
        });
        if (checkTextures) return;
        var outputs=await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,0,[]){Sockets=session.Changes},root,default);
        var reread=(await IasStandardConverter.ReadOutfitAsync(files.Select(f=>outputs.GetValueOrDefault(f)??f),default,true)).First(o=>o.IsOutfit);
        var reopened=await IasStandardConverter.OpenEquipmentAsync(reread,model,game,default);
        Assert.True(reopened.PrimaryFollowsBody);
        var expected=IasEquipmentSession.Values(session.Placement(selected!));
        var actual=IasEquipmentSession.Values(reopened.Placement(selected!));
        for(int i=0;i<12;i++) Assert.Equal(expected[i],actual[i],6);
    }
}
#endif
