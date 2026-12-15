using System.Numerics;
using HD2SourceMigration.AutoPhysics;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.IasPackaging;

internal static class IasAutoPhysicsPresets
{
	// 为自动链及固定身体代理保留独立过滤位；旧 VPK 链仍使用原来的 bit 30。
	private const uint BodyLayer = 1u << 29;
	internal sealed record BodyCapsule(string Name, AnalysisBone Start, AnalysisBone End, float Radius, uint Layer)
	{
		internal bool Shoulder { get; init; }
		internal object Authoring() => new
		{
			name = Name, kind = "CAPSULE", bone = Start.Name, bone_b = End.Name,
			a = new float[3], b = new float[3],
			radius = Radius, group_mask = Layer, collision_mask = BodyLayer,
		};
	}

	internal static object Chain(IasAutoChain chain, IReadOnlyList<BodyCapsule> capsules)
	{
		if (!chain.UpperHair) capsules = capsules.Where(c => !c.Shoulder).ToArray();
		var strip = chain.StripPoints.Length != 0;
		var guide = chain.GuidePoints.Length != 0;
		var filterRest = strip || guide;
		var points = guide ? chain.GuidePoints : chain.StripPoints;
		// 长发来自本机 IAS 作者链的中位刚度、阻尼。裙、头纱暂无可辨认的
		// 作者样本，采用 HD2PHY1 的阻尼/重力默认值和相近布料的低刚度。
		var (stiffness, damping, gravity, limit) = chain.Category switch
		{
			PartCategory.LongHair when chain.UpperHair => (6f, 0.48f, -4f, 10f),
			PartCategory.LongHair when strip => (4f, 0.25f, -4f, 15f),
			PartCategory.LongHair when chain.FittedGuide => (3f, 0.50f, -9.81f, 35f),
			PartCategory.LongHair when chain.HeadGuide => (1.7f, 0.43f, -9.81f, 65f),
			PartCategory.LongHair when guide => (4f, 0.43f, -9.81f, 29f),
			PartCategory.LongHair => (4f, 0.25f, -9.81f, 90f),
			PartCategory.Skirt => (4f, 0.25f, -9.81f, 45f),
			PartCategory.Veil => (4f, 0.25f, -9.81f, 45f),
			PartCategory.CapeOrRibbon => (4f, 0.45f, -9.81f, 55f),
			PartCategory.CoatHem => (4f, 0.25f, -9.81f, 45f),
			_ => (8f, 0.25f, -9.81f, 45f),
		};
		// 宽发片的 15° 取自 W48 作者发链 2.5–30° 范围及 W49 原生对照。
		// 全局弯曲参考让小角度不会在首节之后逐节累积。
		var minimum = chain.Category == PartCategory.LongHair ? 1.4f : MathF.PI / 6;
		var maximum = limit * (MathF.PI / 180);
		var angle = filterRest ? maximum : Math.Clamp(chain.Angle,
			chain.ExistingSkin ? MathF.PI / 12 : Math.Min(minimum, maximum), maximum);
		var collisionMask = capsules.Aggregate(0u, (mask, capsule) => mask | capsule.Layer);
		return new
		{
			name = chain.Bones[0],
			stiffness,
			damping,
			gravity = new[] { 0f, 0f, gravity },
			group_mask = BodyLayer,
			collision_mask = collisionMask,
			root_swing = !chain.FittedGuide && !chain.ExistingSkin,
			local_bend = !filterRest || ((chain.HeadGuide || chain.SupportedHair) && !chain.UpperHair),
			joints = chain.Bones.Select((bone, index) => new
			{
				bone,
				radius = JointRadius(index),
				stiffness_scale = index == 0 ? 0f : 1f,
				damping_scale = index == 0 ? 0f : 1f,
				limit_kind = index == 0 ? "NONE" : "CONE",
				limit_angle = JointLimit(index),
				limit_angle2 = JointLimit(index),
				reference_mode = guide && !chain.UpperHair && index > 0 ? "EXPLICIT_LOCAL" : "ANIMATED_SEGMENT",
				reference_direction = guide && index > 0 ? Direction(chain.GuideDirections[index]) : new[] { 0f, 1f, 0f },
				override_collision_filter = filterRest && index > 0,
				group_mask = filterRest && index > 0 ? BodyLayer : 0u,
				collision_mask = filterRest && index > 0 ? RestContactMask(points[index],
					(chain.UpperHair ? JointRadius(index) : chain.Radii[index - 1]) + (guide ? 0.002f : 0f), capsules) : 0u,
			}).ToArray(),
		};

