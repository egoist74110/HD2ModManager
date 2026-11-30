using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

internal static class AutoPhysicsPresets
{
	internal const string Version = "6";
	internal const float MaxSteadyTipFraction = 0.005f;
	// physbone_compat.lua 的 SOURCE_UNIT_TO_METERS。运行时以这一比例解码长度。
	private const float MetresPerSourceUnit = 0.75f * 0.0254f;

	// 先列出姿态响应的物理值。几何长度与角度在每根骨上运行时传入。
	private sealed record Preset(float TipGravity, float YawK, float YawD, float PitchK, float PitchD, float AlongK, float AlongD);

	private static readonly IReadOnlyDictionary<PartCategory, Preset> Presets = new Dictionary<PartCategory, Preset>
	{
		[PartCategory.LongHair] = new(0, 24, 5, 24, 5, 100, 0), // 6 包 80 骨。沿用 W42 的回正与阻尼，重力按每节长度限幅。
		[PartCategory.Skirt] = new(0, 34, 7, 34, 7, 100, 0), // 4 包 48 骨。裙腰回正比长发强，阻尼比约 0.60。
		[PartCategory.Veil] = new(0, 21, 5, 21, 5, 100, 0), // 无作者头纱标签。沿用披风来源，薄纱回正略低于长发。
		[PartCategory.CapeOrRibbon] = new(0, 27, 6, 27, 6, 100, 0), // 5 包 38 骨。回正取长发和裙摆之间。
		[PartCategory.Tail] = new(0, 50, 7, 50, 7, 100, 0), // 2 包 10 骨的尾骨中位数。
		[PartCategory.Accessory] = new(0, 65, 9, 65, 9, 100, 0), // 无挂件标签。保留 v3 的回正与阻尼，重力受静止偏移预算限制。
		[PartCategory.ShortHair] = new(200, 50, 7, 50, 7, 100, 0), // 2 包 15 骨的前发和侧发中位数。
		[PartCategory.CoatHem] = new(200, 65, 9, 65, 9, 100, 0), // 无外套下摆标签。裙骨中位数加 15 刚度和 2 阻尼。
		[PartCategory.Chest] = new(10, 50, 6, 50, 6, 100, 0), // 9 包 30 骨中位数，只用于显式指定。
	};

	internal static bool UsesSuspendedCenterline(PartCategory category)
		=> category is PartCategory.LongHair or PartCategory.Veil or PartCategory.Skirt or PartCategory.CapeOrRibbon;

	// W43 近地表重力与近临界阻尼。有可靠身体段的悬垂链才使用这些参数。
	private static readonly IReadOnlyDictionary<PartCategory, Preset> ContactPresets = new Dictionary<PartCategory, Preset>
	{
		[PartCategory.LongHair] = new(500, 10, 7, 10, 7, 100, 0),
		[PartCategory.Veil] = new(500, 8, 7, 8, 7, 100, 0),
		[PartCategory.Skirt] = new(500, 16, 9, 16, 9, 100, 0),
		[PartCategory.CapeOrRibbon] = new(500, 12, 8, 12, 8, 100, 0),
	};

	internal static SourceJiggleBone Create(PartCategory category, float metres, float limit, int segments = 1, bool contact = false)
	{
		var p = contact ? ContactPresets[category] : Presets[category];
		// g/(K·L) 是小角度下的单节重力偏转。分摊整链预算并留出 50% 余量，
		// 使父节偏转累加后，末端到作者静止位置的距离仍以整链弧长的 0.5% 为验收上限。
		var gravity = !contact && (UsesSuspendedCenterline(category) || category == PartCategory.Accessory)
			? (MaxSteadyTipFraction * 0.5f / segments) * Math.Min(p.YawK, p.PitchK) * metres / MetresPerSourceUnit
			: p.TipGravity;
		// 仅启用柔性与圆锥限位。未启用的独立轴限位、反弹和基座弹簧字段写 0。
		return new(SourceJiggleBone.Flexible | SourceJiggleBone.AngleConstrained,
			metres / MetresPerSourceUnit, gravity, p.YawK, p.YawD, p.PitchK, p.PitchD, p.AlongK, p.AlongD, limit,
			0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
	}

	internal static float ContactLimit(PartCategory category, bool root) => (category switch
	{
		PartCategory.LongHair => root ? 80f : 11f,
		PartCategory.Veil => root ? 14f : 3f,
		PartCategory.Skirt => root ? 18f : 4f,
		_ => root ? 60f : 11f,
	}) * (MathF.PI / 180);

	internal static float ConeLimit(PartCategory category, float geometryLimit, bool root) => category switch
	{
		PartCategory.LongHair or PartCategory.CapeOrRibbon => (root ? 9f : 5f) * (MathF.PI / 180),
		PartCategory.Veil or PartCategory.Skirt => (root ? 7f : 4f) * (MathF.PI / 180),
		PartCategory.Accessory => Math.Min(geometryLimit, (root ? 7f : 4f) * (MathF.PI / 180)),
		_ => geometryLimit
	};
}
