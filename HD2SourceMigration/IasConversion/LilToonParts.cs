using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

/// <summary>
/// 按骨骼归属、位置和底图颜色判断每个材质属于脸、皮肤、头发还是衣服。
/// 成品里没有材质名，也不能按角色写特例。认不出的一律按衣服处理。
/// </summary>
internal static class LilToonParts
{
    internal sealed record Image(int Width, int Height, byte[] Rgba);
    internal sealed record Surface(ulong Material, Vec3[] Points, int[] Indices, (float U,float V)[] Uv, float[] Head, double[] Front);
    internal sealed record Result(LilToonPart Part, bool Outline)
    {
        internal string Detail { get; init; } = "";
    }

    private sealed class Stats
    {
        internal int Vertices;
        internal double Head, Skin;
        internal double[] Color = [0,0,0];
        internal double Area;
        internal Vec3 Min = new(1e9,1e9,1e9), Max = new(-1e9,-1e9,-1e9);
        internal double Back = 1e9, Ahead = -1e9;
        internal bool OnHead => Head >= .6;
    }

    internal static Surface FromMesh(IasFitMesh mesh)
    {
        var head = new float[mesh.Points.Length];
        var front = new double[mesh.Points.Length];
        if (mesh.SkinData is { } skin && skin.Rig.Slot("head") is var slot and >= 0)
        {
            var under = new bool[skin.Rig.Count];
            for (int i=0;i<under.Length;i++)
                for (int s=i,depth=0;s>=0 && depth<256 && !under[i];s=skin.Rig.Parent(s),depth++) under[i] = s==slot;
            // 脚趾相对脚踝的方向就是角色朝向，不假定坐标轴。
            int foot = skin.Rig.Slot("l_foot"), toe = skin.Rig.Slot("l_toe");
            var ahead = foot >= 0 && toe >= 0 ? skin.Rig.Bind(toe).Origin-skin.Rig.Bind(foot).Origin : default;
            ahead = new(ahead.X,ahead.Y,0);
            ahead = ahead.Length > 1e-6 ? ahead*(1/ahead.Length) : new(0,1,0);
            var origin = skin.Rig.Bind(slot).Origin;
            for (int i=0;i<head.Length;i++)
            {
                head[i] = skin.Weights[i].Where(w=>under[w.Slot]).Sum(w=>w.Weight);
                front[i] = Vec3.Dot(mesh.Points[i]-origin,ahead);
            }
        }
        return new(mesh.MaterialId,mesh.Points,mesh.Indices,mesh.TextureCoordinates,head,front);
    }

    /// <summary>模型实际用到的贴图区域里，遮罩不透明的占比。</summary>
    internal static double Opaque(IEnumerable<Surface> surfaces, Image mask)
    {
        long total = 0, solid = 0;
        foreach (int at in Footprint(surfaces,mask))
        {
            total++;
            if (mask.Rgba[4*at] >= 250) solid++;
        }
        return total == 0 ? 0 : (double)solid/total;
    }

    internal static Dictionary<ulong,Result> Classify(IReadOnlyList<Surface> surfaces, IReadOnlyDictionary<ulong,Image> images)
    {
        var stats = new Dictionary<ulong,Stats>();
        foreach (var group in surfaces.GroupBy(s=>s.Material))
        {
            var s = stats[group.Key] = new();
            foreach (var surface in group)
            {
                for (int i=0;i<surface.Points.Length;i++)
                {
                    var p = surface.Points[i];
                    s.Vertices++;
                    s.Head += surface.Head[i];
                    s.Min = new(Math.Min(s.Min.X,p.X),Math.Min(s.Min.Y,p.Y),Math.Min(s.Min.Z,p.Z));
                    s.Max = new(Math.Max(s.Max.X,p.X),Math.Max(s.Max.Y,p.Y),Math.Max(s.Max.Z,p.Z));
                    s.Back = Math.Min(s.Back,surface.Front[i]);
                    s.Ahead = Math.Max(s.Ahead,surface.Front[i]);
                }
                for (int i=0;i+2<surface.Indices.Length;i+=3)
                    s.Area += Vec3.Cross(surface.Points[surface.Indices[i+1]]-surface.Points[surface.Indices[i]],
                        surface.Points[surface.Indices[i+2]]-surface.Points[surface.Indices[i]]).Length/2;
            }
            if (s.Vertices > 0) s.Head /= s.Vertices;
            if (!images.TryGetValue(group.Key,out var image)) continue;
            int skin = 0, count = 0;
            var pixels = Footprint(group,image).ToArray();
            foreach (int at in pixels)
            {
                count++;
                if (SkinLike(image.Rgba[4*at],image.Rgba[4*at+1],image.Rgba[4*at+2])) skin++;
            }
            if (count == 0) continue;
            s.Skin = (double)skin/count;
            // 逐通道取中位数，少量描线和花纹不影响主色。
            for (int c=0;c<3;c++)
            {
                var values = pixels.Select(at=>image.Rgba[4*at+c]).Order().ToArray();
                s.Color[c] = values[values.Length/2];
            }
        }

        // 脸：头部材质里以肤色为主、面积最大的一块，并且主要在头骨前方。
        var heads = stats.Where(p=>p.Value.OnHead).ToArray();
        var face = heads.Where(p=>p.Value.Skin >= .5 && p.Value.Back > -p.Value.Ahead)
            .OrderByDescending(p=>p.Value.Area).Select(p=>p.Value).FirstOrDefault()
            ?? stats.Values.Where(s=>s.Skin >= .5 && s.Head is > .02 and < .6).OrderByDescending(s=>s.Area).FirstOrDefault();

        return stats.ToDictionary(p=>p.Key,p=>
        {
            var s = p.Value;
            var result = Decide(s);
            return result with { Detail = $"头 {s.Head:P0} 肤色 {s.Skin:P0} 主色 {string.Join('/',s.Color)} 前后 {s.Back:0.00}~{s.Ahead:0.00} 面积 {s.Area:0.000}" };
        });

        Result Decide(Stats s)
        {
            if (s == face) return new(s.OnHead ? LilToonPart.Face : LilToonPart.Skin,true);
            bool near = face != null && SameTone(face.Color,s.Color) && s.Skin >= .5;
            if (!s.OnHead) return new(near ? LilToonPart.Skin : LilToonPart.Cloth,true);
            if (face is { OnHead: true })
            {
                // 眼睛、睫毛、眉毛和口腔嵌在脸的范围内，且只占脸的一小部分。这些部件描边会糊成一团。
                const double margin = .012;
                bool inside = s.Min.X > face.Min.X-margin && s.Max.X < face.Max.X+margin &&
                    s.Min.Z > face.Min.Z-margin && s.Max.Z < face.Max.Z+margin && s.Back > face.Back-margin && s.Ahead < face.Ahead+margin;
                if (inside && s.Area < face.Area*.6) return new(LilToonPart.Face,false);
            }
            return new(near ? LilToonPart.Face : LilToonPart.Hair,true);
        }
    }

