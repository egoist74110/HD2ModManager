using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record GearHeat(IReadOnlyCollection<GearTriangle> Faces,IReadOnlyList<string> Contacts);

public static class IasGearHeat
{
    // All meshes passed here are in the same displayed frame. Keep the exact hit faces,
    // not a bucket of nearby points or the entire intersecting submesh.
    public static GearHeat Measure(IasFitModel character,IReadOnlyList<GearInstance> equipment,CancellationToken ct)
    {
        var faces=new HashSet<GearTriangle>();
        var contacts=new List<string>();
        var trees=new List<(string Name,GearTree Tree,Mat4 Matrix)> { ("角色",new(character,ct),Mat4.Identity) };
        foreach(var (item,mesh,placement) in equipment)
        {
            ct.ThrowIfCancellationRequested();
            var gear=new GearTree(mesh,ct);
            foreach(var (name,tree,toWorld) in trees)
            {
                bool collided=false;
                tree.Hits(gear,toWorld.Inverse()*placement,ct,(a,b)=>
                {
                    collided=true;
                    faces.Add(a.Move(toWorld));
                    faces.Add(b.Move(toWorld));
                });
                if(collided) contacts.Add(name+" × "+item.Label);
            }
            trees.Add((item.Label,gear,placement));
        }
        return new(faces,contacts);
    }
}
