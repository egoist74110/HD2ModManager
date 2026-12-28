using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace HD2ModCore.Localization;

// 作用：报错和转换提示只在显示时翻译。
//
// 这些句子来自 Core、转换器、IAS Worker 和命令行子进程，会参与判断、写进报告，也会跨进程传递，
// 所以产生它们的代码始终输出中文，不调用 L.T。界面显示前调用 L.Message，
// 按 messages.en.json 里的句式（「读取 {0} 失败：{1}」）对出变量，再套英文句子。查不到就显示中文原文。
public static partial class L
{
	private const int CacheLimit = 512;
	private static readonly Lazy<Pattern[]> Patterns = new(LoadPatterns);
	private static readonly ConcurrentDictionary<string, string> MessageCache = new();

	/// <summary>一句话里没有整句匹配时，按这些分隔符拆开再逐段翻译。顺序从大到小。</summary>
	private static readonly (string Chinese, string English)[] Separators =
		[("\n", "\n"), ("；", "; "), ("。", ". "), ("：", ": "), (": ", ": "), (" · ", " · "), ("，", ", "), ("、", ", ")];

	/// <summary>翻译底层产生的一段文字，供界面显示。返回值不能再用于判断或存盘。</summary>
	public static string Message(string? text)
	{
		if (string.IsNullOrEmpty(text)) return string.Empty;
		if (_table is null || !HasChinese(text)) return text;
		if (MessageCache.TryGetValue(text, out var cached)) return cached;
		if (MessageCache.Count >= CacheLimit) MessageCache.Clear();
		return MessageCache[text] = Translate(text, 0);
	}

	/// <inheritdoc cref="Message(string?)"/>
	public static string Message(Exception exception)
		// 合并异常的英文外壳会把各条中文原因串成一句，英文界面逐条翻译更清楚。
		=> _table is not null && exception is AggregateException aggregate && aggregate.Flatten().InnerExceptions is { Count: > 0 } inner
			? string.Join("; ", inner.Select(error => Message(error.Message).TrimEnd('.')).Distinct())
			: Message(exception.Message);

	internal static IReadOnlyDictionary<string, string> EnglishMessages => MessageTable.Value;
	private static readonly Lazy<IReadOnlyDictionary<string, string>> MessageTable = new(() => LoadTable("messages.en.json"));

	/// <summary>不看当前界面语言，直接译成英文。测试用。</summary>
	internal static string TranslateMessage(string text) => Translate(text, 0);

	private static string Translate(string text, int depth)
	{
		if (!HasChinese(text)) return text;
		if (Lookup(text) is { } exact) return exact;
		// 变量里可能套着另一条报错，层数有限；再深就保留原文。
		if (depth > 6) return text;
		if (MatchPattern(text, depth) is { } sentence) return sentence;
		// 拆段后的句子没有句号，词条里却有，补上再对一次。
		if (!text.EndsWith('。') && (Lookup(text + "。") ?? MatchPattern(text + "。", depth)) is { } closed)
			return closed.EndsWith('.') ? closed[..^1] : closed;

		// 去掉两端空白和句末标点再试一次，拼接出来的句子常见这种差别。
		var core = text.Trim().TrimEnd('。', '；', '，');
		if (core.Length > 0 && core.Length < text.Length)
		{
			var start = text.IndexOf(core, StringComparison.Ordinal);
			var inner = Translate(core, depth + 1);
			return inner == core ? text : text[..start] + inner + Punctuation(text[(start + core.Length)..]);
		}

		// 「Save failed: 中文原因」这类半成品：英文开头保留，中文原因作为整句翻译。
		if (EnglishPrefix(text) is var prefix and > 0)
		{
			var rest = text[prefix..];
			var reason = Translate(rest, depth + 1);
			if (reason != rest) return text[..prefix] + reason;
		}

		foreach (var (chinese, english) in Separators)
		{
			if (!text.Contains(chinese, StringComparison.Ordinal)) continue;
			var parts = text.Split(chinese);
			// 有些片段在源码里连着前面的分隔符（" · NumPy 可用"），词典键也带着它。
			var translated = parts.Select((part, index) => index > 0 && Lookup(chinese + part) is { } joined && joined.StartsWith(english, StringComparison.Ordinal)
				? joined[english.Length..] : Translate(part, depth + 1)).ToArray();
			// 一段都没翻出来就保持原样，不把中文句子的标点单独换掉。
			if (!parts.Zip(translated).Any(pair => pair.First != pair.Second)) continue;
			return string.Join(english, translated).TrimEnd(' ');
		}
		return text;
	}

	private static string? MatchPattern(string text, int depth)
	{
		foreach (var pattern in Patterns.Value)
		{
			if (!pattern.TryMatch(text, out var values)) continue;
			var translated = values.Select(value => Translate(value, depth + 1)).ToArray();
			if (pattern.Accepts(translated)) return pattern.Fill(translated);
		}
		return null;
	}

