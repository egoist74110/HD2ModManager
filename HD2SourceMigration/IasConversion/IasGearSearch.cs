using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record GearInstance(IasGearItem Item,IasFitModel Mesh,Mat4 Placement);
public sealed record GearBatchResult(int Total,int Adjusted,int Kept,int Skipped,IReadOnlyList<string> Notes)
{
    public override string ToString() => $"共 {Total} 件 · 调整 {Adjusted} · 沿用 {Kept} · 跳过 {Skipped}";
}

public sealed partial class IasEquipmentSession
{
    private sealed record Sample(IasGearMotion Action,double Phase,GearTree Tree);
    private static IEnumerable<(IasGearMotion Action,double Phase)> ReviewPoses()
    {
        yield return (IasGearMotion.Bind,0);
        yield return (IasGearMotion.Rifle,0);
        yield return (IasGearMotion.Walk,.25);
        yield return (IasGearMotion.Walk,.75);
        yield return (IasGearMotion.Stand,0);
        for (int i=0;i<24;i++) if(i!=6 && i!=18) yield return (IasGearMotion.Walk,i/24d);
        for (int i=0;i<4;i++) yield return (IasGearMotion.Travel,i/4d);
    }

    private async Task<List<Sample>> ReviewAsync(CancellationToken ct)
    {
        var samples=new List<Sample>();
        long bytesPerPose=Body.Meshes.Sum(m=>24L*m.Points.Length+10L*m.Indices.Length);
        if(bytesPerPose*ReviewPoses().Count()>1_500_000_000L)
            throw new InvalidDataException("当前外观过大，无法安全缓存多姿势碰撞网格。");
        foreach (var (action,phase) in ReviewPoses())
        {
            ct.ThrowIfCancellationRequested();
            await LoadMotionAsync(action,ct).ConfigureAwait(false);
            var body=Body;
            if(action!=IasGearMotion.Bind)
            {
                var (clip,kind)=Clip(action);
                var pose=clip.Sample(kind,phase);
                var cache=new Dictionary<IasFitRig,Mat4[]>();
                body=IasFitMotion.Skin(body,r=>cache.TryGetValue(r,out var m)?m:cache[r]=r.Palette(pose,true),ct);
            }
            samples.Add(new(action,phase,new GearTree(body,ct,samples.FirstOrDefault()?.Tree)));
        }
        return samples;
    }

    internal static Mat4 CenterSling(Vec3[] source,Mat4 native)
    {
        var points=source.Select(native.TransformPoint).ToArray();
        var center=new Vec3((points.Min(p=>p.X)+points.Max(p=>p.X))*.5,
            (points.Min(p=>p.Y)+points.Max(p=>p.Y))*.5,points.Average(p=>p.Z));
        return Translate(center*(-1))*native;
    }

    internal static bool NaturalSling(Mat4 native,Mat4 candidate)
    {
        // Allow a diagonal barrel, but keep the weapon's side normal near horizontal.
        // This also guards reuse of corrections from other weapons in a batch.
        var delta=candidate*native.Inverse();
        return Math.Abs(candidate.M31)<=Math.Sin(22*Math.PI/180)
            && delta.M33>=Math.Cos(65*Math.PI/180) && delta.M11>0;
    }

