using System.Text.Json;
using System.Text.RegularExpressions;

namespace HD2ModCore.Ias;

public sealed record IasPanelSkin(string Id, string Name, string ManifestPath, string? BackgroundPath,
    IReadOnlyDictionary<string, string> Colors);

public static class IasPanelSkins
{
    public static string Folder(string installRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installRoot);
        var folder = Path.GetFullPath(Path.Combine(installRoot, "ManagerData", "PanelSkins"));
        EnsureLocalPath(folder);
        return folder;
    }

    internal static void EnsureLocalPath(string path)
    {
        for (var item = Path.GetFullPath(path); item != null; item = Path.GetDirectoryName(item))
            IasPaths.RejectLink(item);
    }

    public static IReadOnlyList<IasPanelSkin> ReadAll(string installRoot)
    {
        var folder = Folder(installRoot);
        if (!Directory.Exists(folder)) return [];
        var skins = new List<IasPanelSkin>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
        {
            EnsureLocalPath(dir);
            if (!File.Exists(Path.Combine(dir, "skin.json"))) continue;
            IasPanelSkin skin;
            try { skin = Read(dir); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException or EndOfStreamException)
            {
                throw new InvalidDataException($"皮肤目录 {Path.GetFileName(dir)} 无效，可移出后重试。{ex.Message}", ex);
            }
            if (!ids.Add(skin.Id)) throw new InvalidDataException($"皮肤 ID 重复：{skin.Id}");
            skins.Add(skin);
        }
        return skins;
    }

    public static IasPanelSkin Import(string installRoot, string source)
    {
        var skin = Read(source);
        var folder = Folder(installRoot);
        var destination = Path.Combine(folder, skin.Id);
        if (ReadAll(installRoot).Any(s => string.Equals(s.Id, skin.Id, StringComparison.OrdinalIgnoreCase)) ||
            Directory.Exists(destination) || File.Exists(destination))
            throw new IOException($"已有同名文件夹或皮肤 {skin.Id}，未覆盖。");

        Directory.CreateDirectory(folder);
        // Stage outside PanelSkins so an interrupted copy cannot enter the official export.
        var staging = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(folder)!, ".import-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            File.Copy(skin.ManifestPath, Path.Combine(staging, "skin.json"));
            if (skin.BackgroundPath is { } file) File.Copy(file, Path.Combine(staging, Path.GetFileName(file)));
            var copy = Read(staging);
            if (copy.Id != skin.Id) throw new IOException("源皮肤在导入时发生变化，请重试。");
            Directory.Move(staging, destination);
            return copy with
            {
                ManifestPath = Path.Combine(destination, "skin.json"),
                BackgroundPath = copy.BackgroundPath == null ? null : Path.Combine(destination, Path.GetFileName(copy.BackgroundPath))
            };
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
        }
    }

    public static string MoveOut(string installRoot, string directory)
    {
        var folder = Folder(installRoot);
        var source = Directory.EnumerateDirectories(folder).Single(d => d == directory);
        EnsureLocalPath(source);
        if (!File.Exists(Path.Combine(source, "skin.json"))) throw new InvalidDataException("所选目录没有 skin.json。");
        var target = Path.Combine(Path.GetDirectoryName(folder)!, "PanelSkins-Disabled", Path.GetFileName(source));
        EnsureLocalPath(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(source, target);
        return target;
    }

    public static IasPanelSkin Read(string directory)
    {
        var manifest = Path.Combine(directory, "skin.json");
        var png = Path.Combine(directory, "background.png");
        EnsureLocalPath(manifest);
        var files = Directory.EnumerateFiles(directory)
            .Where(f => Path.GetFileName(f).ToLowerInvariant() is "background.png" or "background.mp4" or
                "background.m4v" or "background.mov" or "background.wmv" or "background.mp3").ToArray();
        if (files.Length > 1) throw new InvalidDataException("只能提供一种背景文件。");
        var background = files.FirstOrDefault();
        var isPng = string.Equals(background, png, StringComparison.OrdinalIgnoreCase);
        if (background != null)
        {
            EnsureLocalPath(background);
            var ext = Path.GetExtension(background).ToLowerInvariant();
            if (ext == ".mp3") throw new InvalidDataException("音频不能用作面板背景。");
            using var media = File.OpenRead(background);
            Span<byte> header = stackalloc byte[8];
            media.ReadExactly(header);
            if (isPng && !header.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                ext == ".mp4" && !header[4..].SequenceEqual("ftyp"u8)) throw new InvalidDataException("请提供有效的 PNG 或 MP4 背景。");
        }

        using var stream = File.OpenRead(manifest);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            root.EnumerateObject().GroupBy(property => property.Name).Any(group => group.Count() > 1))
            throw new InvalidDataException("skin.json 必须是无重复字段的 JSON 对象。");
        string Field(string key) => root.TryGetProperty(key, out var field) ? field.GetString() ?? "" : "";
        var id = Field("id");
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9_.-]+\z") || id.EndsWith('.') ||
            Regex.IsMatch(id, @"\A(default|ocean)\z|\A(con|prn|aux|nul|com\d|lpt\d)(\.|\z)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            throw new InvalidDataException($"皮肤 ID 无效或已保留：{id}");
        var name = Field("name");
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            !root.TryGetProperty("colors", out var palette) || palette.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{id} 需要显示名称和 colors 对象。");
        if (root.TryGetProperty("accentEdge", out _) && Field("accentEdge") is not ("top" or "bottom" or "none" or "left"))
            throw new InvalidDataException($"{id} 的强调线位置无效。");
        var colors = new Dictionary<string, string>();
        foreach (var color in palette.EnumerateObject())
        {
            if (color.Name is not ("background" or "accent" or "button" or "hover" or "text" or "muted"
                or "selectedText" or "selected" or "divider" or "surface" or "imageTint"))
                throw new InvalidDataException($"{id} 包含无法识别的颜色字段 {color.Name}。");
            if (color.Value.GetString() is not { } hex || !Regex.IsMatch(hex, @"\A#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?\z") ||
                !colors.TryAdd(color.Name, hex))
                throw new InvalidDataException($"{id} 的颜色 {color.Name} 无效或重复。");
        }
        if (root.TryGetProperty("backgroundMotion", out var motion) &&
            (!isPng || !motion.TryGetProperty("type", out var type) || type.GetString() != "scroll" ||
             !motion.TryGetProperty("direction", out var direction) ||
             direction.GetString() is not ("up" or "down" or "left" or "right" or "up-left" or "up-right" or "down-left" or "down-right") ||
             motion.TryGetProperty("seconds", out var seconds) && (!seconds.TryGetDouble(out var time) || !double.IsFinite(time) || time <= 0) ||
             motion.TryGetProperty("frames", out var frames) && (!frames.TryGetInt32(out var count) || count is < 2 or > 192)))
            throw new InvalidDataException($"{id} 的滚动背景参数无效。");
        return new(id, name, manifest, background, colors);
    }
}
