using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public partial class IasEquipmentWindow
{
    private sealed record Gesture(int Axis, double Angle, Point Start, Mat4 Initial, bool Single, bool OnRing)
    {
        public Point Last=Start;
        public Vector Travel;
        public double RawTurn,Turn;
    }
    private Gesture? drag;
    private Mat4 follow=Mat4.Identity;
    private IasFitModel? posedBody;
    private bool focused, sliding;
    private double savedWidth,savedYaw,savedPitch;
    private readonly Stack<Action> past=new(), future=new();
    private Vec3 LocalCenter=>gear==null?Vec3.Zero:(gear.Min+gear.Max)*.5;

    private void StepState()
    {
        BackStep.IsEnabled=past.Count!=0;
        NextStep.IsEnabled=future.Count!=0;
    }

    private void ClearSteps()
    {
        past.Clear();
        future.Clear();
        sliding=false;
        StepState();
    }

    private void Remember(IasGearItem item)
    {
        past.Push(session.CaptureSlot(item));
        future.Clear();
        StepState();
    }

    private void Step(object sender,RoutedEventArgs e)
    {
        if(Selected is not { } item || working || drag!=null) return;
        var (from,to)=sender==BackStep?(past,future):(future,past);
        if(!from.TryPop(out var restore)) return;
        Stop();
        to.Push(session.CaptureSlot(item));
        restore();
        StepState();
        Sync();
        Note.Text=sender==BackStep?L.T("已撤销上一步。"):L.T("已重做。");
    }

    internal static Mat4 Shift(Vec3 p)=>new(1,0,0,p.X,0,1,0,p.Y,0,0,1,p.Z,0,0,0,1);
    internal static Mat4 Around(Mat4 initial,Vec3 localCenter,Mat4 rotation)
    {
        var pivot=initial.TransformPoint(localCenter);
        return Shift(pivot)*rotation*Shift(pivot*(-1))*initial;
    }

    internal static Mat4 Rotation(Vec3 axis,double radians)
    {
        var (x,y,z)=axis.Normalized();
        var (s,c)=Math.SinCos(radians);
        double d=1-c;
        return new(c+x*x*d,x*y*d-z*s,x*z*d+y*s,0,
            y*x*d+z*s,c+y*y*d,y*z*d-x*s,0,
            z*x*d-y*s,z*y*d+x*s,c+z*z*d,0,0,0,0,1);
    }

    private static Vec3 Unit(int axis)=>axis switch {0=>new(1,0,0),1=>new(0,1,0),_=>new(0,0,1)};
    private Vec3 ScreenVector(Vector p)=>new(Vector.Multiply(Axes.Basis[0],p),
        Vector.Multiply(Axes.Basis[1],p),Vector.Multiply(Axes.Basis[2],p));

    private void Aim()
    {
        var look=new Vector3D(-Math.Sin(yaw),Math.Cos(yaw),-Math.Tan(pitch));
        camera.Position=new Point3D(center.X,center.Y,center.Z)-look*4;
        camera.LookDirection=look;
        surfaces.Sort(body,look);
        camera.UpDirection=new(0,0,1);
        Axes.Visibility=gear!=null && !timer.IsEnabled?Visibility.Visible:Visibility.Hidden;
        if(gear==null || Surface.ActualWidth<=0) return;
        look.Normalize();
        var right=Vector3D.CrossProduct(look,camera.UpDirection);
        right.Normalize();
        var up=Vector3D.CrossProduct(right,look);
        Vector Project(Vec3 v)=>new(v.X*right.X+v.Y*right.Y+v.Z*right.Z,-v.X*up.X-v.Y*up.Y-v.Z*up.Z);
        // Project bind-space directions through the current motion before converting to pixels.
        for(int i=0;i<3;i++) Axes.Basis[i]=Project(follow.TransformPoint(Unit(i))-follow.Origin);
        var offset=(follow*placement).TransformPoint(LocalCenter)-center;
        Axes.Pivot=new Point(Surface.ActualWidth/2,Surface.ActualHeight/2)+
            Project(offset)*(Surface.ActualWidth/camera.Width);
        Axes.InvalidateVisual();
    }

    private void ChooseMode(object sender,RoutedEventArgs e)
    {
        if(drag!=null) return;
        Stop();
        Axes.Rotate=sender==RotateMode;
        Axes.Highlight=-1;
        var blue=new SolidColorBrush(Color.FromRgb(36,97,191));
        MoveMode.Background=Axes.Rotate?Brushes.Transparent:blue;
        RotateMode.Background=Axes.Rotate?blue:Brushes.Transparent;
        UpdateHint();
        Aim();
    }

    private void UpdateHint()
    {
        Hint.Text=drag!=null?L.T("Shift 精调   ·   Ctrl 吸附（1 cm / 15°）   ·   Esc 取消"):
            (Axes.Rotate?L.T("拖彩环绕轴旋转，白环沿屏幕旋转"):L.T("拖当前装备自由移动，拖箭头沿轴移动"))+
            L.T("   ·   右键转视角   ·   滚轮缩放");
    }

    private void RestoreCamera()
    {
        focused=false;
        camera.Width=savedWidth;
        yaw=savedYaw;
        pitch=savedPitch;
        if(posedBody!=null) center=(posedBody.Max+posedBody.Min)*.5;
        FocusGear.Content=L.T("聚焦 F");
    }

    private void ToggleFocus(object sender,RoutedEventArgs e)
    {
        if(gear==null || drag!=null) return;
        if(focused) RestoreCamera();
        else
        {
            focused=true;
            savedWidth=camera.Width;
            savedYaw=yaw;
            savedPitch=pitch;
            center=(follow*placement).TransformPoint(LocalCenter);
            if(Selected?.Slot=="sling")
            {
                // An end-on weapon hides the stock and muzzle. Choose the broadside
                // facing away from the character, keeping a useful existing view.
                var span=gear.Max-gear.Min;
                var axis=Unit(span.X>span.Y?(span.X>span.Z?0:2):(span.Y>span.Z?1:2));
                var transform=follow*placement;
                var along=(transform.TransformPoint(axis)-transform.Origin).Normalized();
                var towardCamera=new Vec3(Math.Sin(yaw),-Math.Cos(yaw),Math.Tan(pitch)).Normalized();
                if(Math.Abs(Vec3.Dot(along,towardCamera))>.72)
                {
                    var side=Vec3.Cross(along,new Vec3(0,0,1)).Normalized();
                    var character=posedBody??session.Body;
                    if(Vec3.Dot(side,center-(character.Max+character.Min)*.5)<0) side=side*(-1);
                    if(side.Length>.5) yaw=Math.Atan2(side.X,-side.Y);
                    pitch=.15;
                }
            }
            camera.Width=Math.Clamp((gear.Max-gear.Min).Length*1.65*
                Math.Max(1,Surface.ActualWidth/Math.Max(1,Surface.ActualHeight)),.38,4);
            FocusGear.Content=L.T("全身 F");
        }
        Aim();
    }

    internal bool HitEquipment(Point at)
    {
        RayMeshGeometry3DHitTestResult? closest=null;
        VisualTreeHelper.HitTest(View,null,hit=>
        {
            if(hit is RayMeshGeometry3DHitTestResult mesh &&
                (closest==null || mesh.DistanceToRayOrigin<closest.DistanceToRayOrigin) &&
                !highlights.Children.Contains(mesh.ModelHit)) closest=mesh;
            return HitTestResultBehavior.Continue;
        },new PointHitTestParameters(at));
        return closest!=null && equipment.Children.Contains(closest.ModelHit);
    }

    private void WireManipulation()
    {
        UpdateHint();
        Surface.SizeChanged+=(_,_)=>{EndDrag(false); Aim();};
        Surface.MouseRightButtonDown+=(_,e)=>
        {
            if(drag!=null || Dock.IsMouseOver) return;
            last=e.GetPosition(Surface);
            Surface.CaptureMouse();
        };
        Surface.MouseRightButtonUp+=(_,_)=>{if(last!=null) Surface.ReleaseMouseCapture();};
        Surface.MouseWheel+=(_,e)=>
        {
            if(drag!=null) return;
            camera.Width=Math.Clamp(camera.Width*Math.Pow(.85,e.Delta/120d),.3,6);
            Aim();
        };
        Surface.MouseLeftButtonDown+=(_,e)=>
        {
            if(working || gear==null || last!=null || Dock.IsMouseOver || drag!=null) return;
            var at=e.GetPosition(Surface);
            if(!BeginDrag(at)) return;
            if(!Surface.CaptureMouse()) { EndDrag(false); return; }
            e.Handled=true;
        };
        Surface.MouseMove+=(_,e)=>
        {
            var p=e.GetPosition(Surface);
            if(drag!=null) { PreviewDrag(p,Keyboard.Modifiers); return; }
            if(last is Point prev)
            {
                yaw+=(p.X-prev.X)*.01;
                pitch=Math.Clamp(pitch+(p.Y-prev.Y)*.01,-1.45,1.45);
                last=p;
                Aim();
                return;
            }
            int hover=Axes.IsVisible && !working && !Dock.IsMouseOver?Axes.Pick(p).Axis:-1;
            if(hover==Axes.Highlight) return;
            Axes.Highlight=hover;
            Surface.Cursor=hover<0?null:Cursors.Hand;
            Axes.InvalidateVisual();
        };
        Surface.MouseLeftButtonUp+=(_,_)=>EndDrag(true);
        Surface.LostMouseCapture+=(_,e)=>
        {
            if(e.OriginalSource!=Surface) return;
            last=null;
            EndDrag(false);
        };
        PreviewKeyDown+=(_,e)=>
        {
            if(drag!=null)
            {
                if(e.Key==Key.Escape) EndDrag(false);
                e.Handled=true;
                return;
            }
            if(working || e.IsRepeat || last!=null || GearSearch.Flyout.IsOpen || LookSearch.Flyout.IsOpen ||
               new[]{Item,Category,Appearance,Action}.Any(c=>c.IsDropDownOpen)) return;
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
            {
                e.Handled = true;
                GearSearch.BringIntoView();
                GearSearch.Open();
                return;
            }
            var target=(Keyboard.Modifiers,e.Key) switch
            {
                (ModifierKeys.None,Key.W)=>MoveMode,
                (ModifierKeys.None,Key.E)=>RotateMode,
                (ModifierKeys.None,Key.F)=>FocusGear,
                (ModifierKeys.Control,Key.Z)=>BackStep,
                (ModifierKeys.Control,Key.Y)=>NextStep,
                _=>null
            };
            if(target==null || !target.IsEnabled) return;
            target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            e.Handled=true;
        };
    }

    internal bool BeginDrag(Point at)
    {
        if(working || gear==null || drag!=null) return false;
        var (axis,angle)=Axes.IsVisible?Axes.Pick(at):(-1,0d);
        if(axis<0 && !HitEquipment(at)) return false;
        bool ring=axis>=0;
        if(axis<0) axis=EquipmentGizmo.Plane;
        Stop();
        Aim();
        drag=new(axis,angle,at,placement,Single.IsChecked==true,ring);
        Axes.Highlight=axis;
        ClearHeat();
        UpdateHint();
        return true;
    }

    internal void PreviewDrag(Point location,ModifierKeys modifiers)
    {
        if(drag is not { } d) return;
        var motion=location-d.Start;
        double speed=modifiers.HasFlag(ModifierKeys.Shift)?.2:1;
        // Change sensitivity only for the next movement. Pressing Shift midway
        // through a coarse move must not pull the equipment back to its start.
        d.Travel+=(location-d.Last)*speed;
        d.Last=location;
        bool snap=modifiers.HasFlag(ModifierKeys.Control);
        if(Axes.Rotate)
        {
            double raw=d.OnRing?Axes.Turn(d.Axis,d.Angle,motion,d.RawTurn):motion.X/EquipmentGizmo.Radius;
            d.Turn+=(raw-d.RawTurn)*speed;
            d.RawTurn=raw;
            double turn=d.Turn;
            if(snap) turn=Math.Round(turn/(Math.PI/12))*Math.PI/12;
            var axis=d.Axis==EquipmentGizmo.Plane?
                Vec3.Cross(ScreenVector(new(1,0)),ScreenVector(new(0,1))):Unit(d.Axis);
            placement=turn==0?d.Initial:Around(d.Initial,LocalCenter,Rotation(axis,turn));
            Axes.Readout=$"{(d.Axis==3?L.T("视角"):"XYZ"[d.Axis].ToString())}   {turn*180/Math.PI:+0.0;-0.0;0}°";
        }
        else
        {
            var pixels=d.Travel*(camera.Width/Surface.ActualWidth);
            double Snap(double x)=>snap?Math.Round(x*100)/100:x;
            Vec3 delta;
            if(d.Axis==EquipmentGizmo.Plane)
            {
                delta=ScreenVector(new(Snap(pixels.X),Snap(pixels.Y)));
                Axes.Readout=L.F($"移动   {delta.Length*100:F2} cm");
            }
            else
            {
                var v=Axes.Basis[d.Axis];
                var length=Snap(Vector.Multiply(pixels,v)/v.LengthSquared);
                delta=Unit(d.Axis)*length;
                Axes.Readout=$"{"XYZ"[d.Axis]}   {length*100:+0.00;-0.00;0} cm";
            }
            placement=Shift(delta)*d.Initial;
        }
        Draw(false);
    }

    internal void EndDrag(bool accept)
    {
        if(drag is not { } d) return;
        drag=null;
        Surface.ReleaseMouseCapture();
        Surface.Cursor=null;
        Axes.Highlight=-1;
        Axes.Readout=null;
        UpdateHint();
        if(accept && Selected is { } item && !placement.Equals(d.Initial))
        {
            try
            {
                var restore=session.CaptureSlot(item);
                session.Place(item,placement,d.Single);
                past.Push(restore);
                future.Clear();
                StepState();
                Note.Text=d.Single?L.T("已调整当前装备。"):L.T("已调整整类装备。");
                baseline=placement;
                silent=true;
                foreach(var slider in sliders) slider.Value=0;
                silent=false;
            }
            catch(Exception ex) { placement=d.Initial; Note.Text=L.Message(ex); }
        }
        else placement=d.Initial;
        Draw(false);
    }
}
