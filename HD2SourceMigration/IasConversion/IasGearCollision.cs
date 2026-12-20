using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public readonly record struct GearTriangle(Vec3 A, Vec3 B, Vec3 C)
{
    internal GearTriangle Move(Mat4 m) => new(m.TransformPoint(A),m.TransformPoint(B),m.TransformPoint(C));

    // Separating axes for two planar triangles. In-plane edge normals handle coplanar faces.
    internal bool Intersects(GearTriangle other)
    {
        var u = B-A;
        var v = C-A;
        var p = other.B-other.A;
        var q = other.C-other.A;
        var n = Vec3.Cross(u,v);
        var m = Vec3.Cross(p,q);
        if (Vec3.Dot(n,n)<1e-28 || Vec3.Dot(m,m)<1e-28) return false;
        var offset = other.A-A;
        bool Separate(Vec3 axis)
        {
            var x = Vec3.Dot(axis,u);
            var y = Vec3.Dot(axis,v);
            var d = Vec3.Dot(axis,offset);
            var a = Vec3.Dot(axis,p);
            var b = Vec3.Dot(axis,q);
            return Math.Max(0,Math.Max(x,y)) < d+Math.Min(0,Math.Min(a,b))
                || Math.Min(0,Math.Min(x,y)) > d+Math.Max(0,Math.Max(a,b));
        }
        if (Separate(n) || Separate(m)) return false;
        bool Edge(Vec3 e) => Separate(Vec3.Cross(e,p)) || Separate(Vec3.Cross(e,q)) || Separate(Vec3.Cross(e,q-p));
        if (Edge(u) || Edge(v) || Edge(v-u)) return false;
        return !Separate(Vec3.Cross(n,u)) && !Separate(Vec3.Cross(n,v)) && !Separate(Vec3.Cross(n,v-u))
            && !Separate(Vec3.Cross(m,p)) && !Separate(Vec3.Cross(m,q)) && !Separate(Vec3.Cross(m,q-p));
    }
}

// Reuse the partition for all poses of the same skinned mesh. Only points and bounds change.
internal sealed class GearTree
{
    private readonly record struct Face(int A,int B,int C);
    private readonly record struct Node(int First,int Count,int Left,int Right);
    private readonly record struct Box(Vec3 Min,Vec3 Max)
    {
        public static Box Empty => new(new(double.MaxValue,double.MaxValue,double.MaxValue),
            new(double.MinValue,double.MinValue,double.MinValue));
        public Box Add(Vec3 p) => new(new(Math.Min(Min.X,p.X),Math.Min(Min.Y,p.Y),Math.Min(Min.Z,p.Z)),
            new(Math.Max(Max.X,p.X),Math.Max(Max.Y,p.Y),Math.Max(Max.Z,p.Z)));
        public bool Touch(Box b) => Max.X>=b.Min.X && Min.X<=b.Max.X && Max.Y>=b.Min.Y &&
            Min.Y<=b.Max.Y && Max.Z>=b.Min.Z && Min.Z<=b.Max.Z;
        public bool Near(Vec3 p,double radiusSquared)
        {
            var x=Math.Max(0,Math.Max(Min.X-p.X,p.X-Max.X));
            var y=Math.Max(0,Math.Max(Min.Y-p.Y,p.Y-Max.Y));
            var z=Math.Max(0,Math.Max(Min.Z-p.Z,p.Z-Max.Z));
            return x*x+y*y+z*z<=radiusSquared;
        }
        public Box Move(Mat4 m)
        {
            var center = m.TransformPoint((Min+Max)*.5);
            var r = (Max-Min)*.5;
            var h = new Vec3(Math.Abs(m.M11)*r.X+Math.Abs(m.M12)*r.Y+Math.Abs(m.M13)*r.Z+1e-9,
                Math.Abs(m.M21)*r.X+Math.Abs(m.M22)*r.Y+Math.Abs(m.M23)*r.Z+1e-9,
                Math.Abs(m.M31)*r.X+Math.Abs(m.M32)*r.Y+Math.Abs(m.M33)*r.Z+1e-9);
            return new(center-h,center+h);
        }
    }

