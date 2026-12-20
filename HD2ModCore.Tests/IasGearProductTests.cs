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
            var result=await IasDeploymentService.PrepareEquipmentAsync(archive,work.FullName,writer,default);
            Assert.Null(result.Warning);
            Assert.NotNull(report);
            log.WriteLine($"IAS {version} · {report}");
            Assert.True(report.Adjusted>0);
            var files=IasLibraryScan.ReadFiles(result.Input,default).Where(IasPackageDetector.IsPatchPayload);
            var outfit=(await IasStandardConverter.ReadOutfitAsync(files,default,true)).First(o=>o.IsOutfit);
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
