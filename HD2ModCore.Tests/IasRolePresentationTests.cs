#if WINDOWS
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2ModManager.Services.Ias;
using HD2ModManager.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public class IasRolePresentationTests(ITestOutputHelper output)
{
	[Fact]
	public void OrdinaryOwnerRequiresNativeReplacementAndLegacyRig()
	{
		Assert.True(IasDeploymentService.HasOrdinaryModel("local model={[\"schema\"]=1,[\"rig\"]=\"legacy\",[\"model\"]={[\"id\"]=\"ordinary_0123\",[\"ordinaryReplacement\"]=true}}"u8));
		Assert.False(IasDeploymentService.HasOrdinaryModel("local model={[\"schema\"]=1,[\"rig\"]=\"pose164\",[\"model\"]={[\"id\"]=\"ias_0123\",[\"ordinaryReplacement\"]=true}}"u8));
		Assert.Equal("IAS 2.0 成品", IasModuleService.RoleDescription(new("role", IasDeploymentService.ReadyOrigin, null), true, true));
		Assert.Equal("由普通 Mod 转入 · IAS 2.0.9 模型", IasModuleService.RoleDescription(new("role", IasDeploymentService.OrdinaryOrigin, "2.0.9"), true, true));
	}

	private sealed class ListFactAttribute : FactAttribute
	{
		public ListFactAttribute()
		{
			if (!Directory.Exists(Environment.GetEnvironmentVariable("HD2_IAS_LIST_COPY"))) Skip = "需要角色库副本";
		}
	}

	[ListFact]
	public async Task VerifyCopiedRoleList()
	{
		var dir = Environment.GetEnvironmentVariable("HD2_IAS_LIST_COPY")!;
		using var http = new HttpClient();
		var module = new IasModuleService(() => new StoragePaths(dir), () => null, http);
		var rows = await module.GetCharactersAsync(default);
		Assert.NotEmpty(rows);
		Assert.Equal(rows.Count, rows.Select(row => row.Name).Distinct().Count());
		Assert.Contains(rows, row => new IasCharacterRow(row, (_, _) => Task.CompletedTask).SourceText == "普通 Mod");
		foreach (var info in rows)
		{
			var row = new IasCharacterRow(info, (_, _) => Task.CompletedTask);
			output.WriteLine($"{row.Name} | {row.MetaText} | {row.SourceText} | {row.CanRetarget}");
		}
	}
}
#endif