    private readonly Vec3[] points;
    private readonly Face[] faces;
    private readonly Node[] nodes;
    private readonly Box[] boxes;
    private GearTriangle Triangle(int i)
    {
        var f=faces[i];
        return new(points[f.A],points[f.B],points[f.C]);
    }

    internal GearTree(IasFitModel model,CancellationToken ct,GearTree? topology=null)
    {
        points=model.Meshes.SelectMany(m=>m.Points).ToArray();
        foreach (var p in points)
            if (!double.IsFinite(p.X+p.Y+p.Z)) throw new InvalidDataException("碰撞网格坐标无效。");
        if (topology != null)
        {
            if (topology.points.Length!=points.Length) throw new InvalidDataException("姿势网格拓扑改变。");
            faces=topology.faces;
            nodes=topology.nodes;
        }
        else
        {
            var list = new List<Face>();
            int start=0;
            foreach (var mesh in model.Meshes)
            {
                var indices=mesh.Indices;
                for (int i=0;i<indices.Length;i+=3)
                    list.Add(new(start+indices[i],start+indices[i+1],start+indices[i+2]));
                start+=mesh.Points.Length;
            }
            if (list.Count==0) throw new InvalidDataException("缺少碰撞面。");
            faces=list.ToArray();
            var tree=new List<Node>();
            int Split(int first,int count,int depth)
            {
                ct.ThrowIfCancellationRequested();
                int index=tree.Count;
                tree.Add(default);
                if (count<=6)
                {
                    tree[index]=new(first,count,-1,-1);
                    return index;
                }
                var bounds=Box.Empty;
                for(int i=first;i<first+count;i++) bounds=bounds.Add(points[faces[i].A]);
                var size=bounds.Max-bounds.Min;
                int axis=size.X>size.Y ? (size.X>size.Z?0:2) : (size.Y>size.Z?1:2);
                double Coord(Vec3 p)=>axis==0?p.X:axis==1?p.Y:p.Z;
                double mid=Coord((bounds.Min+bounds.Max)*.5);
                int pivot=first;
                for(int i=first;i<first+count;i++)
                    if(Coord(points[faces[i].A])<mid)
                    {
                        (faces[i],faces[pivot])=(faces[pivot],faces[i]);
                        pivot++;
                    }
                int n=pivot-first;
                if (depth>=30 || n==0 || n==count) n=count/2;
                tree[index]=new(first,count,Split(first,n,depth+1),Split(first+n,count-n,depth+1));
                return index;
            }
            Split(0,faces.Length,0);
            nodes=tree.ToArray();
        }
        boxes=new Box[nodes.Length];
        for(int i=nodes.Length-1;i>=0;i--)
        {
            if ((i&4095)==0) ct.ThrowIfCancellationRequested();
            var node=nodes[i];
            var b=Box.Empty;
            if(node.Left>=0)
            {
                var right=boxes[node.Right];
                b=boxes[node.Left].Add(right.Min).Add(right.Max);
            }
            else for(int j=node.First;j<node.First+node.Count;j++)
            {
                var t=Triangle(j);
                b=b.Add(t.A).Add(t.B).Add(t.C);
            }
            boxes[i]=b;
        }
    }

    // A close vertex pair is a conservative witness of proximity, including tangential contact.
    internal bool HasNearbyPoint(GearTree gear,Mat4 transform,double radius,CancellationToken ct,
        GearRegion[]? regions=null,bool[]? supportNodes=null)
    {
        var limit=radius*radius;
        bool Close(int index,Vec3 p)
        {
            if(regions!=null && regions[index]!=GearRegion.Torso) return false;
            var delta=points[index]-p;
            return Vec3.Dot(delta,delta)<=limit;
        }
        bool Near(int i,Vec3 p)
        {
            if(supportNodes?[i]==false || !boxes[i].Near(p,limit)) return false;
            var node=nodes[i];
            if(node.Left>=0) return Near(node.Left,p) || Near(node.Right,p);
            for(int j=node.First;j<node.First+node.Count;j++)
            {
                var f=faces[j];
                if(Close(f.A,p) || Close(f.B,p) || Close(f.C,p)) return true;
            }
            return false;
        }
        // Sample referenced vertices only. A miss conservatively rejects the position.
        int stride=Math.Max(1,gear.faces.Length/256);
        for(int i=0;i<gear.faces.Length;i+=stride)
        {
            ct.ThrowIfCancellationRequested();
            if(Near(0,transform.TransformPoint(gear.points[gear.faces[i].A]))) return true;
        }
        return false;
    }

