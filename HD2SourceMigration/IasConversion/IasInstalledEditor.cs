using HD2SourceModel;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.IasConversion;

public sealed partial class IasStandardConverter
{
    public static async Task<IasFitModel> ReadEditorModelAsync(IasPreviewPart outfit, CancellationToken token)
    {
        var parts = outfit.Ensemble ?? throw new InvalidDataException("需要完整的默认外观。");
        var meshes = new List<IasFitMesh>();
        var reader = new PatchUnitMeshReader();
        foreach (var part in parts)
        {
            token.ThrowIfCancellationRequested();
            var data = part.Data;
            var unit = await reader.ReadPreviewAsync(data.Unit, data.Entries, token).ConfigureAwait(false);
            if (UnitSourceVisibilityClassifier.Classify(unit).IsHidden) continue;
            var sections = new List<IasFitMesh>();
            AddSurface(unit.Model, sections, token, includeSkin: true, splitSections: true);
            var pair = ChestPair.Find(sections);
            foreach (var mesh in sections)
            {
                var mask = mesh.SkinData!.Weights.Select(pair.Influence).ToArray();
                meshes.Add(mesh with { UnitId = part.Id, SkinData = null, Pair = pair, ChestMask = mask });
            }
        }
        // A rigid F4 replacement may reuse a surface from a skinned outfit.
        // Only borrow weights when both sides have matching bind-space vertices.
        foreach (var look in outfit.Appearances.Skip(1))
        {
            var units = look.Units.ToHashSet();
            if (meshes.Any(m => units.Contains(m.UnitId) && m.Pair.Slots.Count != 0)) continue;
            var reference = meshes.Where(m => outfit.Appearances[0].Units.Contains(m.UnitId) &&
                !units.Contains(m.UnitId) && m.Pair.Slots.Count != 0).ToArray();
            if (reference.Length == 0) continue;
            var field = new SharedChestSurface(reference);
            foreach (var id in units.Except(outfit.Appearances[0].Units))
            {
                var group = meshes.Select((m,i)=>(m,i)).Where(x=>x.m.UnitId==id).ToArray();
                if (group.Length == 0 || group[0].m.Pair.Surface != null) continue;
                var hits = group.SelectMany(x=>x.m.Points).Where(field.Matches).Distinct().ToArray();
                if (hits.Count(p=>p.X<0)<25 || hits.Count(p=>p.X>0)<25) continue;
                var transferred = new ChestPair([]) { Surface = field };
                foreach (var (m,i) in group)
                    meshes[i] = m with { Pair = transferred, ChestMask = m.Points.Select(field.Sample).ToArray() };
            }
        }
        // Shared units use their first appearance as a stable reference across switches.
        var regions = new Dictionary<string,IasBodyPreview.ChestRegion>();
        foreach (var look in outfit.Appearances)
        {
            token.ThrowIfCancellationRequested();
            var active = look.Units.ToHashSet();
            var visible = meshes.Where(m=>active.Contains(m.UnitId)).ToList();
            if (visible.Count == 0) continue;
            var region = IasBodyPreview.LocateChest(IasFitModel.Create(look.Label,visible));
            if (region.Depth > 0)
                foreach (var id in active) regions.TryAdd(id,region);
        }
        for (int i=0;i<meshes.Count;i++)
            meshes[i] = meshes[i] with { Region = regions.GetValueOrDefault(meshes[i].UnitId) };
        return IasFitModel.Create(outfit.Label, meshes) with
        {
            ShapePeers = PairShapePieces(meshes, outfit.Appearances)
        };
    }

