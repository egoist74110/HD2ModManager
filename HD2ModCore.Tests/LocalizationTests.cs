using System.Text;
using System.Text.RegularExpressions;
using HD2ModCore.Localization;

namespace HD2ModCore.Tests;

// 作用：守住界面语言的启动规则，以及源码里用到的词条都有合格的英文。
public class LocalizationTests
{
	[Theory]
	[InlineData(null, false, "zh-CN", L.Chinese)]
	[InlineData(null, false, "zh-TW", L.Chinese)]
	[InlineData(null, false, "zh-HK", L.Chinese)]
	[InlineData(null, false, "zh-MO", L.Chinese)]
	[InlineData(null, false, "zh-Hans-SG", L.Chinese)]
	[InlineData(null, false, "en-US", L.English)]
	[InlineData(null, false, "ja-JP", L.English)]
	[InlineData(null, false, "", L.English)]
	[InlineData(null, true, "en-US", L.Chinese)]
	[InlineData("en-US", true, "zh-CN", L.English)]
	[InlineData("zh-CN", true, "en-US", L.Chinese)]
	[InlineData(" ", true, "en-US", L.Chinese)]
	public void Resolve_FollowsSavedChoiceThenUpgradeThenSystem(string? saved, bool hasSettings, string system, string expected)
		=> Assert.Equal(expected, L.Resolve(saved, hasSettings, system));

	[Fact]
	public void DefaultsToChineseSource()
	{
		// 命令行和 Worker 从不调用 Use，协议文字必须原样输出。
		var count = 3;
		Assert.Equal(L.Chinese, L.Language);
		Assert.Equal("设置", L.T("设置"));
		Assert.Equal($"已导入 {count:D2} 个", L.F($"已导入 {count:D2} 个"));
	}

	[Fact]
	public void LanguagePromptUsesTheChosenLanguage()
	{
		// 界面还是中文时选了 English，提示必须已经是英文。
		Assert.Equal(L.Chinese, L.Language);
		Assert.Equal("Restart now", L.In(L.English, "立即重启"));
		Assert.Equal("立即重启", L.In(L.Chinese, "立即重启"));
	}

	[Fact]
	public void EveryUsedTextHasEnglish()
	{
		var missing = UsedTexts().Where(item => !L.EnglishEntries.ContainsKey(item.Key))
			.Select(item => $"{item.File}: {item.Key}").Distinct().Order().ToArray();
		Assert.True(missing.Length == 0, "en.json 缺少：\n" + string.Join("\n", missing));
	}

	[Fact]
	public void EveryEntryIsUsed()
	{
		var used = UsedTexts().Select(item => item.Key).ToHashSet();
		Assert.DoesNotContain(L.EnglishEntries.Keys, key => !used.Contains(key));
	}

	[Fact]
	public void EnglishKeepsPlaceholdersAndHasNoChinese()
	{
		foreach (var (key, value) in L.EnglishEntries)
		{
			Assert.False(string.IsNullOrWhiteSpace(value), key);
			Assert.False(Regex.IsMatch(value, "[\u4e00-\u9fff，。；：！？（）「」、]"), $"{key} → {value}");
			Assert.Equal(Placeholders(key), Placeholders(value));
		}
	}

	[Fact]
	public void ScannerReadsInterpolationKeysTheWayTheCompilerBuildsThem()
	{
		DateTime? at = DateTime.UnixEpoch;
		FormattableString text = $"{at?.ToLocalTime():MM-dd HH:mm} {at ?? default:yyyy}「{(true ? "a" : "b")}」共 {1 + 2:N0} 个 {{x}}\n完";
		var source = "L.F($\"{at?.ToLocalTime():MM-dd HH:mm} {at ?? default:yyyy}「{(true ? \"a\" : \"b\")}」共 {1 + 2:N0} 个 {{x}}\\n完\")";
		Assert.Equal(text.Format, Assert.Single(ScanCode(source)));
	}

	// 底层项目始终输出中文，界面显示时由 L.Message 翻译（见 L.Messages.cs）。
	private static readonly string[] MessageProjects =
		["HD2ModCore", "HD2SourceMigration", "HD2SourceModel", "HD2ModAdaptation", "HD2IasWorker"];