		float JointLimit(int index)
		{
			if (index == 0) return 0f;
			return guide && !chain.HeadGuide && !chain.SupportedHair
				? (limit - 6f * (index - 1) / Math.Max(1, chain.Bones.Length - 2)) * (MathF.PI / 180) : angle;
		}
		float JointRadius(int index)
		{
			if (index == 0) return 0f;
			if (chain.UpperHair) return Math.Min(chain.Radii[index - 1], 0.035f);
			// Distal joints follow the centreline. Give the curved braid surface room between joints.
			var padding = (chain.HeadGuide || chain.SupportedHair) && index > (chain.Bones.Length - 1) / 4 ? 0.045f : 0f;
			return chain.Radii[index - 1] + (chain.FittedGuide ? padding * 0.75f : padding);
		}
		static float[] Direction(Vector3 vector) => [vector.X, vector.Y, vector.Z];
	}

	internal static object[] HairPoseRules(IasAutoChain[] chains, AnalysisUnit unit, UnitTransformInfo transform)
	{
		var head = unit.Bones.FirstOrDefault(b => b.Name == "head");
		var chest = unit.Bones.FirstOrDefault(b => b.Name == "chest");
		if (head is null || chest is null) return [];
		var headBind = Rotation(head.Index);
		var neutral = Quaternion.Normalize(Quaternion.Inverse(Rotation(chest.Index)) * headBind);
		return chains.Where(c => c.SupportedHair && !c.HeadGuide).Select(c =>
		{
			var toTarget = Quaternion.Inverse(Rotation(c.Anchor)) * headBind;
			return (object)new
			{
				enabled = true, source = head.Name, reference = chest.Name, target = c.Bones[0],
				neutral = new[] { neutral.W, neutral.X, neutral.Y, neutral.Z },
				combination = "SINGLE", influence = c.UpperHair ? 0.10f : 0.26f,
				axes = new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ }.Select((v, i) =>
				{
					var axis = "XYZ"[i].ToString();
					var delta = Vector3.Transform(v, toTarget) * 60f;
					return new { axis, secondary_axis = axis, invert = false, invert_secondary = false,
						points = new object[][] { [-60f, new[] { -delta.X, -delta.Y, -delta.Z }],
							[0f, new float[3]], [60f, new[] { delta.X, delta.Y, delta.Z }] } };
				}).ToArray(),
			};
		}).ToArray();

