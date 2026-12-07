using HD2SourceModel;

namespace HD2SourceMigration.Retarget;

public sealed partial class Retargeter
{
	/// <summary>
	/// Align the palm and phalanges of a native fitted arm to the shipped joint pivots.
	/// Selective finger poses and manually tuned curls use the original rotation-only chain.
	/// </summary>
	private Vec3[] ApplyFingerPose(Vec3[] points, List<FingerPoseRow> rows, HashSet<string> fittedHands)
	{
		var wanted = _options.FingerPoseOnly is { Count: > 0 } only
			? new HashSet<string>(only.Select(item => item.Trim().ToLowerInvariant()), StringComparer.Ordinal)
			: null;

		var frames = new Dictionary<int, Mat4>();
		var palms = new Dictionary<int, PalmSurface>();
		Dictionary<int, List<Vec3>>? tips = null;
		foreach (var side in new[] { "l", "r" })
		{
			var palm = Mat4.Identity;
			var fitPivots = wanted is null && TryFitNativePalm(side, out palm);
			if (fitPivots)
			{
				tips ??= CollectFingertips(points);
				fittedHands.Add(side);
				var hand = _byName[$"{side}_hand"].Index;
				frames[hand] = palm;
				if (FitPalmSurface(side, palm, hand) is { } surface)
				{
					palms[hand] = surface;
					foreach (var (stem, _) in FingerStems)
						if (_byName.TryGetValue($"{side}_{stem}_finger1", out var root))
							palms[root.Index] = surface;
				}
			}

			foreach (var (stem, sourceSuffix) in FingerStems)
			{
				if (wanted is not null
					&& !wanted.Contains(stem)
					&& !wanted.Contains($"{side}_{stem}"))
					continue;

				var hd2Names = new[] { 1, 2, 3 }.Select(k => $"{side}_{stem}_finger{k}").ToArray();
				var sourceNames = new[] { string.Empty, "1", "2" }
					.Select(suffix => $"{side.ToUpperInvariant()}_{sourceSuffix}{suffix}").ToArray();
				if (hd2Names.Any(name => !_byName.ContainsKey(name))
					|| sourceNames.Any(name => !_shortByName.ContainsKey(name)))
					continue;

				var indices = hd2Names.Select(name => _byName[name].Index).ToArray();

				// 我们当前的关节：源关节先被管线自己的变形矩阵带走，再走一遍 `out` 经历过的
				// 仅网格后处理（平移 + 上半身缩放）。<b>不是</b> rest_sym——那是 post 之前的空间。
				var joints = new Vec3[3];
				for (var k = 0; k < 3; k++)
					joints[k] = FingerBindHead(indices[k]);

				var working = new Vec3[3];
				for (var k = 0; k < 3; k++)
					working[k] = _restWorking[indices[k]].Origin;
				var sourceBend = RetargetMath.SafeAcos(
					Vec3.Dot(
						RetargetMath.SafeNormalize(working[1] - working[0]),
						RetargetMath.SafeNormalize(working[2] - working[1]))) * (180.0 / Math.PI);

				var segments = new[]
				{
					RetargetMath.SafeNormalize(joints[1] - joints[0]),
					RetargetMath.SafeNormalize(joints[2] - joints[1]),
					RetargetMath.SafeNormalize(joints[2] - joints[1]),
				};

				// 目标：HD2 原生的手指链。末节没有子节点，所以它的方向就是骨自己的 +X 轴。
				var targets = new Vec3[3];
				targets[0] = RetargetMath.SafeNormalize(
					_restHd2[indices[1]].Origin - _restHd2[indices[0]].Origin);
				targets[1] = RetargetMath.SafeNormalize(
					_restHd2[indices[2]].Origin - _restHd2[indices[1]].Origin);
				var last = _restHd2[indices[2]];
				targets[2] = RetargetMath.SafeNormalize(new Vec3(last.M11, last.M21, last.M31));

				if (fitPivots && TryFitNativeFinger(stem, indices, joints, targets, palm,
					tips!.GetValueOrDefault(indices[2]), frames, out var fittedAngles))
				{
					rows.Add(new FingerPoseRow(side, stem, hd2Names, sourceNames, fittedAngles, new double[3], sourceBend));
					continue;
				}

				// 保住目标扇形，再在<b>已经解好的父坐标系</b>里按比例缩放每一节铰链角。
				// 这样既保持目标弯曲平面，又允许"放松的部分蜷曲"独立于张开。
				var curl = CurlAmountFor(stem);

				targets[0] = RetargetMath.SlerpDirection(segments[0], targets[0], _options.FingerPoseAmount);

				var chain = Mat4.Identity;
				var angles = new double[3];
				var achieved = new Vec3[3];
				for (var k = 0; k < 3; k++)
				{
					var rotation = Mat3.FromMat4(chain);
					var currentWorld = rotation.Transform(segments[k]);
					var targetWorld = targets[k];
					if (k > 0 && curl < 1.0)
					{
						var hinge = RetargetMath.MinArcRotation(currentWorld, targetWorld);
						var (hingeDegrees, hingeAxis) = RetargetMath.AngleAxis(hinge);
						if (hingeDegrees > 1e-9)
						{
							targetWorld = RetargetMath.RotAxisAngle(
								hingeAxis, hingeDegrees * curl * Math.PI / 180.0).Transform(currentWorld);
						}
					}

					achieved[k] = RetargetMath.SafeNormalize(targetWorld);
					var local = RetargetMath.MinArcRotation(
						segments[k], rotation.Transposed().Transform(targetWorld));
					angles[k] = RetargetMath.AngleAxis(local).Degrees;

					// Gp = Gp · T(J) · R · T(−J)：绕关节 J 的旋转。
					chain = chain
						* RetargetMath.Trans(joints[k])
						* local.ToMat4()
						* RetargetMath.Trans(joints[k] * -1.0);
					frames[indices[k]] = chain;
				}

				var residual = new double[3];
				for (var k = 0; k < 3; k++)
				{
					var got = Mat3.FromMat4(frames[indices[k]]).Transform(segments[k]);
					residual[k] = RetargetMath.SafeAcos(
						Vec3.Dot(RetargetMath.SafeNormalize(got), achieved[k])) * (180.0 / Math.PI);
				}

				rows.Add(new FingerPoseRow(side, stem, hd2Names, sourceNames, angles, residual, sourceBend));
			}
		}

		var result = new Vec3[points.Length];
		for (var k = 0; k < points.Length; k++)
		{
			var accumulated = Vec3.Zero;
			var total = 0.0;
			for (var j = 0; j < 3; j++)
			{
				var weight = _weights[k][j];
				if (weight <= 0)
					continue;
				var point = points[k];
				if (_resolved.TryGetValue(_boneIndices[k][j], out var hd2) && frames.TryGetValue(hd2, out var matrix))
				{
					point = palms.TryGetValue(hd2, out var surface) ? surface.Fit(point) : matrix.TransformPoint(point);
				}
				accumulated += point * weight;
				total += weight;
			}

			result[k] = total > 0 ? accumulated / total : points[k];
		}

		return result;
	}