    private static bool SkinLike(int r, int g, int b)
    {
        int max = Math.Max(r,Math.Max(g,b)), min = Math.Min(r,Math.Min(g,b));
        if (r != max || max < 90) return false;
        double chroma = max-min, saturation = chroma/max;
        if (saturation is < .04 or > .6) return false;
        double hue = 60*(g-b)/chroma;
        // 很白的皮肤常偏粉，色相会略过红色。
        // 金发、浅褐发和米色布料偏黄，肤色不会黄到这个程度。
        return hue <= 25 && hue >= (saturation < .15 ? -24 : -6);
    }

    // 比较色度，不比较明暗：身体贴图常比脸略深。
    private static bool SameTone(double[] a, double[] b)
    {
        double sa = a.Sum(), sb = b.Sum();
        if (sa <= 0 || sb <= 0 || sb/sa is < .7 or > 1.4) return false;
        return Math.Sqrt(Enumerable.Range(0,3).Sum(i=>Math.Pow(a[i]/sa-b[i]/sb,2))) < .03;
    }

    private static HashSet<int> Footprint(IEnumerable<Surface> surfaces, Image image)
    {
        var covered = new HashSet<int>();
        foreach (var s in surfaces)
        {
            if (s.Uv.Length != s.Points.Length) continue;
            for (int i=0;i+2<s.Indices.Length;i+=3)
            {
                var a = s.Uv[s.Indices[i]];
                var b = s.Uv[s.Indices[i+1]];
                var c = s.Uv[s.Indices[i+2]];
                double ax = a.U*image.Width, ay = a.V*image.Height, bx = b.U*image.Width, by = b.V*image.Height,
                    cx = c.U*image.Width, cy = c.V*image.Height;
                double minX = Math.Floor(Math.Min(ax,Math.Min(bx,cx))), maxX = Math.Floor(Math.Max(ax,Math.Max(bx,cx))),
                    minY = Math.Floor(Math.Min(ay,Math.Min(by,cy))), maxY = Math.Floor(Math.Max(ay,Math.Max(by,cy)));
                Mark(Math.Floor((ax+bx+cx)/3),Math.Floor((ay+by+cy)/3));
                // 铺贴的大三角形会反复盖满整张图，取中心即可。
                if ((maxX-minX+1)*(maxY-minY+1) > 4d*image.Width*image.Height) continue;
                double area = (bx-ax)*(cy-ay)-(by-ay)*(cx-ax);
                if (area == 0) continue;
                for (double y=minY;y<=maxY;y++)
                for (double x=minX;x<=maxX;x++)
                {
                    double px = x+.5, py = y+.5;
                    double u = ((bx-px)*(cy-py)-(by-py)*(cx-px))/area, v = ((cx-px)*(ay-py)-(cy-py)*(ax-px))/area;
                    if (u >= 0 && v >= 0 && u+v <= 1) Mark(x,y);
                }
            }
        }
        return covered;

        void Mark(double x, double y)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y)) return;
            int column = (int)(x-image.Width*Math.Floor(x/image.Width)), row = (int)(y-image.Height*Math.Floor(y/image.Height));
            covered.Add(Math.Min(row,image.Height-1)*image.Width+Math.Min(column,image.Width-1));
        }
    }

    internal static async Task<List<Surface>> ReadAsync(IReadOnlyList<PatchTocEntry> units, IReadOnlyDictionary<string,IReadOnlyList<PatchTocEntry>> entries,
        IReadOnlySet<ulong> materials, CancellationToken ct)
    {
        var meshes = new List<IasFitMesh>();
        var reader = new PatchUnitMeshReader();
        foreach (var unit in units)
        {
            var model = await reader.ReadPreviewAsync(unit,entries[unit.SourceFilePath],ct).ConfigureAwait(false);
            if (model.Model.Materials.Any(m=>materials.Contains(m.MaterialId)))
                IasStandardConverter.AddSurface(model.Model,meshes,ct,splitSections: true);
        }
        return meshes.Where(m=>materials.Contains(m.MaterialId)).Select(FromMesh).ToList();
    }
}
