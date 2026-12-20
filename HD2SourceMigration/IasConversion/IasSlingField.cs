using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

// A coarse field ranks proposals only. Exact surface and support checks always run before writing.
internal sealed class IasSlingField
{
    private const int N=128, Plane=N*N;
    private const double Scale=80;
    private readonly byte[] occupied=new byte[N*Plane];
    private readonly byte[] distance=new byte[N*Plane];
    private readonly Vec3 anchor;
    internal GearRegion[] Regions { get; }
    internal bool[] SupportNodes { get; }

    private int Index(Vec3 p)
    {
        var r=(p-anchor)*Scale;
        int x=(int)(r.X+64),y=(int)(r.Y+64),z=(int)(r.Z+64);
        return (uint)x<N && (uint)y<N && (uint)z<N ? x+N*y+Plane*z : -1;
    }

    internal IasSlingField(GearBody body,(GearTree Tree,Mat4 Transform)[] checks,CancellationToken ct)
    {
        Regions=body.Vertices;
        SupportNodes=checks[0].Tree.SupportNodes(Regions);
        anchor=body.Anchor;
        Array.Fill(distance,(byte)32);
        foreach(var (tree,transform) in checks)
        {
            ct.ThrowIfCancellationRequested();
            var inverse=transform.Inverse();
            var points=tree.Points;
            for(int i=0;i<points.Length;i++)
            {
                int index=Index(inverse.TransformPoint(points[i]));
                if(index<0) continue;
                occupied[index]=1;
                if(tree==checks[0].Tree && Regions[i]==GearRegion.Torso) distance[index]=0;
            }
        }
        // Manhattan distance in cells from the bind torso. Border voxels stay unused.
        for(int i=Plane;i<distance.Length;i++)
            distance[i]=(byte)Math.Min(distance[i],1+Math.Min(distance[i-1],Math.Min(distance[i-N],distance[i-Plane])));
        for(int i=distance.Length-Plane-1;i>=0;i--)
            distance[i]=(byte)Math.Min(distance[i],1+Math.Min(distance[i+1],Math.Min(distance[i+N],distance[i+Plane])));
    }

    private static double Fraction(int index,int radix)
    {
        double result=0,weight=1d/radix;
        while(index>0) { result+=weight*(index%radix); weight/=radix; index/=radix; }
        return result;
    }

    internal IEnumerable<(Mat4 Placement,Vec3 Direction)> Proposals(Vec3[] points,Mat4 local,bool compact,CancellationToken ct)
    {
        // Cover the entire weapon, independent of how densely the stock or barrel was tessellated.
        var cloud=points.Select(local.TransformPoint).DistinctBy(p=>
            ((int)Math.Round(p.X*35),(int)Math.Round(p.Y*35),(int)Math.Round(p.Z*35))).ToArray();
        int count=Math.Min(cloud.Length,144);
        var probes=Enumerable.Range(0,count).Select(i=>cloud[i*cloud.Length/count]).ToArray();
        var ranked=new List<(double Cost,Mat4 Placement,Vec3 Direction)>();
        // Local Y follows the barrel. Turn it toward the nearest lateral heading.
        double across=Math.IEEERemainder(-Math.Atan2(local.M22,local.M12),Math.PI);
        for(int i=1;i<=(compact?85000:190000);i++)
        {
            if((i&255)==0) ct.ThrowIfCancellationRequested();
            // Translate first. Allow yaw to bring the barrel alongside the torso,
            // but keep the weapon upright relative to its native stowed orientation.
            bool side=i%4==0, rear=!side && i%2==0;
            double yaw=side ? (i%8==0 ? 0 : (Fraction(i,3)-.5)*.95) : across+(Fraction(i,3)-.5)*.55;
            double angle=side ? 0 : (Fraction(i,5)-.5)*2.15;
            double pitch=i%8==0 ? 0 : (Fraction(i,7)-.5)*.50;
            double height=rear ? Fraction(i,11)*.29-.23 : Fraction(i,11)*.44-.14;
            double offset=(Fraction(i,13)-.5)*.54;
            double radius=.10+Fraction(i,17)*.24;
            var radial=side?new Vec3(-1,0,0):new Vec3(0,rear?-1:1,0);
            var origin=anchor+(side?new Vec3(0,offset,height):new Vec3(offset,0,height))+radial*radius;
            var (y,x)=Math.SinCos(yaw);
            var (s,c)=Math.SinCos(angle);
            var (sp,cp)=Math.SinCos(pitch);
            var transform=new Mat4(c*x,-c*y,s,origin.X,
                cp*y+sp*s*x,cp*x-sp*s*y,-sp*c,origin.Y,sp*y-cp*s*x,sp*x+cp*s*y,cp*c,origin.Z,0,0,0,1);
            int hits=0,near=0,best=32;
            foreach(var p in probes)
            {
                int k=Index(transform.TransformPoint(p));
                if(k<0) continue;
                hits+=occupied[k];
                if(hits>5) break;
                best=Math.Min(best,distance[k]);
                if(distance[k]<=5) near++;
            }
            if(best>4 || hits>5 || near<1) continue;
            double cost=(rear?.5:0)+hits*4+Math.Abs(offset)*5+Math.Abs(height)*4+Math.Abs(yaw)+Math.Abs(pitch)*3+
                Math.Abs(angle)*.45+Math.Abs(best-1)*.5-Math.Min(near,18)*.15;
            ranked.Add((cost,transform*local,radial));
        }
        foreach(var proposal in ranked.OrderBy(r=>r.Cost).Take(compact?260:650))
            yield return (proposal.Placement,proposal.Direction);
    }
}
