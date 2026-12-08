using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>The connected leg shell around the knee, with fixed joins to separate boots and clothing.</summary>
internal sealed record NativeLegBody(HashSet<Vec3> Points, LegSections Sections, double Low, double High)
{
    internal Dictionary<Vec3, Vec3> VariantToBody { get; init; } = [];
    internal List<HashSet<Vec3>> ThighAttachments { get; init; } = [];
    internal HashSet<Vec3> WaistAttachments { get; init; } = [];
    internal List<HashSet<Vec3>> LayeredRibbons { get; init; } = [];
    internal HashSet<Vec3> KneeLayers { get; init; } = [];
    private (double Knee, double Boundary)? UpperOpening { get; init; }

    internal static NativeLegBody? Find(IReadOnlyList<(Vec3 A, Vec3 B, Vec3 C)> triangles,
        double lowJoint, double highJoint, double ankle, double hip, RetargetedMesh[]? meshes = null, double? knee = null, Action<string>? report = null)
    {
        var parent = new Dictionary<Vec3, Vec3>();
        Vec3 Root(Vec3 p)
        {
            if (!parent.ContainsKey(p)) parent[p] = p;
            while (p != parent[p]) { parent[p] = parent[parent[p]]; p = parent[p]; }
            return p;
        }
        foreach (var (a,b,c) in triangles)
        {
            parent[Root(b)] = Root(a);
            parent[Root(c)] = Root(a);
        }
        var groups = parent.Keys.ToArray().GroupBy(Root).Select(g =>
            (Points: g.ToHashSet(), Min: g.Min(p => p.Z), Max: g.Max(p => p.Z))).ToArray();
        var crossing = groups.Where(g => g.Min < lowJoint && g.Max > highJoint).ToArray();
        if (crossing.Length == 0) { report?.Invoke("没有贯穿膝部的连续腿面"); return null; }

        var body = crossing.MaxBy(g => g.Points.Count);
        var ribbons = new List<HashSet<Vec3>>();
        (double, double)? upperOpening = null;
        if (knee is double pivot && meshes is not null && body.Min <= ankle)
        {
            var overlaps = groups.Where(g => g.Points != body.Points && g.Min < pivot && g.Max > pivot).ToArray();
            if (overlaps.Length > 0)
            {
                var section = new NativeLegSectionTopology(body.Points, triangles, pivot);
                if (section.IsClosed)
                    foreach (var other in overlaps)
                        if (new NativeLegSectionTopology(other.Points, triangles, pivot).IsLayeredRibbon(meshes))
                            ribbons.Add(other.Points);
                if (ribbons.Count > 0)
                {
                    groups = groups.Where(g => !ribbons.Contains(g.Points)).ToArray();
                    crossing = crossing.Where(g => !ribbons.Contains(g.Points)).ToArray();
                    if (section.FirstOpenEdgeAbove(pivot) is double boundary)
                        upperOpening = (pivot, boundary);
                }
            }
        }
        var layers = new HashSet<Vec3>();
        // A stocking, trouser leg or skirt can cross the knee without extending from ankle to hip.
        // The full leg must be unique and enclose the joint. Keep the garment's own radial offset.
        if (crossing.Length > 1 && knee is double k && meshes is not null)
        {
            var full = crossing.Where(g => g.Min <= ankle && g.Max >= hip).ToArray();
            var legBones = full.Length == 1 ? meshes.SelectMany(m => m.Vertices).Where(v => full[0].Points.Contains(v.Position))
                .SelectMany(v => v.Influences).Where(w => w.Weight > 0).Select(w => w.BoneHash).ToHashSet() : [];
            bool carriesKnee = new[] { 2, 6 }.Any(i => legBones.Contains(NativeLegSurface.Bones[i]) && legBones.Contains(NativeLegSurface.Bones[i + 1]));
            if (full.Length == 1 && carriesKnee && new NativeLegSectionTopology(full[0].Points, triangles, k).IsClosed)
            {
                body = full[0];
                foreach (var other in crossing.Where(g => g.Points != body.Points))
                    layers.UnionWith(other.Points);
                groups = groups.Where(g => !layers.Overlaps(g.Points)).ToArray();
                crossing = full;
            }
        }
        var aliases = new Dictionary<Vec3, Vec3>();
        if (crossing.Length > 1)
        {
            if (meshes is null || crossing.Any(g => g.Min > ankle || g.Max < hip))
            { report?.Invoke($"膝区有 {crossing.Length} 个重叠网格，无法确认同一腿面"); return null; }
            var lookup = meshes.SelectMany(m => m.Vertices).Where(v => body.Points.Contains(v.Position))
                .ToLookup(v => (v.U, v.V), v => v.Position);
            var uvByPoint = meshes.SelectMany(m => m.Vertices).ToLookup(v => v.Position, v => (v.U, v.V));
            // A recolour can carry an offset duplicate of the same UV mesh. Require mutual
            // coverage through the bend; a nearby skirt or knee plate is insufficient.
            double tolerance = (highJoint - lowJoint) * .01;
            foreach (var layer in crossing.Where(g => !ReferenceEquals(g.Points, body.Points)))
            {
                var matched = new HashSet<Vec3>();
                var kneeUvs = new HashSet<(float, float)>();
                foreach (var p in layer.Points)
                {
                    double best = tolerance;
                    foreach (var uv in uvByPoint[p])
                        foreach (var q in lookup[uv])
                        {
                            var distance = Vec3.Distance(p, q);
                            if (distance >= best) continue;
                            best = distance;
                            aliases[p] = q;
                            if (p.Z >= lowJoint && p.Z <= highJoint) kneeUvs.Add((uv.U, uv.V));
                        }
                    if (aliases.TryGetValue(p, out var mapped)) matched.Add(mapped);
                    else if (p.Z > lowJoint + tolerance && p.Z < highJoint - tolerance) return null;
                }
                if (kneeUvs.Count < 3 || body.Points.Any(p =>
                    p.Z > lowJoint + tolerance && p.Z < highJoint - tolerance && !matched.Contains(p))) return null;
            }
        }
        var low = Math.Max(body.Min, ankle);
        var high = Math.Min(body.Max, hip);
        var thighBones = new[] { Hd2NameHash.Of("l_thigh"), Hd2NameHash.Of("r_thigh") };
        var onThigh = meshes?.SelectMany(m => m.Vertices)
            .Where(v => v.Influences.Where(w => thighBones.Contains(w.BoneHash)).Sum(w => w.Weight) > .5)
            .Select(v => v.Position).ToHashSet();
        var thighAttachments = new List<HashSet<Vec3>>();
        var waistAttachments = new HashSet<Vec3>();
        foreach (var g in groups)
        {
            if (g.Min < lowJoint && g.Max > highJoint) continue;
            // Once the continuous skin and its overlapping garment are identified, a separate
            // pocket/hem ending above the pivot cannot be the knee. Keep its original binding.
            if (layers.Count > 0 && knee is double joint && g.Min > joint && g.Min < highJoint &&
                (onThigh is null || g.Points.Count(onThigh.Contains) <= g.Points.Count / 2))
            {
                waistAttachments.UnionWith(g.Points);
                continue;
            }
            if (g.Max <= lowJoint) low = Math.Max(low, g.Max);
            // A separate garter may overlap the upper weight transition while remaining above
            // the actual knee pivot. It follows the thigh without disqualifying the skin below it.
            else if (g.Min >= (knee ?? highJoint) && g.Max < hip && onThigh is not null &&
                     g.Points.Count(onThigh.Contains) > g.Points.Count / 2)
                thighAttachments.Add(g.Points);
            else if (g.Min >= highJoint) high = Math.Min(high, g.Min);
            // A waist-length island can enter the upper blend without crossing the pivot.
            // Preserve its geometry and binding when a separate ankle-to-hip shell is present.
            else if (knee.HasValue && g.Min > knee.Value && g.Max >= hip &&
                     body.Min <= ankle && body.Max >= hip)
                waistAttachments.UnionWith(g.Points);
            else if (g.Max > low && g.Min < high) { report?.Invoke("独立网格进入膝部过渡区"); return null; }
        }
        if (low >= lowJoint || high <= highJoint) { report?.Invoke("腿面接缝进入膝部过渡区"); return null; }
        var sections = new LegSections(body.Min,body.Max);
        foreach (var (a,b,c) in triangles)
            if (body.Points.Contains(a)) sections.Add(a,b,c);
        return new(body.Points,sections,low,high)
        {
            VariantToBody = aliases, ThighAttachments = thighAttachments, WaistAttachments = waistAttachments,
            LayeredRibbons = ribbons, UpperOpening = upperOpening, KneeLayers = layers
        };
    }

