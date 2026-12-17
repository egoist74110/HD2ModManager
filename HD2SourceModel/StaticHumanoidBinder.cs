using Section = HD2SourceModel.HumanoidSections.Section;
using LegSections = (HD2SourceModel.HumanoidSections.Section Left, HD2SourceModel.HumanoidSections.Section Right);

namespace HD2SourceModel;

/// <summary>Bind an upright, separated-limb humanoid in Source coordinates. The HD2 pose is applied downstream.</summary>
public static class StaticHumanoidBinder
{
	private sealed record Segment(string Name, int Parent, Vec3 Start, Vec3 End, int Side, bool Leg);

	public static SourceCharacter Bind(string name, SourceGeometry geometry, IReadOnlyList<string> materials)
	{
		if (geometry.Vertices.Count == 0 || geometry.Triangles.Count == 0)
			throw Unsupported("模型没有三角网格");
		var minZ = geometry.Vertices.Min(v => v.Position.Z);
		var height = geometry.Vertices.Max(v => v.Position.Z) - minZ;
		if (!double.IsFinite(height) || height <= 1e-6) throw Unsupported("无法测量身高");
		var origin = new Vec3(geometry.Vertices[0].Position.X, geometry.Vertices[0].Position.Y, minZ);
		var points = geometry.Vertices.Select(v => (v.Position - origin) / height).ToArray();
		var sections = new HumanoidSections(points, geometry.Triangles);
		var shins = sections.AtHeight(.24);
		var shinLegs = LegPair(shins);
		var visibleLegs = shinLegs ?? LegPair(sections.AtHeight(.16));
		var covered = visibleLegs is null ? CoveredLegs.TryTrack(sections) : null;
		var legs = visibleLegs ?? covered?.At(.24) ?? throw Unsupported("小腿截面无法分成左右两侧");
		var center = (legs.Left.Middle + legs.Right.Middle) * .5;
		var waist = Torso(sections, center, .57);
		var layered = shinLegs is null || waist.Width > .46;
		// A rear layer can overlap the skirt in projection without covering the legs.
		// Follow the central contour up to the waist instead of measuring the combined silhouette.
		HumanoidSections.Section Core(double z) => sections.ContoursAtHeight(z)
			.Where(s => s.Low < center && s.High > center && s.Width is >= .08 and <= .46
				&& s.Back - s.Front >= .045 && Math.Abs(s.Middle - center) < .025)
			.OrderBy(s => s.Width).FirstOrDefault();
		var lowerCore = layered ? default : Core(.57);
		var upperCore = layered ? default : Core(.68);
		var overlapping = lowerCore.Width > 0 && (waist.Back - lowerCore.Back > .04 ||
			upperCore.Width > 0 && lowerCore.Width > 1.5 * upperCore.Width);
		if (overlapping)
			waist = new[] { lowerCore, Core(.61), Core(.65), upperCore }
				.Where(s => s.Width > 0).MinBy(s => s.Width);
		HumanoidDepthSlice[] planes = [];
		if (layered)
		{
			var shinPair = covered?.At(.24) ?? LegPair(shins, center) ?? throw Unsupported("小腿无法与脚踝对应");
			double depth = (shinPair.Left.Depth + shinPair.Right.Depth) / 2;
			var radius = (shinPair.Left.Width + shinPair.Right.Width) / 4;
			if (covered?.At(.43) is { } thighs)
			{
				var thighDepth = (thighs.Left.Depth + thighs.Right.Depth) * .5;
				var torso = sections.ContoursAtHeight(.63).Where(s => s.Low < center && s.High > center &&
					s.Width is >= .07 and <= .46 && s.Back - s.Front > .04).OrderBy(s => Math.Abs(s.Depth - thighDepth)).FirstOrDefault();
				if (torso.Width > 0) depth = torso.Depth;
			}
			planes = [new(points, geometry.Triangles, depth), new(points, geometry.Triangles, depth - radius * .5)];
			var cores = planes.SelectMany(p => p.Cut(.57, atSide: false))
				.Where(s => s.Low < center && s.High > center && s.Width is >= .07 and <= .46).ToArray();
			if (cores.Length == 0) throw Unsupported("无法在肢体深度定位躯干");
			waist = cores.MinBy(s => s.Width);
		}
		if (waist.Width is < .07 or > .46) throw Unsupported("躯干截面的宽度超出首批人形范围");

		// Track the two legs upward until their silhouettes meet at the pelvis.
		LegSections? LegsAt(double z) => covered is null ? LegPair(sections.AtHeight(z), layered ? center : null) : covered.At(z);
		var crotch = .24;
		var upperLegs = legs;
		for (var z = .28; z <= .56; z += .035)
		{
			var next = LegsAt(z);
			if (next is null) break;
			upperLegs = next.Value;
			crotch = z;
		}
		double hipZ = Math.Clamp(crotch + .075, .44, .59);
		var kneeZ = layered ? FindKneeHeight(LegsAt, hipZ) : hipZ * .52;
		double shoulderX = layered ? Math.Clamp(waist.Width * .35, .060, .16) : Math.Clamp(waist.Width * .50, .065, .16);
		if (overlapping) shoulderX = Math.Clamp(waist.Width * .60, .065, .12);
		ArmJoints LocateArm(int side) => layered ? LayeredArm(planes, center, shoulderX, side)
			: Arm(points, sections, center, shoulderX, side, overlapping);
		var left = LocateArm(1);
		var right = LocateArm(-1);
		if (Math.Abs(left.Shoulder.Z - right.Shoulder.Z) > .09)
			throw Unsupported("左右肩高度差过大");

		var shoulderZ = (left.Shoulder.Z + right.Shoulder.Z) * .5;
		var neckZ = Math.Clamp(shoulderZ + .045, .73, .89);
		var headZ = Math.Min(.92, neckZ + .04);
		Vec3 Trunk(double z) => new(center, layered && z < neckZ ? waist.Depth :
			overlapping && Core(z) is { Width: > 0 } core ? core.Depth : Torso(sections, center, z).Depth, z);
		var hip = Trunk(hipZ);
		var lower = Trunk(hipZ + (shoulderZ - hipZ) * .25);
		var middle = Trunk(hipZ + (shoulderZ - hipZ) * .53);
		var chest = Trunk(hipZ + (shoulderZ - hipZ) * .78);
		var neck = Trunk(neckZ);
		var head = Trunk(headZ);
		var bones = new List<Segment>();
		int Add(string n, int parent, Vec3 start, Vec3 end, int side = 0, bool leg = false)
		{
			bones.Add(new(n, parent, start, end, side, leg));
			return bones.Count - 1;
		}

		var pelvis = Add("Pelvis", -1, hip, lower);
		var spine = Add("Spine", pelvis, lower, middle);
		var spine2 = Add("Spine2", spine, middle, chest);
		var spine4 = Add("Spine4", spine2, chest, neck);
		var cervical = Add("Neck1", spine4, neck, head);
		var skull = Add("Head1", cervical, head, Trunk(.96));
		var hands = new List<(int Side, int Bone, ArmJoints Arm)>();
		foreach (var side in new[] { 1, -1 })
		{
			var prefix = side == 1 ? "L_" : "R_";
			var arm = side == 1 ? left : right;
			var collar = Add(prefix + "Clavicle", spine4, new(center + side * shoulderX * .22, arm.Shoulder.Y,
				arm.Shoulder.Z), arm.Shoulder, side);
			var upper = Add(prefix + "UpperArm", collar, arm.Shoulder, arm.Elbow, side);
			var forearm = Add(prefix + "Forearm", upper, arm.Elbow, arm.Wrist, side);
			var hand = Add(prefix + "Hand", forearm, arm.Wrist, arm.Tip, side);
			hands.Add((side, hand, arm));

			Section LegAt(double z)
			{
				var pair = LegsAt(z) ?? throw Unsupported("无法分别定位膝盖和脚踝");
				return side == 1 ? pair.Left : pair.Right;
			}
			Vec3 LegPoint(double z) { var section = LegAt(z); return new(section.Middle, section.Depth, z); }
			var knee = LegPoint(kneeZ);
			var ankle = LegPoint(.065);
			var shoe = LegAt(.035);
			var toe = new Vec3(shoe.Middle, shoe.Front + .15 * (shoe.Back - shoe.Front), .032);
			// The femoral heads sit above the crotch, below the central pelvic origin.
			double hipX = layered ? (side == 1 ? upperLegs.Left.Middle : upperLegs.Right.Middle) : knee.X;
			var hipSide = new Vec3(center + side * Math.Clamp(Math.Abs(hipX - center), .042, .11),
				hip.Y, (crotch + hipZ) * .5);
			var thigh = Add(prefix + "Thigh", pelvis, hipSide, knee, side, true);
			var shin = Add(prefix + "Calf", thigh, knee, ankle, side, true);
			var foot = Add(prefix + "Foot", shin, ankle, toe, side, true);
			Add(prefix + "Toe0", foot, toe, new(shoe.Middle, shoe.Front, .019), side, true);
		}

		var skinned = new SourceVertex[points.Length];
		for (int i = 0; i < skinned.Length; i++)
			skinned[i] = Skin(geometry.Vertices[i], points[i], center, bones, overlapping);
		if (layered)
			SurfaceSkinWeights.Apply(points, geometry.Triangles, skinned, bones.Select(b =>
				new SurfaceSkinWeights.SurfaceBone(b.Name, b.Start, b.End)).ToArray());
		LimitUpperLegCalfWeights(points, skinned, bones);
		BindSeparateLayers(points, geometry, skinned, bones, skull, head, left, right, overlapping);
		var diagnostics = new List<SourceModelDiagnostic>();
		foreach (var (side, hand, arm) in hands)
		{
			var fingers = StaticHandBinder.BindWithWristRecovery(points, geometry.Triangles, skinned,
				hand, bones.Count, arm.Elbow, arm.Wrist, out var wrist, out var recovered);
			if (layered || recovered)
			{
				// Keep surface ownership from the silhouette. Moving its seed bones can
				// attach overlapping hair or ribbons to the arm during weight propagation.
				var centered = CenterLayeredArm(arm, points, geometry.Triangles);
				var forearmIndex = bones[hand].Parent;
				var upper = bones[forearmIndex].Parent;
				var clavicle = bones[upper].Parent;
				bones[clavicle] = bones[clavicle] with { End = centered.Shoulder };
				bones[upper] = bones[upper] with { Start = centered.Shoulder, End = centered.Elbow };
				bones[forearmIndex] = bones[forearmIndex] with { Start = centered.Elbow };
				if (centered != arm)
					CenterElbowWeights(points, skinned, centered with { Wrist = wrist }, upper, forearmIndex);
			}
			if (fingers is null)
			{
				var label = side == 1 ? "左手" : "右手";
				diagnostics.Add(new("GLB_FINGERS_UNRESOLVED", $"无骨 GLB 的{label}未分离出五根手指，继续使用掌骨权重。"));
				continue;
			}

			var prefix = side == 1 ? "L_" : "R_";
			var forearm = bones[hand].Parent;
			bones[forearm] = bones[forearm] with { End = wrist };
			bones[hand] = bones[hand] with { Start = wrist };
			for (var finger = 0; finger < fingers.Length; finger++)
			{
				var chain = fingers[finger];
				var parent = hand;
				for (var joint = 0; joint < chain.Length - 1; joint++)
				{
					var suffix = joint == 0 ? string.Empty : joint.ToString(System.Globalization.CultureInfo.InvariantCulture);
					parent = Add($"{prefix}Finger{finger}{suffix}", parent, chain[joint], chain[joint + 1], side);
				}
			}
		}

		var sourceBones = bones.Select((bone, index) =>
		{
			var bind = Mat4.FromBoneDirection(bone.Start * height + origin, bone.End - bone.Start);
			return new SourceBone(index, "ValveBiped.Bip01_" + bone.Name, bone.Parent, bind.Inverse(), bind, null);
		}).ToArray();
		var parts = geometry.Parts.Select(p => new SourceBodyPart(p.BodyPart,
			[new SourceBodyPartModel(p.Model, p.VertexCount, p.VertexStart, [])])).ToArray();
		var model = new SourceModelDocument(2, name, 0, sourceBones, parts, materials, [])
		{
			MaterialRefs = materials.Select(m => new SourceMaterialRef(m, "", 0)).ToArray(),
			Diagnostics = diagnostics
		};
		return new(model, geometry with { Vertices = skinned }, skinned.Length, false);
	}

