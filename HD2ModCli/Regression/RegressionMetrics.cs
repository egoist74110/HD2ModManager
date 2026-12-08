using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed record BoneMatch(string SourceName, string AdaptedName, int Vertices);
internal sealed record SourceBoneResult(string Part, BoneMatch[] Bones);
internal sealed record LegResult(string Side, int Vertices, int SameSide, int Pelvis, string? Reason = null)
{
	public double? Ratio => Vertices == 0 ? null : (double)SameSide / Vertices;
	public double? PelvisRatio => Vertices == 0 ? null : (double)Pelvis / Vertices;
}
internal sealed record WeightResult(int Vertices, int Invalid, int MaxInfluences, double MaxError);
internal sealed record PhysicsResult(int Bones, int Chains, bool SourceHasPhysics);
internal sealed record AlphaResult(string Material, string Texture, int SourceWidth, int SourceHeight,
	int OutputWidth, int OutputHeight, long OpaquePixels, long OpaqueKept, long TransparentPixels, long TransparentKept, string? Reason)
{
	public double? OpaqueRatio => OpaquePixels == 0 ? null : (double)OpaqueKept / OpaquePixels;
	public double? TransparentRatio => TransparentPixels == 0 ? null : (double)TransparentKept / TransparentPixels;
}

internal readonly record struct FinalInfluence(string? Bone, float Weight);
internal sealed record FinalVertex(Vec3 Position, FinalInfluence[] Influences);

internal static class RegressionMetrics
{
	public const double MinLegRatio = 0.90;
	public const double MaxWeightError = 0.0001;
	// RetargetedMeshBuilder.MaxInfluences and the canonical vec4 index/weight streams.
	public const int MaxInfluences = 4;
	public const double MinAlphaRatio = 0.999;
	private const string ValvePrefix = "ValveBiped.Bip01_";
	private static readonly string[] RequiredParts =
	[
		"Pelvis", "Spine", "Head1", "L_Clavicle", "R_Clavicle", "L_UpperArm", "R_UpperArm",
		"L_Forearm", "R_Forearm", "L_Hand", "R_Hand", "L_Thigh", "R_Thigh", "L_Calf", "R_Calf", "L_Foot", "R_Foot"
	];

	public static SourceBoneResult[] Identify(SourceCharacter character)
	{
		var hits = new Dictionary<int, int>();
		foreach (var vertex in character.Geometry.Vertices)
			foreach (var index in vertex.Influences().Select(weight => weight.BoneIndex).Distinct())
				hits[index] = hits.GetValueOrDefault(index) + 1;
		var bones = character.Model.Bones.ToLookup(bone => bone.Name, StringComparer.OrdinalIgnoreCase);
		return RequiredParts.Select(part => new SourceBoneResult(part, bones[ValvePrefix + part]
			.Select(bone => new BoneMatch(bone.OriginalName ?? bone.DisplayName, bone.DisplayName, hits.GetValueOrDefault(bone.Index)))
			.ToArray())).ToArray();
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

	public static LegResult[] Legs(IEnumerable<FinalVertex> vertices, Vec3? leftKnee, Vec3? rightKnee)
	{
		if (leftKnee is not { } left || rightKnee is not { } right || left.X == right.X)
			return [new("L", 0, 0, 0, "缺少可区分的膝骨绑定位置"), new("R", 0, 0, 0, "缺少可区分的膝骨绑定位置")];
		int[] count = new int[2], same = new int[2], pelvis = new int[2];
		foreach (var vertex in vertices)
		{
			var side = Math.Abs(vertex.Position.X - left.X) <= Math.Abs(vertex.Position.X - right.X) ? 0 : 1;
			if (vertex.Position.Z > (side == 0 ? left.Z : right.Z)) continue;
			count[side]++;
			var dominant = vertex.Influences.OrderByDescending(influence => influence.Weight).FirstOrDefault();
			if (!(dominant.Weight > 0)) continue;
			if (dominant.Bone == "hips") pelvis[side]++;
			if (side == 0 ? dominant.Bone is "l_knee" or "l_foot" or "l_ball" or "l_toe"
				: dominant.Bone is "r_knee" or "r_foot" or "r_ball" or "r_toe")
				same[side]++;
		}
		return [Result(0, "L"), Result(1, "R")];

		LegResult Result(int index, string side) => new(side, count[index], same[index], pelvis[index],
			count[index] == 0 ? "没有该侧膝盖以下的可见网格顶点" : null);
	}

	public static AlphaResult Alpha(string material, string texture, int sourceWidth, int sourceHeight,
		ReadOnlySpan<byte> sourceRgba, int width, int height, ReadOnlySpan<byte> opacity, int opaqueMin, int transparentMax)
	{
		if (sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0 ||
			sourceRgba.Length != (long)sourceWidth * sourceHeight * 4 ||
			(!opacity.IsEmpty && opacity.Length != (long)width * height))
			throw new InvalidDataException("底色或不透明度图的像素数与尺寸不符。");
		long opaque = 0, opaqueKept = 0, transparent = 0, transparentKept = 0;
		for (var y = 0; y < sourceHeight; y++)
		{
			// Both images use texture-row order. Map source texel centers to the
			// output mip0 at the same UV, including diagnostics-approved resizes.
			var targetRow = (int)(((2L * y + 1) * height) / (2L * sourceHeight)) * width;
			for (var x = 0; x < sourceWidth; x++)
			{
				var alpha = sourceRgba[((y * sourceWidth + x) * 4) + 3];
				if (alpha is not (0 or 255)) continue;
				var value = opacity.IsEmpty ? 255 : opacity[targetRow + (int)(((2L * x + 1) * width) / (2L * sourceWidth))];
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
			transparentKept, opaque + transparent == 0 ? "源图没有 alpha=0 或 alpha=255 的像素" : null);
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
		var legStatus = legs.Any(leg => leg.Ratio < MinLegRatio) ? RegressionStatus.Fail
			: legs.Any(leg => leg.Ratio is null) ? RegressionStatus.Unavailable : RegressionStatus.Pass;
		var legValues = new Dictionary<string, double>();
		foreach (var leg in legs.Where(leg => leg.Ratio.HasValue))
		{
			legValues.Add($"{leg.Side}.sameSide", leg.Ratio!.Value);
			legValues.Add($"{leg.Side}.pelvis", leg.PelvisRatio!.Value);
		}
		return
		[
			new("双腿独立", legStatus, string.Join("，", legs.Select(leg => leg.Reason is { } reason
				? $"{leg.Side} {reason}" : $"{leg.Side} {RegressionReport.Percent(leg.Ratio)} / 骨盆 {RegressionReport.Percent(leg.PelvisRatio)}")), legValues),
			new("权重合法", weights.Vertices == 0 ? RegressionStatus.Unavailable : weights.Invalid == 0 ? RegressionStatus.Pass : RegressionStatus.Fail,
				weights.Vertices == 0 ? "无可见蒙皮顶点" : $"{weights.Invalid}/{weights.Vertices} 异常，最多 {weights.MaxInfluences} 影响",
				weights.Vertices == 0 ? null : new() { ["invalid"] = weights.Invalid, ["maxError"] = weights.MaxError }),
			new("物理链", physics.SourceHasPhysics && (physics.Bones == 0 || physics.Chains == 0) ? RegressionStatus.Fail : RegressionStatus.Pass,
				$"{physics.Bones} 骨 / {physics.Chains} 链", new() { ["bones"] = physics.Bones, ["chains"] = physics.Chains })
		];
	}
}
