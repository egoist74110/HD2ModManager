using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2ModManager.ViewModels;
using HD2SourceMigration.IasPackaging;
using Xunit;
using static HD2SourceModel.Tests.SourceFormatFixtures;

namespace HD2ModCore.Tests;

public sealed class IasVpkDropTests : IDisposable
{
    [Fact]
    public void FailureReportSurvivesStagingAndDeduplicatesWarnings()
    {
        var storage = new HD2ModCore.Infrastructure.StoragePaths(scratch.FullName);
        var result = IasModuleService.SaveFailureReport(storage, "角色转换", new(false, "底子占用", ["重复", "重复"]),
            ["失败阶段：登记", "时间\t操作\t清理\t3ms", "原始错误", "失败阶段：其他角色"]);
        Assert.Equal("登记", result.FailureStage);
        Assert.NotNull(result.ReportPath);
        var lines = File.ReadAllLines(result.ReportPath);
        Assert.Matches(@"^管理器 \d+\.\d+\.\d+", lines[1]);
        Assert.Single(lines, line => line == "重复");
        Assert.Contains("原始错误", lines);
    }

    [Fact]
    public async Task NestedConversionErrorPreservesOriginalStageAfterCleanup()
    {
        var lines = new List<string>();
        using var capture = IasTiming.Observe(lines.Add);
        var error = await Assert.ThrowsAsync<IOException>(() => IasTiming.MeasureAsync("启用", () =>
            IasTiming.MeasureAsync("导入成品", () => Task.FromException(new IOException("无效成品")))));
        IasTiming.Record("清理", TimeSpan.Zero);
        IasTiming.ReportFailure(new InvalidDataException("重试耗尽", error));
        Assert.Contains("失败阶段：导入成品", lines);
    }

    [Fact]
    public async Task PartMenuAsksAgainOnlyWhenTheSelectionDoesNotFit()
    {
        var request = new IasPartMenuRequest([new("Hips", "腰胯", 10, [0, 1], [], [new(1, "挂件", false, [1])])], 10, 1024);
        var over = new IasPackagingResult(null, null, null, null, [], ["放不下"])
        {
            PreviewCapacity = System.Text.Json.JsonSerializer.SerializeToElement(new { domains = new[] { new { status = "exceeded" } } })
        };
        var selection = new IasModuleService.PreviewSelection();
        var prompts = new List<IasPartMenuPrompt>();
        var result = await IasModuleService.PackageWithPartMenuAsync("测试", (prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult<IReadOnlyList<IasPartPreset>>(prompts.Count == 1
                ? [new("Hips", "一", [1]), new("Hips", "二", [1])] : [new("Hips", "一", [1])]);
        }, selection, async (menu, _) =>
        {
            var picks = await menu(request, default);
            return picks!.Count > 1 ? over : new("main", "companion", null, null, [], []);
        }, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, prompts.Count);
        Assert.Null(prompts[0].Problem);
        Assert.Equal("放不下", prompts[1].Problem);
        Assert.Equal(2, prompts[1].Previous!.Count);
        Assert.Single(selection.Parts!);
    }

    [Fact]
    public void PartMenuPreviewFollowsTheSetShownForEachPart()
    {
        var menu = new IasPartMenuViewModel(new("测试", new([new("Hips", "腰胯", 1, [0, 1], [], [new(5, "挂件", false, [1])])], 1, 1024), null, null));
        var redraws = 0;
        menu.PreviewChanged += (_, _) => redraws++;
        Assert.True(menu.Shows(("Hips", 0)));
        Assert.False(menu.Shows(("Hips", 1)));

        menu.AddCommand.Execute(null);
        menu.ToggleCommand.Execute(menu.Current.Presets[0].Chips[0]);
        Assert.True(menu.Shows(("Hips", 1)));
        Assert.True(menu.Current.Presets[0].IsShown);
        Assert.True(redraws >= 2);

        menu.ShowCommand.Execute(null);
        Assert.False(menu.Shows(("Hips", 1)));
        menu.ShowCommand.Execute(menu.Current.Presets[0]);
        menu.DeleteCommand.Execute(menu.Current.Presets[0]);
        Assert.True(menu.Current.ShowsDefault);
    }

