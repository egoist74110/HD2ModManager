using System.Text;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed class IasBoneNames(IEnumerable<uint> reserved)
{
	private const int MaxBytes = 63;
	private const string TipSuffix = "_HD2PB_Tip";
	private readonly HashSet<uint> used = [.. reserved];

	public RetargetExtraBone PmxNode(RetargetExtraBone extra, SourceBone source)
	{
		var (name, hash) = Claim($"{source.Namespace ?? "pmx"}_bone_{source.Index}");
		return extra with { Name = name, NameHash = hash };
	}

	public (string Name, uint Hash) Tip(RetargetExtraBone owner) => Claim(owner.Name, TipSuffix);

	private (string Name, uint Hash) Claim(string stem, string suffix = "")
	{
		for (int attempt = 0; ; attempt++)
		{
			var tail = attempt == 0 ? suffix : $"_{attempt}{suffix}";
			var name = TrimUtf8(stem, MaxBytes - tail.Length) + tail;
			var hash = Hd2NameHash.Of(name);
			if (used.Add(hash))
				return (name, hash);
		}
	}

	private static string TrimUtf8(string value, int budget)
	{
		int length = 0;
		foreach (var rune in value.EnumerateRunes())
		{
			if ((budget -= rune.Utf8SequenceLength) < 0)
				break;
			length += rune.Utf16SequenceLength;
		}
		return value[..length];
	}
}