	private static InvalidDataException Unsupported(string why) =>
		new($"无骨 GLB 自动绑骨需要直立、双臂展开、双腿分开的单个人形：{why}。");

	private static void LimitUpperLegCalfWeights(Vec3[] points, SourceVertex[] skin, List<Segment> bones)
	{
		foreach (var side in new[] { "L_", "R_" })
		{
			var thigh = bones.FindIndex(b => b.Name == side + "Thigh");
			var calf = bones.FindIndex(b => b.Name == side + "Calf");
			if (thigh < 0 || calf < 0) continue;
			var axis = bones[thigh].End - bones[thigh].Start;
			var lengthSquared = Vec3.Dot(axis, axis);
			if (lengthSquared < 1e-12) continue;
			for (var i = 0; i < skin.Length; i++)
			{
				var vertex = skin[i];
				if (!vertex.Influences().Any(w => w.BoneIndex == calf && w.Weight > 0)) continue;
				var t = Vec3.Dot(points[i] - bones[thigh].Start, axis) / lengthSquared;
				skin[i] = LimitCalfWeight(vertex, t, thigh, calf);
			}
		}
	}

	private static SourceVertex LimitCalfWeight(SourceVertex vertex, double t, int thigh, int calf)
	{
		var blend = Math.Clamp((t - .45) / .4, 0, 1);
		blend = blend * blend * (3 - 2 * blend);
		if (blend >= 1) return vertex;
		var weights = new[] { vertex.Weight0, vertex.Weight1, vertex.Weight2 };
		var calfSlot = Array.FindIndex(weights, w => w.BoneIndex == calf && w.Weight > 0);
		if (calfSlot < 0) return vertex;
		var thighSlot = Array.FindIndex(weights, w => w.BoneIndex == thigh && w.Weight > 0);
		if (thighSlot < 0)
		{
			thighSlot = Array.FindIndex(weights, w => w.Weight == 0);
			if (thighSlot < 0)
			{
				// Make room before adding the thigh, then restore the displaced influence
				// once the calf reaches zero. Each slot changes identity at zero weight.
				var others = Enumerable.Range(0, weights.Length).Where(i => i != calfSlot)
					.OrderBy(i => weights[i].Weight).ToArray();
				int weak = others[0], strong = others[1];
				var displaced = weights[weak];
				var calfWeight = weights[calfSlot].Weight;
				var progress = (1 - blend) * (calfWeight + 2 * displaced.Weight);
				if (progress < displaced.Weight)
				{
					weights[weak] = displaced with { Weight = displaced.Weight - (float)progress };
					weights[strong] = weights[strong] with { Weight = weights[strong].Weight + (float)progress };
				}
				else
				{
					var movedCalf = (float)Math.Clamp(progress - displaced.Weight, 0, calfWeight);
					var restored = (float)Math.Clamp(progress - displaced.Weight - calfWeight, 0, displaced.Weight);
					weights[weak] = new(thigh, movedCalf);
					weights[calfSlot] = restored > 0 ? displaced with { Weight = restored } : new(calf, calfWeight - movedCalf);
					weights[strong] = weights[strong] with { Weight = weights[strong].Weight + displaced.Weight - restored };
				}
				return WithWeights(vertex, weights);
			}
		}
		var moved = weights[calfSlot].Weight * (float)(1 - blend);
		weights[calfSlot] = new(calf, weights[calfSlot].Weight - moved);
		weights[thighSlot] = new(thigh, weights[thighSlot].Weight + moved);
		return WithWeights(vertex, weights);

		static SourceVertex WithWeights(SourceVertex vertex, SourceVertexWeight[] weights)
		{
			Array.Sort(weights, (a, b) => b.Weight.CompareTo(a.Weight));
			return vertex with { Weight0 = weights[0], Weight1 = weights[1], Weight2 = weights[2] };
		}
	}

