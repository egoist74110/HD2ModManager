using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record IasGearFit(Mat4 Transform, double Gap, int Samples, int Poses, bool Limited, int ContactCells);

public sealed partial class IasEquipmentSession
{
    // Compare near/far surfaces in a 2 cm grid perpendicular to the stowage direction.
    // Quantiles reject isolated spikes. This measures projected clearance, not solid intersection.
    internal static (double Gap,int Cells) Clearance(IEnumerable<Vec3> body, IEnumerable<Vec3> gear, Vec3 axis)
    {
        var across = new Vec3(-axis.Y,axis.X,0);
        (int,int) Cell(Vec3 p) => ((int)Math.Floor(Vec3.Dot(across,p)*50),(int)Math.Floor(p.Z*50));
        var near = new Dictionary<(int,int),double>();
        foreach (var p in gear)
        {
            var cell = Cell(p);
            near[cell] = Math.Min(near.GetValueOrDefault(cell,double.PositiveInfinity),Vec3.Dot(axis,p));
        }
        var far = new Dictionary<(int,int),double>();
        foreach (var p in body)
        {
            var cell = Cell(p);
            if (!near.ContainsKey(cell)) continue;
            far[cell] = Math.Max(far.GetValueOrDefault(cell,double.NegativeInfinity),Vec3.Dot(axis,p));
        }
        var gaps = far.Select(kv=>near[kv.Key]-kv.Value).Order().ToArray();
        return gaps.Length < 4 ? (double.NaN, gaps.Length) : (gaps[gaps.Length/10], gaps.Length);
    }

    private (Vec3 Axis, Vec3 Anchor) Reference(IasGearItem item)
    {
        var hips = Bind("hips").Origin;
        var chest = Bind("chest").Origin;
        var waist = hips + (chest-hips)*.36;
        return item.Slot switch
        {
            "pistol" => (new(1,0,0), Bind("r_thigh").Origin*.7 + Bind("r_knee").Origin*.3),
            "sling" => (new(0,1,0), waist),
            "support" or "support_mg" or "backpack" => (new(0,-1,0),chest),
            "target_designator" => (new(-1,0,0),waist),
            "attach_samplepouch" => (new Vec3(.85,-.53,0).Normalized(),waist),
            _ => (new Vec3(.45,-.89,0).Normalized(),waist)
        };
    }