	[Theory]
	[InlineData("读取动画失败：动作文件不完整。", false)]
	[InlineData("我的护甲 Mod", true)]
	public void MessagesStayChineseWithoutEnglish(string text, bool unknown)
	{
		Assert.Equal(text, L.Message(text));
		if (unknown) Assert.Equal(text, L.TranslateMessage(text));
	}

	[Fact]
	public void MessageFillsVariablesAndTranslatesNestedErrors()
	{
		// 未部署的 Mod 名、路径等变量原样保留，套在里面的报错继续翻译。
		Assert.Equal("IAS worker export failed (exit code 3): Access to the IAS files was denied.",
			L.TranslateMessage("IAS worker export 失败（退出码 3）：访问 IAS 文件被拒绝。"));
		Assert.Equal("Python 3.12.4 · LuaJIT available · NumPy available", L.TranslateMessage("Python 3.12.4 · LuaJIT 可用 · NumPy 可用"));
		Assert.Equal("Primary weapon", L.TranslateMessage("主武器"));
		Assert.Equal("AR-23 Liberator", L.TranslateMessage("AR-23 解放者"));
		var mixed = L.TranslateMessage("我的 Mod：访问 IAS 文件被拒绝。");
		Assert.StartsWith("我的 Mod: ", mixed);
		Assert.EndsWith("Access to the IAS files was denied.", mixed);
		Assert.Equal("Access to the IAS files was denied. 自定义说明.", L.TranslateMessage("访问 IAS 文件被拒绝。自定义说明。"));
		Assert.Equal("我写的说明。", L.TranslateMessage("我写的说明。"));
		// 英文开头加中文原因的半成品，原因仍按整句翻译。
		Assert.Equal("Save failed: IAS worker export failed (exit code 3): Access to the IAS files was denied.",
			L.TranslateMessage("Save failed: IAS worker export 失败（退出码 3）：访问 IAS 文件被拒绝。"));
	}

	[Theory]
	[InlineData("护甲 Mod：甲，包含头盔和身体。")]
	[InlineData("转换 初音")]
	[InlineData("红色 模型")]
	[InlineData("作者备注：这个 Mod 失败：请忽略")]
	[InlineData(@"D:\失败：旧版\a.patch_0")]
	public void ShortPatternsDoNotRewriteUserText(string text) => Assert.Equal(text, L.TranslateMessage(text));

	[Theory]
	[InlineData("{0} mods are ready", "1", "{0} mod is ready")]
	[InlineData("{0} mods are ready", "2", "{0} mods are ready")]
	[InlineData("{0} option mods, {1} patches", "1", "{0} option mod, {1} patch")]
	[InlineData("{0} from other mods", "1", "{0} from other mods")]
	[InlineData("{0} accessories weren't found", "1", "{0} accessory wasn't found")]
	public void CountOfOneUsesTheSingular(string template, string value, string expected)
		=> Assert.Equal(expected, L.Singularize(template, _ => value));

	[Fact]
	public void AggregateReasonsAreTranslatedOneByOne()
	{
		var error = new AggregateException(new IOException("访问 IAS 文件被拒绝。"), new IOException("访问 IAS 文件被拒绝。"));
		Assert.Equal(error.Message, L.Message(error));
	}

	[Fact]
	public void EveryThrownMessageHasEnglish()
	{
		var missing = MessageSources(MessageProjects)
			.SelectMany(file => Regex.Matches(file.Source, @"\bthrow new \w*Exception\(\s*(?<open>\$?"")").Select(match =>
			{
				var position = match.Index + match.Length;
				return (file.File, Text: ReadChain(file.Source, ref position, match.Groups["open"].Value[0] == '$'));
			}))
			// 变量用 1 代替，译文里不能再剩中文。
			.Where(item => L.HasChinese(item.Text))
			.Select(item => (item.File, item.Text, English: L.TranslateMessage(Sample(item.Text))))
			.Where(item => L.HasChinese(item.English))
			.Select(item => $"{item.File}: {item.Text}").Distinct().Order().ToArray();
		Assert.True(missing.Length == 0, "messages.en.json 缺少：\n" + string.Join("\n", missing));
	}

