using System.Globalization;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2ModCli.Regression;

/// <summary>
/// IAS 角色包（自带比例骨架）的离线评审指标。没有源模型，所有判定只依赖最终补丁里的骨架和权重，
/// 动作回放沿用 <see cref="RegressionMotion"/>，因此与 <c>source regress</c> 的数字可直接对照。
/// </summary>
internal static class RegressionIas
{
	internal const string HandOffsetName = "持枪手腕偏移(参考)";
	internal const string FingerDistanceName = "手指到骨距离(参考)";
	private static readonly string[] Sides = ["l", "r"];

	/// <summary>
	/// 给每套骨架挂上 IAS 独立骨架资料：伴生包里有该 Unit 的 rigbin 且槽位数吻合就用它，否则按 Unit 自己的变换表推出。
	/// 返回使用资料文件的骨架数和推出的骨架数。
	/// </summary>
	public static (int FromCompanion, int Derived) AttachProfiles(IReadOnlyList<RegressionSurface> surfaces,
		IReadOnlyDictionary<ulong, IasRigProfile>? companion)
	{
		int fromCompanion = 0, derived = 0;
		foreach (var group in surfaces.GroupBy(surface => surface.Rig))
		{
			var rig = group.Key;
			if (companion is not null && group.Select(surface => surface.Unit).Distinct()
				.Select(unit => companion.GetValueOrDefault(unit)).FirstOrDefault(profile => profile is not null) is { } profile &&
				profile.PaletteSlots == rig.Info.Matrices.Count)
			{
				rig.Independent = profile;
				fromCompanion++;
			}
			else
			{
				rig.Independent = DeriveProfile(rig.Rig);
				derived++;
			}
		}
		return (fromCompanion, derived);
	}

	/// <summary>由 Unit 自带的变换表推出骨架资料：每个槽位一个节点，父子关系取变换表。</summary>
	internal static IasRigProfile DeriveProfile(Hd2Rig rig) => new([],
		rig.Bones.Select((bone, index) => new IasRigNode(bone.DisplayName,
			bone.ParentIndex >= 0 && bone.ParentIndex < index ? bone.ParentIndex : -1, -1, index, 0, bone.WorldBind)).ToArray())
	{
		PaletteSlots = rig.Bones.Count
	};

	/// <summary>
	/// 膝下顶点的“腿独立”判定：按骨架几何（膝、踝连线）把膝下顶点分到左右腿，看主权重骨是否属于同侧腿，
	/// 与 <c>source regress</c> 的“同侧占比 / 骨盆占比”同口径。同时选出脚面顶点供步行跟随使用。
	/// </summary>
	public static (LegResult[] Legs, RegressionMetric Metric, IReadOnlyList<RegressionLegs.FootVertex> Feet) MeasureLegs(
		IReadOnlyList<RegressionSurface> surfaces)
	{
		var total = Sides.ToDictionary(side => side, _ => 0);
		var same = Sides.ToDictionary(side => side, _ => 0);
		var pelvis = Sides.ToDictionary(side => side, _ => 0);
		var others = Sides.ToDictionary(side => side, _ => new Dictionary<string, int>());
		var feet = new List<RegressionLegs.FootVertex>();
		foreach (var surface in surfaces)
		{
			var rig = surface.Rig.Rig;
			var legs = Sides.Select(side => (Side: side, Knee: rig.Find(side + "_knee"), Ankle: rig.Find(side + "_foot"))).ToArray();
			if (legs.Any(leg => leg.Knee is null || leg.Ankle is null)) continue;
			for (var index = 0; index < surface.Vertices.Length; index++)
			{
				var vertex = surface.Vertices[index];
				var candidates = legs.Select(leg => (leg.Side, leg.Ankle, Distance: LegAxisDistance(vertex.Position, leg.Knee!.WorldOrigin,
					leg.Ankle!.WorldOrigin))).Where(leg => leg.Distance is not null).OrderBy(leg => leg.Distance).ToArray();
				if (candidates.Length == 0) continue;
				var owner = candidates[0];
				var dominant = RegressionLegs.Dominant(vertex);
				var isSame = dominant.Slot >= 0 && RegressionLegs.TargetLegSide(rig, dominant.Slot) == owner.Side;
				total[owner.Side]++;
				if (isSame) same[owner.Side]++;
				else others[owner.Side][dominant.Bone ?? "(无)"] = others[owner.Side].GetValueOrDefault(dominant.Bone ?? "(无)") + 1;
				if (dominant.Bone == "hips") pelvis[owner.Side]++;
				if (vertex.Position.Z <= owner.Ankle!.WorldOrigin.Z) feet.Add(new(surface, index, owner.Side));
			}
		}

		var results = Sides.Select(side => new LegResult(side.ToUpperInvariant(), total[side], same[side], pelvis[side],
			total[side] == 0 ? "没有膝下顶点" : null, total[side], total[side],
			others[side].OrderByDescending(row => row.Value).Take(8).ToDictionary(row => row.Key, row => row.Value))).ToArray();
		var values = new Dictionary<string, double>();
		foreach (var leg in results.Where(leg => leg.Ratio.HasValue))
		{
			values.Add($"{leg.Side}.sameSide", leg.Ratio!.Value);
			values.Add($"{leg.Side}.pelvis", leg.PelvisRatio!.Value);
		}
		var status = results.Any(leg => leg.Vertices == 0) ? RegressionStatus.Unavailable
			: results.Any(leg => leg.Ratio < RegressionMetrics.MinLegRatio) ? RegressionStatus.Fail : RegressionStatus.Pass;
		var metric = new RegressionMetric("双腿独立", status, string.Join("，", results.Select(leg => leg.Reason is { } reason
			? $"{leg.Side} {reason}" : $"{leg.Side} {RegressionReport.Percent(leg.Ratio)} / 骨盆 {RegressionReport.Percent(leg.PelvisRatio)}（膝下 {leg.Vertices} 顶点）"))
			+ "；按骨架几何分侧，无源模型对应", values);
		return (results, metric, feet);
	}