	private static HumanoidSections.Section Torso(HumanoidSections sections, double x, double z)
	{
		foreach (var piece in sections.AtHeight(z))
			if (piece.Low <= x && piece.High >= x) return piece;
		throw Unsupported("未找到连续的躯干或头部截面");
	}

	private static (HumanoidSections.Section Left, HumanoidSections.Section Right)? LegPair(
		IEnumerable<HumanoidSections.Section> pieces, double? center = null)
	{
		var candidates = pieces.Where(p => p.Width is > .012 and < .23);
		if (center is double mid)
		{
			// Starting at the ankles, track the innermost bilateral pair. A tail or ribbon
			// outside the legs may be as wide as a shin, but has no matching opposite leg.
			var left = candidates.Where(p => p.Low > mid).OrderBy(p => p.Middle).FirstOrDefault();
			var right = candidates.Where(p => p.High < mid).OrderByDescending(p => p.Middle).FirstOrDefault();
			if (left.Width == 0 || right.Width == 0 || Math.Abs((left.Middle + right.Middle) / 2 - mid) > .025 ||
				Math.Min(left.Width, right.Width) < .4 * Math.Max(left.Width, right.Width) ||
				left.Middle - right.Middle > .39 || pieces.Any(p => p.Low <= mid && p.High >= mid)) return null;
			return (left, right);
		}
		var legs = candidates.OrderByDescending(p => p.Width).Take(3).ToArray();
		if (legs.Length < 2 || (legs.Length == 3 && legs[2].Width >= .7 * legs[1].Width) || legs[1].Width < .4 * legs[0].Width ||
			Math.Abs(legs[0].Middle - legs[1].Middle) > .39) return null;
		return legs[0].Middle > legs[1].Middle ? (legs[0], legs[1]) : (legs[1], legs[0]);
	}