	private Vec3 FingerBindHead(int index) => Post(_deform[index].TransformPoint(_restWorking[index].Origin));

	private Vec3 NativeHandHead(int index) => _restHd2[index].Origin - new Vec3(0, 0, _options.GroundLift);

	/// <summary>Match the wrist and two outer knuckles to define the palm plane while preserving its thickness.</summary>
	private bool TryFitNativePalm(string side, out Mat4 palm)
	{
		palm = Mat4.Identity;
		if (_options.HandReorient != HandReorientMode.Solve || _options.HandTurn != 0.0 ||
			_options.PalmScale != 1.0 || _options.PalmScaleAuto || _options.FingerPoseAmount != 1.0 ||
			_options.FingerCurlAmount is not (null or 1.0) || _options.FingerCurlMap is not null)
			return false;

		if (!_byName.TryGetValue($"{side}_hand", out var hand) || !_nativeArmFrames.ContainsKey(hand.Index) ||
			!_shortByName.ContainsKey($"{side.ToUpperInvariant()}_Finger1") ||
			!_shortByName.ContainsKey($"{side.ToUpperInvariant()}_Finger4") ||
			!_byName.TryGetValue($"{side}_index_finger1", out var index) ||
			!_byName.TryGetValue($"{side}_pinky_finger1", out var pinky))
			return false;

		var sourceWrist = FingerBindHead(hand.Index);
		var targetWrist = NativeHandHead(hand.Index);
		var sourceBasis = PalmBasis(FingerBindHead(index.Index) - sourceWrist, FingerBindHead(pinky.Index) - sourceWrist);
		var targetBasis = PalmBasis(NativeHandHead(index.Index) - targetWrist, NativeHandHead(pinky.Index) - targetWrist);
		if (!sourceBasis.TryInvert(out var inverse) || targetBasis.Determinant < 1e-8)
			return false;

		palm = RetargetMath.Trans(targetWrist) * (targetBasis * inverse).ToMat4() * RetargetMath.Trans(sourceWrist * -1);
		return true;

		static Mat3 PalmBasis(Vec3 index, Vec3 pinky) =>
			Mat3.FromColumns(index, pinky, Vec3.Cross(index, pinky).Normalized());
	}

