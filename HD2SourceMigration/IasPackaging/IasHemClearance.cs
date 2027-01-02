using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static class IasHemClearance
{
    // Measure in the final bind pose, after the avatar's stance and proportions have changed.
    public static RetargetResult Apply(SourceGeometry geometry, RetargetResult fit, Hd2Rig rig,
        IReadOnlyList<int> panels, bool inferred, CancellationToken token)
    {
        Vec3? Joint(string name) => rig.Bones.FirstOrDefault(b => b.Name == name) is { } bone &&
            fit.ShippedRest.TryGetValue(bone.Index, out var matrix) ? matrix.Origin : null;
        if (Joint("l_thigh") is not { } left || Joint("r_thigh") is not { } right ||
            Joint("l_knee") is not { } knee || Joint("r_knee") is not { } other) return fit;
        var hip = (left + right) * .5;
        double length = hip.Z - (knee.Z + other.Z) * .5;
        if (length <= 0 || Math.Abs(left.X - right.X) < .15 * length) return fit;
        var points = fit.Output;
        var cloth = new List<int>();
        var legs = new HashSet<Vec3>();
        foreach (var group in geometry.Triangles.GroupBy(t => t.MaterialIndex))
        {
            token.ThrowIfCancellationRequested();
            var ids = new HashSet<int>();
            foreach (var t in group) { ids.Add(t.A); ids.Add(t.B); ids.Add(t.C); }
            double low = ids.Min(i => points[i].Z);
            if (!panels.Contains(group.Key))
            {
                // A body or fitted wrap must extend both below the knees and up to the hips.
                if (low > hip.Z - length || ids.Max(i => points[i].Z) < hip.Z - .15 * length) continue;
                foreach (var i in ids)
                {
                    var p = points[i];
                    if (Math.Abs(p.X - hip.X) < .65 * length && p.Z > hip.Z - length &&
                        p.Z < hip.Z + .22 * length) legs.Add(p);
                }
                continue;
            }
            // Only a free panel spanning both thighs and surrounding them front to back.
            if (low < hip.Z - length || low > hip.Z - .12 * length) continue;
            var band = ids.Select(i => points[i]).Where(p => p.Z < hip.Z).ToArray();
            if (band.Length < 32 || band.Min(p => p.X) >= Math.Min(left.X, right.X) ||
                band.Max(p => p.X) <= Math.Max(left.X, right.X) ||
                band.Min(p => p.Y) >= hip.Y || band.Max(p => p.Y) <= hip.Y) continue;
            cloth.AddRange(ids);
        }
        if (legs.Count < 64 || cloth.Count == 0) return fit;
        var moved = points.ToArray();
        Separate(moved, cloth, legs, hip, length, token);
        if (!cloth.Any(i => moved[i] != points[i])) return fit;
        var result = fit with { Output = moved, IdleOutput = moved };
        // Keep authored chains intact. Generated cloth still needs its leg motion
        // when the physics solver is idle. Share the gradient across trim and lining.
        if (!inferred) return result;
        int l = rig.Find("l_thigh")!.Index, r = rig.Find("r_thigh")!.Index;
        var follow = new Dictionary<int, (int, int, double, double)>();
        foreach (int index in cloth)
        {
            var p = moved[index];
            var (blend, rightShare) = Follow(p, hip, length, right.X - left.X);
            if (blend > 0) follow[index] = (l, r, blend, rightShare);
        }
        return result with { HemFollow = follow };
    }

    internal static (double Blend, double RightShare) Follow(Vec3 p, Vec3 hip, double length, double signedWidth)
    {
        // Blend through the centre instead of pinning it to the pelvis when both knees rise.
        double t = Math.Clamp(.5 + (p.X - hip.X) / (.74 * signedWidth), 0, 1);
        double down = Math.Clamp((hip.Z + .04 * length - p.Z) / (.245 * length), 0, 1);
        return (.86 * down, t * t * (3 - 2 * t));
    }

    internal static void Separate(Vec3[] points, IEnumerable<int> cloth, IEnumerable<Vec3> legs,
        Vec3 hip, double length, CancellationToken token)
    {
        // A continuous envelope shared by all layers, UV seams and reversed faces.
        // The taper retains pleats instead of clamping every vertex to the same depth.
        double cell = length * .12;
        int Bin(double value) => (int)Math.Floor(value / cell);
        var grid = legs.ToLookup(p => (Bin(p.X), Bin(p.Z)));
        foreach (var i in cloth.Distinct())
        {
            token.ThrowIfCancellationRequested();
            var p = points[i];
            if (p.Z >= hip.Z + .16 * length || Math.Abs(p.Y - hip.Y) < .075 * length) continue;
            double sign = Math.Sign(p.Y - hip.Y);
            double penetration = double.NegativeInfinity;
            int x = Bin(p.X), z = Bin(p.Z);
            for (int dx = -1; dx <= 1; dx++)
            for (int dz = -1; dz <= 1; dz++)
            foreach (var q in grid[(x + dx, z + dz)])
            {
                double u = (p.X - q.X) / cell, v = (p.Z - q.Z) / cell;
                double r2 = u * u + v * v;
                if (r2 < 1)
                    penetration = Math.Max(penetration, sign * (q.Y - p.Y) - .06 * length * r2);
            }
            double lift = Math.Clamp(.8 * (penetration + .05 * length), 0, .09 * length);
            double fade = Math.Clamp((hip.Z + .16 * length - p.Z) / (.24 * length), 0, 1);
            points[i] = p with { Y = p.Y + sign * lift * fade };
        }
    }
}