    internal double FitStrength(Vec3 p, double jointLow, double jointHigh)
    {
        if (!Points.Contains(p) || p.Z <= Low || p.Z >= High) return 0;
        var t = p.Z < jointLow ? (p.Z-Low)/(jointLow-Low)
            : p.Z > jointHigh ? (High-p.Z)/(High-jointHigh) : 1;
        // Taper before the classified thigh loses its complete cross-section at a hip seam.
        if (UpperOpening is { } open && p.Z > open.Knee)
            t = Math.Min(t, Math.Clamp((open.Boundary - p.Z) / (open.Boundary - open.Knee), 0, 1));
        return t*t*(3-2*t);
    }

    internal void ConformKneeLayers(IReadOnlyList<(Vec3 A, Vec3 B, Vec3 C)> triangles, Dictionary<Vec3, Vec3> moved,
        Dictionary<Vec3, IReadOnlyList<RetargetedInfluence>> mapped, Vec3 bootOffset)
    {
        var bands = Enumerable.Range(0, LegSections.Count).Select(_ => new List<(Vec3 A, Vec3 B, Vec3 C)>()).ToArray();
        foreach (var face in triangles)
        {
            if (!Points.Contains(face.A)) continue;
            int lo = Sections.Index(Math.Min(face.A.Z, Math.Min(face.B.Z, face.C.Z)));
            int hi = Sections.Index(Math.Max(face.A.Z, Math.Max(face.B.Z, face.C.Z)));
            for (int i = lo; i <= hi; i++) bands[i].Add(face);
        }
        foreach (var p in KneeLayers)
        {
            if (p.Z <= Low) { if (bootOffset != Vec3.Zero) moved[p] = p + bootOffset; continue; }
            if (p.Z >= High || Sections.At(p.Z) is not { } ring) continue;
            var center = new Vec3((ring.Left + ring.Right) / 2, (ring.Back + ring.Front) / 2, p.Z);
            var ray = (p - center).Normalized();
            double outer = 0;
            (Vec3 A, Vec3 B, Vec3 C) hit = default;
            Vec3 bary = default;
            foreach (var face in bands[Sections.Index(p.Z)])
            {
                var ab = face.B - face.A; var ac = face.C - face.A;
                var h = Vec3.Cross(ray, ac); double det = Vec3.Dot(ab, h);
                if (Math.Abs(det) < 1e-12) continue;
                var s = center - face.A; double u = Vec3.Dot(s, h) / det;
                var q = Vec3.Cross(s, ab); double v = Vec3.Dot(ray, q) / det;
                if (u < 0 || v < 0 || u + v > 1) continue;
                double distance = Vec3.Dot(ac, q) / det;
                if (distance <= outer) continue;
                outer = distance; hit = face; bary = new(1 - u - v, u, v);
            }
            if (outer <= 0) continue;
            Vec3 Delta(Vec3 q) => moved.GetValueOrDefault(q, q) - q;
            moved[p] = p + Delta(hit.A) * bary.X + Delta(hit.B) * bary.Y + Delta(hit.C) * bary.Z;
            // Only skin-like layers receive donor weights. Loose clothing retains its existing drivers.
            double faceSpan = Math.Max(Vec3.Distance(hit.A, hit.B), Math.Max(Vec3.Distance(hit.B, hit.C), Vec3.Distance(hit.C, hit.A)));
            if (Math.Abs(Vec3.Distance(p, center) - outer) > faceSpan) continue;
            if (!mapped.TryGetValue(hit.A, out var a) || !mapped.TryGetValue(hit.B, out var b) ||
                !mapped.TryGetValue(hit.C, out var c)) continue;
            var weights = new Dictionary<uint,double>();
            foreach (var (skin, fraction) in new[] { (a,bary.X), (b,bary.Y), (c,bary.Z) })
                foreach (var w in skin) weights[w.BoneHash] = weights.GetValueOrDefault(w.BoneHash) + w.Weight * fraction;
            mapped[p] = RetargetedMeshBuilder.PackWeights(weights);
        }
    }