	private sealed class CoveredLegs(HumanoidSections sections, LegSections ankles)
	{
		private readonly SortedList<double, LegSections> _track = new() { [.065] = ankles };
		private double _end = double.PositiveInfinity;
		internal static CoveredLegs? TryTrack(HumanoidSections sections)
		{
			if (LegPair(sections.AtHeight(.065)) is not { } ankles) return null;
			var track = new CoveredLegs(sections, ankles);
			var previous = ankles;
			for (var z = .085; z <= .58; z += .02)
			{
				if (track.Follow(z, previous) is not { } next) { track._end = z; break; }
				track._track.Add(z, next);
				previous = next;
			}
			return track._end > .24 ? track : null;
		}

		internal LegSections? At(double z)
		{
			if (z >= _end) return null;
			if (_track.TryGetValue(z, out var hit)) return hit;
			var nearest = _track.MinBy(pair => Math.Abs(pair.Key - z)).Value;
			return Follow(z, nearest);
		}

		private LegSections? Follow(double z, LegSections previous)
		{
			var contours = sections.ContoursAtHeight(z);
			var mid = (ankles.Left.Middle + ankles.Right.Middle) * .5;
			Section Closest(Section from, bool left) => contours.Where(s =>
					(left ? s.Low > mid : s.High < mid) && s.Width is > .012 and < .18 &&
					s.Back - s.Front is > .012 and < .23 && Math.Abs(s.Depth - from.Depth) < .04 &&
					Math.Abs(s.Middle - from.Middle) < .04 && s.Width > from.Width * .45 && s.Width < from.Width * 2.2)
				.OrderBy(s => Math.Abs(s.Depth - from.Depth) + Math.Abs(s.Middle - from.Middle) + Math.Abs(s.Width - from.Width) * .5)
				.FirstOrDefault();
			var l = Closest(previous.Left, true);
			var r = Closest(previous.Right, false);
			if (l.Width == 0 || r.Width == 0 || Math.Abs(l.Depth - r.Depth) > .045 ||
				Math.Abs((l.Middle + r.Middle) * .5 - mid) > .025 || Math.Min(l.Width, r.Width) < .4 * Math.Max(l.Width, r.Width))
				return null;
			return (l, r);
		}
	}