	// A vertex belongs to a leg when it is below the knee and horizontally close to the knee-to-ankle axis.
	// Skirts, capes and hair hanging past the knee are far from the axis and do not enter the denominator.
	private static double? LegAxisDistance(Vec3 point, Vec3 knee, Vec3 ankle)
	{
		var shin = knee.Z - ankle.Z;
		if (shin <= 0 || point.Z > knee.Z) return null;
		var t = Math.Clamp((knee.Z - point.Z) / shin, 0, 1.5);
		var axis = knee + (ankle - knee) * t;
		var horizontal = Math.Sqrt((point.X - axis.X) * (point.X - axis.X) + (point.Y - axis.Y) * (point.Y - axis.Y));
		return horizontal <= 0.6 * shin ? horizontal : null;
	}

	/// <summary>
	/// 手指网格到所属指骨线段的距离（毫米）：顶点主权重骨是指骨时，取该骨到其首个指骨子骨（末节取与父骨等长的延伸）
	/// 的线段。分别在绑定姿势和持枪姿势下统计，持枪姿势用蒙皮后的顶点对刚性姿态线段，反映权重混杂造成的偏离。参考项，不判失败。
	/// </summary>
	public static RegressionMetric FingerDistance(IReadOnlyList<RegressionSurface> surfaces,
		Dictionary<RegressionRig, Mat4[]> rifle)
	{
		var bind = new List<double>();
		var gripping = new List<double>();
		var perBone = new Dictionary<string, List<double>>();
		foreach (var surface in surfaces)
		{
			var rig = surface.Rig.Rig;
			var palette = rifle[surface.Rig];
			var segments = new Dictionary<int, (Vec3 Head, Vec3 Tail)?>();
			foreach (var vertex in surface.Vertices)
			{
				var dominant = RegressionLegs.Dominant(vertex);
				if (dominant.Slot < 0 || dominant.Bone is null || !dominant.Bone.Contains("_finger", StringComparison.Ordinal)) continue;
				if (!segments.TryGetValue(dominant.Slot, out var segment))
					segments.Add(dominant.Slot, segment = Segment(rig, dominant.Slot));
				if (segment is not { } line) continue;
				var distance = 1000 * DistanceToSegment(vertex.Position, line.Head, line.Tail);
				bind.Add(distance);
				if (!perBone.TryGetValue(dominant.Bone, out var list)) perBone.Add(dominant.Bone, list = []);
				list.Add(distance);
				var pose = palette[dominant.Slot];
				gripping.Add(1000 * DistanceToSegment(RegressionMotion.Skin(vertex, palette),
					pose.TransformPoint(line.Head), pose.TransformPoint(line.Tail)));
			}
		}
		if (bind.Count == 0)
			return new(FingerDistanceName, RegressionStatus.Unavailable, "没有主权重为指骨的顶点");
		bind.Sort();
		gripping.Sort();
		var values = new Dictionary<string, double>
		{
			["count"] = bind.Count, ["bind.p95"] = Percentile(bind), ["bind.max"] = bind[^1],
			["rifle.p95"] = Percentile(gripping), ["rifle.max"] = gripping[^1]
		};
		var worst = perBone.Select(row => (row.Key, Max: row.Value.Max())).OrderByDescending(row => row.Max).Take(3);
		return new(FingerDistanceName, RegressionStatus.Pass, string.Create(CultureInfo.InvariantCulture,
			$"{bind.Count} 顶点；绑定 P95 {values["bind.p95"]:F1} mm，最大 {values["bind.max"]:F1} mm；持枪 P95 {values["rifle.p95"]:F1} mm，最大 {values["rifle.max"]:F1} mm；偏离最大 {string.Join("、", worst.Select(row => $"{row.Key} {row.Max:F1}"))}；参考项不判失败"), values);
	}

	private static double Percentile(List<double> sorted) => sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1];

	private static (Vec3 Head, Vec3 Tail)? Segment(Hd2Rig rig, int slot)
	{
		var bone = rig.Bones[slot];
		var child = rig.Bones.FirstOrDefault(other => other.Index != slot && other.ParentIndex == slot && other.Name?.Contains("_finger", StringComparison.Ordinal) == true);
		if (child is not null) return (bone.WorldOrigin, child.WorldOrigin);
		if (bone.ParentIndex >= 0 && bone.ParentIndex < rig.Bones.Count && bone.ParentIndex != slot)
			return (bone.WorldOrigin, bone.WorldOrigin + (bone.WorldOrigin - rig.Bones[bone.ParentIndex].WorldOrigin));
		return null;
	}

	private static double DistanceToSegment(Vec3 point, Vec3 head, Vec3 tail)
	{
		var line = tail - head;
		var length2 = Vec3.Dot(line, line);
		var t = length2 > 1e-12 ? Math.Clamp(Vec3.Dot(point - head, line) / length2, 0, 1) : 0;
		return Vec3.Distance(point, head + line * t);
	}
}
