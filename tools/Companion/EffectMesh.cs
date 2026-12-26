using HD2GameItemAssets;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

internal static class EffectMesh
{
    public static RetargetExtraBone[] Bones(string addon)
    {
        RetargetExtraBone Fx(string id,double x,double y,double z) => new("fx_"+id,
            (uint)(StingrayHash.Murmur64A($"{addon}/effects/{id}")>>32),0,new(x,y,z));
        return [Fx("ring",0,0,.025),Fx("alert",.219,-.09,.636),
                Fx("sleep1",-.206,-.09,.568),Fx("sleep2",-.279,-.09,.661),
                Fx("star1",-.242,-.07,.505),Fx("star2",.325,-.07,.368)];
    }

    public static void Append(List<RetargetedVertex> vertices,List<(int,int,int)> triangles,
        RetargetExtraBone[] effects)
    {
        foreach (var bone in effects)
        {
            void Triangle(Vec3 a,Vec3 b,Vec3 c)
            {
                var normal=Vec3.Cross(b-a,c-a).Normalized();
                int start=vertices.Count;
                // Small UV island in the lime swatch of the supplied 01 eye atlas.
                void Add(Vec3 p,double u,double v) => vertices.Add(new(bone.WorldOrigin+p,
                    normal,(float)u,(float)v,[new(bone.NameHash,1f)]));
                Add(a,.89,.62); Add(b,.91,.62); Add(c,.90,.64);
                triangles.Add((start,start+1,start+2));
            }
            void Quad(Vec3 a,Vec3 b,Vec3 c,Vec3 d)
            {
                Triangle(a,b,c); Triangle(a,c,d);
            }
            // Closed bevelled strokes keep the symbols visible at grazing angles.
            void Stroke(Vec3 a,Vec3 b,double width)
            {
                var side=Vec3.Cross(b-a,new(0,1,0)).Normalized()*width;
                var depth=new Vec3(0,.006,0);
                Vec3[] offsets=[side,depth,side*(-1),depth*(-1)];
                for (int i=0;i<4;i++)
                {
                    var p=offsets[i]; var q=offsets[(i+1)%4];
                    Quad(a+p,b+p,b+q,a+q);
                    Triangle(a,a+p,a+q); Triangle(b,b+q,b+p);
                }
            }
            switch (bone.Name)
            {
                case "fx_ring":
                    Vec3 Ring(int i,double r,double z) =>
                        new(r*Math.Cos(i*Math.PI/24),r*Math.Sin(i*Math.PI/24),z);
                    for (int i=0;i<48;i++)
                    {
                        if (i%12>=11) continue;
                        Vec3[] Slice(int j) => [Ring(j,.31,0),Ring(j,.30,.005),
                            Ring(j,.29,0),Ring(j,.30,-.005)];
                        var a=Slice(i); var b=Slice(i+1);
                        for (int j=0;j<4;j++)
                        {
                            int k=(j+1)%4;
                            Quad(a[j],b[j],b[k],a[k]);
                        }
                        if (i%12==0) Quad(a[0],a[1],a[2],a[3]);
                        if (i%12==10) Quad(b[3],b[2],b[1],b[0]);
                    }
                    break;
                case "fx_alert":
                    Stroke(new(-.003,0,-.014),new(.012,0,.066),.016);
                    Stroke(new(-.010,0,-.059),new(-.006,0,-.034),.014);
                    break;
                case "fx_sleep1":
                case "fx_sleep2":
                    Stroke(new(-.033,0,.031),new(.032,0,.031),.009);
                    Stroke(new(.027,0,.033),new(-.027,0,-.033),.009);
                    Stroke(new(-.032,0,-.031),new(.033,0,-.031),.009);
                    break;
                default:
                    Vec3 Tip(int i) => new(Math.Cos(i*Math.PI/4)*(i%2==0?.048:.018),
                        0,Math.Sin(i*Math.PI/4)*(i%2==0?.066:.018));
                    for (int i=0;i<8;i++)
                    {
                        Triangle(new(0,-.014,0),Tip(i),Tip(i+1));
                        Triangle(new(0,.014,0),Tip(i+1),Tip(i));
                    }
                    break;
            }
        }
    }
}