	private static double FindKneeHeight(Func<double, LegSections?> atHeight, double hipZ)
	{
		// Look for the bilateral narrowing between the calf belly and lower thigh.
		// Cylindrical legs or heavy boots may hide it; keep the proportion estimate there.
		var widths = new List<(double Height, double Width)>();
		for (var z = hipZ * .49; z <= hipZ * .82; z += .012)
		{
			var legs = atHeight(z);
			if (legs is null) break;
			widths.Add((z, (legs.Value.Left.Width + legs.Value.Right.Width) * .5));
		}
		double bestHeight = hipZ * .52, bestProminence = .002;
		for (int i = 2; i < widths.Count - 2; i++)
		{
			var before = widths.Take(i).Max(s => s.Width);
			var after = widths.Skip(i + 1).Max(s => s.Width);
			var prominence = Math.Min(before, after) - widths[i].Width;
			if (prominence <= bestProminence) continue;
			bestHeight = widths[i].Height;
			bestProminence = prominence;
		}
		return bestHeight;
	}

	private sealed record ArmJoints(Vec3 Shoulder, Vec3 Elbow, Vec3 Wrist, Vec3 Tip);

	private static void CenterElbowWeights(Vec3[] points, SourceVertex[] skin, ArmJoints arm, int upper, int lower)
	{
		var upperAxis = arm.Elbow - arm.Shoulder;
		var lowerAxis = arm.Wrist - arm.Elbow;
		var axis = (upperAxis.Normalized() + lowerAxis.Normalized()).Normalized();
		var transition = .25 * Math.Min(upperAxis.Length, lowerAxis.Length);
		if (transition < 1e-6) return;
		for (var i = 0; i < skin.Length; i++)
		{
			var v = skin[i];
			var armWeight = 0f;
			var other = default(SourceVertexWeight);
			var otherCount = 0;
			Collect(v.Weight0);
			Collect(v.Weight1);
			Collect(v.Weight2);
			if (armWeight == 0 || otherCount > 1) continue;
			var t = Math.Clamp(.5 + Vec3.Dot(points[i] - arm.Elbow, axis) / (2 * transition), 0, 1);
			var blend = (float)(t * t * (3 - 2 * t));
			var a = new SourceVertexWeight(upper, armWeight * (1 - blend));
			var b = new SourceVertexWeight(lower, armWeight * blend);
			if (a.Weight < b.Weight) (a, b) = (b, a);
			if (a.Weight < other.Weight) (a, other) = (other, a);
			if (b.Weight < other.Weight) (b, other) = (other, b);
			skin[i] = v with { Weight0 = a, Weight1 = b, Weight2 = other };

			void Collect(SourceVertexWeight w)
			{
				if (w.Weight <= 0) return;
				if (w.BoneIndex == upper || w.BoneIndex == lower) armWeight += w.Weight;
				else { other = w; otherCount++; }
			}
		}
	}

