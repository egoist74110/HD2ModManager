using System.Numerics;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.AutoPhysics;

internal sealed record IasAutoChain(string PartId, PartCategory Category, string[] Bones, float[] Radii, float Angle)
{
	internal int Anchor { get; init; }
	internal int Column { get; init; }
	internal Vector3[] StripPoints { get; init; } = [];
	internal Vector3[] GuidePoints { get; init; } = [];
	internal Vector3[] GuideDirections { get; init; } = [];
	internal bool HeadGuide { get; init; }
	internal bool FittedGuide { get; init; }
	internal bool UpperHair { get; init; }
	internal bool SupportedHair { get; init; }
}
internal sealed record IasAutoEdit(UnitMeshWriteResult Write, IasAutoChain[] Chains, AutoPhysicsPartResult[] Parts);

public static partial class PatchAutoPhysics
{
	internal static IasAutoEdit? EditForIas(string identity, AnalyzedUnit analysis, PatchPhysicsInput input,
		List<AutoPhysicsSkip> skipped, HashSet<uint> reservedNodes, int sharedGuideBudget)
	{
		var selected = SelectForIas(analysis, skipped);
		if (selected.Count == 0) return null;
		var chains = new List<IasAutoChain>();
		var edit = EditUnit(identity, analysis with { PatchInput = input }, selected, skipped, reservedNodes, [], chains, sharedGuideBudget);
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
		GeometryChainBuilder.Result topology, Retarget.RetargetExtraBone[] extras, DonorChains[] donors, int first, bool guide)
	{
		var scale = PartAnalysis.Frame.Create(unit.PatchInput!.Geometry.Bones)!.Scale;
		var strip = IsIasHairStrip(part, topology);
		var fitted = guide && topology.Meshes.Any(plan => plan.Skin.Values.Any(point => point.GuideTakeover.HasValue));
		var radii = SectionRadii(topology, strip || part.Category is not (PartCategory.LongHair or PartCategory.Tail), scale);
		return donors.SelectMany(donor => donor.Driven.Select((nodes, column) =>
			new IasAutoChain(part.Id, part.Category, extras.Skip(nodes[0] - first).Take(nodes.Length + 1).Select(extra => extra.Name).ToArray(),
				strip ? radii[column].Select(radius => Math.Min(radius, 0.03f * scale)).ToArray() : radii[column],
				topology.Chains[column].AngleLimit)
			{
				Anchor = donor.Bone,
				Column = column,
				StripPoints = strip ? topology.Chains[column].Points : [],
				GuidePoints = guide ? topology.Chains[column].Points : [],
				GuideDirections = guide ? BraidDirections(topology.Chains[column].Points,
					unit.PatchInput!.Model.TransformInfo.Matrices[donor.Bone].Values, fitted) : [],
				HeadGuide = guide && unit.PatchInput!.Geometry.Bones[donor.Bone].Name is "head" or "neck",
				FittedGuide = fitted,
				UpperHair = topology.HasUpperHair && column > 0,
				SupportedHair = topology.HasUpperHair,
			})).ToArray();
	}

	private static Vector3[] BraidDirections(Vector3[] points, IReadOnlyList<float> anchorWorld, bool fitted)
	{
		var basis = Matrix(anchorWorld);
		if (!Matrix4x4.Invert(basis, out var toLocal))
			throw new InvalidDataException("发辫锚骨的静止坐标不可逆。");
		var directions = new Vector3[points.Length];
		for (var i = 1; i < points.Length; i++)
		{
			var initial = Vector3.Normalize(points[i] - points[i - 1]);
			// Keep the root profile at the scalp and lead the free length downward.
			var down = Vector3.Lerp(initial, -Vector3.UnitZ, Math.Min(1f, i / 4f));
			if (down.LengthSquared() < 1e-8f) down = -Vector3.UnitZ;
			if (fitted) down = Vector3.Lerp(initial, Vector3.Normalize(down), 0.25f);
			directions[i] = Vector3.Normalize(Vector3.TransformNormal(down, toLocal));
		}
		return directions;
	}

	private static bool IsIasHairStrip(PartCandidate part, GeometryChainBuilder.Result topology)
		=> part.Category == PartCategory.LongHair && topology.Chains.Length > 1 && !topology.HasUpperHair;

