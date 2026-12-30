using System.IO.Compression;
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2ModManager.ViewModels;
using HD2SourceMigration.IasPackaging;
using Xunit;

namespace HD2ModCore.Tests;

/// <summary>角色源模型（GMod / PMX / GLB / FBX / VRM / Unity 包 / VRChat）作为 IAS 拖入与「从库里选」的输入。</summary>
public sealed class IasSourceModelDropTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ias-source-drop-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private string WriteFile(string name, string content = "x")
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Zip(string name, params string[] entries)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var stream = zip.CreateEntry(entry).Open();
            stream.WriteByte(1);
        }
        return path;
    }

    [Theory]
    [InlineData("b.vrm", false)]
    [InlineData(null, true)]
    public async Task AvatarPackageWithTwoCharactersAsksOnceAndPassesTheChoiceOn(string? pick, bool skipped)
    {
        var path = Zip("avatar.zip", "model/a.vrm", "model/b.vrm");
        var prompts = new List<IasOptionPrompt>();
        string? stem = null;

        await IasModuleService.AddDropConversionsAsync(
            [new IasModuleService.DropConversion(path, IasDropItemKind.SourceModel, "avatar", [], [])], 0, [], null,
            (conversion, _) =>
            {
                stem = conversion.ModelStem;
                return Task.FromResult<IReadOnlyList<string>>([]);
            },
            CancellationToken.None, (prompt, _) =>
            {
                prompts.Add(prompt);
                return Task.FromResult<string[]?>(pick is null ? null : ["model/" + pick]);
            }).ContinueWith(task => Assert.Equal(skipped, task.IsCanceled), TaskScheduler.Default);

        var shown = Assert.Single(prompts);
        Assert.True(shown.SingleChoice);
        Assert.Equal(["a", "b"], shown.Options.Select(option => option.Name));
        Assert.Equal(pick is null ? null : "model/" + pick, stem);
    }

    [Theory]
    [InlineData("a.gma")]
    [InlineData("a.glb")]
    [InlineData("a.fbx")]
    [InlineData("a.vrm")]
    [InlineData("a.unitypackage")]
    [InlineData("a.pmx.zip")]
    public void SourceModelFilesAreClassifiedAndAcceptedWhileHovering(string name)
    {
        var path = name.EndsWith(".zip", StringComparison.Ordinal) ? Zip(name, "model/a.pmx") : WriteFile(name);

        Assert.True(IasPackageDetector.MayAccept(path));
        Assert.Equal(IasInputKind.SourceModel, IasPackageDetector.Classify(path));
    }

    [Theory]
    [InlineData("model/a.pmx", "PMX")]
    [InlineData("Assets/avatar.fbx", "VRChat")]
    public void ZipWithAPmxOrAvatarModelIsASourceNotAGenericArchive(string entry, string format)
    {
        var path = Zip("character.zip", entry, "tex/a.png");

        Assert.True(IasPackageDetector.MayAccept(path));
        Assert.Equal(IasInputKind.SourceModel, IasPackageDetector.Classify(path));
        Assert.Equal(format, IasPackageDetector.DescribeSourceFormat(path));
    }

    [Fact]
    public void GenericZipsAndVpkKeepTheirKinds()
    {
        Assert.Equal(IasInputKind.Unsupported, IasPackageDetector.Classify(Zip("readme.zip", "readme.txt")));
        Assert.Equal(IasInputKind.Archive, IasPackageDetector.Classify(Zip("outer.zip", "inner/pack.zip")));
        var vpk = WriteFile("model.vpk");
        Assert.Equal(IasInputKind.L4d2Vpk, IasPackageDetector.Classify(vpk));
        Assert.False(IasPackageDetector.IsSourceModel(vpk));
    }

    [Fact]
    public void DirectoryOfSourcesIsClassifiedByItsNames()
    {
        WriteFile("dir/a.gma");
        Assert.Equal(IasInputKind.SourceModel, IasPackageDetector.Classify(Path.Combine(_root, "dir")));
        WriteFile("dir2/a.vpk");
        WriteFile("dir2/b.gma");
        Assert.Equal(IasInputKind.L4d2Vpk, IasPackageDetector.Classify(Path.Combine(_root, "dir2")));
    }

    [Theory]
    [InlineData("a.vpk", "求生 VPK")]
    [InlineData("a.gma", "GMod")]
    [InlineData("a.pmx.zip", "PMX")]
    [InlineData("a.GLB", "GLB")]
    [InlineData("a.fbx", "FBX")]
    [InlineData("a.vrm", "VRM")]
    [InlineData("a.unitypackage", "Unity 包")]
    public void FormatLabelsMatchTheLibraryCards(string name, string label) =>
        Assert.Equal(label, IasPackageDetector.DescribeSourceFormat(name));

    [Theory]
    [InlineData("洛天依.pmx.zip", "洛天依")]
    [InlineData("miku.gma", "miku")]
    [InlineData("a.b.glb", "a.b")]
    public void DisplayNameStripsTheFormatExtension(string name, string expected) =>
        Assert.Equal(expected, IasPackageDetector.SourceDisplayName(name));

    [Fact]
    public async Task WorkspaceKeepsAPmxZipWholeInsteadOfUnpackingIt()
    {
        var pmx = Zip("luo.pmx.zip", "luo/model.pmx");
        using var workspace = new IasDropWorkspace();

        var input = await workspace.InspectAsync(pmx, default);

        Assert.Equal([pmx], input.Sources);
        Assert.Empty(input.Main);
        Assert.Empty(input.Vpks);
    }

    [Fact]
    public async Task WorkspaceCollectsEverySourceFromAnUnpackedArchiveWithoutVpkGrouping()
    {
        var inner = Zip("inner/avatar.zip", "Assets/avatar.fbx");
        var bundle = Path.Combine(_root, "bundle.zip");
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(inner, "chars/avatar.zip");
            using (var stream = zip.CreateEntry("chars/miku.gma").Open()) stream.WriteByte(1);
            using (var stream = zip.CreateEntry("chars/a.glb").Open()) stream.WriteByte(1);
            using (var stream = zip.CreateEntry("chars/other.vpk").Open()) stream.WriteByte(1);
        }
        using var workspace = new IasDropWorkspace();

        var input = await workspace.InspectAsync(bundle, default);

        Assert.Equal(["a.glb", "avatar.zip", "miku.gma"], input.Sources.Select(path => Path.GetFileName(path)!).Order().ToArray());
        Assert.Equal("other.vpk", Path.GetFileName(Assert.Single(input.Vpks)));
        Assert.All(input.Sources, path => Assert.True(File.Exists(path)));
    }

    [Fact]
    public async Task LooseGmodDoesNotResolveARegistrationUsingAssetsFromAnotherAddon()
    {
        WriteFile("add-ons/one/lua/autorun/player.lua", "player_manager.AddValidModel('Player', 'models/player.mdl')");
        WriteFile("add-ons/one/models/player.mdl");
        WriteFile("add-ons/two/models/player.vvd");
        WriteFile("add-ons/two/models/player.dx90.vtx");
        using var workspace = new IasDropWorkspace();

        var input = await workspace.InspectAsync(Path.Combine(_root, "add-ons"), default);

        Assert.Empty(input.Sources);
    }

    [Fact]
    public async Task LibraryModWithGModOrPmxSourcesIsASourceCandidateWithItsFormatLabel()
    {
        var gmod = Path.GetDirectoryName(WriteFile("lib/gmod-mod/miku.gma"))!;
        var pmx = Path.GetDirectoryName(Zip("lib/pmx-mod/luo.pmx.zip", "luo.pmx"))!;
        var vpk = Path.GetDirectoryName(WriteFile("lib/vpk-mod/model.vpk"))!;

        var gmodFacts = await IasLibraryCandidateReader.InspectAsync(gmod, default);
        var pmxFacts = await IasLibraryCandidateReader.InspectAsync(pmx, default);
        var vpkFacts = await IasLibraryCandidateReader.InspectAsync(vpk, default);

        Assert.Equal(IasLibrarySource.SourceModel, gmodFacts.Source);
        Assert.Equal("GMod", gmodFacts.SourceFormat);
        Assert.Equal([Path.Combine(gmod, "miku.gma")], gmodFacts.SourcePackages);
        Assert.Equal("PMX", pmxFacts.SourceFormat);
        Assert.Equal(IasLibrarySource.L4d2Vpk, vpkFacts.Source);
        Assert.Null(vpkFacts.SourceFormat);
        Assert.Null(IasLibraryCandidateReader.UnavailableReason(gmodFacts));

        var card = new IasLibraryCandidate("g", "米库", null, "") { Source = gmodFacts.Source, SourceFormat = gmodFacts.SourceFormat };
        Assert.Equal("GMod", card.SourceText);
        Assert.Equal("源模型", (card with { SourceFormat = null }).SourceText);
    }

    [Fact]
    public void SourceModelsAppearUnderTheRenamedSourceTab()
    {
        var model = new IasLibraryPickerViewModel();
        model.SetCandidates(
        [
            new("a", "米库", null, "") { Source = IasLibrarySource.SourceModel, SourceFormat = "GMod" },
            new("b", "泳装", null, "求生 VPK") { Source = IasLibrarySource.L4d2Vpk },
            new("c", "护甲", null, "普通 Mod"),
        ]);

        model.Filter = IasLibraryFilter.Vpk;

        var shown = model.CurrentItems.Concat(model.OtherItems).ToArray();
        Assert.Equal(2, shown.Length);
        Assert.Contains(shown, item => item.Name == "泳装");
        Assert.Equal("GMod", shown.Single(item => item.Name == "米库").SourceText);
        Assert.Contains("Content=\"{l:T 源模型}\"", File.ReadAllText(FindRepoFile("HD2ModManager/Views/IasLibraryPickerDialog.xaml")));
    }

    [Theory]
    [InlineData(IasDropItemKind.L4d2Vpk, "model.VPK", true)]
    [InlineData(IasDropItemKind.SourceModel, "model.pmx", false)]
    [InlineData(IasDropItemKind.SourceModel, "addon.gma", false)]
    [InlineData(IasDropItemKind.L4d2Vpk, "addon.zip", false)]
    public void SourcePackagingKeepsSlotAllocationAcrossPreviewRetries(IasDropItemKind kind, string input, bool reuse)
    {
        var options = new IasPackagingOptions("out", "data") { MaterialVpkPaths = ["textures.vpk"] };
        var initial = IasModuleService.SourceOptions(options, kind, input, null);
        var selected = new HashSet<int> { 12, 19 };
        var retry = IasModuleService.SourceOptions(options, kind, input, selected);
        Assert.Equal(reuse, initial.UseSpareEyeSlot);
        Assert.Equal(reuse, initial.UseSpareWingSlot);
        Assert.Equal(initial with { IncludedVisibilityChoices = selected }, retry);
        Assert.Same(options.MaterialVpkPaths, retry.MaterialVpkPaths);
    }

    [Fact]
    public void SourceModelsShareTheVpkTargetAllocationInBothModes()
    {
        Assert.True(IasModuleService.UsesVpkTargets(IasDropItemKind.SourceModel));
        Assert.True(IasModuleService.UsesVpkTargets(IasDropItemKind.L4d2Vpk));
        Assert.False(IasModuleService.UsesVpkTargets(IasDropItemKind.PatchMod));
    }

    [Theory]
    [InlineData("无法从原装备匹配模型骨骼，请选择配套 IAS 骨骼包", true)]
    [InlineData("使用私有部件编号的模型请选择配套 IAS 骨骼包", true)]
    [InlineData("模型含重名的标准骨骼，需要配套 IAS 骨骼包", true)]
    [InlineData("转换失败：（model_profile.py 第 166 行）", false)]
    public void OnlyTheRigPackRejectionsTriggerTheCompanionFallback(string message, bool expected) =>
        Assert.Equal(expected, IasModuleService.NeedsCompanion(message));

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, relative))) dir = Path.GetDirectoryName(dir);
        return Path.Combine(dir ?? throw new FileNotFoundException(relative), relative);
    }
}