	// Give the palm and all five proximal phalanges one continuous bind surface.
	// Independent transforms on either side of the web can crease a triangle even
	// when the animated edge lengths and the individual joint pivots are correct.
	private PalmSurface? FitPalmSurface(string side, Mat4 palm, int hand)
	{
		var wrist = FingerBindHead(hand);
		var index = FingerBindHead(_byName[$"{side}_index_finger1"].Index);
		var pinky = FingerBindHead(_byName[$"{side}_pinky_finger1"].Index);
		var normal = Vec3.Cross(index - wrist, pinky - wrist).Normalized();
		var halfWrist = (index - pinky) * .28;
		var along = ((index + pinky) * .5 - wrist).Normalized();
		var across = Vec3.Cross(normal, along);
		var heel = wrist - ((index + pinky) * .5 - wrist) * .35;
		var anchors = new List<(Vec3 Center, Vec3 Delta)> { (wrist, Vec3.Zero),
			(wrist + halfWrist, Vec3.Zero), (wrist - halfWrist, Vec3.Zero),
			(heel + halfWrist, Vec3.Zero), (heel - halfWrist, Vec3.Zero) };
		foreach (var (stem, suffix) in FingerStems)
		{
			for (var k = 1; k <= 3; k++)
			{
				var sourceName = $"{side.ToUpperInvariant()}_{suffix}" + (k == 1 ? "" : (k - 1).ToString());
				if (!_shortByName.ContainsKey(sourceName) || !_byName.TryGetValue($"{side}_{stem}_finger{k}", out var joint))
					return null;
				var source = FingerBindHead(joint.Index);
				anchors.Add((source, NativeHandHead(joint.Index) - palm.TransformPoint(source)));
			}
		}
		return new PalmSurface(palm, along, across, anchors.ToArray());
	}

	private sealed record PalmSurface(Mat4 Frame, Vec3 Along, Vec3 Across, (Vec3 Center, Vec3 Delta)[] Anchors)
	{
		internal Vec3 Fit(Vec3 point)
		{
			// Local affine interpolation on the palm plane preserves thickness and
			// reproduces a linear stretch between neighboring knuckles.
			double total = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
			Vec3 offset = Vec3.Zero, dx = Vec3.Zero, dy = Vec3.Zero;
			foreach (var (center, delta) in Anchors)
			{
				var direction = center - point;
				var x = Vec3.Dot(direction, Along);
				var y = Vec3.Dot(direction, Across);
				var squared = x * x + y * y;
				if (squared < 1e-12) return Frame.TransformPoint(point) + delta;
				var weight = 1 / (squared * squared);
				offset += delta * weight;
				total += weight;
				sx += weight * x;
				sy += weight * y;
				sxx += weight * x * x;
				sxy += weight * x * y;
				syy += weight * y * y;
				dx += delta * (weight * x);
				dy += delta * (weight * y);
			}
			offset /= total;
			var mx = sx / total;
			var my = sy / total;
			sxx -= sx * mx;
			sxy -= sx * my;
			syy -= sy * my;
			var det = sxx * syy - sxy * sxy;
			if (det > 1e-10 * sxx * syy)
			{
				offset -= (dx - offset * sx) * ((syy * mx - sxy * my) / det)
					+ (dy - offset * sy) * ((sxx * my - sxy * mx) / det);
			}
			return Frame.TransformPoint(point) + offset;
		}
	}