    public async Task<IasGearFit> FitAsync(IasGearItem item, IasFitModel gear, Mat4 current, bool fit,
        bool dynamic, bool hair, CancellationToken ct)
    {
        if (fit && item.Slot=="sling")
        {
            var found=await SearchAsync(new(item,gear,current),[],ct).ConfigureAwait(false);
            return await FitAsync(item,gear,found??current,false,true,hair,ct).ConfigureAwait(false)
                with { Limited=found==null };
        }
        var (axis, anchor) = Reference(item);
        var basis = current;
        if (fit && Frame(item.Slot)?.Pose == null)
        {
            // Recenter using the fitted skeleton, retaining the lateral offset of asymmetric weapons.
            var reference = item.Slot switch
            {
                "pistol" => new Vec3(.10,0,.84),
                "target_designator" or "attach_intelpad" or "attach_samplepouch" => new Vec3(0,-.021,1.11),
                _ => new Vec3(0,-.029,1.344)
            };
            basis = Translate(anchor-reference)*basis;
        }
        var vertices = gear.Meshes.SelectMany(m=>m.Points).Select(basis.TransformPoint).ToArray();
        if (item.Slot == "backpack")
        {
            // Harness straps wrap around the shoulders. Measure the central back plate.
            var mid = (vertices.Min(p=>p.Z)+vertices.Max(p=>p.Z))*.5;
            vertices = vertices.Where(p=>Math.Abs(p.X-basis.Origin.X)<.09 && Math.Abs(p.Z-mid)<.10).ToArray();
        }
        var poses = new List<(IasGearMotion Action,double Phase)> { (IasGearMotion.Bind,0) };
        if (dynamic)
        {
            await LoadMotionAsync(IasGearMotion.Walk,ct).ConfigureAwait(false);
            poses.Add((IasGearMotion.Stand,0));
            poses.Add((IasGearMotion.Rifle,0));
            for (int i=0;i<4;i++) poses.Add((IasGearMotion.Walk,i*.25));
        }
        if(!fit && item.Slot=="sling")
        {
            var regions=ClassifyBody().Vertices;
            var gun=new GearTree(gear,ct);
            var probes=gear.Meshes.SelectMany(m=>m.Indices.Distinct().Select(i=>m.Points[i]))
                .DistinctBy(p=>((int)(p.X*200),(int)(p.Y*200),(int)(p.Z*200))).ToArray();
            GearTree? first=null;
            bool[]? mask=null;
            double largest=0;
            int collisions=0;
            foreach(var (action,phase) in poses)
            {
                var pose=Pose(item,basis,action,phase,ct);
                var surface=new GearTree(pose.Character,ct,first);
                first??=surface;
                mask??=surface.SupportNodes(regions);
                if(!mask[0]) throw new InvalidDataException("当前外观缺少可识别的躯干蒙皮。");
                if(surface.Hits(gun,pose.Equipment,ct)) collisions++;
                var gap=surface.SeatingVector(probes,pose.Equipment,regions,mask,ct,.12);
                largest=Math.Max(largest,gap is { } d?Math.Sqrt(Vec3.Dot(d,d)):.12);
            }
            return new(basis,largest,probes.Length,poses.Count,largest>=.12,collisions);
        }
        var bodyBones = new[] { "boss","hips","spine1","spine2","chest","neck","l_clavicle","r_clavicle" }
            .Select(Hd2NameHash.Of).ToHashSet();
        if (item.Slot == "pistol") bodyBones.UnionWith([Hd2NameHash.Of("r_thigh"),Hd2NameHash.Of("r_knee")]);
        var relevant = new List<(int Mesh,int Point)>();
        for (int i=0;i<Body.Meshes.Count;i++)
        {
            ct.ThrowIfCancellationRequested();
            var mesh = Body.Meshes[i];
            var skin = mesh.SkinData!;
            for (int j=0;j<mesh.Points.Length;j++)
            {
                var delta = mesh.Points[j]-anchor;
                if (Math.Abs(delta.Z)>.48 || Math.Abs(delta.X)>.38 || Math.Abs(delta.Y)>.34) continue;
                var weight = 0f;
                foreach (var (slot,w) in skin.Weights[j])
                    if (bodyBones.Contains(skin.Rig.Hash(slot))) weight += w;
                if (weight >= .5 || (hair && axis.Y < -.7 && delta.Y < 0 && delta.Z > -.22))
                    relevant.Add((i,j));
            }
        }
        var gaps = new List<(double Gap,int Cells)>();
        int contacts=0;
        var tree=new GearTree(gear,ct);
        GearTree? topology=null;
        foreach (var (action,phase) in poses)
        {
            ct.ThrowIfCancellationRequested();
            var pose = Pose(item,Mat4.Identity,action,phase,ct);
            var inverse = pose.Equipment.Inverse();
            var points=relevant.Select(v=>inverse.TransformPoint(pose.Character.Meshes[v.Mesh].Points[v.Point]));
            var gap=Clearance(points,vertices,axis);
            if(double.IsFinite(gap.Gap)) gaps.Add(gap);
            var body=new GearTree(pose.Character,ct,topology);
            topology??=body;
            if(!fit && body.Hits(tree,pose.Equipment*basis,ct)) contacts++;
        }
        if(gaps.Count==0) throw new InvalidDataException("装备与角色的重叠采样不足，请先手动移近。");
        var worst=gaps.MinBy(g=>g.Gap);
        double shift=fit ? (item.Slot=="pistol" ? .003 : .012)-worst.Gap : 0;
        double move=Math.Clamp(shift,-.12,.14);
        return new(Translate(axis*move)*basis,worst.Gap+move,worst.Cells,gaps.Count,shift!=move,contacts);
    }

    public async Task<IReadOnlyList<string>> FillMissingAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var notes = new List<string>();
        if (PreservedSlots.Length > 0)
            notes.Add($"体型配置或父骨不统一，保留原设置 · {string.Join("、",PreservedSlots)}");
        var missing=Items.Where(i=>Frame(i.Slot)==null).ToArray();
        if(missing.Length==0) return notes;
        var result=await FitCatalogAsync(null,ct,missing).ConfigureAwait(false);
        if (result.Skipped>0) notes.Add(result+"，未通过的装备保留原设置");
        return notes;
    }
}