	private static bool IsRearStrand(IGrouping<int, int> group, Vec3[] sites, Vec3 head)
	{
		// Normalized coordinates. Only disconnected narrow panels rooted behind the
		// skull qualify. The nearest body bone at the free end is often a thigh.
		if (group.Count() < 32) return false;
		var delta = group.Select(i => sites[i] - head).ToArray();
		var top = delta.Max(p => p.Z);
		var length = top - delta.Min(p => p.Z);
		if (top is < -.05 or > .035 || length < .14 || delta.Any(p => p.Y < .015 || p.Z < -.58) ||
			delta.Max(p => p.X) - delta.Min(p => p.X) > Math.Min(.12, length * .42)) return false;
		var roots = delta.Where(p => p.Z >= top - .018).ToArray();
		return roots.Length >= 3 && roots.Average(p => p.Length) <= .105 &&
			roots.Max(p => p.X) - roots.Min(p => p.X) <= .07;
	}

	// A frontal slice locates the limb but its fixed depth can pass along the
	// front of the sleeve. Recover the axis from transverse mesh contours before
	// supplying source joints to the shared arm fit.
	private static ArmJoints CenterLayeredArm(ArmJoints arm, Vec3[] points, IReadOnlyList<SourceTriangle> triangles)
	{
		var axis = (arm.Wrist - arm.Shoulder).Normalized();
		var across = Vec3.Cross(axis, new Vec3(0, 1, 0)).Normalized();
		var depth = Vec3.Cross(axis, across);
		var local = points.Select(p => p - arm.Shoulder)
			.Select(p => new Vec3(Vec3.Dot(p, across), Vec3.Dot(p, depth), Vec3.Dot(p, axis))).ToArray();
		var cuts = new HumanoidSections(local, triangles);
		var length = Vec3.Distance(arm.Shoulder, arm.Wrist);
		(Vec3 Position, bool OffCenter)? Sample(double fraction)
		{
			var z = fraction * length;
			var contour = cuts.ContoursAtHeight(z)
				.Where(s => s.Width > .014 && s.Back - s.Front > .014 && s.Width < .10 && s.Back - s.Front < .10)
				.Where(s => Math.Max(s.Width, s.Back - s.Front) < 2 * Math.Min(s.Width, s.Back - s.Front))
				.OrderBy(s => s.Middle * s.Middle + s.Depth * s.Depth).FirstOrDefault();
			if (contour.Width == 0 || Math.Sqrt(contour.Middle * contour.Middle + contour.Depth * contour.Depth) > .06)
				return null;
			var outline = arm.Elbow - arm.Shoulder;
			var along = Vec3.Dot(outline, axis);
			if (along <= 1e-6) return null;
			var expected = outline * (z / along);
			var offCenter = Math.Abs(Vec3.Dot(expected, across) - contour.Middle) > contour.Width / 4
				|| Math.Abs(Vec3.Dot(expected, depth) - contour.Depth) > (contour.Back - contour.Front) / 4;
			return (arm.Shoulder + axis * z + across * contour.Middle + depth * contour.Depth, offCenter);
		}

		// A centered axis, or a single protruding decoration, does not justify
		// replacing the original shoulder/elbow landmarks.
		if (Sample(.22) is not { OffCenter: true } upper || Sample(.38) is not { OffCenter: true } lower
			|| Sample(.55) is not { } elbow)
			return arm;
		var shoulder = upper.Position + (upper.Position - lower.Position) * (.22 / (.38 - .22));
		if (Vec3.Distance(shoulder, arm.Shoulder) > .065) return arm;
		return arm with { Shoulder = shoulder, Elbow = elbow.Position };
	}

