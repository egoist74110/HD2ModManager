using System.Text;
using System.Text.RegularExpressions;
using HD2ModCore.Localization;

namespace HD2ModCore.Ias;

/// <summary>Only edit fields already written by the game's IAS appearance module.</summary>
public sealed class IasAppearanceSettings
{
    private const string FileName = "IAS_Patch_Appearance.cfg";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string gameRoot;
    private readonly string path;
    private string original;
    private string? previous;
    private readonly Func<bool> isRunning;

    public IReadOnlyDictionary<string, string> Values { get; private set; }
    public IReadOnlyDictionary<string, string> Pool { get; private set; }
    public string? LastBackup { get; private set; }

    public IasAppearanceSettings(string gameRoot, Func<bool> isRunning)
    {
        this.gameRoot = gameRoot;
        this.isRunning = isRunning;
        path = Locate(gameRoot);
        original = Utf8.GetString(File.ReadAllBytes(path));
        (Values, Pool) = Parse(original);
    }

    private static string Locate(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        var matches = new[] { Path.Combine(root, FileName), Path.Combine(root, "bin", FileName) }
            .Where(File.Exists).ToArray();
        if (matches.Length != 1) throw new InvalidDataException(matches.Length == 0
            ? L.T("未找到 IAS 设置。请在游戏中打开 F4 面板并保存一次设置，再退出游戏。")
            : L.T("游戏根目录和 bin 都有 IAS 设置，无法确认生效文件。请在游戏内修改。"));
        var file = matches[0];
        IasPanelSkins.EnsureLocalPath(file);
        if (File.Exists(file + ".bak") || File.Exists(file + ".new"))
            throw new IOException("IAS 正在保存或上次保存未完成，请先在游戏中确认配置。");
        return file;
    }

    private static bool Known(string key) => key is "panelSkin" or "panelKey" or "viewKey" or "squadKey"
        or "panelCameraLock" or "panelLayout" or "deathHold" or "deathCleanup" or "deathLimit"
        or "randomEnabled" or "randomMission" or "randomRespawn" or "squadPhysics" or "squadSimple" or "squadHz";

    private static bool Valid(string key, string value) => key switch
    {
        "panelKey" or "viewKey" or "squadKey" => Regex.IsMatch(value, @"\Af([1-9]|1[012])\z"),
        "panelSkin" => Regex.IsMatch(value, @"\A[a-zA-Z0-9_.-]+\z"),
        "panelLayout" => Regex.IsMatch(value, @"\A(70|80|90|1[0-5]0)(-(10000|[0-9]{1,4})-(10000|[0-9]{1,4}))?\z"),
        "deathLimit" => Regex.IsMatch(value, @"\A([1-9]|[12][0-9]|30)\z"),
        "squadHz" => value is "0" or "15" or "30" or "60",
        _ => value is "0" or "1"
    };

    private static (Dictionary<string, string>, Dictionary<string, string>) Parse(string text)
    {
        var values = new Dictionary<string, string>();
        var pool = new Dictionary<string, string>();
        foreach (var line in text.Split('\n'))
        {
            var equal = line.IndexOf('=');
            if (equal <= 0) continue;
            var key = line[..equal];
            var value = line[(equal + 1)..].TrimEnd('\r');
            if (key.StartsWith("@random.", StringComparison.Ordinal) && key.Length > 8)
            {
                if (!pool.TryAdd(key[8..], value)) throw new InvalidDataException("随机池有重复角色，请在游戏中检查。");
            }
            if (Known(key) && (!Valid(key, value) || !values.TryAdd(key, value)))
                throw new InvalidDataException($"IAS 设置 {key} 重复或格式未知，请在游戏中检查。");
        }
        if (!values.ContainsKey("panelKey") || !values.ContainsKey("viewKey") || !values.ContainsKey("squadKey"))
            throw new InvalidDataException("无法确认 IAS 快捷键格式，请在游戏中设置。");
        if (new[] { values["panelKey"], values["viewKey"], values["squadKey"] }.Distinct().Count() != 3)
            throw new InvalidDataException("面板、第一人称和队友幻化的快捷键不能相同。");
        return (values, pool);
    }

    public void Save(IReadOnlyDictionary<string, string> updates, IReadOnlySet<string>? removed = null)
    {
        foreach (var (key, value) in updates)
            if (!Values.ContainsKey(key) || !Valid(key, value)) throw new InvalidDataException($"不支持的设置或值：{key}");
        var lines = new List<string>();
        foreach (var line in original.Split('\n'))
        {
            var equal = line.IndexOf('=');
            var key = equal > 0 ? line[..equal] : "";
            if (key.StartsWith("@random.", StringComparison.Ordinal) && removed?.Contains(key[8..]) == true) continue;
            lines.Add(updates.TryGetValue(key, out var value) ? key + "=" + value + (line.EndsWith('\r') ? "\r" : "") : line);
        }
        Replace(string.Join('\n', lines));
    }

    public void Undo()
    {
        if (LastBackup is not { } backup) throw new InvalidOperationException("当前没有可恢复的备份。");
        IasPanelSkins.EnsureLocalPath(backup);
        if (previous == null || !File.ReadAllBytes(backup).AsSpan().SequenceEqual(Utf8.GetBytes(previous)))
            throw new IOException("备份内容已改变，无法安全恢复。");
        Replace(previous);
    }

    private void Replace(string text)
    {
        var parsed = Parse(text);
        if (text == original) return;
        var temp = path + "." + Guid.NewGuid().ToString("N");
        var backup = temp + ".hd2mm-backup";
        if (Locate(gameRoot) != path || isRunning()) throw new IOException("请退出游戏并重新打开设置后保存。");
        var created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                stream.Write(Utf8.GetBytes(text));
            }
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(Utf8.GetBytes(original)))
                throw new IOException("IAS 设置已被其他程序修改，请重新打开窗口。");
            File.Replace(temp, path, backup);
            LastBackup = backup;
            previous = original;
            original = text;
            (Values, Pool) = parsed;
        }
        finally { if (created) File.Delete(temp); }
    }
}
