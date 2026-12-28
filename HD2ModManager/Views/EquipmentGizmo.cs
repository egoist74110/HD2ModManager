using System.Globalization;
using System.Windows;
using System.Windows.Media;
using HD2ModCore.Localization;

namespace HD2ModManager.Views;

public sealed class EquipmentGizmo : FrameworkElement
{
    internal const int Plane=3;
    internal const double Radius=84;
    private static readonly Brush[] ColorsByAxis =
        [new SolidColorBrush(Color.FromRgb(255,111,108)),new SolidColorBrush(Color.FromRgb(94,229,161)),
         new SolidColorBrush(Color.FromRgb(91,181,255)),Brushes.WhiteSmoke];
    private static readonly Brush Ink=new SolidColorBrush(Color.FromArgb(210,10,21,35));
    internal Point Pivot;
    internal Vector[] Basis=[new(1,0),new(0,-1),new(0,0)];
    internal bool Rotate;
    internal int Highlight=-1;
    internal string? Readout;

    internal Vector Ring(int axis,double t)
    {
        var (s,c)=Math.SinCos(t);
        return axis==Plane?new Vector(c,s)*(Radius+15):
            (Basis[(axis+1)%3]*c+Basis[(axis+2)%3]*s)*Radius;
    }

    private Vector Arrow(int axis)
    {
        var v=Basis[axis];
        if(v.Length<.12) return default;
        // Put almost coincident handles on opposite ends of their projected axes.
        for(int i=0;i<axis;i++)
            if(Basis[i].Length>=.12 && Vector.Multiply(v,Basis[i])>.86*v.Length*Basis[i].Length)
                return v*(-Radius/v.Length);
        return v*(Radius/v.Length);
    }

    // Test the same projected segments used to draw the handles, even for edge-on rings.
    internal (int Axis,double Angle) Pick(Point location)
    {
        var p=location-Pivot;
        if(!Rotate && p.Length<=13) return (Plane,0);
        int choice=-1;
        double angle=0,best=Rotate?9:12;
        for(int axis=0;axis<(Rotate?4:3);axis++)
        {
            Vector a=Rotate?Ring(axis,0):default;
            int steps=Rotate?96:1;
            for(int j=1;j<=steps;j++)
            {
                var b=Rotate?Ring(axis,j*Math.Tau/steps):Arrow(axis);
                var line=b-a;
                if(line.LengthSquared>1e-6)
                {
                    var u=Math.Clamp(Vector.Multiply(p-a,line)/line.LengthSquared,0,1);
                    var gap=(p-a-u*line).Length;
                    if(gap<best)
                    {
                        choice=axis;
                        best=gap;
                        angle=(j-1+u)*Math.Tau/steps;
                    }
                }
                a=b;
            }
        }
        return (choice,angle);
    }

    internal double Turn(int axis,double angle,Vector motion,double previous)
    {
        // Map the cursor back to the ring plane. Unwrap at ±π for continuous turns.
        var a=Ring(axis,angle);
        var tangent=Ring(axis,angle+Math.PI/2);
        double det=Vector.CrossProduct(a,tangent);
        if(Math.Abs(det)<Radius*Radius*.16)
        {
            // Near edge-on the projected ring degenerates into a line.
            return tangent.Length<20?motion.X/Radius:Vector.Multiply(tangent,motion)/tangent.LengthSquared;
        }
        var cursor=a+motion;
        if(cursor.Length<5) return previous;
        double turn=Math.Atan2(Vector.CrossProduct(a,cursor)/det,Vector.CrossProduct(cursor,tangent)/det);
        return previous+Math.IEEERemainder(turn-previous,Math.Tau);
    }

    protected override void OnRender(DrawingContext dc)
    {
        void Label(Point p,string text,Brush color)
        {
            var glyph=new FormattedText(text,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
                new Typeface("Segoe UI Semibold"),13,color,VisualTreeHelper.GetDpi(this).PixelsPerDip);
            var box=new Rect(p.X-glyph.Width/2-6,p.Y-glyph.Height/2-2,glyph.Width+12,glyph.Height+4);
            dc.DrawRoundedRectangle(Ink,null,box,6,6);
            dc.DrawText(glyph,new Point(box.Left+6,box.Top+2));
        }
        for(int pass=0;pass<=4;pass++)
        {
            int axis=pass==4?Highlight:pass;
            if(axis<0 || (!Rotate && axis==Plane) || (pass<4 && axis==Highlight)) continue;
            bool active=axis==Highlight;
            var brush=ColorsByAxis[axis];
            var pen=new Pen(brush,active?4:axis==Plane?1.5:2.6);
            var outline=new Pen(Ink,pen.Thickness+2);
            if(Rotate)
            {
                var path=new StreamGeometry();
                using(var ctx=path.Open())
                {
                    ctx.BeginFigure(Pivot+Ring(axis,0),false,true);
                    for(int i=1;i<96;i++) ctx.LineTo(Pivot+Ring(axis,i*Math.Tau/96),true,true);
                }
                dc.DrawGeometry(null,outline,path);
                dc.DrawGeometry(null,pen,path);
                if(active && Readout==null)
                    Label(Pivot+new Vector(0,-120),axis==Plane?L.T("视角旋转"):"XYZ"[axis]+L.T(" 轴旋转"),brush);
            }
            else
            {
                var arrow=Arrow(axis);
                if(arrow.Length<1) continue;
                var end=Pivot+arrow;
                var unit=arrow/Radius;
                var side=new Vector(-unit.Y,unit.X);
                dc.DrawLine(outline,Pivot,end);
                dc.DrawLine(pen,Pivot,end);
                var head=new StreamGeometry();
                using(var ctx=head.Open())
                {
                    ctx.BeginFigure(end+unit*2,true,true);
                    ctx.LineTo(end-unit*13+side*6,true,false);
                    ctx.LineTo(end-unit*13-side*6,true,false);
                }
                dc.DrawGeometry(brush,new Pen(Ink,1),head);
                Label(end-unit*29,"XYZ"[axis].ToString(),brush);
            }
        }
        dc.DrawEllipse(Highlight==Plane?Brushes.White:Ink,new Pen(Brushes.White,2),Pivot,8,8);
        if(Readout!=null)
            Label(new Point(Math.Clamp(Pivot.X,90,Math.Max(90,ActualWidth-90)),
                Math.Max(20,Pivot.Y-120)),Readout,Brushes.White);
    }
}