    private sealed record Carry(Mat4 Correction,Vec3 Direction);
    private sealed class SlingCache
    {
        public IasSlingField? Field;
        public List<Carry> Preferred { get; }=[];
    }
    private sealed record Obstacle(IasGearItem Item,GearTree Tree,Mat4 Placement);
    private Mat4? Search(GearInstance instance,List<Sample> poses,IReadOnlyList<Obstacle> attached,CancellationToken ct,
        SlingCache cache,bool compact=false)
    {
        var (item,mesh,initial)=instance;
        var tree=new GearTree(mesh,ct);
        var checks=poses.Select(p=>(p.Tree,Transform:Follow(item,Mat4.Identity,p.Action,p.Phase))).ToList();
        var supportChecks=checks.ToArray();
        foreach(var other in attached.Where(g=>g.Item.Slot!=item.Slot))
        {
            var sameParent=Parent(other.Item,Frame(other.Item.Slot))==Parent(item,Frame(item.Slot));
            foreach(var p in sameParent ? poses.Take(1) : poses)
                checks.Add((other.Tree,Follow(other.Item,other.Placement,p.Action,p.Phase).Inverse()*
                    Follow(item,Mat4.Identity,p.Action,p.Phase)));
        }
        bool Clear(Mat4 candidate)
        {
            for(int i=0;i<checks.Count;i++)
            {
                var check=checks[i];
                if (!check.Tree.Hits(tree,check.Transform*candidate,ct)) continue;
                // Nearby candidates usually hit the same pose first.
                (checks[0],checks[i])=(checks[i],checks[0]);
                return false;
            }
            return true;
        }
        var (axis,anchor)=Reference(item);
        if(item.Slot!="sling")
        {
            if (Frame(item.Slot)?.Pose!=null && Clear(initial)) return initial;
            var basis=initial;
            if(Frame(item.Slot)?.Pose==null)
            {
                var reference=item.Slot switch
                {
                    "pistol"=>new Vec3(.10,0,.84),
                    "support" or "support_mg" or "backpack"=>new Vec3(0,-.029,1.344),
                    _=>new Vec3(0,-.021,1.11)
                };
                basis=Translate(anchor-reference)*initial;
            }
            // Move from the authored reference outward until clear, then close the gap.
            foreach(double height in new[]{0,.04,-.04,.08,-.08})
            for(int i=0;i<=18;i++)
            {
                var from=Translate(new Vec3(0,0,height))*basis;
                var placed=Translate(axis*(i*.015))*from;
                if(!Clear(placed)) continue;
                if(i==0)
                    for(int j=1;j<=6;j++)
                    {
                        var closer=Translate(axis*(-j*.012))*from;
                        if(!Clear(closer)) break;
                        placed=closer;
                    }
                if(poses[0].Tree.Hits(tree,Translate(axis*(-.065))*placed,ct)) return placed;
                break;
            }
            return null;
        }
        var source=mesh.Meshes.SelectMany(m=>m.Indices.Distinct().Select(i=>m.Points[i])).ToArray();
        // A previous single-item edit may itself be flat or inverted. Never compound it.
        var native=Matrix(GearCatalog.Data.Stowed[item.Slot])*Matrix(item.Offset);
        var local=CenterSling(source,native);
        var field=cache.Field??=new IasSlingField(ClassifyBody(),supportChecks,ct);
        bool Supported(Mat4 m)
        {
            for(int i=0;i<supportChecks.Length;i++)
            {
                var check=supportChecks[i];
                double reach=poses[i].Action switch
                {
                    IasGearMotion.Bind=>.032, IasGearMotion.Stand=>.04, _=>.065
                };
                if(!check.Tree.HasNearbyPoint(tree,check.Transform*m,reach,ct,field.Regions,field.SupportNodes)) return false;
            }
            return true;
        }

        if(NaturalSling(native,initial) && Clear(initial) && Supported(initial)) return initial;
        if(!initial.Equals(native) && NaturalSling(native,native) && Clear(native) && Supported(native)) return native;

        Mat4? result=null;
        IEnumerable<(Mat4 Placement,Vec3 Direction)> Candidates()
        {
            foreach(var previous in cache.Preferred)
                foreach(double delta in new[]{0,.008,-.008,.016,-.016,.024,-.024})
                    yield return (Translate(previous.Direction*delta)*previous.Correction*local,previous.Direction);
            if(result!=null) yield break;
            foreach(var proposal in field.Proposals(source,local,compact,ct))
                yield return proposal;
        }
        Vec3 direction=default;
        int budget=compact?6:24;
        double best=double.MaxValue;
        foreach(var (candidate,radial) in Candidates())
        {
            if(result!=null && --budget==0) break;
            if(!NaturalSling(native,candidate) || !Clear(candidate) || !Supported(candidate)) continue;
            var placed=candidate;
            foreach(double step in new[]{.012,.006,.003})
            {
                var closer=Translate(radial*(-step))*placed;
                if(Clear(closer) && Supported(closer)) placed=closer;
            }
            double score=0;
            foreach(int i in new[]{0,4,1,2,3})
            {
                var (body,transform)=supportChecks[i];
                if(body.HasNearbyPoint(tree,transform*placed,.015,ct,field.Regions,field.SupportNodes)) continue;
                score+=body.HasNearbyPoint(tree,transform*placed,.025,ct,field.Regions,field.SupportNodes)?1:3;
            }
            if(score>=best) continue;
            best=score;
            result=placed;
            direction=radial;
            if(score==0 || compact && score<=3) break;
        }
        if(result is { } found)
        {
            var probes=source.Where(p=>Math.Abs(local.TransformPoint(p).X)<.22)
                .Where((_,i)=>i%Math.Max(1,source.Length/2048)==0).ToArray();
            var (standing,follow)=supportChecks[poses.FindIndex(p=>p.Action==IasGearMotion.Stand)];
            var shift=standing.SeatingVector(probes,follow*found,field.Regions,field.SupportNodes,ct);
            if(shift is { } delta && Vec3.Dot(delta,delta)>.003*.003)
            {
                var inverse=follow.Inverse();
                var move=inverse.TransformPoint(delta)-inverse.Origin;
                foreach(double fraction in new[]{.85,.6,.35,.15})
                {
                    var trial=Translate(move*fraction)*found;
                    if(!Clear(trial) || !Supported(trial)) continue;
                    result=found=trial;
                    break;
                }
            }
            cache.Preferred.Insert(0,new(found*local.Inverse(),direction));
            if(cache.Preferred.Count>8) cache.Preferred.RemoveAt(8);
        }
        return result;
    }