	[Fact]
	public void EveryMessageComesFromTheSource()
	{
		// 相邻字面量的「" + $"」先去掉，再按固定文字逐段找，改了中文却没改词典时会在这里报出来。
		var source = string.Join('\n', MessageSources([.. MessageProjects, "HD2ModCli"]).Select(file => Regex.Replace(file.Source, @"""\s*\+\s*\$?""", string.Empty)))
			.Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\\\", "\\")
			+ Regex.Unescape(File.ReadAllText(Path.Combine(Root(), "HD2SourceMigration", "IasConversion", "EquipmentCatalog.json")));
		var stale = L.EnglishMessages.Keys.Where(key => Regex.Split(key, @"(?<!\{)\{\d+[^{}]*\}")
			.Any(literal => !source.Contains(literal, StringComparison.Ordinal)
				&& !source.Contains(literal.Replace("{{", "{").Replace("}}", "}"), StringComparison.Ordinal))).ToArray();
		Assert.True(stale.Length == 0, "源码里已没有：\n" + string.Join("\n", stale));
	}

	[Fact]
	public void EnglishMessagesKeepPlaceholdersAndHaveNoChinese()
	{
		foreach (var (key, value) in L.EnglishMessages)
		{
			Assert.False(string.IsNullOrWhiteSpace(value), key);
			Assert.False(Regex.IsMatch(value, "[\u4e00-\u9fff，。；：！？（）「」、]"), $"{key} → {value}");
			Assert.Equal(Placeholders(key), Placeholders(value));
			Assert.False(L.EnglishEntries.ContainsKey(key), "两份词典重复：" + key);
		}
	}

	private static string Sample(string template)
		=> Regex.Replace(template, @"(?<!\{)\{\d+[^{}]*\}", "1").Replace("{{", "{").Replace("}}", "}");

	private static IEnumerable<(string File, string Source)> MessageSources(string[] projects)
	{
		foreach (var project in projects)
		foreach (var file in Directory.EnumerateFiles(Path.Combine(Root(), project), "*.cs", SearchOption.AllDirectories))
		{
			var relative = Path.GetRelativePath(Root(), file).Replace('\\', '/');
			if (!relative.Contains("/bin/") && !relative.Contains("/obj/") && !relative.Contains("/Localization/"))
				yield return (relative, File.ReadAllText(file));
		}
	}

	private static string Root()
	{
		var root = new DirectoryInfo(AppContext.BaseDirectory);
		while (root is not null && !File.Exists(Path.Combine(root.FullName, "WpfApp1.sln"))) root = root.Parent;
		Assert.NotNull(root);
		return root.FullName;
	}

	/// <summary>读一整串「"a" + 变量 + $"b"」，变量记成占位符。position 停在表达式结束处。</summary>
	private static string ReadChain(string source, ref int position, bool interpolated)
	{
		var text = new StringBuilder();
		while (true)
		{
			var literal = ReadLiteral(source, ref position, interpolated);
			text.Append(interpolated ? literal : literal.Replace("{", "{{").Replace("}", "}}"));
			while (true)
			{
				var plus = Regex.Match(source[position..Math.Min(source.Length, position + 400)], @"^(?:\s|//[^\n]*\n)*\+(?:\s|//[^\n]*\n)*");
				if (!plus.Success) return text.ToString();
				position += plus.Length;
				if (source[position] == '"' || source[position] == '$' && source[position + 1] == '"')
				{
					interpolated = source[position] == '$';
					position += interpolated ? 2 : 1;
					break;
				}
				text.Append("{0}");
				SkipOperand(source, ref position);
			}
		}
	}

	private static void SkipOperand(string source, ref int position)
	{
		for (var depth = 0; ; position++)
		{
			var current = source[position];
			if (current == '"')
			{
				var nested = source[position - 1] == '$';
				position++;
				ReadLiteral(source, ref position, nested);
				position--;
			}
			else if (current is '(' or '[' or '{') depth++;
			else if (depth == 0 && current is '+' or ')' or ',' or ';' && depth == 0) return;
			else if (current is ')' or ']' or '}') depth--;
		}
	}

