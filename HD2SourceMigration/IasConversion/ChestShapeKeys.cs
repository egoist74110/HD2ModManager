using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

// Per-side control poses in units of the measured radius. Rotation is about
// the lateral axis. The final two channels are corrective shape displacements.
internal static class ChestShapeKeys
{
    private readonly record struct Pose(double Width, double Depth, double Height,
        double Out, double Forward, double Down, double Pitch, double Upper, double Lower);

    private static readonly Pose[] Keys =
    [
        new(.81, .73, .81, -.045, -.105, -.045,  .035, -.042, -.035),
        new(.91, .86, .91, -.025, -.055, -.025,  .020, -.022, -.015),
        new(1,   1,   1,    0,     0,     0,      0,     0,     0),
        new(1.18,1.09,1.13, .088,  .098,  .012, -.042,  .053,  .063),
        new(1.36,1.16,1.25, .175,  .184,  .036, -.100,  .090,  .132)
    ];

    internal static Vec3 Evaluate(double size, double side, double depth, double z)
    {
        // Generate a corrective shape at each knot from the unmodified bind pose.
        Vec3 Delta(int i)
        {
            if (i==2) return default;
            var k = Keys[i];
            var y = (depth + 1) * k.Depth;
            var h = z * k.Height;
            var (sin,cos) = Math.SinCos(k.Pitch);
            var upper = Math.Exp(-2.8*(z-.55)*(z-.55));
            var lower = Math.Exp(-3.2*(z+.55)*(z+.55));
            var correction = k.Upper*upper + k.Lower*lower;
            return new((k.Width-1)*side+k.Out,
                y*cos-h*sin+k.Forward-(depth+1)+correction,
                y*sin+h*cos-k.Down-z-.24*k.Lower*lower);
        }

        var index = 2 + 2*Math.Clamp(size,-1,1);
        var left = Math.Min(3,(int)index);
        var u = index-left;
        if (u==0) return Delta(left);
        if (u==1) return Delta(left+1);
        var a = Delta(left);
        var b = Delta(left+1);
        var before = left==0 ? a*2-b : Delta(left-1);
        var after = left==3 ? b*2-a : Delta(left+2);
        // Cubic Hermite with limited slopes prevents overshoot at extrema.
        static double Slope(double x, double y) => x*y<=0 ? 0 : 2*x*y/(x+y);
        static Vec3 Tangent(Vec3 x,Vec3 y) => new(Slope(x.X,y.X),Slope(x.Y,y.Y),Slope(x.Z,y.Z));
        return a + (b-a)*(u*u*(3-2*u)) + Tangent(a-before,b-a)*(u*(1-u)*(1-u))
            - Tangent(b-a,after-b)*(u*u*(1-u));
    }
}