	private static ArmJoints LayeredArm(HumanoidDepthSlice[] planes, double center, double shoulderX, int side)
	{
		List<Vec3> Candidates(double lateral, bool shoulderJoint = false)
		{
			var x = center + side * lateral;
			var sections = planes.SelectMany(p => p.Cut(x, atSide: true)).ToArray();
			var candidates = sections
				.Where(s => s.Middle is > .40 and < .90 && s.Width < .17)
				.Select(s => new Vec3(x, s.Depth, s.Middle)).ToList();
			if (shoulderJoint && candidates.All(p => p.Z < .64 || p.Z > .90))
				candidates.AddRange(sections.Where(s => s.Width >= .17 && s.High is > .67 and < .90)
					.Select(s => new Vec3(x, s.Depth, s.High - .025)));
			if (candidates.Count == 0) throw Unsupported("在肢体深度没有找到肩到手掌的截面");
			return candidates;
		}
		var shoulder = Candidates(shoulderX, shoulderJoint: true).MinBy(p => Math.Abs(p.Z - .77));
		if (shoulder.Z is < .64 or > .90) throw Unsupported("无法定位肩部");
		double span = planes.Max(p => p.Reach(center, side, shoulder.Z)) - shoulderX;
		if (span is < .14 or > .58) throw Unsupported("手臂没有从躯干向两侧伸展");
		var elbows = Candidates(shoulderX + span * .45);
		var wrists = Candidates(shoulderX + span * .75);
		var tips = Candidates(shoulderX + span * .92);
		// Follow one approximately straight extended arm through all three stations.
		// Picking each cross section independently can jump between a cuff and the arm.
		var chains = from tip in tips
			where tip.Z < shoulder.Z + .10 && tip.Z > shoulder.Z - .40
			let axis = tip - shoulder
			let elbow = elbows.MinBy(p => Vec3.Distance(p, shoulder + axis * (.45 / .92)))
			let wrist = wrists.MinBy(p => Vec3.Distance(p, shoulder + axis * (.75 / .92)))
			let error = Vec3.Distance(elbow, shoulder + axis * (.45 / .92)) +
				Vec3.Distance(wrist, shoulder + axis * (.75 / .92))
			orderby error
			select new ArmJoints(shoulder, elbow, wrist, tip);
		return chains.FirstOrDefault() ?? throw Unsupported("手臂角度超出 A/T 站姿范围");
	}

	private static ArmJoints Arm(Vec3[] points, HumanoidSections sections, double center, double shoulderX, int side, bool overlapping)
	{
		var extent = points.Where(p => p.Z is > .36 and < .93)
			.Select(p => side * (p.X - center)).DefaultIfEmpty().Max();
		if (extent < shoulderX + .15 || extent > .69) throw Unsupported("手臂没有从躯干向两侧伸展");

		Vec3 Section(double lateral, double expectedZ)
		{
			double x = center + side * lateral;
			var candidates = sections.AtSide(x).Where(s => s.Middle is > .34 and < .91 && s.Width < .22)
				.OrderBy(s => Math.Abs(s.Middle - expectedZ)).ToArray();
			if (candidates.Length == 0) throw Unsupported("肩到手掌之间没有连续的手臂截面");
			return new(x, candidates[0].Depth, candidates[0].Middle);
		}

		var span = extent - shoulderX;
		if (overlapping)
		{
			// Extrapolate the sleeve axis from outside the rear layer. The cuff
			// can flare, so keep it out of the shoulder estimate.
			var inner = Section(shoulderX + span * .35, .76);
			var outer = Section(shoulderX + span * .55, inner.Z);
			var start = inner + (inner - outer) * (.35 / .20);
			var mid = Section(shoulderX + span * .375, inner.Z);
			var end = Section(shoulderX + span * .75, outer.Z);
			var distal = Section(shoulderX + span * .95, end.Z);
			if (start.Z is >= .64 and <= .90 && distal.Z <= start.Z + .1 && distal.Z >= start.Z - .40)
				return new(start, mid, end, distal);
		}
		var upper = Section(shoulderX + span * .24, .76);
		var elbow = Section(shoulderX + span * .45, upper.Z);
		var wrist = Section(shoulderX + span * .75, elbow.Z);
		var tip = Section(shoulderX + span * .95, wrist.Z);
		var shoulder = upper + (upper - elbow) * (.24 / .21);
		if (shoulder.Z is < .64 or > .90 || tip.Z > shoulder.Z + .1 || tip.Z < shoulder.Z - .40)
			throw Unsupported("手臂角度超出 A/T 站姿范围");
		return new(shoulder, elbow, wrist, tip);
	}



