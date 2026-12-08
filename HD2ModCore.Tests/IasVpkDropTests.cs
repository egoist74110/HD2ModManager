using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using Xunit;
using static HD2SourceModel.Tests.SourceFormatFixtures;

namespace HD2ModCore.Tests;

public sealed class IasVpkDropTests : IDisposable
{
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

    private string WriteModel(string name, int vertexCount)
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
        return WriteVpk(name, new("mdl", "models/survivors", name, [], mdl), new("vvd", "models/survivors", name, [], vvd),
            new("vtx", "models/survivors", name + ".dx90", [], vtx));
    }

    private string WriteVpk(string name, params VpkFileSpec[] files)
    {
        var path = Path.Combine(scratch.FullName, name + ".vpk");
        File.WriteAllBytes(path, BuildVpk(1, 18, files));
        return path;
    }

    public void Dispose() => scratch.Delete(recursive: true);
}