	/// <summary>第一个汉字之前最后一个「: 」的结尾位置，没有则为 0。</summary>
	private static int EnglishPrefix(string text)
	{
		for (var index = 0; index < text.Length; index++)
			if (text[index] is >= '\u4e00' and <= '\u9fff')
			{
				var colon = text.LastIndexOf(": ", index, StringComparison.Ordinal);
				return colon < 0 ? 0 : colon + 2;
			}
		return 0;
	}

	private static string? Lookup(string text)
		=> MessageTable.Value.TryGetValue(text, out var message) ? Unescape(message)
			: EnglishTable.Value.TryGetValue(text, out var entry) ? entry : null;

	private static string Punctuation(string text)
		=> text.Replace("。", ".").Replace("；", ";").Replace("，", ",");

	private static string Unescape(string text) => text.Replace("{{", "{").Replace("}}", "}");

	internal static bool HasChinese(string text)
	{
		foreach (var character in text)
			if (character is >= '\u4e00' and <= '\u9fff') return true;
		return false;
	}

	private static Pattern[] LoadPatterns()
		// 界面词典里的短句式（「护甲{0}」「转换 {0}」）只供 L.F 使用，拿来匹配会改坏别的句子和 Mod 名。
		=> MessageTable.Value.Concat(EnglishTable.Value.Where(entry => entry.Key == "{0}失败：{1}" || new Pattern(entry.Key, entry.Value).Weight > 2))
			.Where(entry => entry.Key.Contains('{') && !entry.Key.Contains('|'))
			.Select(entry => new Pattern(entry.Key, entry.Value))
			.Where(pattern => pattern.Weight >= 2)
			// 固定文字越多越具体，先试；否则「{0}失败：{1}」会抢走更完整的句子。
			.OrderByDescending(pattern => pattern.Weight)
			.ToArray();

	private sealed class Pattern
	{
		private static readonly Regex Hole = new(@"(?<!\{)\{(?<index>\d+)[^{}]*\}", RegexOptions.Compiled);
		private readonly string[] _literals;
		private readonly int[] _indexes;
		private readonly string _english;
		private Regex? _regex;

		public Pattern(string chinese, string english)
		{
			_english = english;
			_indexes = Hole.Matches(chinese).Select(match => int.Parse(match.Groups["index"].Value)).ToArray();
			_literals = Hole.Split(chinese).Where((_, index) => index % 2 == 0).Select(Unescape).ToArray();
			Weight = _literals.Sum(literal => literal.Count(character => character is >= '\u4e00' and <= '\u9fff'));
		}

		/// <summary>句式里固定汉字的数量。</summary>
		public int Weight { get; }

		/// <summary>固定汉字只有两个的句式太宽，变量里还剩中文就不采用；冒号后的末尾变量是原因，可以保留中文。</summary>
		public bool Accepts(string[] values)
		{
			if (Weight > 2) return true;
			for (var index = 0; index < _indexes.Length; index++)
			{
				var reason = index == _indexes.Length - 1 && _literals[index].TrimEnd().EndsWith('：');
				var value = values[_indexes[index]];
				// 以路径分隔符结尾，说明句式切开了一条文件路径。
				if (!reason && (HasChinese(value) || value.EndsWith('\\') || value.EndsWith('/'))) return false;
			}
			return true;
		}

		public bool TryMatch(string text, out string[] values)
		{
			values = [];
			// 先按顺序找固定文字，绝大多数句式在这里就排除了，不必跑正则。
			var position = 0;
			foreach (var literal in _literals)
			{
				var found = text.IndexOf(literal, position, StringComparison.Ordinal);
				if (found < 0) return false;
				position = found + literal.Length;
			}
			_regex ??= new Regex("^" + string.Join("(.*?)", _literals.Select(Regex.Escape)) + "$",
				RegexOptions.Singleline | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
			try
			{
				var match = _regex.Match(text);
				if (!match.Success) return false;
				values = new string[_indexes.Max() + 1];
				Array.Fill(values, string.Empty);
				for (var index = 0; index < _indexes.Length; index++)
					values[_indexes[index]] = match.Groups[index + 1].Value;
				return true;
			}
			catch (RegexMatchTimeoutException)
			{
				return false;
			}
		}

		public string Fill(string[] values)
		{
			var english = Singularize(_english, index => index < values.Length ? values[index] : null);
			var result = new StringBuilder();
			var position = 0;
			foreach (Match hole in Hole.Matches(english))
			{
				result.Append(Unescape(english[position..hole.Index]));
				result.Append(values[int.Parse(hole.Groups["index"].Value)]);
				position = hole.Index + hole.Length;
			}
			return result.Append(Unescape(english[position..])).ToString();
		}
	}
}