    internal bool ConformBand(HashSet<Vec3> band, Vec3 center, Vec3 skinPoint,
        IReadOnlyList<(Vec3 A, Vec3 B, Vec3 C)> triangles, Dictionary<Vec3, Vec3> moved)
    {
        if (Sections.At(center.Z) is not { } ring) return false;
        double x = (ring.Left + ring.Right) * .5, y = (ring.Back + ring.Front) * .5;
        if (band.Min(p => p.X) >= x || band.Max(p => p.X) <= x ||
            band.Min(p => p.Y) >= y || band.Max(p => p.Y) <= y) return false;
        return ConformToSkin(band, center, skinPoint, triangles, moved);
    }

    internal bool ConformToSkin(HashSet<Vec3> band, Vec3 center, Vec3 skinPoint,
        IReadOnlyList<(Vec3 A, Vec3 B, Vec3 C)> triangles, Dictionary<Vec3, Vec3> moved)
    {
        // The distance to a known skin point bounds the nearest-triangle search.
        double radius = band.Max(p => Vec3.Distance(p, skinPoint));
        double low = band.Min(p => p.Z) - radius, high = band.Max(p => p.Z) + radius;
        var skin = triangles.Where(t => Points.Contains(t.A) &&
            Math.Min(t.A.Z, Math.Min(t.B.Z, t.C.Z)) <= high &&
            Math.Max(t.A.Z, Math.Max(t.B.Z, t.C.Z)) >= low).ToArray();
        var fitted = new Dictionary<Vec3, Vec3>(band.Count);
        foreach (var p in band)
        {
            double best = double.PositiveInfinity;
            foreach (var (a, b, c) in skin)
            {
                var normal = Vec3.Cross(b - a, c - a);
                if (normal.Length < 1e-12) continue;
                var weights = NativeHandSurface.Closest(p, a, b, c);
                var offset = p - (a * weights.X + b * weights.Y + c * weights.Z);
                double distance = Vec3.Dot(offset, offset);
                if (distance >= best) continue;
                var newA = moved.GetValueOrDefault(a, a);
                var newB = moved.GetValueOrDefault(b, b);
                var newC = moved.GetValueOrDefault(c, c);
                var newNormal = Vec3.Cross(newB - newA, newC - newA);
                if (newNormal.Length < 1e-12) continue;
                best = distance;
                normal = normal.Normalized();
                double gap = Vec3.Dot(offset, normal);
                var surface = newA * weights.X + newB * weights.Y + newC * weights.Z;
                fitted[p] = surface + (offset - normal * gap) + newNormal.Normalized() * gap;
            }
            if (!fitted.ContainsKey(p)) return false;
        }
        foreach (var (original, point) in fitted) moved[original] = point;
        return true;
    }
}