	// Long, disconnected head ornaments can run behind both arms and across the waist.
	// Keep the surface with its root for subsequent chain generation.
	private static void BindSeparateLayers(Vec3[] points, SourceGeometry geometry,
		SourceVertex[] skin, List<Segment> bones, int skull, Vec3 head, ArmJoints left, ArmJoints right, bool overlapping)
	{
		var (ids, sites, _, count) = SurfaceSkinWeights.Weld(points);
		var (offsets, neighbors) = SurfaceSkinWeights.BuildGraph(geometry.Triangles, ids, sites, count);
		var (component, _) = SurfaceSkinWeights.FindComponents(offsets, neighbors);
		var attached = new bool[count];
		var torso = new bool[count];
		foreach (var group in Enumerable.Range(0, count).Where(i => component[i] >= 0).GroupBy(i => component[i]))
		{
			var top = group.MaxBy(i => sites[i].Z);
			var root = sites[top];
			attached[group.Key] = IsRearStrand(group, sites, head) ||
				overlapping && root.Z >= head.Z && Vec3.Distance(root, head) <= .15 &&
				!group.Any(i => sites[i].Z < .34 || Math.Abs(sites[i].X - head.X) > .20) &&
				group.Any(i => sites[i].Z < head.Z - .12);
			// A separate bodice or strap inside both upper arms doesn't follow the
			// elbow. Restrict it to the trunk only when it stays clear of both shafts.
			torso[group.Key] = overlapping && root.Z < head.Z && group.All(i =>
			{
				var p = sites[i];
				var arm = p.X > head.X ? left : right;
				var axis = arm.Elbow - arm.Shoulder;
				return Math.Abs(p.X - head.X) < Math.Abs(arm.Elbow.X - head.X) &&
					(Vec3.Dot(p - arm.Shoulder, axis) < .22 * Vec3.Dot(axis, axis) ||
					Vec3.Cross(p - arm.Shoulder, axis).Length > .038 * axis.Length);
			});
		}
		// A hair tie and the tuft below it may be disconnected from the shaft.
		// Require the same primitive and contact with the bottom of a head-bound strand.
		foreach (var part in geometry.Parts)
		{
			var groups = Enumerable.Range(part.VertexStart, part.VertexCount)
				.Select(i => ids[i]).Distinct().Where(i => component[i] >= 0)
				.GroupBy(i => component[i]).ToArray();
			var ends = groups.Where(g => attached[g.Key]).Select(g => sites[g.MinBy(i => sites[i].Z)]).ToArray();
			foreach (var group in groups)
			{
				if (attached[group.Key]) continue;
				var tip = sites[group.MaxBy(i => sites[i].Z)];
				if (ends.Any(end => Vec3.Distance(end, tip) < .025) &&
					group.All(i => Vec3.Distance(sites[i], tip) < .10))
					attached[group.Key] = true;
			}
		}
		for (var i = 0; i < skin.Length; i++)
		{
			var group = component[ids[i]];
			if (group < 0) continue;
			if (attached[group])
				skin[i] = skin[i] with { Weight0 = new(skull, 1), Weight1 = default, Weight2 = default };
			else if (torso[group])
				skin[i] = Skin(skin[i], points[i], head.X, bones, true, excludeArms: true);
		}
	}

	private static SourceVertex Skin(SourceVertex vertex, Vec3 point, double center, List<Segment> bones, bool overlapping,
		bool excludeArms = false)
	{
		Span<double> best = stackalloc double[3] { double.MaxValue, double.MaxValue, double.MaxValue };
		Span<int> indices = stackalloc int[3];
		for (int i = 0; i < bones.Count; i++)
		{
			var bone = bones[i];
			if (excludeArms && bone.Side != 0 && !bone.Leg) continue;
			var lateral = bone.Side * (point.X - center);
			if (bone.Side != 0 && lateral < (bone.Leg ? -.002 : -.015)) continue;
			var axis = bone.End - bone.Start;
			double along = Math.Clamp(Vec3.Dot(point - bone.Start, axis) / Math.Max(Vec3.Dot(axis, axis), 1e-12), .07, .93);
			var delta = point - (bone.Start + axis * along);
			// The arm and torso may overlap in depth. Measure mostly in the frontal plane;
			// the depth term still distinguishes a protruding foot from a shin.
			var distance = delta.X * delta.X + .50 * delta.Y * delta.Y + delta.Z * delta.Z;
			if (overlapping && bone.Side != 0 && !bone.Leg)
			{
				// A chest panel or a trailing layer can be close in projection but
				// lie well outside the sleeve. Penalize excess radial distance smoothly.
				var excess = Math.Max(0, delta.Length - .038);
				distance += 6 * excess * excess;
			}
			for (int rank = 0; rank < 3; rank++)
			{
				if (distance >= best[rank]) continue;
				for (int slot = 2; slot > rank; slot--)
				{
					best[slot] = best[slot - 1];
					indices[slot] = indices[slot - 1];
				}
				best[rank] = distance;
				indices[rank] = i;
				break;
			}
		}

		// Smooth joint transition with compact falloff, in units of character height.
		var second = Math.Exp(-(best[1] - best[0]) / .001);
		var third = Math.Exp(-(best[2] - best[0]) / .001);
		var total = 1 + second + third;
		return vertex with
		{
			Weight0 = new(indices[0], (float)(1 / total)),
			Weight1 = new(indices[1], (float)(second / total)),
			Weight2 = new(indices[2], (float)(third / total))
		};
	}
}