		Quaternion Rotation(int index) => Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(
			PatchAutoPhysics.Matrix(transform.Matrices[index].Values)));
	}

	private static uint RestContactMask(Vector3 point, float radius, IReadOnlyList<BodyCapsule> capsules)
		// 作者静态造型已伸入同一个代理时，推出它可能与限位不相容。只屏蔽这一对。
		=> capsules.Where(c => BodyCollision.DistanceToSegment(point, c.Start.Origin, c.End.Origin) >=
			c.Radius + radius).Aggregate(0u, (mask, c) => mask | c.Layer);

	internal static object[] StripLinks(IEnumerable<IasAutoChain> chains)
		=> chains.Where(chain => chain.StripPoints.Length != 0)
			.GroupBy(chain => (chain.PartId, chain.Anchor))
			.SelectMany(group =>
			{
				var columns = group.OrderBy(chain => chain.Column).ToArray();
				return columns.Zip(columns.Skip(1)).Where(pair => pair.Second.Column == pair.First.Column + 1)
					.Select(pair => (object)new
					{
						name = pair.First.Bones[0],
						chain_a = pair.First.Bones[0],
						chain_b = pair.Second.Bones[0],
						flags = 1, // HD2PHY1 LINK_FLAG_STRIP
						coupling = 1f,
						max_correction = 0.25f,
					});
			}).ToArray();

	internal static BodyCapsule[] BodyColliders((AnalysisUnit Geometry, AnalyzedUnit Analysis)[] donors,
		AnalysisUnit[] consumers, bool isolatedLayers, bool guideOnly, bool upperHair)
	{
		var bind = consumers[0];
		var frame = PartAnalysis.Frame.Create(bind.Bones);
		if (frame is null) return [];
		var bones = bind.Bones.Where(bone => consumers.All(unit => unit.Bones.Any(b => b.Name == bone.Name)))
			.GroupBy(bone => bone.Name, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
		var body = donors.Where(donor => BodyCollision.IsBodySlot(donor.Analysis.Slot) ||
			donor.Analysis.Slot is "Torso" or "Torso_Armor" or "Hip" or "Hips" or "LeftLeg" or "RightLeg").ToArray();
		var shapes = new List<BodyCapsule>();
		// 固定双端胶囊是 AQ SDK 的正式作者格式。零局部偏移使两端跟随各自的动画骨。
		// 优先从同 bind 的身体表面估半径，缺表面时用骨架尺度上的保守代理。
		Add("hips", "spine", 0.20f);
		Add("spine", "spine1", 0.21f);
		Add("spine1", "chest", 0.23f);
		Add("chest", "neck", 0.23f);
		Add("l_thigh", "l_knee", 0.145f);
		Add("r_thigh", "r_knee", 0.145f);
		if (guideOnly && bones.TryGetValue("l_thigh", out var left) && bones.TryGetValue("r_thigh", out var right))
		{
			var width = Vector3.Distance(left.Origin, right.Origin);
			if (width > 1e-4f)
				shapes.Add(new("pelvis_bridge", left, right, width * 0.92f, NextLayer()));
		}
		if (upperHair)
		{
			foreach (var side in new[] { "l", "r" })
			{
				if (bones.TryGetValue(side + "_clavicle", out var inner) && bones.TryGetValue(side + "_shoulder", out var outer))
				{
					var segment = outer.Origin - inner.Origin;
					var span = segment.Length();
					if (span <= 1e-4f) continue;
					// The shoulder proxy follows the actual clavicle. Placing it at the
					// fitted hair surface can push the back of the skull during a shrug.
					var radius = Math.Min(0.40f * span, frame.NeckLength * 0.6f);
					shapes.Add(new($"auto_{side}_shoulder", inner, outer, radius, NextLayer()) { Shoulder = true });
				}
			}
		}
		return shapes.ToArray();

		uint NextLayer() => isolatedLayers ? 1u << (20 + shapes.Count) : BodyLayer;

		void Add(string start, string end, float fallback)
		{
			if (!bones.TryGetValue(start, out var a) || !bones.TryGetValue(end, out var b) ||
				Vector3.DistanceSquared(a.Origin, b.Origin) < 1e-8f)
				return;
			var radii = body.Select(donor => BodyCollision.RadialSamples(donor.Geometry, a, b, donor.Analysis.Parts))
				.Where(samples => samples.Length >= 12).Select(samples => BodyCollision.Percentile(samples, 0.70f)).ToArray();
			var radius = radii.Length == 0 ? frame.Scale * fallback : Math.Clamp(radii.Max(), frame.Scale * 0.07f, frame.Scale * 0.36f);
			if (guideOnly) radius += start.EndsWith("_thigh", StringComparison.Ordinal) ? 0.024f : 0.014f;
			shapes.Add(new($"auto_body_{start}_{end}", a, b, radius, NextLayer()));
		}
	}
}