    // Unit and material IDs may differ across body shapes. Match only within
    // one F4 choice, never across simultaneous layers or unrelated outfits.
    internal static Dictionary<int,int[]> PairShapePieces(IReadOnlyList<IasFitMesh> meshes,
        IReadOnlyList<IasAppearance> appearances)
    {
        var result = new Dictionary<int,int[]>();
        var byUnit = Enumerable.Range(0, meshes.Count).ToLookup(i => meshes[i].UnitId);
        foreach (var family in appearances.Where(a => !string.IsNullOrEmpty(a.Family)).GroupBy(a => a.Family))
        {
            var looks = family.ToArray();
            if (looks.Length < 2) continue;
            var units = looks.SelectMany(a=>a.Units).Distinct().ToArray();
            var members = units.ToDictionary(id=>id, id=>looks.Where(a=>a.Units.Contains(id)).ToHashSet());
            var candidates = units.Where(id=>members[id].Count < looks.Length).SelectMany(id=>byUnit[id]);
            foreach (var group in candidates.GroupBy(i =>
            {
                var m = meshes[i];
                return (m.MeshIndex,m.SectionIndex,m.Faces[0],m.Faces.Length,m.Points.Length);
            }))
            {
                var ids = group.ToArray();
                if (ids.Length < 2) continue;
                foreach (var i in ids)
                {
                    var a = meshes[i];
                    var matches = ids.Where(j =>
                    {
                        var b = meshes[j];
                        return a.Faces.AsSpan().SequenceEqual(b.Faces) &&
                            a.Indices.AsSpan().SequenceEqual(b.Indices) &&
                            a.Points.AsSpan().SequenceEqual(b.Points);
                    }).ToArray();
                    if (matches.Length < 2) continue;
                    var scopes = matches.SelectMany(j=>members[meshes[j].UnitId]).ToArray();
                    if (scopes.Distinct().Count()!=scopes.Length) continue;
                    if (result.TryGetValue(i,out var previous)) matches = previous.Union(matches).ToArray();
                    foreach (var j in matches) result[j] = matches;
                }
            }
        }
        return result;
    }
}


internal sealed class SharedChestSurface
{
    private readonly Dictionary<(int,int,int),List<(Vec3 Point,double Weight)>> cells = [];
    private static (int,int,int) Cell(Vec3 p) =>
        ((int)Math.Floor(p.X*50),(int)Math.Floor(p.Y*50),(int)Math.Floor(p.Z*50));

    internal SharedChestSurface(IEnumerable<IasFitMesh> meshes)
    {
        foreach (var mesh in meshes)
        for (int i=0;i<mesh.Points.Length;i++)
        {
            var p = mesh.Points[i];
            if (p.Z is <1.31 or >1.60 || p.Y<.025 || Math.Abs(p.X)>.19) continue;
            var key = Cell(p);
            if (!cells.TryGetValue(key,out var list)) cells.Add(key,list=[]);
            list.Add((p,mesh.ChestInfluence(i)));
        }
    }

    internal bool Matches(Vec3 p) => cells.TryGetValue(Cell(p),out var list) &&
        list.Any(x=>x.Weight>.5 && (p-x.Point).Length<.001);

    internal double Sample(Vec3 p)
    {
        if (p.Z is <1.31 or >1.60 || p.Y<.025 || Math.Abs(p.X)>.19) return 0;
        var (x,y,z) = Cell(p);
        double sum=0, total=0, nearest=.02;
        for(int i=x-1;i<=x+1;i++)
        for(int j=y-1;j<=y+1;j++)
        for(int k=z-1;k<=z+1;k++)
        {
            if (!cells.TryGetValue((i,j,k),out var list)) continue;
            foreach (var v in list)
            {
                var d = (p-v.Point).Length;
                if (d>=.02) continue;
                nearest=Math.Min(nearest,d);
                var w=(.02-d)/(.0001+d);
                sum+=w*w*v.Weight;
                total+=w*w;
            }
        }
        var fade = Math.Min(1,(.02-nearest)/.012);
        return total==0 ? 0 : sum/total*fade*fade*(3-2*fade);
    }
}