	private Dictionary<int, List<Vec3>> CollectFingertips(Vec3[] points)
	{
		var tips = new Dictionary<int, List<Vec3>>();
		foreach (var side in new[] { "l", "r" })
			foreach (var (stem, _) in FingerStems)
				if (_byName.TryGetValue($"{side}_{stem}_finger3", out var tip))
					tips[tip.Index] = [];

		for (var i = 0; i < points.Length; i++)
			for (var j = 0; j < 3; j++)
				if (_weights[i][j] >= .7 && _resolved.TryGetValue(_boneIndices[i][j], out var index) &&
					tips.TryGetValue(index, out var vertices))
					vertices.Add(points[i]);
		return tips;
	}

	/// <summary>Fit both ends of each phalanx to the native pivots so adjacent frames meet at each hinge.</summary>
	private bool TryFitNativeFinger(string stem, int[] indices, Vec3[] joints, Vec3[] axes, Mat4 palm,
		List<Vec3>? tipVertices, Dictionary<int, Mat4> frames, out double[] angles)
	{
		angles = new double[3];
		var source = joints.Select(palm.TransformPoint).ToArray();
		var target = indices.Select(NativeHandHead).ToArray();
		var first = source[1] - source[0];
		var second = source[2] - source[1];
		if (Math.Min(first.Length, second.Length) < .002 || axes.Any(axis => axis == Vec3.Zero))
			return false;

		var framesForFinger = new Mat4[3];
		var rotation = Mat3.Identity;
		var middleLength = (target[2] - target[1]).Length;
		var tipLength = FingertipLength(stem, tipVertices, palm, source[2], second, middleLength);
		for (var k = 0; k < indices.Length; k++)
		{
			var segment = k == 0 ? first : second;
			var length = k < 2 ? (target[k + 1] - target[k]).Length : tipLength;
			var swing = RetargetMath.MinArcRotation(rotation.Transform(segment), axes[k]);
			rotation = swing * rotation;
			angles[k] = RetargetMath.AngleAxis(swing).Degrees;
			var end = target[k] + axes[k] * length;
			if (NativeArmFit.Segment(source[k], source[k] + segment, target[k], end, rotation.ToMat4()) is not { } fit)
				return false;
			framesForFinger[k] = fit * palm;
		}

		for (var k = 0; k < indices.Length; k++)
			frames[indices[k]] = framesForFinger[k];
		return true;
	}

	private static double FingertipLength(string stem, List<Vec3>? vertices, Mat4 palm, Vec3 pivot,
		Vec3 sourceSegment, double middleLength)
	{
		if (vertices is null || vertices.Count < 8)
			return middleLength;

		// The last bone has no child pivot. Use the reference mod's tip reach as an upper bound,
		// expressed as a fraction of the native middle segment. Preserve naturally shorter tips.
		var reachRatio = stem switch { "thumb" => 1.10, "index" => .82, "middle" => .65, "ring" => .90, _ => 1.16 };
		var axis = sourceSegment.Normalized();
		var projection = vertices.Select(point => Vec3.Dot(palm.TransformPoint(point) - pivot, axis)).ToList();
		var reach = Percentile(projection, 95);
		return reach > .002 ? Math.Max(.55 * middleLength, Math.Min(middleLength,
			middleLength * reachRatio * sourceSegment.Length / reach)) : middleLength;
	}

	/// <summary>
	/// 单指的蜷曲比例。标量或按茎名的映射二选一，映射可含 <c>"*"</c> 作兜底——
	/// 拇指要 1.00 而其余保持 0.60 就是靠这个表达的。
	/// </summary>
	private double CurlAmountFor(string stem)
	{
		if (_options.FingerCurlMap is { } map)
		{
			if (map.TryGetValue(stem, out var exact))
				return exact;
			if (map.TryGetValue("*", out var fallback))
				return fallback;
			return _options.FingerPoseAmount;
		}

		return _options.FingerCurlAmount ?? _options.FingerPoseAmount;
	}
}
