using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public class IasEquipmentTests(Xunit.Abstractions.ITestOutputHelper log)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FixedMountKeepsEveryPreviewTransformWithoutLiveDriver(bool driven)
    {
        var bind=new Mat4(0,-1,0,.07,1,0,0,.03,0,0,1,1.2,0,0,0,1);
        var socket=IasEquipmentSession.Matrix(GearCatalog.Data.Stowed["sling"]);
        var local=IasEquipmentSession.Values(bind.Inverse()*socket);
        var offsets=new Dictionary<string,double[]>
        {
            ["0000000000000001"]=IasEquipmentSession.Values(IasEquipmentSession.Translate(new(.1,0,.02))),
            ["0000000000000002"]=IasEquipmentSession.Values(new Mat4(1,0,0,0,0,0,-1,.1,0,1,0,0,0,0,0,1))
        };
        var original=driven ? new IasSocketFrame("spine2",local,"sling",local,offsets)
                            : new IasSocketFrame("native",null,null,null,offsets);
        var mounted=IasEquipmentSession.FixedMount(original,"spine2",bind,socket);
        Assert.Equal("spine2",mounted.Parent);
        Assert.Null(mounted.Driver);
        Assert.Null(mounted.Motion);
        foreach(var (id,delta) in offsets)
        {
            var actual=bind*IasEquipmentSession.Matrix(mounted.Pose!)*IasEquipmentSession.Matrix(mounted.Offsets[id]);
            var expected=socket*IasEquipmentSession.Matrix(delta);
            foreach(var (x,y) in IasEquipmentSession.Values(actual).Zip(IasEquipmentSession.Values(expected)))
                Assert.Equal(y,x,7);
        }
    }

    [Fact]
    public void ProjectedClearanceHasSignedGapAndRequiresCoverage()
    {
        var points = Enumerable.Range(0,20).Select(i=>new Vec3(.1,i*.03,1)).ToArray();
        var axis = new Vec3(1,0,0);
        foreach (var distance in new[]{ .025,-.027 })
            Assert.Equal(distance,IasEquipmentSession.Clearance(points,points.Select(p=>p+axis*distance),axis).Gap,6);
        Assert.True(double.IsNaN(IasEquipmentSession.Clearance(points,[],axis).Gap));
    }

    [Fact]
    public void EveryBundledEntryHasValidUnitsAndOffsets()
    {
        var data = GearCatalog.Data;
        foreach (var item in data.Items.Values.SelectMany(v=>v))
        {
            Assert.NotEqual("0000000000000000",item.Id);
            Assert.Equal(16,item.Archive.Length);
            Assert.Equal(12,item.Offset.Length);
            Assert.All(item.Offset,x=>Assert.True(double.IsFinite(x)));
        }
        Assert.Equal(9,data.Stowed.Count);
    }

    [Fact]
    public async Task LocalInstalledRoleRoundTrip()
    {
        if (Environment.GetEnvironmentVariable("HD2_GEAR_ROLE") is not { } dir) return;
        var game = Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var files = Directory.GetFiles(dir).Where(p=>System.Text.RegularExpressions.Regex.IsMatch(p,@"\.patch_\d+$")).ToArray();
        var outfit = (await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
        var model = await IasStandardConverter.ReadEditorModelAsync(outfit,default);
        var session = await IasStandardConverter.OpenEquipmentAsync(outfit,model,game,default);
        var item = session.Items.First(i=>i.Slot=="backpack");
        var gear = await session.LoadAsync(item, default);
        Assert.NotEmpty(gear.Meshes);
        foreach (var action in Enum.GetValues<IasGearMotion>())
        {
            await session.LoadMotionAsync(action,default);
            var posed = session.Pose(item,session.Placement(item),action,.3,default);
            log.WriteLine($"{action}: {posed.Character.Height:F3}, duration {session.Duration(action):F2}");
            Assert.InRange(posed.Character.Height,.5,4);
        }
        var notes = await session.FillMissingAsync(default);
        log.WriteLine(string.Join("\n",notes));
        log.WriteLine(string.Join(", ",session.Changes.Keys));
        Assert.True(session.Changes.Count>0,string.Join("\n",notes));
        var moved = IasEquipmentSession.Translate(new(.025,0,0))*session.Placement(item);
        session.Place(item,moved,true);
        Assert.True(Vec3.Distance(moved.Origin,session.Placement(item).Origin)<.00001);
        var temp = Directory.CreateTempSubdirectory("ias-gear-test-");
        try
        {
            var staged = await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,0,[]) { Sockets=session.Changes },temp.FullName,default);
            var updated = (await IasStandardConverter.ReadOutfitAsync(files.Select(p=>staged.GetValueOrDefault(p)??p),default,true)).First(o=>o.IsOutfit);
            var reopened = await IasStandardConverter.OpenEquipmentAsync(updated,model,game,default);
            foreach (var sample in session.Items.Where(i=>session.Changes.ContainsKey(i.Slot)))
            {
                var expected = IasEquipmentSession.Values(session.Placement(sample));
                var actual = IasEquipmentSession.Values(reopened.Placement(sample));
                for (int i=0;i<12;i++) Assert.Equal(expected[i],actual[i],6);
            }
            Assert.Empty(reopened.Changes);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>reopened.FillMissingAsync(cancelled.Token));
            Assert.Empty(reopened.Changes);
            Assert.True(Vec3.Distance(moved.Origin,reopened.Placement(item).Origin)<.00001);
            reopened.Reset(item,true);
            Assert.False(reopened.Changes[item.Slot]?.Offsets.ContainsKey(item.Id)??false);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(0,true)]
    [InlineData(12,true)]
    [InlineData(90,false)]
    [InlineData(180,false)]
    public void SlingRejectsShelfAndInvertedPosesRelativeToEachNativeWeapon(double degrees,bool allowed)
    {
        var (s,c)=Math.SinCos(degrees*Math.PI/180);
        var tilt=new Mat4(1,0,0,0,0,c,-s,0,0,s,c,0,0,0,0,1);
        var reversed=new Mat4(-1,0,0,0,0,-1,0,0,0,0,1,0,0,0,0,1);
        foreach(var item in GearCatalog.Data.Items["primary"])
        {
            var native=IasEquipmentSession.Matrix(GearCatalog.Data.Stowed["sling"])*IasEquipmentSession.Matrix(item.Offset);
            var local=IasEquipmentSession.CenterSling([new(-.4,0,0),new(.4,0,0)],native);
            Assert.True(Vec3.Distance(local.Origin,Vec3.Zero)<1e-6);
            Assert.Equal(allowed,IasEquipmentSession.NaturalSling(native,tilt*local));
            Assert.False(IasEquipmentSession.NaturalSling(native,reversed*local));
            var rolled=local*new Mat4(0,0,1,0,0,1,0,0,-1,0,0,0,0,0,0,1);
            Assert.False(IasEquipmentSession.NaturalSling(native,rolled));
        }
    }
}
