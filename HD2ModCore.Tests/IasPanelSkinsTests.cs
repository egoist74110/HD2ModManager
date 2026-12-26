using HD2ModCore.Ias;

namespace HD2ModCore.Tests;

public sealed class IasPanelSkinsTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    private string Skin(string id, string colors = """{"accent":"#ABCDEF44"}""")
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        File.WriteAllText(Path.Combine(folder, "skin.json"), $$"""
            {"id":"{{id}}","name":"夜航","colors":{{colors}}}
            """);
        return folder;
    }

    [Fact]
    public void ImportCopiesOnlyOfficialFilesAndMoveOutPreservesOriginal()
    {
        var source = Skin("night");
        File.WriteAllText(Path.Combine(source, "unexpected.lua"), "ignored");
        var imported = IasPanelSkins.Import(root, source);
        Assert.Equal("#ABCDEF44", Assert.Single(IasPanelSkins.ReadAll(root)).Colors["accent"]);
        var directory = Path.GetDirectoryName(imported.ManifestPath)!;
        Assert.Single(Directory.GetFiles(directory));
        Assert.Throws<IOException>(() => IasPanelSkins.Import(root, Skin("NIGHT")));
        Assert.Throws<InvalidOperationException>(() => IasPanelSkins.MoveOut(root, source));
        var moved = IasPanelSkins.MoveOut(root, directory);
        Assert.Empty(IasPanelSkins.ReadAll(root));
        Assert.Equal("night", IasPanelSkins.Import(root, moved).Id);
        Assert.True(File.Exists(Path.Combine(moved, "skin.json")));
    }

    [Theory]
    [InlineData("../out")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("CON.ext")]
    [InlineData("default")]
    [InlineData("Ocean")]
    [InlineData("night.")]
    public void RejectsUnsafeOrReservedIds(string id)
    {
        Assert.Throws<InvalidDataException>(() => IasPanelSkins.Import(root, Skin(id)));
        Assert.Empty(IasPanelSkins.ReadAll(root));
    }

    [Theory]
    [InlineData("""{"panel":"#000000"}""")]
    [InlineData("""{"accent":"#1020"}""")]
    public void RejectsInvalidColorsBeforeCopy(string colors) =>
        Assert.Throws<InvalidDataException>(() => IasPanelSkins.Import(root, Skin("night", colors)));

    [Fact]
    public void RejectsMultipleBackgrounds()
    {
        var folder = Skin("night");
        File.WriteAllText(Path.Combine(folder, "background.mp4"), "invalid");
        File.WriteAllText(Path.Combine(folder, "background.png"), "invalid");
        Assert.Throws<InvalidDataException>(() => IasPanelSkins.Import(root, folder));
    }

    private const string Original = "panelKey=f4\r\nviewKey=f9\r\nsquadKey=f10\r\npanelSkin=ocean\r\n" +
        "deathLimit=5\r\npanelLayout=100-50-120\r\n@random.id=角色=甲\r\n@morph.a=0.2\r\nother=原值\n";
    private string Config => Path.Combine(root, "IAS_Patch_Appearance.cfg");

    [Fact]
    public void SavesKnownFieldsPreservesUnknownBytesAndRestoresBackup()
    {
        File.WriteAllText(Config, Original);
        var settings = new IasAppearanceSettings(root, () => false);
        Assert.Equal("角色=甲", settings.Pool["id"]);
        settings.Save(new Dictionary<string, string> { ["panelSkin"] = "default", ["deathLimit"] = "30" },
            new HashSet<string> { "id" });
        Assert.Equal(Original.Replace("ocean", "default").Replace("Limit=5", "Limit=30")
            .Replace("@random.id=角色=甲\r\n", ""), File.ReadAllText(Config));
        Assert.Equal(Original, File.ReadAllText(settings.LastBackup!));
        settings.Undo();
        Assert.Equal(Original, File.ReadAllText(Config));
    }

    [Theory]
    [InlineData("panelKey", "f9")]
    [InlineData("squadKey", "f13")]
    [InlineData("deathLimit", "31")]
    [InlineData("panelLayout", "90-1-10001")]
    [InlineData("randomEnabled", "1")]
    [InlineData("other", "1")]
    [InlineData("panelSkin", "a\nother=1")]
    public void RejectsConflictsInvalidRangesAndUnsupportedKeys(string key, string value)
    {
        File.WriteAllText(Config, Original);
        var settings = new IasAppearanceSettings(root, () => false);
        Assert.Throws<InvalidDataException>(() => settings.Save(new Dictionary<string, string> { [key] = value }));
        Assert.Equal(Original, File.ReadAllText(Config));
    }

    [Fact]
    public void RejectsModifiedBackupAndKeepsCurrentSettings()
    {
        File.WriteAllText(Config, Original);
        var settings = new IasAppearanceSettings(root, () => false);
        settings.Save(new Dictionary<string, string> { ["deathLimit"] = "6" });
        File.AppendAllText(settings.LastBackup!, "changed=1");
        Assert.Throws<IOException>(() => settings.Undo());
        Assert.Equal(Original.Replace("Limit=5", "Limit=6"), File.ReadAllText(Config));
    }

    [Fact]
    public void RejectsRunningGameConcurrentChangesAndAmbiguousLocations()
    {
        File.WriteAllText(Config, Original);
        bool running = true;
        var settings = new IasAppearanceSettings(root, () => running);
        var updates = new Dictionary<string, string> { ["deathLimit"] = "1" };
        Assert.Throws<IOException>(() => settings.Save(updates));
        running = false;
        File.AppendAllText(Config, "external=1");
        Assert.Throws<IOException>(() => settings.Save(updates));
        Directory.CreateDirectory(Path.Combine(root, "bin"));
        File.WriteAllText(Path.Combine(root, "bin", Path.GetFileName(Config)), Original);
        Assert.Throws<InvalidDataException>(() => new IasAppearanceSettings(root, () => false));
        Assert.Equal(Original + "external=1", File.ReadAllText(Config));
    }
}
