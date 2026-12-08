using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>AR186220 skin in avatar bind space, without textures, clothing or equipment controls.</summary>
internal sealed class NativeLegSurface
{
    internal static readonly uint[] Bones = new[] { "hips","spine1","l_thigh","l_knee","l_foot","l_ball",
        "r_thigh","r_knee","r_foot","r_ball" }.Select(Hd2NameHash.Of).ToArray();
    internal static readonly Lazy<NativeLegSurface[]> Both = new(Read);
    internal readonly Vec3 Hip, Knee, Ankle;
    private readonly Vec3[] points;
    private readonly float[][] weights;
    private readonly (int A, int B, int C)[] faces;
    private readonly List<int>[] bands;
    internal readonly LegSections Sections;
    internal readonly double BlendLow, BlendHigh;

    private static NativeLegSurface[] Read()
    {
        using var stream = typeof(NativeLegSurface).Assembly.GetManifestResourceStream("HD2.NativeLegSurface")
            ?? throw new InvalidDataException("Missing native leg surface.");
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != 0x3147454c) throw new InvalidDataException("Invalid leg surface header.");
        return [new(reader), new(reader)];
    }

    private NativeLegSurface(BinaryReader reader)
    {
        Vec3 Point() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        Hip = Point(); Knee = Point(); Ankle = Point(); _ = Point(); // Forefoot bind pivot.
        points = new Vec3[reader.ReadInt32()]; faces = new (int, int, int)[reader.ReadInt32()];
        weights = new float[points.Length][];
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = Point();
            weights[i] = new float[Bones.Length];
            int count = reader.ReadByte();
            for (int k = 0; k < count; k++) weights[i][reader.ReadByte()] += reader.ReadSingle();
        }
        var joint = Enumerable.Range(0, points.Length).Where(i =>
            (weights[i][2] > 0 && weights[i][3] > 0) || (weights[i][6] > 0 && weights[i][7] > 0)).ToArray();
        BlendLow = joint.Min(i => points[i].Z);
        BlendHigh = joint.Max(i => points[i].Z);
        Sections = new(points.Min(p => p.Z), points.Max(p => p.Z));
        bands = Enumerable.Range(0, LegSections.Count).Select(_ => new List<int>()).ToArray();
        for (int i = 0; i < faces.Length; i++)
        {
            var (a, b, c) = faces[i] = (reader.ReadUInt16(), reader.ReadUInt16(), reader.ReadUInt16());
            Sections.Add(points[a], points[b], points[c]);
            var lo = Sections.Index(Math.Min(points[a].Z, Math.Min(points[b].Z, points[c].Z)));
            var hi = Sections.Index(Math.Max(points[a].Z, Math.Max(points[b].Z, points[c].Z)));
            for (int k = Math.Max(0, lo - 1); k <= Math.Min(bands.Length - 1, hi + 1); k++) bands[k].Add(i);
        }
    }

    internal IReadOnlyList<RetargetedInfluence>? Sample(Vec3 point)
    {
        var closest = double.PositiveInfinity;
        int face = -1;
        Vec3 bary = default;
        foreach (var i in bands[Sections.Index(point.Z)])
        {
            var (a, b, c) = faces[i];
            var q = NativeHandSurface.Closest(point, points[a], points[b], points[c]);
            var delta = points[a] * q.X + points[b] * q.Y + points[c] * q.Z - point;
            var distance = Vec3.Dot(delta, delta);
            if (distance >= closest) continue;
            closest = distance; face = i; bary = q;
        }
        if (face < 0) return null;
        return Weights(face, bary);
    }

    // Intersect a horizontal ray with the authored surface. Positions and weights
    // come from exactly the same barycentric coordinates, including the knee pit.
    internal (Vec3 Point, IReadOnlyList<RetargetedInfluence> Skin)? SurfaceAt(Vec3 origin, Vec3 direction)
    {
        double farthest = 0;
        int face = -1;
        Vec3 bary = default;
        foreach (int i in bands[Sections.Index(origin.Z)])
        {
            var (a,b,c) = faces[i];
            var ab = points[b] - points[a];
            var ac = points[c] - points[a];
            var h = Vec3.Cross(direction, ac);
            var det = Vec3.Dot(ab, h);
            if (Math.Abs(det) < 1e-13) continue;
            var s = origin - points[a];
            var u = Vec3.Dot(s, h) / det;
            if (u < 0 || u > 1) continue;
            var q = Vec3.Cross(s, ab);
            var v = Vec3.Dot(direction, q) / det;
            if (v < 0 || u + v > 1) continue;
            var distance = Vec3.Dot(ac, q) / det;
            if (distance <= farthest) continue;
            farthest = distance;
            face = i;
            bary = new(1-u-v,u,v);
        }
        if (face < 0) return null;
        return (origin + direction*farthest, Weights(face,bary));
    }

    private IReadOnlyList<RetargetedInfluence> Weights(int face, Vec3 bary)
    {
        var f = faces[face];
        var result = new Dictionary<uint, double>();
        for (int k = 0; k < Bones.Length; k++)
        {
            var w = bary.X * weights[f.A][k] + bary.Y * weights[f.B][k] + bary.Z * weights[f.C][k];
            if (w > 0) result.Add(Bones[k], w);
        }
        return RetargetedMeshBuilder.PackWeights(result);
    }
}

// Horizontal cross sections register corresponding directions on the two leg shells.
internal sealed class LegSections(double low, double high)
{
    internal const int Count = 129;
    internal double Low => low;
    internal double High => high;
    private readonly Bounds?[] rows = new Bounds?[Count];
    internal readonly record struct Bounds(double Left, double Right, double Back, double Front)
    {
        internal Bounds Include(Vec3 p) => new(Math.Min(Left, p.X), Math.Max(Right, p.X), Math.Min(Back, p.Y), Math.Max(Front, p.Y));
        internal static Bounds Mix(Bounds a, Bounds b, double t) => new(a.Left + (b.Left - a.Left) * t, a.Right + (b.Right - a.Right) * t,
            a.Back + (b.Back - a.Back) * t, a.Front + (b.Front - a.Front) * t);
    }
    internal int Index(double z) => (int)Math.Clamp(Math.Floor((z - low) / (high - low) * (Count - 1)), 0, Count - 1);
    internal void Add(Vec3 a, Vec3 b, Vec3 c)
    {
        Edge(a, b); Edge(b, c); Edge(c, a);
    }
    private void Edge(Vec3 a, Vec3 b)
    {
        if (b.Z < a.Z) (a, b) = (b, a);
        if (b.Z - a.Z < 1e-9) return;
        for (int i = Index(a.Z); i <= Index(b.Z) + 1 && i < Count; i++)
        {
            double z = low + i * (high - low) / (Count - 1);
            if (z < a.Z || z > b.Z) continue;
            var p = a + (b - a) * ((z - a.Z) / (b.Z - a.Z));
            rows[i] = rows[i]?.Include(p) ?? new Bounds(p.X, p.X, p.Y, p.Y);
        }
    }
    internal Bounds? At(double z)
    {
        var t = Math.Clamp((z - low) / (high - low) * (Count - 1), 0, Count - 1);
        int i = (int)t, j = Math.Min(i + 1, Count - 1);
        if (rows[i] is { } a && rows[j] is { } b) return Bounds.Mix(a, b, t - i);
        return rows[i] ?? rows[j];
    }
}