	private static string[] Placeholders(string text)
		=> Regex.Matches(text, @"(?<!\{)\{\d+[^{}]*\}").Select(match => match.Value).Order().ToArray();

	private static IEnumerable<(string File, string Key)> UsedTexts()
	{
		var root = Root();
		foreach (var project in new[] { "HD2ModManager", "HD2ModCore" })
		foreach (var file in Directory.EnumerateFiles(Path.Combine(root, project), "*.*", SearchOption.AllDirectories))
		{
			var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
			if (relative.Contains("/bin/") || relative.Contains("/obj/") || relative.Contains("/Localization/")) continue;
			var keys = file.EndsWith(".xaml") ? ScanXaml(File.ReadAllText(file)) : file.EndsWith(".cs") ? ScanCode(File.ReadAllText(file)) : [];
			foreach (var key in keys) yield return (relative, key);
		}
	}

	private static IEnumerable<string> ScanXaml(string source)
	{
		foreach (Match match in Regex.Matches(source, @"\{l:T\s+(?:'(?<q>(?:[^'\\]|\\.)*)'|(?<p>[^,{}""]+))(?:,\s*Context=(?<c>[^,{}""]+))?\}"))
		{
			var text = match.Groups["q"].Success ? Regex.Replace(match.Groups["q"].Value, @"\\(.)", "$1") : match.Groups["p"].Value.Trim();
			text = System.Net.WebUtility.HtmlDecode(text);
			yield return match.Groups["c"].Success ? $"{match.Groups["c"].Value.Trim()}|{text}" : text;
		}
	}

	private static IEnumerable<string> ScanCode(string source)
	{
		foreach (Match match in Regex.Matches(source, @"\bL\.(?:T\(|F\(|In\(Language,)\s*(?<open>\$?"")"))
		{
			var position = match.Index + match.Length;
			var text = ReadLiteral(source, ref position, match.Groups["open"].Value[0] == '$');
			var context = Regex.Match(source[position..Math.Min(source.Length, position + 80)], @"^\s*,\s*(?:context:\s*)?""(?<c>[^""]+)""");
			yield return context.Success ? $"{context.Groups["c"].Value}|{text}" : text;
		}
	}

	private static string ReadLiteral(string source, ref int position, bool interpolated)
	{
		var text = new StringBuilder();
		var argument = 0;
		while (source[position] != '"')
		{
			var current = source[position];
			if (current == '\\')
			{
				text.Append(source[position + 1] switch { 'n' => '\n', 'r' => '\r', 't' => '\t', var other => other });
				position += 2;
			}
			else if (interpolated && current is '{' or '}' && source[position + 1] == current)
			{
				text.Append(current, 2);
				position += 2;
			}
			else if (interpolated && current == '{')
			{
				position++;
				text.Append('{').Append(argument++).Append(ReadHoleFormat(source, ref position)).Append('}');
			}
			else
			{
				text.Append(current);
				position++;
			}
		}
		position++;
		return text.ToString();
	}

	/// <summary>跳过一个 {…}，返回顶层的「,对齐」和「:格式」部分。</summary>
	private static string ReadHoleFormat(string source, ref int position)
	{
		var depth = 0;
		var format = -1;
		var conditional = 0;
		for (; ; position++)
		{
			var current = source[position];
			if (current is '"')
			{
				var nested = position > 0 && source[position - 1] == '$';
				position++;
				ReadLiteral(source, ref position, nested);
				position--;
			}
			else if (current is '(' or '[' or '{') depth++;
			else if (current == '}' && depth == 0)
			{
				var end = position++;
				return format < 0 ? string.Empty : source[format..end];
			}
			else if (current is ')' or ']' or '}') depth--;
			else if (depth == 0 && current == '?')
			{
				// 「?.」「?[」「??」不是三目运算，后面的冒号仍然是格式。
				if (source[position + 1] == '?') position++;
				else if (source[position + 1] is not ('.' or '[')) conditional++;
			}
			else if (depth == 0 && current == ':' && conditional > 0) conditional--;
			else if (depth == 0 && format < 0 && current is (',' or ':')) format = position;
		}
	}
}
