using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public class IasGearCollisionTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Fact]
    public void OnlyTrunkSupportsGunEvenWhenRigidPropsFollowSpine()
    {
        var point=new Vec3(.05,.11,0);
        Assert.Equal(GearRegion.Torso,GearBody.ClassifyPoint(point,.85f,0,0));
        Assert.Equal(GearRegion.Hair,GearBody.ClassifyPoint(point,0,1,0));
        Assert.Equal(GearRegion.Limb,GearBody.ClassifyPoint(point,.2f,0,.8f));
        Assert.Equal(GearRegion.Decoration,GearBody.ClassifyPoint(point,0,0,0));
        Assert.Equal(GearRegion.Decoration,GearBody.ClassifyPoint(new(0,.23,-.08),1,0,0));
        var surface=new GearTree(IasFitModel.Create("section",
            [new([Vec3.Zero,new(.12,0,0),new(0,.12,0)],[0,1,2])]),default);
        var offset=IasEquipmentSession.Translate(new(0,0,.01));
        GearRegion[] labels=[GearRegion.Hair,GearRegion.Decoration,GearRegion.Limb];
        Assert.False(surface.HasNearbyPoint(surface,offset,.035,default,labels));
        Assert.Null(surface.SeatingVector([Vec3.Zero],offset,labels,surface.SupportNodes(labels),default));
        Assert.True(surface.Hits(surface,Mat4.Identity,default));
        labels[0]=GearRegion.Torso;
        Assert.True(surface.HasNearbyPoint(surface,offset,.035,default,labels));
        Assert.Equal(new Vec3(0,0,-.01),surface.SeatingVector([Vec3.Zero],offset,labels,surface.SupportNodes(labels),default));
    }

    [Fact]
    public void SurfaceCollisionIncludesCrossingAndCoplanarButRejectsSeparatedAndDegenerate()
    {
        GearTriangle a=new(new(0,0,0),new(1,0,0),new(0,1,0));
        GearTriangle b=new(new(.3,.3,-1),new(.3,.3,1),new(1,1,1));
        Assert.True(a.Intersects(b));
        Assert.True(b.Intersects(a));
        Assert.True(a.Intersects(a));
        Assert.False(a.Intersects(a.Move(IasEquipmentSession.Translate(new(.6,.6,0)))));
        Assert.False(a.Intersects(a.Move(IasEquipmentSession.Translate(new(0,0,.0001)))));
        Assert.False(a.Intersects(new(a.A,a.A,a.C)));
        var mesh=IasFitModel.Create("mesh",[new([a.A,a.B,a.C],Enumerable.Repeat(new[]{0,1,2},8).SelectMany(x=>x).ToArray())]);
        var body=new GearTree(mesh,default);
        var gear=new GearTree(IasFitModel.Create("gear",[new([b.A,b.B,b.C],[0,1,2])]),default);
        Assert.True(body.Hits(gear,Mat4.Identity,default));
        Assert.True(body.HasNearbyPoint(body,IasEquipmentSession.Translate(new(.01,0,.02)),.035,default));
        Assert.False(body.HasNearbyPoint(body,IasEquipmentSession.Translate(new(0,0,.198)),.075,default));
        Assert.False(body.Hits(gear,IasEquipmentSession.Translate(new(0,0,2)),default));
    }

    [Fact]
    public void HeatIdentifiesOnlyTheTouchingGearPairInWorldCoordinates()
    {
        var mesh=IasFitModel.Create("unit",[new([new(0,0,0),new(1,0,0),new(0,1,0)],[0,1,2])]);
        var first=GearCatalog.Data.Items["primary"][0];
        var second=GearCatalog.Data.Items["backpack"][0];
        var offset=IasEquipmentSession.Translate(new(0,0,2));
        GearInstance a=new(first,mesh,offset);
        GearInstance b=new(second,mesh,IasEquipmentSession.Translate(new(.1,0,2)));
        var heat=IasGearHeat.Measure(mesh,[a,b],default);
        Assert.Equal(first.Label+" × "+second.Label,Assert.Single(heat.Contacts));
        Assert.Equal(2,heat.Faces.Count);
        Assert.All(heat.Faces,t=>Assert.Equal(2,t.A.Z));
        Assert.Empty(IasGearHeat.Measure(mesh,[a,b with {Placement=IasEquipmentSession.Translate(new(0,0,3))}],default).Faces);
    }

    [Fact]
    public async Task LocalRefitFlatPrimaryOrPreserveCurrent()
    {
        if(Environment.GetEnvironmentVariable("HD2_GEAR_ROLE") is not { } dir) return;
        var files=Directory.GetFiles(dir).Where(f=>System.Text.RegularExpressions.Regex.IsMatch(f,@"\.patch_\d+$")).ToArray();
        var outfit=(await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
        var body=await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var session=await IasStandardConverter.OpenEquipmentAsync(outfit,body,game,default);
        var item=session.Items.First(i=>i.Slot=="sling");
        var native=IasEquipmentSession.Matrix(GearCatalog.Data.Stowed["sling"])*IasEquipmentSession.Matrix(item.Offset);
        var flat=native*new Mat4(0,0,1,0,0,1,0,0,-1,0,0,0,0,0,0,1);
        session.Place(item,flat,true);
        var before=session.Placement(item);
        Assert.False(IasEquipmentSession.NaturalSling(native,before));
        var gear=await session.LoadAsync(item,default);
        var corrected=await session.SearchAsync(new(item,gear,before),[],default);
        Assert.Equal(before,session.Placement(item));
        log.WriteLine($"{item.Label} · {(corrected.HasValue?"已找到位置":"保留原设置")}");
        if(corrected is { } pose)
        {
            Assert.True(IasEquipmentSession.NaturalSling(native,pose));
            Assert.Equal(0,(await session.FitAsync(item,gear,pose,false,true,true,default)).ContactCells);
        }
    }

    [Fact]
    public async Task LocalMountPrimaryPreservesEveryWeaponAndMatchesBodyAnimation()
    {
        if(Environment.GetEnvironmentVariable("HD2_MOUNT_OUT") is not { } root) return;
        var dir=Environment.GetEnvironmentVariable("HD2_GEAR_ROLE")!;
        var files=Directory.GetFiles(dir).Where(f=>System.Text.RegularExpressions.Regex.IsMatch(f,@"\.patch_\d+$")).ToArray();
        var outfit=(await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
        var model=await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var session=await IasStandardConverter.OpenEquipmentAsync(outfit,model,game,default);
        var primary=session.Items.Where(i=>i.Slot=="sling").ToArray();
        var before=primary.Select(session.Placement).ToArray();
        var item=primary[0];
        session.MountPrimaryOnBody(item);
        var staged=await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,0,[]){Sockets=session.Changes},root,default);
        var updated=(await IasStandardConverter.ReadOutfitAsync(files.Select(f=>staged.GetValueOrDefault(f)??f),default,true)).First(o=>o.IsOutfit);
        var reopened=await IasStandardConverter.OpenEquipmentAsync(updated,model,game,default);
        Assert.True(reopened.PrimaryFollowsBody);
        var frame=reopened.Frame("sling")!;
        Assert.Null(frame.Motion);
        Assert.NotEqual("native",frame.Parent);
        static void Same(Mat4 a,Mat4 b)
        {
            foreach(var (x,y) in IasEquipmentSession.Values(a).Zip(IasEquipmentSession.Values(b)))
                Assert.InRange(Math.Abs(x-y),0,1e-5);
        }
        for(int i=0;i<primary.Length;i++) Same(before[i],reopened.Placement(primary[i]));
        var gear=await reopened.LoadAsync(item,default);
        var rig=reopened.Body.Meshes.Select(m=>m.SkinData?.Rig).First(r=>r!=null && r.Slot(frame.Parent)>=0)!;
        var bind=rig.Bind(rig.Slot(frame.Parent));
        var samples=new List<object>();
        await Replay(root,reopened,item,gear,reopened.Placement(item),(action,phase,pose)=>
        {
            var parent=reopened.Follow(item,bind,action,phase);
            var socket=parent*IasEquipmentSession.Matrix(frame.Pose!);
            if(frame.Offsets.TryGetValue(item.Id,out var delta)) socket*=IasEquipmentSession.Matrix(delta);
            Same(pose.Equipment,socket*IasEquipmentSession.Matrix(item.Offset));
            samples.Add(new { parent=IasEquipmentSession.Values(parent),expected=IasEquipmentSession.Values(pose.Equipment) });
        });
        File.WriteAllText(Path.Combine(root,"mount.json"),System.Text.Json.JsonSerializer.Serialize(new { frame,item.Id,item.Offset,samples }));
        foreach(var single in new[]{true,false})
        {
            session.UndoSlot(item);
            var moved=IasEquipmentSession.Translate(new(.01,-.02,.03))*before[0];
            session.Place(item,moved,single);
            Assert.True(session.PrimaryFollowsBody);
            Same(moved,session.Placement(item));
            if(single) Same(before[1],session.Placement(primary[1]));
        }
    }

    [Fact]
    public async Task LocalGearCatalog()
    {
        if(Environment.GetEnvironmentVariable("HD2_COLLISION_OUT") is not { } root) return;
        var dir=Environment.GetEnvironmentVariable("HD2_GEAR_ROLE")!;
        var files=Directory.GetFiles(dir).Where(f=>System.Text.RegularExpressions.Regex.IsMatch(f,@"\.patch_\d+$")).ToArray();
        var outfit=(await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
        var body=await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var session=await IasStandardConverter.OpenEquipmentAsync(outfit,body,game,default);
        var primary=session.Items.Where(i=>i.Slot=="sling").ToArray();
        var selected=Environment.GetEnvironmentVariable("HD2_ALL_ITEMS")=="1"?session.Items:
            primary.Take(3).Append(session.Items.First(i=>i.Slot=="backpack")).ToArray();
        var untouched=primary.Where(i=>session.Origin(i)!="单件偏移").ToArray();
        var result=await session.FitCatalogAsync(new Trace(root),default,selected);
        log.WriteLine($"主武器 {primary.Count(i=>session.Origin(i)=="单件偏移")}/{primary.Length}");
        log.WriteLine(result.ToString());
        File.WriteAllLines(Path.Combine(root,"report.txt"),new[]{result.ToString()}.Concat(result.Notes));
        Assert.True(result.Adjusted>0);
        var staged=await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,0,[]){Sockets=session.Changes},root,default);
        var updated=(await IasStandardConverter.ReadOutfitAsync(files.Select(f=>staged.GetValueOrDefault(f)??f),default,true)).First(o=>o.IsOutfit);
        var reopened=await IasStandardConverter.OpenEquipmentAsync(updated,body,game,default);
        foreach(var fitted in selected.Where(i=>session.Origin(i)=="单件偏移"))
        {
            if(untouched.Contains(fitted))
            {
                var native=IasEquipmentSession.Matrix(GearCatalog.Data.Stowed["sling"])*IasEquipmentSession.Matrix(fitted.Offset);
                Assert.True(IasEquipmentSession.NaturalSling(native,reopened.Placement(fitted)));
            }
            var actual=IasEquipmentSession.Values(reopened.Placement(fitted));
            var expected=IasEquipmentSession.Values(session.Placement(fitted));
            for(int i=0;i<12;i++) Assert.Equal(expected[i],actual[i],6);
        }
        var item=primary.First(i=>reopened.Origin(i)=="单件偏移");
        var gear=await reopened.LoadAsync(item,default);
        var placement=reopened.Placement(item);
        var gap=await reopened.FitAsync(item,gear,placement,false,true,true,default);
        Assert.Equal(0,gap.ContactCells);
        Assert.InRange(gap.Gap,0,.075);
        log.WriteLine($"{item.Label} · 最大躯干采样间隙 {gap.Gap*1000:F1} mm");
        Assert.True(Vec3.Distance(placement.Origin,session.Placement(item).Origin)<.000001);
        await Replay(root,reopened,item,gear,placement);
    }

    private static async Task Replay(string root,IasEquipmentSession session,IasGearItem item,IasFitModel gear,
        Mat4 placement,Action<IasGearMotion,double,IasEquipmentPose>? inspect=null)
    {
        using var bw=new BinaryWriter(File.Create(Path.Combine(root,"sling.bin")));
        bw.Write(session.Body.Meshes.Count);
        bw.Write(gear.Meshes.Count);
        foreach(var m in session.Body.Meshes.Concat(gear.Meshes))
        {
            bw.Write(m.Points.Length); bw.Write(m.Indices.Length);
            foreach(var idx in m.Indices) bw.Write(idx);
        }
        for(int i=0;i<28;i++)
        {
            var action=i switch{0=>IasGearMotion.Bind,1=>IasGearMotion.Stand,2=>IasGearMotion.Rifle,_=>IasGearMotion.Walk};
            await session.LoadMotionAsync(action,default);
            var phase=i<3?0:(i-3)/24d;
            var pose=session.Pose(item,placement,action,phase,default);
            inspect?.Invoke(action,phase,pose);
            foreach(var v in pose.Character.Meshes.SelectMany(m=>m.Points).Concat(gear.Meshes.SelectMany(m=>m.Points).Select(pose.Equipment.TransformPoint)))
            {
                bw.Write((float)v.X); bw.Write((float)v.Y); bw.Write((float)v.Z);
            }
        }
    }

    private sealed class Trace(string root):IProgress<string>
    {
        public void Report(string value)=>File.AppendAllText(Path.Combine(root,"progress.log"),$"{DateTime.Now:HH:mm:ss} {value}\n");
    }
}