    [Fact]
    public async Task PartMenuWithTwoOutfitsKeepsBothInEachPartAndRestoresThem()
    {
        var hips = new HD2SourceMigration.IasPackaging.IasPart("Hips", "腰胯", 1, [0, 1, 2], [2], [new(5, "挂件", true, [1])])
            { OutfitHidden = new Dictionary<int, int[]> { [7] = [0] } };
        var head = new HD2SourceMigration.IasPackaging.IasPart("Head", "头部", 0, [3], [], []);
        var request = new HD2SourceMigration.IasPackaging.IasPartMenuRequest([hips, head], 2, 1024)
            { Outfits = [new(null, "红"), new(7, "蓝")] };
        var menu = new IasPartMenuViewModel(new("测试", request, null, null));
        Assert.True(menu.Mixed);
        // 头部两套一样，只留默认那套。
        Assert.Single(menu.Parts[1].Groups, group => group.IsVisible);
        var blue = menu.Current.Groups[1];
        menu.AddCommand.Execute(blue);
        menu.ToggleCommand.Execute(blue.Presets[0].Chips[0]);
        Assert.Equal(["红·默认", "蓝·默认", "蓝·不穿戴"], menu.MenuRows.Select(row => row.Label));
        Assert.Equal(2 + 2 + 1, menu.Used);
        Assert.True(menu.Shows(("Hips", 2)));
        Assert.False(menu.Shows(("Hips", 0)));

        menu.MainCommand.Execute(menu.Outfits[1]);
        menu.ConfirmCommand.Execute(null);
        var saved = await menu.Result;
        Assert.Contains(saved, preset => preset is { Region: "Hips", Default: true, Outfit: 7 });
        var again = new IasPartMenuViewModel(new("测试", request, saved, null));
        Assert.True(again.Outfits[1].IsMain);
        Assert.True(again.Outfits.All(outfit => outfit.IsIncluded));
        Assert.Single(again.Current.Presets);

        again.ToggleOutfitCommand.Execute(again.Outfits[0]);
        again.ToggleOutfitCommand.Execute(again.Outfits[1]);
        Assert.Equal([false, true], again.Outfits.Select(outfit => outfit.IsIncluded));
    }

    [Fact]
    public async Task SavedPartMenuIsReusedWithoutAsking()
    {
        var selection = new IasModuleService.PreviewSelection { Parts = [new("Hips", null, [1])], KeepParts = true };
        await IasModuleService.PackageWithPartMenuAsync("测试", (_, _) => throw new InvalidOperationException("不该弹窗"),
            selection, async (menu, _) =>
            {
                Assert.Same(selection.Parts, await menu(new([], 0, 1024), default));
                return new("main", "companion", null, null, [], []);
            }, default);
    }

    [Fact]
    public async Task BoneCapacityRetryDoesNotRequireGeometryCounts()
    {
        var over = new IasPackagingResult(null, null, null, null, [], ["骨架容量不足"])
        {
            AdjustableVisibilityChoices = new Dictionary<int, string> { [1] = "饰品" },
            PreviewCapacity = System.Text.Json.JsonSerializer.SerializeToElement(new
                { domains = new[] { new { status = "exceeded", nodeLimit = 256 } } })
        };
        var selection = new IasModuleService.PreviewSelection();
        var result = await IasModuleService.PackageWithPreviewRetryAsync("测试", (prompt, _) =>
        {
            Assert.Equal("骨架容量不足", prompt.Reason);
            return Task.FromResult<string[]?>(["base"]);
        }, selected => Task.FromResult(selected is null ? over : new("main", "companion", null, null, [], [])),
            default, selection);
        Assert.True(result.IsSuccess);
        Assert.Empty(selection.Included!);
    }

