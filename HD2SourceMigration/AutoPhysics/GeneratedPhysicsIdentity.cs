using System.Globalization;
using System.Text.RegularExpressions;

namespace HD2SourceMigration.AutoPhysics;

internal static partial class GeneratedPhysicsIdentity
{
	internal static string Name(string identity, PartCategory category, int chain, int segment) =>
		FormattableString.Invariant($"ap_{identity}_{category.ToString().ToLowerInvariant()}_{chain}_{segment}");

	[GeneratedRegex(@"\Aap_([0-9a-f]{24})_([a-z]+)_(0|[1-9][0-9]*)_0\z", RegexOptions.CultureInvariant)]
	private static partial Regex RootPattern();

	// 从真实绑定验证命名及父链。仅凭 Unit 节点的显示名无法区分作者骨和已生成的骨。
	internal static int? Anchor(AnalysisUnit unit, ExistingChain chain)
	{
		if (chain.Source != "管理器 rig" || chain.DrivenBones.Count == 0) return null;
		var match = RootPattern().Match(chain.Name);
		if (!match.Success || !Enum.TryParse<PartCategory>(match.Groups[2].Value, true, out var category) ||
			!int.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
			return null;
		var bones = chain.DrivenBones.Order().ToArray();
		for (var segment = 0; segment < bones.Length; segment++)
		{
			var bone = unit.Bones[bones[segment]];
			var name = Name(match.Groups[1].Value, category, index, segment);
			if ((bone.Hash ?? Hd2NameHash.Of(bone.Name)) != Hd2NameHash.Of(name) ||
				segment > 0 && bone.Parent != bones[segment - 1])
				return null;
		}
		return unit.Bones[bones[0]].Parent;
	}
}
