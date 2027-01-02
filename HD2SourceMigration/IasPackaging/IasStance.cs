using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>IAS 绑定空间。角色向前为 +Y，左侧为 -X。只定义外观，动画轴由写出层保留。</summary>
internal static class IasStance
{
	private const double Rad = Math.PI / 180;
	internal static int Side(string side) => side == "l" ? -1 : 1;

	// 踝落在同侧髋下。窄髋留出鞋间隙，限制极端姿势的单次修正。
	internal static double LegAngle(Vec3 hip, Vec3 other, Vec3 ankle)
	{
		var axis = ankle - hip;
		var span = hip.X - other.X;
		if (axis.Z >= -.1 || Math.Abs(span) < .01) return 0;
		var radius = Math.Sqrt(axis.X * axis.X + axis.Z * axis.Z);
		var gap = Math.Max(0, .08 * radius - Math.Abs(span) * .5);
		var target = Math.CopySign(gap, span);
		return Math.Clamp(Math.Atan2(axis.X, -axis.Z) - Math.Asin(target / radius), -8 * Rad, 8 * Rad);
	}

	// 限制过宽的肩线，保留窄肩和不对称高度。单侧最多内收半个腕宽。
	internal static Vec3 Shoulder(Vec3 shoulder, Vec3 other, double reach)
	{
		var span = new Vec3(other.X - shoulder.X, other.Y - shoulder.Y, 0);
		if (reach <= 0 || span.Length <= reach * .42) return shoulder;
		return shoulder + span.Normalized() * Math.Min((span.Length - reach * .42) * .25, reach * .025);
	}

	internal static (Vec3 Upper, Vec3 Fore) Arm(string side, double breadth, double reach)
	{
		var sign = Side(side);
		// 宽肩角色稍收上臂，窄肩留出腰胯间隙。前臂保留向外延伸量。
		var elevation = (34 + Math.Clamp((breadth / Math.Max(.01, reach) - .4) * 20, -2, 2)) * Rad;
		var upper = new Vec3(sign * Math.Cos(elevation), -.035, -Math.Sin(elevation)).Normalized();
		return (upper, new Vec3(sign * .695, .64, -.325).Normalized());
	}

	internal static Mat3 Palm(string side, Vec3 fore)
	{
		var sign = Side(side);
		var forward = (fore + new Vec3(-sign * .10, .04, -.11)).Normalized();
		var normal = Vec3.Cross(forward, new Vec3(-sign * .50, .73, .46)).Normalized();
		return Mat3.FromColumns(forward, Vec3.Cross(normal, forward), normal);
	}

	// 各指在掌坐标系内独立定义张开角与三节累计弯曲角。左右手法线反向。
	internal static Vec3 Finger(Mat3 palm, string side, string stem, int joint)
	{
		(double spread, double baseCurl, double midCurl, double tipCurl) = stem switch
		{
			"thumb" => (33, 12, 14, 31),
			"index" => (9, 16, 32, 37),
			"middle" => (0, 16, 41, 45),
			"ring" => (-4, 20, 36, 51),
			"pinky" => (-12, 21, 27, 46),
			_ => throw new ArgumentOutOfRangeException(nameof(stem))
		};
		var curl = -Side(side) * Rad * (joint switch { 0 => baseCurl, 1 => midCurl, _ => tipCurl });
		return palm.Transform(new Vec3(Math.Cos(curl) * Math.Cos(spread * Rad),
			Math.Cos(curl) * Math.Sin(spread * Rad), Math.Sin(curl)));
	}
}