    public async Task<Mat4?> SearchAsync(GearInstance gear,IReadOnlyList<GearInstance> attached,CancellationToken ct)
        => Search(gear,await ReviewAsync(ct).ConfigureAwait(false),
            attached.Select(o=>new Obstacle(o.Item,new GearTree(o.Mesh,ct),o.Placement)).ToArray(),ct,new());

    public async Task<GearBatchResult> FitCatalogAsync(IProgress<string>? progress,CancellationToken ct,
        IReadOnlyList<IasGearItem>? selection=null,IReadOnlyList<GearInstance>? pinned=null)
    {
        var items=selection??Items;
        var original=new Dictionary<string,IasSocketFrame?>(changes);
        var notes=new List<string>();
        var preferred=new SlingCache();
        var obstacles=pinned?.Select(o=>new Obstacle(o.Item,new GearTree(o.Mesh,ct),o.Placement)).ToList()??[];
        int adjusted=0,kept=0,done=0,primaryCount=0;
        try
        {
            progress?.Report("准备动作碰撞检测…");
            var poses=await ReviewAsync(ct).ConfigureAwait(false);
            foreach(var item in items.OrderBy(i=>i.Slot switch { "sling"=>0,"backpack"=>1,_=>2 }))
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report($"装备适配 {++done}/{items.Count} · {item.Label}");
                if(Frame(item.Slot) is { } frame && frame.Offsets.ContainsKey(item.Id)
                    || pinned?.Any(o=>o.Item==item)==true)
                {
                    kept++;
                    continue;
                }
                try
                {
                    var mesh=await LoadAsync(item,ct).ConfigureAwait(false);
                    var current=Placement(item);
                    var compact=item.Slot=="sling" && ++primaryCount>3 && primaryCount%16!=0;
                    var found=Search(new(item,mesh,current),poses,obstacles,ct,preferred,compact);
                    if(found is not { } placement) { notes.Add(item.Label+" · 动作中无可用位置"); continue; }
                    if(item.Slot is "backpack" or "sling" && !obstacles.Any(o=>o.Item.Slot==item.Slot))
                        obstacles.Add(new(item,new GearTree(mesh,ct),placement));
                    if(placement.Equals(current)) { kept++; continue; }
                    Place(item,placement,true);
                    adjusted++;
                }
                catch(Exception ex) when(ex is IOException or InvalidDataException or InvalidOperationException or ArgumentException)
                {
                    notes.Add(item.Label+" · "+ex.Message);
                }
            }
            ct.ThrowIfCancellationRequested();
            return new(items.Count,adjusted,kept,notes.Count,notes);
        }
        catch
        {
            changes.Clear();
            foreach(var pair in original) changes.Add(pair.Key,pair.Value);
            throw;
        }
    }
}
