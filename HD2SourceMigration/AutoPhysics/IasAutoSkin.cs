using System.Numerics;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.AutoPhysics;

internal sealed record IasAutoChain(string PartId, PartCategory Category, string[] Bones, float[] Radii, float Angle)
{
	internal int Anchor { get; init; }
	internal int Column { get; init; }
	internal Vector3[] StripPoints { get; init; } = [];
}
internal sealed record IasAutoEdit(UnitMeshWriteResult Write, IasAutoChain[] Chains, AutoPhysicsPartResult[] Parts);

public static partial class PatchAutoPhysics
{
	internal static IasAutoEdit? EditForIas(string identity, AnalyzedUnit analysis, PatchPhysicsInput input,
		List<AutoPhysicsSkip> skipped, HashSet<uint> reservedNodes)
	{
		var selected = SelectForIas(analysis, skipped);
		if (selected.Count == 0) return null;
		var chains = new List<IasAutoChain>();
		var edit = EditUnit(identity, analysis with { PatchInput = input }, selected, skipped, reservedNodes, [], chains);
		return edit is null ? null : new(edit.Write, chains.ToArray(), edit.Parts);
	}

	internal static IReadOnlyList<PartCandidate> SelectForIas(AnalyzedUnit analysis, List<AutoPhysicsSkip> skipped)
	{
		var selected = new List<PartCandidate>();
		foreach (var part in analysis.Parts)
		{
			var reason = analysis.Conflict ?? (part.Coverage != CoverageStatus.Uncovered ? part.CoverageReason ?? "部位已有物理或覆盖范围不明。" :
				part.Confidence != PartConfidence.High ? part.Rejection ?? "部位置信度不足。" :
				part.Category is PartCategory.Chest or PartCategory.ShortHair ? "不自动补此部位。" : null);
			if (reason is not null) skipped.Add(new(part.Id, reason));
			else selected.Add(part);
		}
		if (analysis.Conflict is { } conflict) skipped.Add(new(analysis.Asset, conflict));
		return selected;
	}

	private static IasAutoChain[] DescribeIasChains(AnalyzedUnit unit, PartCandidate part,
		GeometryChainBuilder.Result topology, Retarget.RetargetExtraBone[] extras, DonorChains[] donors, int first)
	{
		var scale = PartAnalysis.Frame.Create(unit.PatchInput!.Geometry.Bones)!.Scale;
		var strip = IsIasHairStrip(part, topology);
		var radii = SectionRadii(topology, strip || part.Category is not (PartCategory.LongHair or PartCategory.Tail), scale);
		return donors.SelectMany(donor => donor.Driven.Select((nodes, column) =>
			new IasAutoChain(part.Id, part.Category, extras.Skip(nodes[0] - first).Take(nodes.Length + 1).Select(extra => extra.Name).ToArray(),
				strip ? radii[column].Select(radius => Math.Min(radius, 0.03f * scale)).ToArray() : radii[column],
				topology.Chains[column].AngleLimit)
			{
				Anchor = donor.Bone,
				Column = column,
				StripPoints = strip ? topology.Chains[column].Points : [],
			})).ToArray();
	}

	private static bool IsIasHairStrip(PartCandidate part, GeometryChainBuilder.Result topology)
		=> part.Category == PartCategory.LongHair && topology.Chains.Length > 1;

	internal static GeometryChainBuilder.Result AlignIasStrip(GeometryChainBuilder.Result topology)
	{
		// IAS 的横向条带按同编号关节配对。取所有列均能负担的节数，
		// 在各列原拟合曲线上用同一组归一化位置采样。
		var count = topology.Chains.Min(chain => chain.Points.Length);
		var fractions = Enumerable.Range(0, count).Select(i => (float)i / (count - 1)).ToArray();
		return topology with
		{
			Chains = topology.Chains.Select(chain => chain.Points.Length == count ? chain :
				chain with { Points = fractions.Select(t => Sample(chain, t)).ToArray(), Fractions = fractions }).ToArray(),
		};

		static Vector3 Sample(GeometryChainBuilder.Chain chain, float t)
		{
			var i = Array.FindIndex(chain.Fractions, 1, value => value >= t);
			return Vector3.Lerp(chain.Points[i - 1], chain.Points[i],
				(t - chain.Fractions[i - 1]) / (chain.Fractions[i] - chain.Fractions[i - 1]));
		}
	}

	internal static AutoSkinWeights.Influence[] IasStripBasis(uint[] left, uint[] right, float[] fractions, float lateral, float t)
	{
		var (a, b, mix) = Basis(fractions, t);
		return new AutoSkinWeights.Influence[]
		{
			new(left[a], (1 - lateral) * (1 - mix)), new(left[b], (1 - lateral) * mix),
			new(right[a], lateral * (1 - mix)), new(right[b], lateral * mix),
		}.Where(slot => slot.Weight > 0).GroupBy(slot => slot.Index)
			.Select(group => new AutoSkinWeights.Influence(group.Key, group.Sum(slot => slot.Weight))).ToArray();
	}
}