internal sealed record ChestPair(HashSet<int> Slots)
{
    internal SharedChestSurface? Surface { get; init; }
    // Only accept paired, local influences. Spine weights span both sides,
    // while hanging strands extend up past the shoulder line.
    internal static ChestPair Find(List<IasFitMesh> sections)
    {
        var boxes = new Dictionary<int,(Vec3 Lo,Vec3 Hi)>();
        foreach (var mesh in sections)
        for (int i=0;i<mesh.Points.Length;i++)
        {
            var p=mesh.Points[i];
            foreach (var (slot,w) in mesh.SkinData!.Weights[i])
            {
                if (w <= .2) continue;
                var (a,b)=boxes.GetValueOrDefault(slot,(p,p));
                boxes[slot]=(new(Math.Min(a.X,p.X),Math.Min(a.Y,p.Y),Math.Min(a.Z,p.Z)),
                    new(Math.Max(b.X,p.X),Math.Max(b.Y,p.Y),Math.Max(b.Z,p.Z)));
            }
        }
        var sides=boxes.Where(k =>
        {
            var (a,b)=k.Value;
            return a.Z>1.30 && b.Z<1.60 && a.Y>-.01 && b.Y>.09 &&
                Math.Max(Math.Abs(a.X),Math.Abs(b.X))<.19 && (a.X>-.025 || b.X<.025);
        }).ToArray();
        var anchors=sides.Where(k=>k.Value.Hi.Z-k.Value.Lo.Z>.065 && k.Value.Hi.Y-k.Value.Lo.Y>.045 &&
            k.Value.Lo.Z<1.47 && k.Value.Hi.Z>1.42).ToArray();
        var slots=new HashSet<int>();
        foreach(var (slot,(a,b)) in anchors)
        {
            if (!anchors.Any(k=>k.Key!=slot && (a.X+b.X)*(k.Value.Lo.X+k.Value.Hi.X)<0 &&
                Math.Abs(a.X+k.Value.Hi.X)<.03 && Math.Abs(b.X+k.Value.Lo.X)<.03 &&
                Math.Abs(a.Z-k.Value.Lo.Z)<.035 && Math.Abs(b.Y-k.Value.Hi.Y)<.035)) continue;
            slots.Add(slot);
            foreach(var (child,(lo,hi)) in sides)
                if (lo.X>=a.X && hi.X<=b.X && lo.Z>=a.Z && hi.Z<=b.Z && lo.Y>=a.Y && hi.Y<=b.Y)
                    slots.Add(child);
        }
        return new(slots);
    }

    internal double Influence(IReadOnlyList<(int Slot,float Weight)> weights)
    {
        double sum=0;
        foreach (var (slot,w) in weights) if (Slots.Contains(slot)) sum+=w;
        return Math.Clamp(sum,0,1);
    }
}

public readonly record struct ChestTuning(double Roundness, double Upper, double Drop, double Spacing, double Height, double Projection)
{
    public bool Valid => new[]{Roundness,Upper,Drop,Spacing,Height,Projection}.All(v=>double.IsFinite(v) && Math.Abs(v)<=1);
}

public static class IasBodyPreview
{
    public readonly record struct ChestRegion(double Height, double Depth, double Center = .061, double Radius = .06);