    [Fact]
    public async Task PreviewRetryKeepsPreviousChoicesAndAllowsDefaultOnly()
    {
        var over = new IasPackagingResult(null, null, null, null, [], ["预览容量超限"])
            { AdjustableVisibilityChoices = new Dictionary<int, string> { [3] = "饰品", [9] = "饰品" } };
        var success = new IasPackagingResult("main", "companion", null, null, [], []);
        var attempts = new List<IReadOnlySet<int>?>();
        var result = await IasModuleService.PackageWithPreviewRetryAsync("测试", async (prompt, _) =>
        {
            var card = new IasOptionPromptViewModel(prompt, 1, 1);
            Assert.False(card.CanConfirm);
            var variants = card.Groups.Last().Options;
            Assert.Equal(attempts.Count == 1, variants[0].IsSelected);
            Assert.True(variants[1].IsSelected);
            variants[attempts.Count - 1].ToggleCommand.Execute(null);
            Assert.True(card.CanConfirm);
            card.ConfirmCommand.Execute(null);
            return await card.Result;
        }, selected =>
        {
            attempts.Add(selected);
            return Task.FromResult(selected is { Count: 0 } ? success : over);
        }, default);
        Assert.Same(success, result);
        Assert.Equal(3, attempts.Count);
        Assert.Null(attempts[0]);
        Assert.Equal(9, Assert.Single(attempts[1]!));
        Assert.Empty(attempts[2]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyChineseZipValidatesDecodedVpkNames(bool duplicate)
    {
        using var workspace = new IasDropWorkspace();
        var path = Path.Combine(scratch.FullName, "角色.zip");
        using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create,
            System.Text.CodePagesEncodingProvider.Instance.GetEncoding(936)))
        {
            zip.CreateEntry("主体/埃利.vpk");
            zip.CreateEntry(duplicate ? "主体/埃利.vpk" : "主体/尼克.vpk");
        }
        if (duplicate)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => workspace.InspectAsync(path, default));
            return;
        }
        var input = await workspace.InspectAsync(path, default);
        Assert.Equal(new[] { "埃利.vpk", "尼克.vpk" }, input.Vpks.Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void MatchedSwitchAndFirstNumberedLayersFollowTheModel()
    {
        var model = WriteModel("model", 3);
        var component = WriteVpk("hide", new VpkFileSpec("vmt", "materials/models/fixture", "surface", [],
            "VertexLitGeneric { $no_draw 1 }"u8.ToArray()));
        var basis = WriteVpk("基础材质", new VpkFileSpec("vtf", "materials/models/fixture", "surface", [], [1]));
        string Layer(string name) => WriteVpk(name, new VpkFileSpec("vmt", "materials/models/fixture", "basic", [],
            "VertexLitGeneric { $basetexture models/fixture/surface }"u8.ToArray()));
        var first = Layer("组件材质A1");
        var second = Layer("组件材质A2");
        var other = Layer("组件材质B1");
        Directory.CreateDirectory(Path.Combine(scratch.FullName, "可选项丨配色"));
        var color = WriteVpk(Path.Combine("可选项丨配色", "换色"),
            new VpkFileSpec("vtf", "materials/models/fixture", "surface", [], [2]));
        var plan = IasModuleService.PlanDroppedVpks([second, model, component, basis, other, first, color], []);
        Assert.Equal(new[] { basis, first, other, component }, Assert.Single(plan.Groups).MaterialVpkPaths);
    }

    [Fact]
    public void SharedMaterialPrefersSurvivorButStandaloneInfectedStillImports()
    {
        var survivor = WriteModel("survivor", 3);
        var infected = WriteModel("infected", 4, "models/infected");
        var basis = WriteVpk("textures", new VpkFileSpec("vtf", "materials/models/fixture", "surface", [], [1]));
        var together = IasModuleService.PlanDroppedVpks([infected, survivor, basis], []);
        Assert.Equal(survivor, Assert.Single(together.Groups).ModelVpkPath);
        var alone = IasModuleService.PlanDroppedVpks([infected, basis], []);
        Assert.Equal(infected, Assert.Single(alone.Groups).ModelVpkPath);
    }

    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("ias-vpk-tests-");

    [Fact]
    public async Task MaterialOnlyDropPromptsForAModelWithoutAttemptingConversion()
    {
        using var workspace = new IasDropWorkspace();
        var material = WriteVpk("textures", new VpkFileSpec("vmt", "materials/fixture", "surface", [], "VertexLitGeneric {}"u8.ToArray()));
        var input = await workspace.InspectAsync(material, default);
        var warnings = new List<string>();
        var plan = IasModuleService.PlanDroppedVpks(input.Vpks, warnings);

        Assert.Empty(plan.Groups);
        var result = await IasModuleService.AddDropConversionsAsync([], 0, warnings, plan.NoModelsMessage,
            (_, _) => throw new InvalidOperationException("不应转换单独的材质包"), default);
        Assert.False(result.Success);
        Assert.Contains("只有材质包，没有角色模型", result.Message);
        Assert.Contains("textures.vpk", Assert.Single(result.Warnings));
    }

    [Fact]
    public async Task ModelsFromSeparateDropItemsAreDeduplicatedAndShareTheirMaterialSource()
    {
        using var workspace = new IasDropWorkspace();
        var bill = WriteModel("bill", 3);
        var coach = WriteModel("coach", 3);
        var material = WriteVpk("textures",
            new("vmt", "materials/models/fixture", "surface", [], "VertexLitGeneric { $basetexture models/fixture/surface }"u8.ToArray()),
            new("vtf", "materials/models/fixture", "surface", [], [1]));
        var component = WriteVpk("hide",
            new VpkFileSpec("vmt", "materials/fixture", "surface", [], "VertexLitGeneric { $no_draw 1 }"u8.ToArray()));
        var inputs = await Task.WhenAll(new[] { coach, material, bill, component }.Select(path => workspace.InspectAsync(path, default)));
        var warnings = new List<string>();

        var plan = IasModuleService.PlanDroppedVpks(inputs.SelectMany(input => input.Vpks).ToArray(), warnings);

        var group = Assert.Single(plan.Groups);
        Assert.Equal(bill, group.ModelVpkPath);
        Assert.Equal(material, Assert.Single(group.MaterialVpkPaths));
        Assert.Contains(warnings, warning => warning.Contains("coach.vpk") && warning.Contains("同一个模型"));
        Assert.Contains(warnings, warning => warning.Contains("hide.vpk") && warning.Contains("$no_draw"));
    }

    [Theory]
    [InlineData(null, "other")]
    [InlineData("0", "first,other")]
    [InlineData("1", "second,other")]
    [InlineData("0,1", "first,second,other")]
    public async Task SameArchiveVersionSelectionDoesNotAffectSeparateDrop(string? selection, string expected)
    {
        IasModuleService.DropConversion Version(string name, string archive) =>
            new(Path.Combine(name, "player.vpk"), IasDropItemKind.L4d2Vpk, name, [], [])
            { VariantGroup = (archive, "PLAYER") };
        var seen = new List<string>();
        int prompts = 0;
        var result = await IasModuleService.AddDropConversionsAsync(
            [Version("first", "one.zip"), Version("second", "one.zip"), Version("other", "two.zip")],
            0, [], null, (model, _) =>
            {
                seen.Add(model.Name!);
                return Task.FromResult<IReadOnlyList<string>>([]);
            }, default, (prompt, _) =>
            {
                prompts++;
                Assert.Equal(new[] { "first", "second" }, prompt.Options.Select(o => o.Name));
                Assert.Empty(prompt.Preselected);
                return Task.FromResult(selection?.Split(','));
            });
        Assert.True(result.Success, result.Message);
        Assert.Equal(1, prompts);
        Assert.Equal(expected.Split(','), seen);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedFirstModelDoesNotStopTheNextGroup(bool secondSucceeds)
    {
        var first = WriteModel("first", 3);
        var second = WriteModel("second", 4);
        var warnings = new List<string>();
        var plan = IasModuleService.PlanDroppedVpks([second, first], warnings);
        var groups = plan.Groups.Select(group => new IasModuleService.DropConversion(group.ModelVpkPath,
            IasDropItemKind.L4d2Vpk, group.DisplayName, [], group.MaterialVpkPaths)).ToArray();
        var visited = new List<string>();

        var result = await IasModuleService.AddDropConversionsAsync(groups, 0, warnings, plan.NoModelsMessage,
            (group, _) =>
            {
                visited.Add(group.Path);
                return group.Path == second && secondSucceeds
                    ? Task.FromResult<IReadOnlyList<string>>(["第二组已写入"])
                    : Task.FromException<IReadOnlyList<string>>(new InvalidDataException("合成失败"));
            }, default);

        Assert.Equal(new[] { first, second }, visited);
        Assert.Equal(secondSucceeds, result.Success);
        Assert.Contains(result.Warnings, warning => warning.Contains("first.vpk") && warning.Contains("合成失败"));
        if (secondSucceeds)
            Assert.Contains("第二组已写入", result.Warnings);
        else
        {
            Assert.Contains("first.vpk", result.Message);
            Assert.Contains(result.Warnings, warning => warning.Contains("second.vpk") && warning.Contains("合成失败"));
        }
    }

    [Fact]
    public async Task LibraryInputIncludesOnlyTheCharacterItsMaterialAndVolumes()
    {
        var model = WriteModel("bill", 3);
        var material = WriteVpk("textures",
            new("vmt", "materials/models/fixture", "surface", [], "VertexLitGeneric { $basetexture models/fixture/surface }"u8.ToArray()),
            new("vtf", "materials/models/fixture", "surface", [], [1]));
        var volume = Path.Combine(scratch.FullName, "bill_000.vpk");
        File.WriteAllBytes(volume, [1]);
        File.WriteAllText(Path.Combine(scratch.FullName, "0123456789abcdef.patch_0"), "patch");
        var facts = await IasLibraryCandidateReader.InspectAsync(scratch.FullName, default);
        Assert.Null(facts.Error);
        Assert.Equal([model, material], facts.SourceVpks);
        Assert.Equal([model, volume, material], facts.Input.Files);
        File.Delete(volume);
        var changed = await IasLibraryCandidateReader.InspectAsync(scratch.FullName, default);
        Assert.Throws<InvalidOperationException>(() => facts.Input.Verify(changed));
        File.Delete(model);
        var onlyMaterial = await IasLibraryCandidateReader.InspectAsync(scratch.FullName, default);
        Assert.Contains("材质", onlyMaterial.Error);
        File.WriteAllText(Path.Combine(scratch.FullName, "vpk2patch.json"),
            """{"patches":[{"kind":"model","name":"bill.vpk"}]}""");
        var missing = await IasLibraryCandidateReader.InspectAsync(scratch.FullName, default);
        Assert.True(missing.Input.MissingOriginal);
        Assert.EndsWith(".patch_0", Assert.Single(missing.Files));
    }

    internal string WriteModel(string name, int vertexCount, string folder = "models/survivors")
    {
        var bones = new List<BoneSpec>();
        int Add(string part, int parent, float x, float z)
        {
            bones.Add(new("ValveBiped.Bip01_" + part, parent, [1, 0, 0, -x, 0, 1, 0, 0, 0, 0, 1, -z]));
            return bones.Count - 1;
        }

        int pelvis = Add("Pelvis", -1, 0, 6);
        int spine = Add("Spine", pelvis, 0, 7);
        Add("Head1", spine, 0, 10);
        foreach (var side in new[] { 1, -1 })
        {
            var prefix = side == 1 ? "L_" : "R_";
            int clavicle = Add(prefix + "Clavicle", spine, side, 9);
            int arm = Add(prefix + "UpperArm", clavicle, 2 * side, 9);
            int elbow = Add(prefix + "Forearm", arm, 4 * side, 9);
            Add(prefix + "Hand", elbow, 6 * side, 9);
            int thigh = Add(prefix + "Thigh", pelvis, side, 6);
            int knee = Add(prefix + "Calf", thigh, side, 3);
            Add(prefix + "Foot", knee, side, 0);
        }

        vertexCount = (bones.Count + vertexCount) * 3;
        var vertices = Enumerable.Range(0, vertexCount).Select(i =>
            new VertexSpec([1, 0, 0], [(byte)(i / 3 % bones.Count), 0, 0], new(i % 3 == 1 ? 1 : 0, 0, i % 3 == 2 ? 1 : 0),
                new(0, 1, 0), 0, 0)).ToArray();
        var indices = Enumerable.Range(0, vertexCount).Select(i => (ushort)i).ToArray();
        var mdl = BuildMdl(name, 49, [.. bones],
            [new BodyPartSpec("body", [new ModelSpec(name, vertexCount, 0, [new MeshSpec(0, vertexCount, 0)])])],
            ["models/fixture/surface"]);
        var vvd = BuildVvd(vertices);
        var vtx = BuildVtx(7, 25, [BodyPart(SingleMesh(Group(indices, indices)))]);
        return WriteVpk(name, new("mdl", folder, name, [], mdl), new("vvd", folder, name, [], vvd),
            new("vtx", folder, name + ".dx90", [], vtx));
    }

    private string WriteVpk(string name, params VpkFileSpec[] files)
    {
        var path = Path.Combine(scratch.FullName, name + ".vpk");
        File.WriteAllBytes(path, BuildVpk(1, 18, files));
        return path;
    }

    public void Dispose() => scratch.Delete(recursive: true);
}
