using System.Collections;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed record BoneMatch(string SourceName, string AdaptedName, int Vertices,
	int? IncludingChildren = null, BoneMatch[]? WeightedChildren = null);
internal sealed record SourceBoneResult(string Part, BoneMatch[] Bones);
internal sealed record LegResult(string Side, int Vertices, int SameSide, int Pelvis, string? Reason = null,
	int SourceVertices = 0, int MatchedSourceVertices = 0, IReadOnlyDictionary<string, int>? OtherBones = null)
{
	public double? Ratio => Vertices == 0 ? null : (double)SameSide / Vertices;
	public double? PelvisRatio => Vertices == 0 ? null : (double)Pelvis / Vertices;
}
internal sealed record WeightResult(int Vertices, int Invalid, int MaxInfluences, double MaxError);
internal sealed record PhysicsResult(int Bones, int Chains, bool SourceHasPhysics);
internal sealed record AlphaResult(string Material, string Texture, int SourceWidth, int SourceHeight,
	int OutputWidth, int OutputHeight, long OpaquePixels, long OpaqueKept, long TransparentPixels, long TransparentKept, string? Reason)
{
	public string? Interpretation { get; init; }
	public double? OpaqueRatio => OpaquePixels == 0 ? null : (double)OpaqueKept / OpaquePixels;
	public double? TransparentRatio => TransparentPixels == 0 ? null : (double)TransparentKept / TransparentPixels;
}

internal readonly record struct FinalInfluence(string? Bone, float Weight, int Slot = -1);
internal sealed record FinalVertex(Vec3 Position, FinalInfluence[] Influences);

internal static class RegressionMetrics
{
	public const double MinLegRatio = 0.90;
	public const double MaxWeightError = 0.0001;
	// RetargetedMeshBuilder.MaxInfluences and the canonical vec4 index/weight streams.
	public const int MaxInfluences = 4;
	public const double MinAlphaRatio = 0.999;
	internal const string ValvePrefix = "ValveBiped.Bip01_";
	private static readonly string[] RequiredParts =
	[
		"Pelvis", "Spine", "Head1", "L_Clavicle", "R_Clavicle", "L_UpperArm", "R_UpperArm",
		"L_Forearm", "R_Forearm", "L_Hand", "R_Hand", "L_Thigh", "R_Thigh", "L_Calf", "R_Calf", "L_Foot", "R_Foot"
	];

	public static SourceBoneResult[] Identify(SourceCharacter character)
	{
		var hits = new Dictionary<int, HashSet<int>>();
		for (var index = 0; index < character.Geometry.Vertices.Count; index++)
			foreach (var influence in character.Geometry.Vertices[index].Influences())
			{
				if (!hits.TryGetValue(influence.BoneIndex, out var vertices))
					hits.Add(influence.BoneIndex, vertices = []);
				vertices.Add(index);
			}
		var bones = character.Model.Bones.ToLookup(bone => bone.Name, StringComparer.OrdinalIgnoreCase);
		var children = character.Model.Bones.ToLookup(bone => bone.ParentIndex);
		var required = RequiredParts.Select(part => ValvePrefix + part).ToHashSet(StringComparer.OrdinalIgnoreCase);
		return RequiredParts.Select(part => new SourceBoneResult(part, bones[ValvePrefix + part]
			.Select(bone =>
			{
				var vertices = new HashSet<int>(hits.GetValueOrDefault(bone.Index) ?? []);
				var weighted = new List<BoneMatch>();
				var seen = new HashSet<int> { bone.Index };
				var pending = new Stack<SourceBone>(children[bone.Index]);
				while (pending.TryPop(out var child))
				{
					if (!seen.Add(child.Index) || required.Contains(child.DisplayName)) continue;
					if (hits.TryGetValue(child.Index, out var childVertices))
					{
						vertices.UnionWith(childVertices);
						weighted.Add(Direct(child));
					}
					foreach (var next in children[child.Index]) pending.Push(next);
				}
				return Direct(bone) with { IncludingChildren = vertices.Count, WeightedChildren = [.. weighted] };
			})
			.ToArray())).ToArray();

		BoneMatch Direct(SourceBone bone) => new(bone.OriginalName ?? bone.DisplayName, bone.DisplayName,
			hits.GetValueOrDefault(bone.Index)?.Count ?? 0);
	}

	public static WeightResult Weights(IEnumerable<FinalVertex> vertices)
	{
		int count = 0, invalid = 0, maxInfluences = 0;
		double maxError = 0;
		foreach (var vertex in vertices)
		{
			count++;
			var influences = vertex.Influences;
			var positive = influences.Count(influence => influence.Weight > 0);
			maxInfluences = Math.Max(maxInfluences, positive);
			var error = Math.Abs(influences.Sum(influence => (double)influence.Weight) - 1);
			var finite = double.IsFinite(error);
			if (finite) maxError = Math.Max(maxError, error);
			if (!finite || error >= MaxWeightError || positive > MaxInfluences ||
				influences.Any(influence => influence.Weight < 0 || (influence.Weight > 0 && influence.Bone is null)))
				invalid++;
		}
		return new(count, invalid, maxInfluences, maxError);
	}

