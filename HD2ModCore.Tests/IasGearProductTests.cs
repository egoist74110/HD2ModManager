#if WINDOWS
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasConversion;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public class IasGearProductTests(ITestOutputHelper log)
{
    [Fact]
    public async Task UnsupportedMaterialsDoNotBlockGearAndCancellationPropagates()
    {
        var work=Directory.CreateTempSubdirectory("ias-feature-test-");
        try
        {
            string archive=Path.Combine(work.FullName,"role.zip");
            using (var zip=System.IO.Compression.ZipFile.Open(archive,System.IO.Compression.ZipArchiveMode.Create))
                zip.CreateEntry("info.txt");
            bool called=false;
            Task<IReadOnlyDictionary<string,string>> Gear(IReadOnlyList<string> files,string stage,CancellationToken ct)
            {
                called=true;
                return Task.FromResult<IReadOnlyDictionary<string,string>>(new Dictionary<string,string>());
            }
            var result=await IasDeploymentService.PrepareConvertedProductAsync(archive,work.FullName,Gear,default,
                (_,_,_)=>throw new InvalidDataException("unsupported"));
            Assert.Contains("动漫渲染",result.Warning);
            Assert.Equal(archive,result.Input);
            Assert.True(called);
            await Assert.ThrowsAsync<OperationCanceledException>(()=>IasDeploymentService.PrepareConvertedProductAsync(
                archive,work.FullName,null,default,(_,_,_)=>throw new OperationCanceledException()));
        }
        finally { work.Delete(true); }
    }

    [Fact]
    public async Task PhysicsRunsFirstAndItsFailureKeepsTheProduct()
    {
        var work=Directory.CreateTempSubdirectory("ias-physics-order-");
        try
        {
            string archive=Path.Combine(work.FullName,"role.zip");
            using (var zip=System.IO.Compression.ZipFile.Open(archive,System.IO.Compression.ZipArchiveMode.Create))
                zip.CreateEntry("info.txt");
            var order=new List<string>();
            IasPhysicsWriter Step(string name,bool fail=false) => (_,_,_) =>
            {
                order.Add(name);
                return fail ? throw new InvalidDataException("no solver")
                    : Task.FromResult<IReadOnlyDictionary<string,string>>(new Dictionary<string,string>());
            };
            var result=await IasDeploymentService.PrepareConvertedProductAsync(archive,work.FullName,Step("gear"),default,
                Step("anime"),Step("physics",fail:true));
            Assert.Equal(["physics","anime","gear"],order);
            Assert.Contains("物理自动校准",result.Warning);
            Assert.Contains("no solver",result.Warning);
            Assert.Equal(archive,result.Input);
        }
        finally { work.Delete(true); }
    }

    // HD2_CALIBRATE_ARCHIVES lists fresh official products. The calibrated copies go to HD2_CALIBRATE_OUTPUT.
    [Fact]
    public async Task CalibrationRoundTripOnFreshProduct()
    {
        if (Environment.GetEnvironmentVariable("HD2_CALIBRATE_ARCHIVES") is not { } archives) return;
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var solver=IasOfficialClient.GamePackage(Environment.GetEnvironmentVariable("HD2_IAS_CLIENT")!);
        var work=Directory.CreateTempSubdirectory("ias-calibrate-");
        try
        {
            foreach (var archive in archives.Split(';'))
            {
                IasPhysicsCalibration? report=null;
                var watch=System.Diagnostics.Stopwatch.StartNew();
                var result=await IasDeploymentService.PrepareConvertedProductAsync(archive,work.FullName,null,default,null,
                    async (files,stage,ct)=>
                    {
                        var (changed,done)=await IasStandardConverter.CalibratePhysicsAsync(files,solver,game,stage,ct);
                        report=done;
                        return changed;
                    });
                Assert.Null(result.Warning);
                Assert.NotNull(report);
                log.WriteLine($"{Path.GetFileName(archive)} · {report.Chains} 条链 · 试跑 {report.Trials} · 调整 {report.Adjusted} · 未达标 {report.Unsolved.Count} · {watch.Elapsed.TotalSeconds:0.0} 秒");
                foreach (var c in report.Changes) log.WriteLine($"  {c.Bone} {c.Kind} 第 {c.Step} 档 达标={c.Solved} {c.Before} -> {c.After}");
                Assert.Equal(report.Adjusted==0,result.Input==archive);
                if (Environment.GetEnvironmentVariable("HD2_CALIBRATE_OUTPUT") is { } output)
                {
                    var target=Path.Combine(output,Path.GetFileName(archive));
                    if (Directory.Exists(result.Input)) System.IO.Compression.ZipFile.CreateFromDirectory(result.Input,target);
                    else File.Copy(result.Input,target);
                }
            }
        }
        finally { work.Delete(true); }
    }

    [Fact]
    public async Task AnimeRoundTripOnFreshProduct()
    {
        if (Environment.GetEnvironmentVariable("HD2_ANIME_ARCHIVES") is not { } archives) return;
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var work=Directory.CreateTempSubdirectory("ias-anime-");
        try
        {
            foreach (var archive in archives.Split(';'))
            {
                var result=await IasDeploymentService.PrepareConvertedProductAsync(archive,work.FullName,null,default,
                    (files,stage,ct)=>IasStandardConverter.ApplyAnimeRenderingAsync(files,game,stage,ct));
                Assert.Null(result.Warning);
                var files=IasLibraryScan.ReadFiles(result.Input,default).Where(IasPackageDetector.IsPatchPayload).ToArray();
                var part=await AnimeTone.BindAsync(files,default);
                Assert.NotNull(part);
                Assert.Equal(new AnimeTone(),AnimeTone.Read(part,default));
                Assert.Empty(await IasStandardConverter.ApplyAnimeRenderingAsync(files,game,work.FullName,default));
                log.WriteLine($"Verified anime material in {archive}");
            }
        }
        finally { work.Delete(true); }
    }

    [Fact]
    public async Task LocalFreshConversion()
    {
        if (Environment.GetEnvironmentVariable("HD2_GEAR_FIXTURE") is not { } fixture) return;
        var game=Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
        var client=Environment.GetEnvironmentVariable("HD2_IAS_CLIENT")!;
        var version=IasDeploymentService.ReadClientVersion(client);
        Assert.False(string.IsNullOrEmpty(version));
        var work=Directory.CreateTempSubdirectory("ias-gear-role-");
        try
        {
            var worker=new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),Path.Combine(work.FullName,"worker"));
            var archive=Path.Combine(work.FullName,"official.zip");
            var response=await worker.RunAsync(new IasWorkerRequest("convert-official-role",
                Directory.GetParent(game)!.FullName,client,"",work.FullName,archive,"",version)
            {
                NativeRole=new(Path.Combine(fixture,"IAS_MainMod.zip"),Path.Combine(fixture,"IAS_Companion.hd2irpack.zip"))
            },default);
            Assert.True(response.Success,response.Error);
            GearBatchResult? report=null;
            var writer=IasModuleService.EquipmentWriter(game,_=>{},batch=>report=batch);
            var result=await IasDeploymentService.PrepareConvertedProductAsync(archive,work.FullName,writer,default,
                Environment.GetEnvironmentVariable("HD2_GEAR_ANIME")=="1"
                    ? (files,stage,ct)=>IasStandardConverter.ApplyAnimeRenderingAsync(files,game,stage,ct) : null);
            Assert.Null(result.Warning);
            Assert.NotNull(report);
            log.WriteLine($"IAS {version} · {report}");
            Assert.True(report.Adjusted>0);
            var files=IasLibraryScan.ReadFiles(result.Input,default).Where(IasPackageDetector.IsPatchPayload);
            var outfit=(await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
            if (Environment.GetEnvironmentVariable("HD2_GEAR_ANIME")=="1")
                Assert.Equal(new AnimeTone(),AnimeTone.Read(outfit,default));
            var model=await IasStandardConverter.ReadEditorModelAsync(outfit,default);
            var reopened=await IasStandardConverter.OpenEquipmentAsync(outfit,model,game,default);
            var primary=reopened.Items.Where(i=>i.Slot=="sling" && reopened.Origin(i)=="单件偏移").ToArray();
            log.WriteLine($"成品主武器偏移 {primary.Length}");
            Assert.NotEmpty(primary);
        }
        finally { work.Delete(true); }
    }
}
#endif
