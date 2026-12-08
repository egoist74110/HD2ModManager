using System.Text;

namespace HD2SourceModel;

internal static class GmodPlayerModel
{
	// The first supported convention is a literal player_manager.AddValidModel(name, path)
	// in an autorun script. Never evaluate addon code to resolve dynamic registrations.
	public static ISourceAssetEntry Select(ISourceAssetArchive archive)
	{
		var registered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in archive.WithExtension("lua").Where(entry =>
			entry.Path.StartsWith("lua/autorun/", StringComparison.OrdinalIgnoreCase)))
		{
			if (entry.TotalLength > 1024 * 1024)
				throw new InvalidDataException($"GMod 注册脚本过大，无法自动选模：{entry.Path}");
			var script = Encoding.UTF8.GetString(archive.Read(entry));
			foreach (var path in RegisteredPaths(script))
				registered.Add(path.Replace(@"\\", "/").Replace('\\', '/'));
		}

		if (registered.Count == 0)
			throw new InvalidDataException("未识别到玩家本体的静态注册；当前自动导入支持直接注册模型路径的 GMod 包。");
		if (registered.Count > 1)
			throw new InvalidDataException("此 GMod 包注册了多个玩家本体，超出当前单角色自动导入范围：" +
				string.Join("、", registered.Order(StringComparer.OrdinalIgnoreCase)));
		var model = registered.Single();
		return archive.Find(model) ?? throw new InvalidDataException($"GMod 注册的玩家模型缺失：{model}");
	}

	private static IEnumerable<string> RegisteredPaths(string script)
	{
		string[] prefix = ["player_manager", ".", "AddValidModel", "("];
		int step = 0;
		string? model = null;
		foreach (var token in Tokens(script))
		{
			bool quoted = token.Length >= 2 && token[0] is '\'' or '"';
			bool matches = step switch
			{
				< 4 => token == prefix[step],
				4 => quoted,
				5 => token == ",",
				6 => quoted && token[1..^1].EndsWith(".mdl", StringComparison.OrdinalIgnoreCase),
				7 => token == ")",
				_ => false,
			};
			if (!matches)
			{
				step = token == prefix[0] ? 1 : 0;
				continue;
			}
			if (step == 6) model = token[1..^1];
			if (++step == 8)
			{
				yield return model!;
				step = 0;
			}
		}
	}

	private static IEnumerable<string> Tokens(string text)
	{
		for (int i = 0; i < text.Length;)
		{
			if (char.IsWhiteSpace(text[i])) { i++; continue; }
			// GLua accepts C-style comments in addition to Lua comments.
			if (text.AsSpan(i).StartsWith("/*", StringComparison.Ordinal))
			{
				int close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
				i = close < 0 ? text.Length : close + 2;
				continue;
			}
			if (text.AsSpan(i).StartsWith("//", StringComparison.Ordinal))
			{
				while (i < text.Length && text[i] is not ('\r' or '\n')) i++;
				continue;
			}
			bool comment = text.AsSpan(i).StartsWith("--", StringComparison.Ordinal);
			if (comment) i += 2;
			// Long comments and strings use matching Lua delimiters such as [=[ ... ]=].
			if (i < text.Length && text[i] == '[')
			{
				int end = i + 1;
				while (end < text.Length && text[end] == '=') end++;
				if (end < text.Length && text[end] == '[')
				{
					var close = "]" + text[(i + 1)..end] + "]";
					int pos = text.IndexOf(close, end + 1, StringComparison.Ordinal);
					i = pos < 0 ? text.Length : pos + close.Length;
					if (!comment) yield return "[]";
					continue;
				}
			}
			if (comment)
			{
				while (i < text.Length && text[i] is not ('\r' or '\n')) i++;
				continue;
			}
			int start = i++;
			char first = text[start];
			if (first is '\'' or '"')
			{
				while (i < text.Length)
				{
					char c = text[i++];
					if (c == first) break;
					if (c == '\\' && i < text.Length) i++;
				}
			}
			else if (char.IsLetterOrDigit(first) || first == '_')
			{
				while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
			}
			yield return text[start..i];
		}
	}
}