    public static ChestRegion LocateChest(IasFitModel model)
    {
        // Use a robust front envelope to ignore isolated accessories and loose vertices.
        var slices = model.Meshes.SelectMany(m => m.Points.Where((_,i)=>m.ChestInfluence(i)>.4))
            .Where(p => Math.Abs(p.X) is > .04 and < .115 && p.Z is >= 1.34 and < 1.54)
            .GroupBy(p => (int)(p.Z * 50))
            .Where(g => g.Count() >= 20)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Y).Order().ElementAt(g.Count() * 19 / 20));
        var peaks = slices.Keys.Where(i => slices.ContainsKey(i-1) && slices.ContainsKey(i+1))
            .Select(i => new ChestRegion((i+.5)/50, (slices[i-1]+2*slices[i]+slices[i+1])/4))
            .Where(r => r.Depth > .04).OrderByDescending(r => r.Depth).ToArray();
        if (peaks.Length == 0) return default;
        var peak = peaks[0];
        var surface = model.Meshes.SelectMany(m => m.Points.Where((_,i) => m.ChestInfluence(i) > .4))
            .Where(p => Math.Abs(p.Z - peak.Height) < .055 && p.Y > peak.Depth - .075)
            .ToArray();
        var front = surface.Where(p => p.Y >= peak.Depth - .012).Select(p => Math.Abs(p.X)).Order().ToArray();
        if (front.Length < 4) return default;
        var widths = surface.Select(p => Math.Abs(p.X)).Order().ToArray();
        var center = Math.Clamp(front[front.Length / 2], .04, .095);
        var radius = (widths[widths.Length * 98 / 100] - widths[widths.Length / 50]) * .5;
        return peak with { Center = center, Radius = Math.Clamp(radius, .042, .085) };
    }

    // HD2 bind space in metres. Apply the same smooth field to every clothing layer.
    public static HD2SourceModel.Vec3 Move(HD2SourceModel.Vec3 p, double fullness, double roundness, double chest, ChestRegion region = default, double influence = 1, ChestTuning tune = default)
    {
        static double Falloff(double x)
        {
            var t = Math.Max(0, 1 - x*x);
            return t*t;
        }
        var x = Math.Abs(p.X);
        var dx = x - .105;
        var leg = Falloff(dx/.15) * Falloff(p.Y/.2) *
            (.24 * fullness * Falloff((p.Z-.735)/.24) + .18 * roundness * Falloff((p.Z-.79)/.15));
        var basePoint = new HD2SourceModel.Vec3(p.X + Math.Sign(p.X) * dx * leg * Math.Min(1,x/.055),
            p.Y + p.Y*leg, p.Z);
        if (region.Depth <= 0 || (chest == 0 && tune == default) || influence <= 0) return basePoint;

        if (chest > 0)
        {
            basePoint += Expand(p, region.Height, influence, chest);
            if (tune == default) return basePoint;
            chest = 0;
        }

        // Measure the profile in local radii. Keep the attachment stationary,
        // distributing growth around the lower arc instead of extending the tip.
        var r = region.Radius;
        var z = (p.Z - region.Height) / r;
        var depth = (p.Y - region.Depth) / r;
        var t = Math.Clamp((depth + 2.05) / 1.50, 0, 1);
        var root = t*t*(3-2*t);
        var guard = Math.Clamp((.12 - Math.Abs(p.Z - region.Height)) / .035, 0, 1);
        var amount = influence * root * guard*guard*(3-2*guard);
        var side = (x - region.Center) / r;
        var key = ChestShapeKeys.Evaluate(chest,side,depth,z);
        var lower = Math.Clamp(.5 - z*.55, 0, 1);
        var arc = lower*lower*(3-2*lower);
        var width = r*key.X + r*(.14*tune.Spacing + .12*side*tune.Roundness);
        var rise = r*key.Z + r*(.18*tune.Height - .20*tune.Drop*(.4+.6*arc) + .11*z*tune.Roundness);
        var reach = r*key.Y + r*(.2*tune.Projection + .17*(1-arc)*tune.Upper
            + .07*tune.Roundness*(1-Falloff(z)));
        return new(basePoint.X + Math.Sign(p.X)*Math.Min(1,x/region.Center)*width*amount,
            basePoint.Y + reach*amount, basePoint.Z + rise*amount);
    }

    // Bind-space dimensions in metres, shared by the viewport and patch writer.
    private static Vec3 Expand(Vec3 p, double height, double weight, double size)
    {
        static double Ease(double u)
        {
            u = Math.Clamp(u, 0, 1);
            return u*u*(3-2*u);
        }
        var z = p.Z-height;
        var x = Math.Abs(p.X);
        var depth = p.Y-.056;
        var mask = Ease((p.Y-.025)/.080)*Ease((.12-Math.Abs(z))/.052)
            *weight*(2-weight)*(1-.70*Ease((z-.004)/.068));
        if (mask == 0) return default;
        var angle = -(.16+.17*size)*size;
        var (sin, cos) = Math.SinCos(angle);
        var y = depth*(1+.64*size);
        var h = z*(1+.40*size);
        var arc = Ease((.046-z)/.097);
        return new Vec3(Math.Sign(p.X)*(.54*(x-.064)+.027)*Ease(x/.065)*size,
            y*cos-h*sin-depth+.030*size*arc,
            y*sin+h*cos-z-.013*size*size*arc)*mask;
    }
}
