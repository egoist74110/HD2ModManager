using System.Numerics;
using HD2SourceMigration.AutoPhysics;

namespace HD2SourceMigration.IasPackaging;

internal static class IasAutoPhysicsPresets
{
	// 为自动链及固定身体代理保留独立过滤位；旧 VPK 链仍使用原来的 bit 30。
	private const uint BodyLayer = 1u << 29;
	internal sealed record BodyCapsule(string Name, AnalysisBone Start, AnalysisBone End, float Radius, uint Layer)
	{
		internal object Authoring() => new
		{
			name = Name, kind = "CAPSULE", bone = Start.Name, bone_b = End.Name,
			a = new[] { 0f, 0f, 0f }, b = new[] { 0f, 0f, 0f },
			radius = Radius, group_mask = Layer, collision_mask = BodyLayer,
		};
	}

	internal static object Chain(IasAutoChain chain, IReadOnlyList<BodyCapsule> capsules)
	{
		var strip = chain.StripPoints.Length != 0;
		// 长发来自本机 IAS 作者链的中位刚度、阻尼。裙、头纱暂无可辨认的
		// 作者样本，采用 HD2PHY1 的阻尼/重力默认值和相近布料的低刚度。
		var (stiffness, damping, gravity, limit) = chain.Category switch
		{
			PartCategory.LongHair when strip => (4f, 0.25f, -4f, 15f),
			PartCategory.LongHair => (4f, 0.25f, -9.81f, 90f),
			PartCategory.Skirt => (4f, 0.25f, -9.81f, 45f),
			PartCategory.Veil => (4f, 0.25f, -9.81f, 45f),
			PartCategory.CapeOrRibbon => (4f, 0.45f, -9.81f, 55f),
			PartCategory.CoatHem => (4f, 0.25f, -9.81f, 45f),
			_ => (8f, 0.25f, -9.81f, 45f),
		};
		// 宽发片的 15° 取自 W48 作者发链 2.5–30° 范围及 W49 原生对照。
		// 全局弯曲参考让小角度不会在首节之后逐节累积。
		var minimum = strip ? MathF.PI / 12 : chain.Category == PartCategory.LongHair ? 1.4f : MathF.PI / 6;
		var angle = Math.Clamp(chain.Angle, minimum, limit * MathF.PI / 180);
		var collisionMask = capsules.Aggregate(0u, (mask, capsule) => mask | capsule.Layer);
		return new
		{
			name = chain.Bones[0],
			stiffness,
			damping,
			gravity = new[] { 0f, 0f, gravity },
			group_mask = BodyLayer,
			collision_mask = collisionMask,
			root_swing = true,
			local_bend = !strip,
			joints = chain.Bones.Select((bone, index) => new
			{
				bone,
				radius = index == 0 ? 0f : chain.Radii[index - 1],
				stiffness_scale = index == 0 ? 0f : 1f,
				damping_scale = index == 0 ? 0f : 1f,
				limit_kind = index == 0 ? "NONE" : "CONE",
				limit_angle = index == 0 ? 0f : angle,
				limit_angle2 = index == 0 ? 0f : angle,
				override_collision_filter = strip && index > 0,
				group_mask = strip && index > 0 ? BodyLayer : 0u,
				collision_mask = strip && index > 0 ? RestContactMask(chain.StripPoints[index], chain.Radii[index - 1], capsules) : 0u,
			}).ToArray(),
		};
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
		AnalysisUnit[] consumers, bool isolatedLayers)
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
		return shapes.ToArray();

		void Add(string start, string end, float fallback)
		{
			if (!bones.TryGetValue(start, out var a) || !bones.TryGetValue(end, out var b) ||
				Vector3.DistanceSquared(a.Origin, b.Origin) < 1e-8f)
				return;
			var radii = body.Select(donor => BodyCollision.RadialSamples(donor.Geometry, a, b, donor.Analysis.Parts))
				.Where(samples => samples.Length >= 12).Select(samples => BodyCollision.Percentile(samples, 0.70f)).ToArray();
			var radius = radii.Length == 0 ? frame.Scale * fallback : Math.Clamp(radii.Max(), frame.Scale * 0.07f, frame.Scale * 0.36f);
			shapes.Add(new($"auto_body_{start}_{end}", a, b, radius,
				isolatedLayers ? 1u << (20 + shapes.Count) : BodyLayer));
		}
	}
}
