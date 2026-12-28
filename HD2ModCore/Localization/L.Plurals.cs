using System.Text.RegularExpressions;

namespace HD2ModCore.Localization;

// 作用：英文译文里数量为 1 时改用单数（「1 mods are」→「1 mod is」）。只改译文模板，不碰变量内容。
public static partial class L
{
	[GeneratedRegex(@"(?<=(?<!\{)\{(?<index>\d+)[^{}]*\} (?:(?!(?:and|at|by|for|from|in|of|on|or|out|to|with|without) )[A-Za-z-]+ )?)" +
		@"(?<noun>accessories|archives|bodies|bones|characters|columns|conflicts|days|entries|errors|files|folders|frames|groups|helmets|items|layers|mappings|materials|meshes|models|mods|nodes|notes|options|packages|packs|parts|patches|pieces|places|positions|profiles|records|references|resources|results|rounds|rules|sections|sets|slots|sources|targets|tasks|textures|times|units|Units|VPKs|AssetKeys|versions|warnings)\b" +
		@"(?: (?<verb>are|were|have|need|use|provide|aren't|weren't|haven't|don't)\b)?")]
	private static partial Regex CountedNoun();

	internal static string Singularize(string template, Func<int, string?> value)
		=> CountedNoun().Replace(template, match =>
		{
			if (value(int.Parse(match.Groups["index"].Value)) != "1") return match.Value;
			var noun = match.Groups["noun"].Value;
			noun = noun.EndsWith("ies", StringComparison.Ordinal) ? noun[..^3] + "y"
				: noun.EndsWith("ches", StringComparison.Ordinal) || noun.EndsWith("shes", StringComparison.Ordinal) ? noun[..^2]
				: noun[..^1];
			return match.Groups["verb"].Value switch
			{
				"" => noun,
				"are" => noun + " is",
				"were" => noun + " was",
				"have" => noun + " has",
				"aren't" => noun + " isn't",
				"weren't" => noun + " wasn't",
				"haven't" => noun + " hasn't",
				"don't" => noun + " doesn't",
				var verb => $"{noun} {verb}s",
			};
		});
}