	public static AlphaResult Alpha(string material, string texture, int sourceWidth, int sourceHeight,
		ReadOnlySpan<byte> sourceRgba, int width, int height, ReadOnlySpan<byte> opacity, int opaqueMin, int transparentMax,
		int sourcePixelFootprint = 1, BitArray? covered = null, float alphaFactor = 1)
	{
		if (sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0 ||
			sourceRgba.Length != (long)sourceWidth * sourceHeight * 4 ||
			(!opacity.IsEmpty && opacity.Length != (long)width * height))
			throw new InvalidDataException("底色或不透明度图的像素数与尺寸不符。");
		long opaque = 0, opaqueKept = 0, transparent = 0, transparentKept = 0;
		Span<byte> alphaLookup = stackalloc byte[256];
		for (int i = 0; i < alphaLookup.Length; i++)
			alphaLookup[i] = (byte)Math.Round(Math.Clamp(i * alphaFactor, 0, 255));
		for (var y = 0; y < sourceHeight; y += sourcePixelFootprint)
		{
			// Both images use texture-row order. Map source texel centers to the
			// output mip0 at the same UV, including diagnostics-approved resizes.
			var targetRow = (sourcePixelFootprint == 1 ? (int)(((2L * y + 1) * height) / (2L * sourceHeight))
				: y / sourcePixelFootprint) * width;
			for (var x = 0; x < sourceWidth; x += sourcePixelFootprint)
			{
				int pixel = y * sourceWidth + x;
				if (sourcePixelFootprint == 1 && covered is not null && !covered[pixel]) continue;
				var alpha = alphaLookup[sourceRgba[pixel * 4 + 3]];
				if (alpha is not (0 or 255)) continue;
				if (sourcePixelFootprint > 1 && !UniformFootprint(sourceRgba, sourceWidth, sourceHeight, x, y,
					sourcePixelFootprint, alpha, alphaLookup, covered))
					continue;
				var column = sourcePixelFootprint == 1 ? (int)(((2L * x + 1) * width) / (2L * sourceWidth)) : x / sourcePixelFootprint;
				var value = opacity.IsEmpty ? 255 : opacity[targetRow + column];
				if (alpha == 255)
				{
					opaque++;
					if (value >= opaqueMin) opaqueKept++;
				}
				else
				{
					transparent++;
					if (value <= transparentMax) transparentKept++;
				}
			}
		}
		return new(material, texture, sourceWidth, sourceHeight, width, height, opaque, opaqueKept, transparent,
			transparentKept, opaque + transparent == 0 ? "测量区域没有生效 alpha=0 或 alpha=255 的像素" : null);
	}

	private static bool UniformFootprint(ReadOnlySpan<byte> rgba, int width, int height, int x, int y, int size, byte alpha,
		ReadOnlySpan<byte> alphaLookup, BitArray? covered)
	{
		bool anyCovered = covered is null;
		for (var row = y; row < Math.Min(y + size, height); row++)
			for (var col = x; col < Math.Min(x + size, width); col++)
			{
				int pixel = row * width + col;
				if (alphaLookup[rgba[pixel * 4 + 3]] != alpha) return false;
				anyCovered |= covered?[pixel] == true;
			}
		return anyCovered;
	}

	public static PhysicsResult Physics(IEnumerable<PhysBoneSpringRig.BoneBinding> bindings,
		IReadOnlySet<string> finalBones, bool sourceHasPhysics)
	{
		// The runtime maps ValveBiped attachment names to HD2 anchors. Chain roots
		// are records whose parent is outside the spring set, regardless of alias.
		var live = bindings.Where(bone => finalBones.Contains(bone.Name))
			.GroupBy(bone => bone.Name, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First());
		return new(live.Count, live.Values.Count(bone => !live.ContainsKey(bone.ParentName)), sourceHasPhysics);
	}

	public static RegressionMetric[] MeshMetrics(LegResult[] legs, WeightResult weights, PhysicsResult physics)
	{
		var legStatus = legs.Any(leg => leg.SourceVertices > 0 &&
			(leg.SameSide + leg.SourceVertices - leg.MatchedSourceVertices) < leg.SourceVertices * MinLegRatio)
			? RegressionStatus.Fail
			: legs.Any(leg => leg.SourceVertices == 0 || leg.SameSide < leg.SourceVertices * MinLegRatio)
				? RegressionStatus.Unavailable : RegressionStatus.Pass;
		var legValues = new Dictionary<string, double>();
		foreach (var leg in legs.Where(leg => leg.Ratio.HasValue))
		{
			legValues.Add($"{leg.Side}.sameSide", leg.Ratio!.Value);
			legValues.Add($"{leg.Side}.pelvis", leg.PelvisRatio!.Value);
		}
		return
		[
			new("双腿独立", legStatus, string.Join("，", legs.Select(leg => leg.Reason is { } reason
				? $"{leg.Side} {reason}" : $"{leg.Side} {RegressionReport.Percent(leg.Ratio)} / 骨盆 {RegressionReport.Percent(leg.PelvisRatio)}" +
					$"（源对应 {leg.MatchedSourceVertices}/{leg.SourceVertices}）")), legValues),
			new("权重合法", weights.Vertices == 0 ? RegressionStatus.Unavailable : weights.Invalid == 0 ? RegressionStatus.Pass : RegressionStatus.Fail,
				weights.Vertices == 0 ? "无可见蒙皮顶点" : $"{weights.Invalid}/{weights.Vertices} 异常，最多 {weights.MaxInfluences} 影响",
				weights.Vertices == 0 ? null : new() { ["invalid"] = weights.Invalid, ["maxError"] = weights.MaxError }),
			new("物理链", physics.SourceHasPhysics && (physics.Bones == 0 || physics.Chains == 0) ? RegressionStatus.Fail : RegressionStatus.Pass,
				$"{physics.Bones} 骨 / {physics.Chains} 链", new() { ["bones"] = physics.Bones, ["chains"] = physics.Chains })
		];
	}
}