	internal static GeometryChainBuilder.Result FitBraidGuide(GeometryChainBuilder.Result topology, Vector3 anchor)
	{
		var chain = topology.Chains.Single();
		var axis = chain.Points[^1] - chain.Points[0];
		var lengthSquared = axis.LengthSquared();
		if (lengthSquared <= topology.SeamTolerance * topology.SeamTolerance || chain.Points.Length < 5) return topology;
		var firstLod = topology.Meshes.Min(plan => plan.Mesh.Lod);
		var samples = topology.Meshes.Where(plan => plan.Mesh.Lod == firstLod)
			.SelectMany(plan => plan.Skin.Where(row => AutoSkinWeights.GuideTakeover(row.Value.Progress, row.Value.Takeover) > 0.05f)
				.Select(row => plan.Mesh.Vertices[row.Key].Position)).Distinct()
			.Select(p => (Point: p, Along: Vector3.Dot(p - chain.Points[0], axis) / lengthSquared))
			.OrderBy(s => s.Along).ToArray();
		if (samples.Length < 8) return topology;
		// Ignore isolated wisps at either end when locating the mobile cross-sections.
		var firstSection = Math.Clamp(samples[samples.Length / 50].Along, 0f, 0.5f);
		var start = Math.Clamp(Vector3.Dot(anchor - chain.Points[0], axis) / lengthSquared, 0f, firstSection);
		var end = Math.Clamp(samples[^(1 + samples.Length / 100)].Along, start + 0.1f, 1f);
		var segments = Math.Max(2, (int)MathF.Ceiling((chain.Points.Length - 1) * (end - start) / 2));
		var step = (end - start) / segments;
		var points = new Vector3[segments + 1];
		for (var i = 0; i <= segments; i++)
		{
			var t = Math.Max(firstSection, start + step * i);
			var slice = samples.Where(s => Math.Abs(s.Along - t) <= step * 0.6f).ToArray();
			if (slice.Length == 0) return topology;
			var offsets = slice.Select(s => s.Point - (chain.Points[0] + axis * s.Along)).ToArray();
			var middle = new Vector3(Median(p => p.X), Median(p => p.Y), Median(p => p.Z));
			var center = chain.Points[0] + axis * t + middle - axis * (Vector3.Dot(middle, axis) / lengthSquared);
			var root = new Vector3((anchor.X + center.X) * 0.5f, (anchor.Y + center.Y) * 0.5f, anchor.Z);
			points[i] = t <= start + step * i ? center : Vector3.Lerp(root, center, step * i / (t - start));
			float Median(Func<Vector3, float> coordinate) => offsets.Select(coordinate).Order().ElementAt(offsets.Length / 2);
		}
		var smooth = points.Select((p, i) => i == 0 || i == segments ? p :
			(points[i - 1] + 2f * p + points[i + 1]) / 4f).ToArray();
		var fittedAxis = smooth[^1] - smooth[0];
		if (fittedAxis.LengthSquared() <= topology.SeamTolerance * topology.SeamTolerance) return topology;
		var fractions = smooth.Select(p => Vector3.Dot(p - smooth[0], fittedAxis) / fittedAxis.LengthSquared()).ToArray();
		fractions[0] = 0;
		fractions[^1] = 1;
		if (fractions.Zip(fractions.Skip(1)).Any(pair => pair.Second - pair.First < 1e-5f)) return topology;
		var fitted = chain with { Points = smooth, Fractions = fractions };
		var width = Vector3.Distance(smooth[0], smooth[1]);
		// The first populated braid section is below the hair draped over the
		// shoulders. Let the original weights carry that contact area through a head turn.
		var release = Math.Max(0, (firstSection - start) / (end - start) - 0.5f / segments);
		var plans = topology.Meshes.Select(plan => plan with
		{
			Skin = plan.Skin.ToDictionary(row => row.Key, row =>
			{
				var p = plan.Mesh.Vertices[row.Key].Position;
				var t = Longitudinal(fitted, p);
				var endIndex = Array.FindIndex(fractions, 1, f => f >= t);
				var segment = endIndex - 1;
				var mix = (t - fractions[segment]) / (fractions[endIndex] - fractions[segment]);
				var center = Vector3.Lerp(smooth[segment], smooth[endIndex], mix);
				var core = AutoSkinWeights.Smooth(Math.Clamp((1.5f * width - Vector3.Distance(p, center)) / width, 0, 1));
				var scalp = AutoSkinWeights.Smooth(Math.Clamp(row.Value.Progress / 0.10f, 0, 1));
				var weight = scalp * AutoSkinWeights.Smooth(Math.Clamp((t - release) * segments / 2f, 0, 1)) *
					Math.Max(core, AutoSkinWeights.GuideTakeover(row.Value.Progress, row.Value.Takeover));
				return row.Value with { GuideTakeover = weight };
			})
		}).ToArray();
		return topology with { Chains = [fitted], Meshes = plans };
	}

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
