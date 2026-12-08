using System.Text.RegularExpressions;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2ModCli.Regression;

/// <summary>某个 .hd2phys 文件（一个域）的链、骨统计。</summary>
internal sealed record IasPhysicsDomain(string Domain, string File, int Chains, int Bones,
	IReadOnlyList<string> Roots, IReadOnlyList<string> BoneNames, int MappedToSkeleton, string? Error);

/// <summary>伴生包物理汇总，以及（给了源模型时）与源 jiggle/物理骨的对照。</summary>
internal sealed record IasPhysicsSummary(IReadOnlyList<IasPhysicsDomain> Domains, int Chains, int Bones,
	bool SourceGiven, int SourceBones, IReadOnlyList<string> Missing, bool Partial, IReadOnlyList<string> Notes);

/// <summary>
/// IAS 的物理不在主包而在伴生包：<c>HD2IndependentRig/*.hd2phys</c>（HD2PHY1，按域分文件）。
/// 链的第 0 个关节是驱动（锚点）骨，不参与模拟，除非链带 RootSwing；其后每个关节是被模拟的骨。
/// </summary>
internal static class RegressionIasPhysics
{
	private static readonly Regex DomainName = new(@"\.(?<domain>[A-Za-z][A-Za-z0-9_]*)\.[0-9a-f]{16}\.hd2phys$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

	internal static IReadOnlyList<IasPhysicsDomain> ReadDomains(string directory, IReadOnlySet<string> skeletonNames)
	{
		var domains = new List<IasPhysicsDomain>();
		foreach (var path in Directory.EnumerateFiles(directory, "*.hd2phys", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
		{
			var file = Path.GetFileName(path);
			var domain = DomainOf(file);
			try
			{
				var source = IasPhysicsReader.Read(File.ReadAllBytes(path));
				var roots = new List<string>();
				var bones = new List<string>();
				foreach (var chain in source.Chains)
				{
					roots.Add(chain.Joints[0].Name);
					for (var index = chain.RootSwing ? 0 : 1; index < chain.Joints.Count; index++)
						bones.Add(chain.Joints[index].Name);
				}
				domains.Add(new(domain, file, source.Chains.Count, bones.Count, roots, bones,
					bones.Count(skeletonNames.Contains), null));
			}
			catch (Exception error) when (error is InvalidDataException or EndOfStreamException or IOException)
			{
				domains.Add(new(domain, file, 0, 0, [], [], 0, error.Message));
			}
		}
		return domains;
	}

	internal static string DomainOf(string file)
	{
		if (file.EndsWith(".canonical.hd2phys", StringComparison.OrdinalIgnoreCase)) return "canonical";
		return DomainName.Match(file) is { Success: true } match ? match.Groups["domain"].Value : "other";
	}

	/// <summary>读源模型的 jiggle/物理骨（PMX 刚体链也会被读成 jiggle 骨）。</summary>
	internal static IReadOnlyList<string> ReadSourceBones(string path)
	{
		using var archive = SourceAssetArchive.Open(path);
		var (character, _, _, _) = SourceAssetArchive.ReadCharacter(archive, path, null);
		return SourceModelInspector.JiggleFacts(character.Model).Select(fact => fact.BoneName).ToArray();
	}

	internal static string Normalize(string name) => Regex.Replace(name, "[^A-Za-z0-9]", "").ToLowerInvariant();

	internal static IasPhysicsSummary Summarize(IReadOnlyList<IasPhysicsDomain> domains, IReadOnlyList<string>? sourceBones,
		IReadOnlyList<string> notes)
	{
		var all = domains.SelectMany(domain => domain.BoneNames).ToArray();
		var inCompanion = all.Select(Normalize).ToHashSet(StringComparer.Ordinal);
		var missing = sourceBones?.Where(name => !inCompanion.Contains(Normalize(name))).ToArray() ?? [];
		return new(domains, domains.Sum(domain => domain.Chains), all.Distinct(StringComparer.Ordinal).Count(),
			sourceBones is not null, sourceBones?.Count ?? 0, missing, domains.Any(domain => domain.Error is not null), notes);
	}

	internal static RegressionMetric Metric(IasPhysicsSummary summary)
	{
		var hasSource = summary.SourceGiven && summary.SourceBones > 0;
		var text = $"{summary.Bones} 骨 / {summary.Chains} 链（伴生包 {summary.Domains.Count} 个物理文件）";
		if (summary.SourceGiven)
			text += $"；源物理骨 {summary.SourceBones}，缺失 {summary.Missing.Count}";
		else
			text += "；未给 --source，未与源对照";
		if (summary.Partial) text += "；**部分读取**（有物理文件无法解析）";
		var fail = hasSource && (summary.Chains == 0 || summary.Missing.Count > 0);
		return new("物理链", fail ? RegressionStatus.Fail : RegressionStatus.Pass, text,
			new() { ["bones"] = summary.Bones, ["chains"] = summary.Chains, ["sourceBones"] = summary.SourceBones, ["missing"] = summary.Missing.Count });
	}

	internal static string ToMarkdown(IasPhysicsSummary summary)
	{
		var md = new System.Text.StringBuilder("## IAS 物理（伴生包）\n\n");
		md.AppendLine("| 域 | 文件 | 链 | 骨 | 能对上 Unit 骨名 |").AppendLine("| --- | --- | --- | --- | --- |");
		foreach (var domain in summary.Domains)
			md.AppendLine($"| {domain.Domain} | `{domain.File}` | {domain.Chains} | {domain.Bones} | {domain.MappedToSkeleton}/{domain.Bones}{(domain.Error is null ? "" : " · 读取失败：" + domain.Error)} |");
		foreach (var domain in summary.Domains.Where(domain => domain.Roots.Count > 0))
			md.AppendLine().AppendLine($"- **{domain.Domain}** 链根：" + string.Join("，", domain.Roots.Distinct()));
		if (summary.SourceGiven)
		{
			md.AppendLine().AppendLine($"- 源物理骨 {summary.SourceBones} 根，伴生包链中缺失 {summary.Missing.Count} 根" +
				(summary.Missing.Count == 0 ? "。" : "：" + string.Join("，", summary.Missing)));
		}
		foreach (var note in summary.Notes) md.AppendLine("- " + note);
		return md.ToString();
	}
}
