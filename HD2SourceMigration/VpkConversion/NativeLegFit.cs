using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

public sealed record NativeLegFitResult(string Side, int KneeSurfacePoints, int SampledPoints, string? Reason);

internal static class NativeLegFit
{
    private readonly record struct ThighFallback(int Side, uint Thigh, uint Calf, bool AboveBlend, RetargetedVertex Vertex);

    internal static NativeLegFitResult[] Apply(RetargetedMesh[] meshes, UnitTransformInfo rig, IReadOnlyList<IReadOnlyDictionary<uint, Mat4>> poses)
    {
        NativeLegFitResult[] coverage = [new("l",0,0,"缺少验收动作"),new("r",0,0,"缺少验收动作")];
        if (poses.Count == 0) return coverage;
        var source = meshes.ToArray();
        var output = source.Select(m => m.Vertices.ToArray()).ToArray();
        var fitted = source.Select(m => m.Vertices.ToArray()).ToArray();
        var fallbacks = source.Select(_ => new Dictionary<int,ThighFallback>()).ToArray();
        for (int side = 0; side < 2; side++)
        {
            int first = 2 + side * 4;
            var slots = NativeLegSurface.Bones;
            bool Head(int k, out Vec3 p) => ForearmWeightReweight.TryHead(rig, slots[first + k], out p);
            coverage[side] = coverage[side] with { Reason = "目标髋膝踝前掌不完整或高度顺序无效" };
            if (!Head(0, out var hip) || !Head(1, out var knee) || !Head(2, out var ankle) || !Head(3, out _)) continue;
            if (hip.Z <= knee.Z || knee.Z <= ankle.Z) continue;
            var reference = NativeLegSurface.Both.Value[side];
            var candidates = new HashSet<Vec3>();
            var triangles = new List<(Vec3 A, Vec3 B, Vec3 C)>();
            foreach (var mesh in source)
            {
                // A complete anatomical triangle supplies a section. Other bones, independent garments and
                // equipment never acquire leg weights merely because they lie near a knee.
                var tags = mesh.Vertices.Select(Classify).ToArray();
                foreach (var section in mesh.Sections)
                    foreach (var (a, b, c) in section.Triangles)
                    {
                        if (tags[a] < 0 || tags[b] < 0 || tags[c] < 0 || (tags[a] | tags[b] | tags[c]) == 0) continue;
                        var pa = mesh.Vertices[a].Position; var pb = mesh.Vertices[b].Position; var pc = mesh.Vertices[c].Position;
                        triangles.Add((pa, pb, pc));
                        candidates.Add(pa); candidates.Add(pb); candidates.Add(pc);
                    }
            }
            coverage[side] = coverage[side] with { Reason = "缺少有高度跨度的同侧蒙皮三角面" };
            if (triangles.Count == 0) continue;
            var sole = candidates.Min(p => p.Z);
            var top = candidates.Max(p => p.Z);
            if (top - sole < 1e-6) continue;
            var target = new LegSections(sole, top);
            foreach (var (a, b, c) in triangles) target.Add(a, b, c);
            double LegScale(bool upper) => upper ? (hip.Z-knee.Z)/(reference.Hip.Z-reference.Knee.Z)
                : (knee.Z-ankle.Z)/(reference.Knee.Z-reference.Ankle.Z);
            double TargetZ(double z) => knee.Z + (z-reference.Knee.Z)*LegScale(z>=reference.Knee.Z);
            double ReferenceZ(double z) => reference.Knee.Z + (z-knee.Z)/LegScale(z>=knee.Z);
            var lowJoint = TargetZ(reference.BlendLow);
            var highJoint = TargetZ(reference.BlendHigh);
            string? reason = null;
            var body = NativeLegBody.Find(triangles, lowJoint, highJoint, ankle.Z, hip.Z, source, knee.Z, message => reason = message);
            int kneeSurfacePoints = 0;
            // Preserve the complete boot as a rigid shell at the join. Pinning the boot to its
            // old position would force a second bend between the fitted calf and the cuff.
            var bootOffset = Vec3.Zero;
            // A recovered bare leg has no independent boot to align at the ankle.
            if (body is not null && (body.LayeredRibbons.Count == 0 || body.Low > ankle.Z) &&
                body.Sections.At(body.Low) is { } cuff &&
                reference.Sections.At(ReferenceZ(body.Low)) is { } donorCuff)
            {
                var refCenter = new Vec3((donorCuff.Left+donorCuff.Right)*.5, (donorCuff.Front+donorCuff.Back)*.5, reference.Knee.Z);
                var fittedCenter = knee + (refCenter-reference.Knee)*LegScale(false);
                bootOffset = new(fittedCenter.X-(cuff.Left+cuff.Right)*.5, fittedCenter.Y-(cuff.Front+cuff.Back)*.5, 0);
            }
            var moved = new Dictionary<Vec3, Vec3>();
            var mapped = new Dictionary<Vec3, IReadOnlyList<RetargetedInfluence>>();
            var ribbonPoints = body?.LayeredRibbons.SelectMany(strip => strip).ToHashSet();
            foreach (var p in candidates)
            {
                if (body?.WaistAttachments.Contains(p) == true || body?.KneeLayers.Contains(p) == true || ribbonPoints?.Contains(p) == true) continue;
                if (body is not null && p.Z <= body.Low && bootOffset != Vec3.Zero) moved[p] = p + bootOffset;
                double z = p.Z >= knee.Z ? reference.Knee.Z + (p.Z - knee.Z) * (reference.Hip.Z - reference.Knee.Z) / (hip.Z - knee.Z)
                    : reference.Ankle.Z + (p.Z - ankle.Z) * (reference.Knee.Z - reference.Ankle.Z) / (knee.Z - ankle.Z);
                if (p.Z < ankle.Z && ankle.Z > sole)
                    z = reference.Ankle.Z + (p.Z - ankle.Z) * (reference.Ankle.Z - reference.Sections.Low) / (ankle.Z - sole);
                if (z > reference.Sections.High || target.At(p.Z) is not { } from || reference.Sections.At(z) is not { } to) continue;
                if (from.Right - from.Left < 1e-6 || from.Front - from.Back < 1e-6) continue;
                var x = (p.X - from.Left) / (from.Right - from.Left); var y = (p.Y - from.Back) / (from.Front - from.Back);
                double strength = body?.FitStrength(p, lowJoint, highJoint) ?? 0;
                if (strength > 0 && body!.Sections.At(p.Z) is { } shell && shell.Right > shell.Left && shell.Front > shell.Back)
                {
                    var center = new Vec3((to.Left+to.Right)*.5,(to.Back+to.Front)*.5,z);
                    var direction = new Vec3(((p.X-shell.Left)/(shell.Right-shell.Left)-.5)*(to.Right-to.Left),
                        ((p.Y-shell.Back)/(shell.Front-shell.Back)-.5)*(to.Front-to.Back),0);
                    if (reference.SurfaceAt(center, direction.Normalized()) is { } hit)
                    {
                        var point = knee + (hit.Point-reference.Knee)*LegScale(z>=reference.Knee.Z);
                        var attachment = p.Z < lowJoint ? p + bootOffset : p;
                        moved[p] = attachment + (point-attachment)*strength;
                        mapped[p] = hit.Skin;
                        if (p.Z >= lowJoint && p.Z <= highJoint) kneeSurfacePoints++;
                        continue;
                    }
                }
                var match = reference.Sample(new(to.Left + x * (to.Right - to.Left), to.Back + y * (to.Front - to.Back), z));
                if (match is { Count: > 0 } && match.All(w => rig.NameHashes.Contains(w.BoneHash))) mapped.Add(p, match);
            }
            if (body is not null)
            {
                if (body.KneeLayers.Count > 0)
                    body.ConformKneeLayers(triangles, moved, mapped, bootOffset);
                foreach (var strip in body.LayeredRibbons)
                {
                    var center = strip.Aggregate(Vec3.Zero, (sum, p) => sum + p) / strip.Count;
                    var closest = body.Points.MinBy(p => Vec3.Distance(p, center));
                    body.ConformToSkin(strip, center, closest, triangles, moved);
                }
                foreach (var attachment in body.ThighAttachments)
                {
                    var center = attachment.Aggregate(Vec3.Zero, (sum, p) => sum + p) / attachment.Count;
                    var closest = body.Points.MinBy(p => Vec3.Distance(p, center));
                    if (body.ConformBand(attachment, center, closest, triangles, moved)) continue;
                    // Small pendants follow as rigid pieces.
                    if (!moved.TryGetValue(closest, out var fittedPoint)) continue;
                    var displacement = fittedPoint - closest;
                    foreach (var p in attachment) moved[p] = p + displacement;
                }
                foreach (var (variant, original) in body.VariantToBody)
                {
                    if (moved.TryGetValue(original, out var point)) moved[variant] = point + (variant - original);
                    if (mapped.TryGetValue(original, out var skin)) mapped[variant] = skin;
                }
            }
            coverage[side] = new(coverage[side].Side, kneeSurfacePoints, mapped.Count,
                kneeSurfacePoints > 0 ? null : reason ?? "膝部连续表面无法与参考面建立对应");
            for (int m = 0; m < source.Length; m++)
                for (int i = 0; i < output[m].Length; i++)
                {
                    var v = source[m].Vertices[i];
                    if (Classify(v) < 0) continue;
                    if (moved.TryGetValue(v.Position, out var position)) fitted[m][i] = v with { Position = position };
                    if (mapped.TryGetValue(v.Position, out var skin))
                    {
                        var surfacePoint = body?.VariantToBody.GetValueOrDefault(v.Position, v.Position) ?? v.Position;
                        if (surfacePoint.Z > knee.Z && body?.Points.Contains(surfacePoint) == true && moved.ContainsKey(surfacePoint))
                        {
                            // The motion check can roll back to the source binding. A calf influence
                            // outside the donor's knee transition would fold the fitted thigh a second time.
                            var strength = Math.Clamp((surfacePoint.Z-knee.Z)/(highJoint-knee.Z),0,1)
                                * body.FitStrength(surfacePoint,lowJoint,highJoint);
                            var limited = LimitCalf(fitted[m][i],skin,slots[first],slots[first+1],strength);
                            if (!ReferenceEquals(limited,fitted[m][i]))
                                fallbacks[m][i] = new(side,slots[first],slots[first+1],surfacePoint.Z >= highJoint,limited);
                        }
                        output[m][i] = fitted[m][i] with { Influences = skin };
                    }
                    else if (moved.ContainsKey(v.Position)) output[m][i] = fitted[m][i];
                }

            int Classify(RetargetedVertex v)
            {
                bool leg = false;
                foreach (var w in v.Influences)
                {
                    if (w.Weight <= 0) continue;
                    int index = Array.IndexOf(slots, w.BoneHash);
                    if (index >= first && index < first + 4) leg = true;
                    else if (index != 0) return -1;
                }
                if (v.Influences.Count == 0) return -1;
                if (!leg && (side == 0 ? v.Position.X > 0 : v.Position.X <= 0)) return -1;
                return leg ? 1 : 0;
            }
        }
        var checkedSkin = fitted.Select(vertices => vertices.ToArray()).ToArray();
        var distorted = new HashSet<int>();
        for (int i = 0; i < meshes.Length; i++)
        {
            NativeSkinMotionCheck.Accept(checkedSkin[i],output[i],source[i].Sections,poses,preferReference: true);
            CheckThighMotion(checkedSkin[i], source[i].Sections, fallbacks[i], poses, distorted);
        }
        for (int i = 0; i < meshes.Length; i++)
        {
            var accepted = checkedSkin[i];
            var corrections = fallbacks[i].Where(pair => distorted.Contains(pair.Value.Side)).ToArray();
            if (corrections.Length > 0)
            {
                accepted = fitted[i];
                foreach (var (index, fallback) in corrections) accepted[index] = fallback.Vertex;
                NativeSkinMotionCheck.Accept(accepted,output[i],source[i].Sections,poses,preferReference: true);
            }
            var dirty = accepted.Select((v,k) => v.Position != source[i].Vertices[k].Position).ToArray();
            if (dirty.Any(changed => changed))
            {
                var normals = RetargetedMeshBuilder.TransportNormals(source[i].Vertices.Select(v => v.Position).ToArray(),
                    source[i].Vertices.Select(v => v.Normal.Normalized()).ToArray(), accepted.Select(v => v.Position).ToArray(),
                    source[i].Sections.Select(s => s.Triangles));
                foreach (var section in source[i].Sections)
                    foreach (var (a,b,c) in section.Triangles)
                        if (dirty[a] || dirty[b] || dirty[c])
                        {
                            accepted[a] = accepted[a] with { Normal = normals[a] };
                            accepted[b] = accepted[b] with { Normal = normals[b] };
                            accepted[c] = accepted[c] with { Normal = normals[c] };
                        }
            }
            meshes[i] = source[i] with { Vertices = accepted };
        }
        return coverage;
    }
    // Above the reference knee blend the thigh is rigid relative to the calf. An isolated
    // residual influence can move the skin farther than a whole adjacent face during a step.
    private static void CheckThighMotion(RetargetedVertex[] vertices, IReadOnlyList<RetargetedSection> sections,
        Dictionary<int,ThighFallback> fallbacks, IReadOnlyList<IReadOnlyDictionary<uint,Mat4>> poses, HashSet<int> distorted)
    {
        var offsets = new Dictionary<int,double>();
        foreach (var (i, fallback) in fallbacks)
        {
            if (!fallback.AboveBlend || distorted.Contains(fallback.Side)) continue;
            var v = vertices[i];
            var calf = v.Influences.FirstOrDefault(w => w.BoneHash == fallback.Calf).Weight;
            if (calf <= 0) continue;
            double offset = 0;
            foreach (var pose in poses)
                if (pose.TryGetValue(fallback.Thigh,out var thighMatrix) && pose.TryGetValue(fallback.Calf,out var calfMatrix))
                    offset = Math.Max(offset,calf*Vec3.Distance(thighMatrix.TransformPoint(v.Position),calfMatrix.TransformPoint(v.Position)));
            if (offset > 0) offsets.Add(i,offset);
        }
        if (offsets.Count == 0) return;
        foreach (var section in sections)
            foreach (var (a,b,c) in section.Triangles)
            {
                double offset = Math.Max(offsets.GetValueOrDefault(a),Math.Max(offsets.GetValueOrDefault(b),offsets.GetValueOrDefault(c)));
                if (offset == 0) continue;
                var p = vertices[a].Position;
                var q = vertices[b].Position;
                var r = vertices[c].Position;
                double span = Math.Max(Vec3.Distance(p,q),Math.Max(Vec3.Distance(q,r),Vec3.Distance(r,p)));
                if (span <= 1e-8 || offset <= span) continue;
                if (offsets.GetValueOrDefault(a) > span) distorted.Add(fallbacks[a].Side);
                if (offsets.GetValueOrDefault(b) > span) distorted.Add(fallbacks[b].Side);
                if (offsets.GetValueOrDefault(c) > span) distorted.Add(fallbacks[c].Side);
            }
    }

    internal static RetargetedVertex LimitCalf(RetargetedVertex vertex, IReadOnlyList<RetargetedInfluence> reference,
        uint thigh, uint calf, double strength)
    {
        float Weight(IReadOnlyList<RetargetedInfluence> skin, uint bone) =>
            skin.FirstOrDefault(w => w.BoneHash == bone).Weight;
        float oldCalf = Weight(vertex.Influences,calf);
        if (oldCalf <= 0 || strength <= 0) return vertex;
        float refCalf = Weight(reference,calf), refThigh = Weight(reference,thigh);
        if (refThigh <= 0) return vertex;
        float limit = (Weight(vertex.Influences,thigh) + oldCalf) * refCalf / (refThigh+refCalf);
        float excess = (float)((oldCalf-limit)*strength);
        if (excess <= 0) return vertex;
        var skin = vertex.Influences.ToDictionary(w => w.BoneHash,w => (double)w.Weight);
        skin[thigh] = skin.GetValueOrDefault(thigh) + excess;
        skin[calf] -= excess;
        return vertex with { Influences = RetargetedMeshBuilder.PackWeights(skin.Where(w => w.Value > 0)) };
    }
}
