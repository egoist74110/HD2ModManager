using System.Globalization;
using System.Text.Json;

namespace HD2ModCore.Localization;

// 作用：界面文字的中英切换。中文原文就是词条键，英文放在内嵌的 en.json。
//
// 报错和转换提示走 L.Message，见 L.Messages.cs。
//
// 只有管理器启动时会调用 Use；命令行和 IAS Worker 从不调用，始终输出中文，
// 所以管理器按中文前缀解析子进程输出的逻辑不受界面语言影响。
public static partial class L
{
	public const string Chinese = "zh-CN";
	public const string English = "en-US";
	private static readonly Lazy<IReadOnlyDictionary<string, string>> EnglishTable = new(() => LoadTable("en.json"));
	private static volatile IReadOnlyDictionary<string, string>? _table;

	/// <summary>当前进程的界面语言。启动时确定，切换后重启生效。</summary>
	public static string Language => _table is null ? Chinese : English;

	public static void Use(string language) => _table = language == English ? EnglishTable.Value : null;

	/// <summary>翻译固定文字。同一中文在不同位置译法不同时传 context，键为「context|中文」。</summary>
	public static string T(string text, string? context = null)
	{
		if (_table is not { } table) return text;
		if (context is not null && table.TryGetValue($"{context}|{text}", out var specific)) return specific;
		return table.TryGetValue(text, out var translated) ? translated : text;
	}

	/// <summary>
	/// 用指定语言显示，不管当前界面语言。切换语言的提示要用刚选的语言，否则看不懂旧语言的人没法完成切换。
	/// </summary>
	public static string In(string language, string text)
		=> language == English && EnglishTable.Value.TryGetValue(text, out var translated) ? translated : text;

	/// <summary>翻译带变量的文字：<c>L.F($"已导入 {count} 个 Mod")</c> 的键是「已导入 {0} 个 Mod」。</summary>
	public static string F(FormattableString text)
		{
		var template = T(text.Format);
		if (_table is not null)
			template = Singularize(template, index => index < text.ArgumentCount ? text.GetArgument(index)?.ToString() : null);
		return string.Format(CultureInfo.CurrentCulture, template, text.GetArguments());
	}

	/// <summary>
	/// 决定启动语言。选过的语言优先；旧版升级上来的用户没有这一项，保持中文；
	/// 全新安装按 Windows 显示语言，中文（不分地区和简繁）用中文，其他用英文。
	/// </summary>
	public static string Resolve(string? saved, bool hasSettings, string systemLanguage)
	{
		if (!string.IsNullOrWhiteSpace(saved)) return IsChinese(saved) ? Chinese : English;
		return hasSettings || IsChinese(systemLanguage) ? Chinese : English;
	}

	internal static IReadOnlyDictionary<string, string> EnglishEntries => EnglishTable.Value;

	private static bool IsChinese(string language)
		=> language.Equals("zh", StringComparison.OrdinalIgnoreCase)
			|| language.StartsWith("zh-", StringComparison.OrdinalIgnoreCase);

	private static IReadOnlyDictionary<string, string> LoadTable(string file)
	{
		var name = "HD2ModCore.Localization." + file;
		using var stream = typeof(L).Assembly.GetManifestResourceStream(name)
			?? throw new InvalidOperationException($"缺少英文词典 {name}。");
		return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)
			?? throw new InvalidOperationException($"英文词典 {name} 内容为空。");
	}
}