    internal ReadOnlySpan<Vec3> Points => points;

    // Return the displacement to an actual trunk vertex, in character coordinates.
    // Use the middle of the weapon for seating to avoid resting it on the muzzle alone.
    internal Vec3? SeatingVector(Vec3[] probes,Mat4 transform,GearRegion[] regions,bool[] mask,CancellationToken ct,
        double radius=.055)
    {
        double best=radius*radius;
        Vec3? shift=null;
        void Consider(int index,Vec3 p)
        {
            if(regions[index]!=GearRegion.Torso) return;
            var d=points[index]-p;
            double squared=Vec3.Dot(d,d);
            if(squared>=best) return;
            best=squared;
            shift=d;
        }
        void Visit(int index,Vec3 p)
        {
            if(!mask[index] || !boxes[index].Near(p,best)) return;
            var node=nodes[index];
            if(node.Left>=0) { Visit(node.Left,p); Visit(node.Right,p); return; }
            for(int j=node.First;j<node.First+node.Count;j++)
            {
                var f=faces[j];
                Consider(f.A,p);
                Consider(f.B,p);
                Consider(f.C,p);
            }
        }
        foreach(var point in probes)
        {
            ct.ThrowIfCancellationRequested();
            Visit(0,transform.TransformPoint(point));
        }
        return shift;
    }

    // A posed tree shares topology with the bind tree. Exclude whole subtrees made
    // solely of limbs, hair or accessories during proximity queries, never during Hits.
    internal bool[] SupportNodes(GearRegion[] labels)
    {
        if(labels.Length!=points.Length) throw new InvalidDataException("支撑区域与模型拓扑不一致。");
        var mask=new bool[nodes.Length];
        for(int i=nodes.Length-1;i>=0;i--)
        {
            var node=nodes[i];
            if(node.Left>=0) mask[i]=mask[node.Left] || mask[node.Right];
            else for(int j=node.First;j<node.First+node.Count;j++)
            {
                var f=faces[j];
                if(labels[f.A]!=GearRegion.Torso && labels[f.B]!=GearRegion.Torso && labels[f.C]!=GearRegion.Torso) continue;
                mask[i]=true;
                break;
            }
        }
        return mask;
    }

    // The second tree is rigidly transformed into this tree's coordinates.
    internal bool Hits(GearTree gear,Mat4 transform,CancellationToken ct,Action<GearTriangle,GearTriangle>? report=null)
    {
        int visited=0;
        bool hit=false;
        bool Visit(int i,int j,Box moved)
        {
            if ((visited++ & 2047)==0) ct.ThrowIfCancellationRequested();
            if (!boxes[i].Touch(moved)) return false;
            var a=nodes[i];
            var b=gear.nodes[j];
            if(a.Left>=0 && (b.Left<0 || a.Count>=b.Count))
                return Visit(a.Left,j,moved) || Visit(a.Right,j,moved);
            if(b.Left>=0)
                return Visit(i,b.Left,gear.boxes[b.Left].Move(transform)) || Visit(i,b.Right,gear.boxes[b.Right].Move(transform));
            for(int y=b.First;y<b.First+b.Count;y++)
            {
                var t=gear.Triangle(y).Move(transform);
                var bounds=Box.Empty.Add(t.A).Add(t.B).Add(t.C);
                if(!boxes[i].Touch(bounds)) continue;
                for(int x=a.First;x<a.First+a.Count;x++)
                {
                    var s=Triangle(x);
                    if(!bounds.Touch(Box.Empty.Add(s.A).Add(s.B).Add(s.C)) || !s.Intersects(t)) continue;
                    if(report==null) return true;
                    hit=true;
                    report(s,t);
                }
            }
            return false;
        }
        return Visit(0,0,gear.boxes[0].Move(transform)) || hit;
    }
}
