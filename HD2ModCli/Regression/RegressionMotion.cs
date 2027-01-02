using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed class RegressionMotion
{
	internal const int WalkFps = 60;
	// P0 batch 3, left/right P95 in mm: Luo Tianyi 7.29/8.49, Alda 2.39/3.24,
	// Cartethyia 5.74/7.10, Gemini 17.92/20.75, Miku 2.96/3.93,
	// Nanachi 10.39/12.49, Urara Zoey 0.00/0.00. Toe roll and mixed ankle
	// weights can move individual vertices further (largest sample max: 45.11 mm).
	// Keep the 30 mm P95 limit and report maxima separately to expose those tails.
	private const double WalkP95LimitMm = 30;
	private const string HandStretchName = "手部拉伸";
	private const string ArmStretchName = "手臂拉伸";
	internal static readonly string[] MetricNames = ["肩缝站姿", "持枪手腕", HandStretchName, ArmStretchName, "步行跟随", "足底定位", "腿段弯曲"];
	private static readonly string[] Sides = ["l", "r"];
	private readonly Hd2Rig avatar;

	private RegressionMotion(Hd2Rig avatar, Dictionary<uint, Mat4> stand, Dictionary<uint, Mat4> rifle,
		Dictionary<uint, Mat4>[] walk)
	{
		this.avatar = avatar;
		Stand = stand;
		Rifle = rifle;
		Walk = walk;
	}

	public Dictionary<uint, Mat4> Stand { get; }
	public Dictionary<uint, Mat4> Rifle { get; }
	public Dictionary<uint, Mat4>[] Walk { get; }

	public static async Task<RegressionMotion> ReadAsync(string gameData, UnitBoneNames names, CancellationToken token)
	{
		var game = new GameDataPackageResolver(gameData);
		var motion = await IasFitMotion.ReadAsync(game, token).ConfigureAwait(false);
		var transforms = await new CanonicalAvatarRigReader(game).ReadTransformInfoAsync(cancellationToken: token).ConfigureAwait(false);
		var rig = Hd2RigReader.FromTransformInfo(transforms, names);
		var duration = motion.Duration(IasFitMotion.Action.Walk);
		var frames = (int)Math.Ceiling(duration * WalkFps);
		var walk = Enumerable.Range(0, frames + 1).Select(frame =>
			motion.Sample(IasFitMotion.Action.Walk, Math.Min(1, frame / (WalkFps * duration)))).ToArray();
		return new(rig, motion.Sample(IasFitMotion.Action.Stand, 0), motion.Sample(IasFitMotion.Action.Rifle, 0), walk);
	}

	/// <param name="stockProportions">
	/// 默认 true：模型已拟合到原版骨架，肩缝和持枪手腕直接与原版对照。
	/// false 用于 IAS 自带比例的骨架：这两项不适用，其余指标不变。
	/// </param>
	public RegressionMetric[] Measure(IReadOnlyList<RegressionSurface> surfaces,
		IReadOnlyList<RegressionLegs.FootVertex> feet, CancellationToken token, bool stockProportions = true)
	{
		var rigs = surfaces.Select(surface => surface.Rig).Distinct().ToDictionary(rig => rig, rig => rig.CreateSkin());
		var stand = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(Stand));
		var rifle = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(Rifle));
		return
		[
			stockProportions ? AnchorMetric(MetricNames[0], "shoulder", Stand, stand, seam: true)
				: new(MetricNames[0], RegressionStatus.Unavailable, "IAS 自带比例，不与原版站姿比对"),
			stockProportions ? AnchorMetric(MetricNames[1], "hand", Rifle, rifle, seam: false)
				: new(MetricNames[1], RegressionStatus.Unavailable, "IAS 自带比例，见持枪手腕偏移（参考）"),
			.. Stretch(surfaces, stand, rifle, token),
			WalkFollow(feet, rigs, token),
			FootPlacement(feet),
			LegBending(surfaces, rigs, token)
		];
	}

	public Dictionary<RegressionRig, Mat4[]> RiflePalettes(IReadOnlyList<RegressionSurface> surfaces) =>
		surfaces.Select(surface => surface.Rig).Distinct().ToDictionary(rig => rig, rig => rig.CreateSkin().Palette(Rifle));

	/// <summary>
	/// 持枪姿势下，骨架自身手关节位置与原版手关节位置的距离。IAS 运行时有手部 IK 补偿，离线回放没有，
	/// 所以只作参考，不判失败。
	/// </summary>
	public RegressionMetric HandOffsets(Dictionary<RegressionRig, Mat4[]> rifle)
	{
		var values = new Dictionary<string, double>();
		foreach (var side in Sides)
		{
			var name = side + "_hand";
			if (avatar.Find(name) is not { } original || !Rifle.TryGetValue(Hd2NameHash.Of(name), out var delta)) continue;
			var stock = delta.TransformPoint(original.WorldOrigin);
			var distances = rifle.Where(row => row.Key.Rig.Find(name) is not null)
				.Select(row => 1000 * Vec3.Distance(row.Value[row.Key.Rig.Find(name)!.Index].TransformPoint(row.Key.Rig.Find(name)!.WorldOrigin), stock)).ToArray();
			if (distances.Length > 0) values.Add(side, distances.Max());
		}
		return new(RegressionIas.HandOffsetName, values.Count == 2 ? RegressionStatus.Pass : RegressionStatus.Unavailable,
			"持枪时手腕相对原版手腕，" + string.Join(" / ", Sides.Select(side => values.TryGetValue(side, out var mm)
				? FormattableString.Invariant($"{side.ToUpperInvariant()} {mm:F1} mm") : $"{side.ToUpperInvariant()} —")) +
			"；IAS 运行时有手部 IK，离线回放没有，不计失败", values);
	}

	private RegressionMetric AnchorMetric(string name, string joint, Dictionary<uint, Mat4> pose,
		Dictionary<RegressionRig, Mat4[]> palettes, bool seam)
	{
		var values = new Dictionary<string, double>();
		foreach (var side in Sides)
		{
			var jointName = side + "_" + joint;
			var collarName = side + "_clavicle";
			if (avatar.Find(jointName) is not { } original || !pose.TryGetValue(Hd2NameHash.Of(jointName), out var gameDelta))
				continue;
			var originalAnchor = Anchor(original.WorldOrigin, gameDelta, pose.GetValueOrDefault(Hd2NameHash.Of(collarName)));
			var distances = new List<double>();
			foreach (var (rig, palette) in palettes)
			{
				if (rig.Rig.Find(jointName) is not { } bone || (seam && rig.Rig.Find(collarName) is null)) continue;
				var collar = rig.Rig.Find(collarName);
				var readback = Anchor(bone.WorldOrigin, palette[bone.Index], collar is null ? null : palette[collar.Index]);
				distances.Add(1000 * Vec3.Distance(readback, originalAnchor));
			}
			if (distances.Count > 0) values.Add(side, distances.Max());
		}
		return new(name, values.Values.Any(value => value >= 1) ? RegressionStatus.Fail :
			values.Count == 2 ? RegressionStatus.Pass : RegressionStatus.Unavailable,
			"仅检查骨架，" + string.Join(" / ", Sides.Select(side => values.TryGetValue(side, out var mm) ? FormattableString.Invariant($"{side.ToUpperInvariant()} {mm:F3} mm") : $"{side.ToUpperInvariant()} —")), values);

		Vec3 Anchor(Vec3 point, Mat4 jointDelta, Mat4? collarDelta) =>
			jointDelta.TransformPoint(seam ? NativeArmFit.ShoulderAnchor(point, collarDelta, jointDelta) : point);
	}

	private sealed class EdgeStretch
	{
		public int Count { get; private set; }
		public int Over { get; private set; }
		public int Under { get; private set; }
		public double Max { get; private set; }

		public void Add(double ratio)
		{
			Count++;
			if (ratio > 3) Over++;
			if (ratio < 1d / 3) Under++;
			Max = Math.Max(Max, ratio);
		}

		public bool Failed(bool checkCompression) => Over > 0 || (checkCompression && Under > 0);

		public string Report(Dictionary<string, double> values, string key, bool checkCompression)
		{
			if (Count == 0) return "无符合条件的边";
			values.Add(key + ".over3", Over);
			values.Add(key + ".max", Max);
			if (!checkCompression) return FormattableString.Invariant($"{Over}/{Count}，最大 {Max:F2}×");
			values.Add(key + ".underThird", Under);
			return FormattableString.Invariant($"拉长 {Over}/{Count}，最大 {Max:F2}×，压扁 {Under}");
		}
	}

	private static RegressionMetric[] Stretch(IReadOnlyList<RegressionSurface> surfaces,
		Dictionary<RegressionRig, Mat4[]> stand, Dictionary<RegressionRig, Mat4[]> rifle, CancellationToken token)
	{
		// All source formats have already mapped their skin weights to the HD2 rig.
		var seen = new Dictionary<(ulong Unit, Vec3 A, Vec3 B, Vec3 StandA, Vec3 StandB, Vec3 RifleA, Vec3 RifleB), int>();
		EdgeStretch[] standingEdges = [new(), new(), new()]; // Fingers, left arm, right arm.
		EdgeStretch[] grippingEdges = [new(), new(), new()];
		foreach (var surface in surfaces)
		{
			token.ThrowIfCancellationRequested();
			var regions = surface.Vertices.Select(StretchRegions).ToArray();
			if (!regions.Any(region => region != 0)) continue;
			var standing = surface.Vertices.Select(vertex => Skin(vertex, stand[surface.Rig])).ToArray();
			var gripping = surface.Vertices.Select(vertex => Skin(vertex, rifle[surface.Rig])).ToArray();
			foreach (var (a, b, c) in surface.Faces)
			{
				MeasureEdge(a, b);
				MeasureEdge(b, c);
				MeasureEdge(c, a);
			}

			void MeasureEdge(int a, int b)
			{
				var mask = regions[a] | regions[b];
				if (mask == 0) return;
				var pa = surface.Vertices[a].Position;
				var pb = surface.Vertices[b].Position;
				var bind = Vec3.Distance(pa, pb);
				if (bind <= 0.001) return;
				if ((pa.X, pa.Y, pa.Z).CompareTo((pb.X, pb.Y, pb.Z)) > 0) (a, b, pa, pb) = (b, a, pb, pa);
				var key = (surface.Unit, pa, pb, standing[a], standing[b], gripping[a], gripping[b]);
				var counted = seen.GetValueOrDefault(key);
				mask &= ~counted;
				if (mask == 0) return;
				seen[key] = counted | mask;
				var standRatio = Vec3.Distance(standing[a], standing[b]) / bind;
				var rifleRatio = Vec3.Distance(gripping[a], gripping[b]) / bind;
				for (int region = 0; region < standingEdges.Length; region++)
				{
					if ((mask & (1 << region)) == 0) continue;
					standingEdges[region].Add(standRatio);
					grippingEdges[region].Add(rifleRatio);
				}
			}
		}

		var hands = new Dictionary<string, double>();
		var handStatus = Status([0], compression: false);
		var arms = new Dictionary<string, double>();
		return
		[
			new(HandStretchName, handStatus, handStatus == RegressionStatus.Unavailable
				? "没有满足长度及指骨权重筛选的边" : Poses(0, hands, "", compression: false), hands),
			new(ArmStretchName, Status([1, 2], compression: true),
				$"L {Poses(1, arms, "l.", compression: true)}；R {Poses(2, arms, "r.", compression: true)}", arms)
		];

		string Poses(int region, Dictionary<string, double> values, string prefix, bool compression) =>
			$"站 {standingEdges[region].Report(values, prefix + "stand", compression)} / 枪 {grippingEdges[region].Report(values, prefix + "rifle", compression)}";

		RegressionStatus Status(int[] regions, bool compression) =>
			regions.Any(region => standingEdges[region].Failed(compression) || grippingEdges[region].Failed(compression))
				? RegressionStatus.Fail
				: regions.All(region => standingEdges[region].Count > 0) ? RegressionStatus.Pass : RegressionStatus.Unavailable;
	}

	private static int StretchRegions(FinalVertex vertex)
	{
		double fingers = 0, left = 0, right = 0;
		foreach (var influence in vertex.Influences)
		{
			var bone = influence.Bone;
			if (bone is null) continue;
			if (bone.Contains("_finger", StringComparison.Ordinal)) fingers += influence.Weight;
			if (bone.Length < 3 || bone[1] != '_' || bone[0] is not ('l' or 'r')) continue;
			if (bone.AsSpan(2) is not ("clavicle" or "shoulder" or "upper_arm" or "upperarm" or "forearm" or "elbow"
				or "shoulder_twist" or "upperarm_twist" or "forearm_twist" or "elbow_twist" or "hand_twist")) continue;
			if (bone[0] == 'l') left += influence.Weight;
			else right += influence.Weight;
		}
		return (fingers > 0.08 ? 1 : 0) | (left > 0.30f ? 2 : 0) | (right > 0.30f ? 4 : 0);
	}

	internal static RegressionMetric FootPlacement(IReadOnlyList<RegressionLegs.FootVertex> feet)
	{
		var summaries = new List<string>();
		var values = new Dictionary<string, double>();
		var status = RegressionStatus.Pass;
		foreach (var side in Sides)
		{
			var offsets = new List<double>();
			foreach (var foot in feet.Where(f => f.Side == side))
			{
				var rig = foot.Surface.Rig.Rig;
				if (rig.Find(side + "_foot") is not { } ankle || rig.Find(side + "_knee") is not { } knee) continue;
				var shin = knee.WorldOrigin.Z - ankle.WorldOrigin.Z;
				if (shin > 0) offsets.Add((foot.Surface.Vertices[foot.Index].Position.Z - ankle.WorldOrigin.Z) / shin);
			}
			if (offsets.Count == 0)
			{
				if (status == RegressionStatus.Pass) status = RegressionStatus.Unavailable;
				summaries.Add($"{side} 缺少源脚面对应点");
				continue;
			}
			offsets.Sort();
			var sole = offsets[(offsets.Count - 1) / 100];
			if (sole >= .5 || sole <= -1) status = RegressionStatus.Fail;
			values[side + ".error"] = Math.Abs(sole);
			summaries.Add($"{side} 足底相对踝高 {sole:F2} 倍小腿长");
		}
		return new("足底定位", status, string.Join(" / ", summaries), values);
	}

	private RegressionMetric WalkFollow(IReadOnlyList<RegressionLegs.FootVertex> feet,
		Dictionary<RegressionRig, IasFitRig> rigs, CancellationToken token)
	{
		var samples = feet.Select(foot => (foot, ankle: foot.Surface.Rig.Rig.Find(foot.Side + "_foot")))
			.Where(item => item.ankle is not null).ToArray();
		var deviations = samples.GroupBy(item => item.foot.Side)
			.ToDictionary(group => group.Key, group => new List<double>(group.Count() * Walk.Length));
		foreach (var frame in Walk)
		{
			token.ThrowIfCancellationRequested();
			var palettes = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(frame));
			foreach (var (foot, ankle) in samples)
			{
				var palette = palettes[foot.Surface.Rig];
				var vertex = foot.Surface.Vertices[foot.Index];
				var expected = palette[ankle!.Index].TransformPoint(vertex.Position);
				var mm = 1000 * Vec3.Distance(expected, Skin(vertex, palette));
				deviations[foot.Side].Add(mm);
			}
		}
		var values = new Dictionary<string, double>();
		var summaries = new List<string>();
		bool failed = false;
		foreach (var side in Sides)
		{
			var label = side.ToUpperInvariant();
			if (!deviations.TryGetValue(side, out var distances) || distances.Count == 0)
			{
				summaries.Add($"{label} —");
				continue;
			}
			distances.Sort();
			// Nearest-rank percentile over all vertex/frame pairs on this side.
			var p95 = distances[(int)Math.Ceiling(distances.Count * 0.95) - 1];
			var max = distances[^1];
			values.Add(side + ".p95", p95);
			values.Add(side, max); // Preserve the batch 2 maximum for baseline comparison.
			failed |= p95 > WalkP95LimitMm;
			summaries.Add(FormattableString.Invariant($"{label} P95 {p95:F2} mm，最大 {max:F2} mm"));
		}
		return new(MetricNames[4], failed ? RegressionStatus.Fail : values.Count == 4 ? RegressionStatus.Pass : RegressionStatus.Unavailable,
			FormattableString.Invariant($"{Walk.Length} 帧，P95 ≤ {WalkP95LimitMm} mm，") + string.Join(" / ", summaries), values);
	}

	// 鞋能跟脚并不代表腿没弯。每帧在绑定态选定的中段比较实际表面与所属骨刚性随动的差值。
	private RegressionMetric LegBending(IReadOnlyList<RegressionSurface> surfaces,
		Dictionary<RegressionRig, IasFitRig> rigs, CancellationToken token)
	{
		var samples = new Dictionary<string, List<(RegressionRig Rig, FinalVertex Vertex, int Slot, double Length)>>();
		foreach (var side in Sides)
		foreach (var (start, end) in new[] { ("thigh", "knee"), ("knee", "foot") })
		{
			var key = side + "_" + start;
			var points = samples[key] = [];
			foreach (var surface in surfaces)
			{
				var rig = surface.Rig.Rig;
				if (rig.Find(key) is not { } a || rig.Find(side + "_" + end) is not { } b) continue;
				var axis = b.WorldOrigin - a.WorldOrigin;
				var length = axis.Length;
				if (length < 1e-6) continue;
				foreach (var v in surface.Vertices)
				{
					var delta = v.Position - a.WorldOrigin;
					var t = Vec3.Dot(delta, axis) / (length * length);
					if (t is < .4 or > .65 || (delta - axis * t).Length > .23 * length) continue;
					double weight = 0;
					foreach (var w in v.Influences)
						if (w.Slot == a.Index || w.Slot == b.Index) weight += w.Weight;
					if (weight > .9) points.Add((surface.Rig, v, a.Index, length));
				}
			}
		}
		var peaks = new Dictionary<string, double>();
		var worst = new Dictionary<string, int>();
		var errors = new double[samples.Values.Max(list => list.Count)];
		for (int frame = 0; frame < Walk.Length; frame++)
		{
			token.ThrowIfCancellationRequested();
			var palettes = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(Walk[frame]));
			foreach (var (key, points) in samples)
			{
				if (points.Count < 10) continue;
				int i = 0;
				foreach (var (rig, vertex, slot, length) in points)
					errors[i++] = SegmentError(vertex, palettes[rig], slot, length);
				Array.Sort(errors, 0, i);
				var p95 = errors[(int)Math.Ceiling(i * .95) - 1];
				if (peaks.TryGetValue(key, out var peak) && p95 <= peak) continue;
				peaks[key] = p95;
				worst[key] = frame + 1;
			}
		}
		// 只拦截大幅错绑。相对骨长的 10% 为诊断阈值，不能替代膝盖轮廓检查。
		var status = peaks.Values.Any(p => p > .1) ? RegressionStatus.Fail
			: peaks.Count == samples.Count ? RegressionStatus.Pass : RegressionStatus.Unavailable;
		var summary = samples.Keys.Select(k => peaks.TryGetValue(k, out var p)
			? $"{k} {p:P1}（第 {worst[k]} 帧）" : $"{k} 样本不足");
		return new("腿段弯曲", status, "中段随动偏差 P95 峰值 / 骨长，限 10%：" + string.Join("，", summary), peaks);
	}

	internal static double SegmentError(FinalVertex vertex, Mat4[] palette, int slot, double length) =>
		Vec3.Distance(Skin(vertex, palette), palette[slot].TransformPoint(vertex.Position)) / length;

	internal static Vec3 Skin(FinalVertex vertex, Mat4[] palette)
	{
		var position = Vec3.Zero;
		double total = 0;
		foreach (var influence in vertex.Influences)
		{
			if (influence.Slot < 0 || !(influence.Weight > 0)) continue;
			position += palette[influence.Slot].TransformPoint(vertex.Position) * influence.Weight;
			total += influence.Weight;
		}
		return total > 0 ? position / total : vertex.Position;
	}
}
