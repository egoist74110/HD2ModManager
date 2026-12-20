using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal enum GearRegion { Decoration, Hair, Limb, Torso, Head }

internal sealed class GearBody
{
    private static readonly HashSet<uint> Trunk = new[] { "hips","spine1","spine2","chest" }.Select(Hd2NameHash.Of).ToHashSet();
    private static readonly HashSet<uint> Head = new[] { "head","neck" }.Select(Hd2NameHash.Of).ToHashSet();
    private static readonly HashSet<uint> Limbs = new[] { "l_thigh","r_thigh","l_clavicle","r_clavicle",
        "l_upperarm","r_upperarm","l_arm","r_arm" }.Select(Hd2NameHash.Of).ToHashSet();

    internal GearRegion[][] Regions { get; }
    internal Vec3 Anchor { get; }
    internal GearRegion[] Vertices { get; }
    internal GearBody(IasFitModel body,Vec3 hips,Vec3 chest)
    {
        Anchor=hips+(chest-hips)*.36;
        var cache=new Dictionary<(IasFitRig,int),GearRegion>();
        GearRegion Classify(IasFitRig rig,int slot)
        {
            if(cache.TryGetValue((rig,slot),out var known)) return known;
            var result=GearRegion.Decoration;
            for(int s=slot,depth=0;s>=0 && depth<64;s=rig.Parent(s),depth++)
            {
                var hash=rig.Hash(s);
                if(Head.Contains(hash)) { result=GearRegion.Hair; break; }
                if(Limbs.Contains(hash)) { result=GearRegion.Limb; break; }
                if(Trunk.Contains(hash)) { if(depth==0) result=GearRegion.Torso; break; }
            }
            return cache[(rig,slot)]=result;
        }
        Regions=body.Meshes.Select(mesh=>
        {
            var labels=new GearRegion[mesh.Points.Length];
            if(mesh.SkinData is not { } skin) return labels;
            for(int i=0;i<labels.Length;i++)
            {
                float trunk=0,hair=0,limbs=0;
                foreach(var (slot,w) in skin.Weights[i])
                    switch(Classify(skin.Rig,slot))
                    {
                        case GearRegion.Torso: trunk+=w; break;
                        case GearRegion.Hair: hair+=w; break;
                        case GearRegion.Limb: limbs+=w; break;
                    }
                var d=mesh.Points[i]-Anchor;
                labels[i]=ClassifyPoint(d,trunk,hair,limbs);
            }
            return labels;
        }).ToArray();
        Vertices=Regions.SelectMany(r=>r).ToArray();
    }
    internal static GearRegion ClassifyPoint(Vec3 d,float trunk,float hair,float limbs)
    {
        // Long head-bound geometry entering the trunk band is treated as hair.
        // The head and its rigid accessories are excluded from support as well.
        if(hair>=.45) return d.Z>.30 ? GearRegion.Head : GearRegion.Hair;
        if(limbs>=.45) return GearRegion.Limb;
        // Rigid props can be weighted entirely to the spine. Limit support to the
        // elliptical trunk, allowing more room at the upper chest than at the belt.
        var depth=d.Y<0?.175:d.Z>.055?.27:.155;
        if(trunk<.55 || d.Z<-.205 || d.Z>.285 || d.X*d.X/(.215*.215)+d.Y*d.Y/(depth*depth)>1)
            return GearRegion.Decoration;
        return GearRegion.Torso;
    }
}

public sealed partial class IasEquipmentSession
{
    internal GearBody ClassifyBody() => new(Body,Bind("hips").Origin,Bind("chest").Origin);
}
