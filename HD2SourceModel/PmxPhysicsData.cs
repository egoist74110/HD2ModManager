namespace HD2SourceModel;

/// <summary>Lengths use Source inches. Dimensions and angles retain the PMX local XYZ axes.</summary>
public sealed record PmxRigidBody(int Bone, byte Mode, byte Shape, byte Group, ushort Mask,
	Vec3 Dimensions, Vec3 Center, Vec3 Rotation, float AngularDamping)
{
	public float Mass { get; init; }
	public float LinearDamping { get; init; }
	public float Restitution { get; init; }
	public float Friction { get; init; }
}

public sealed record PmxRigidJoint(byte Type, int A, int B,
	Vec3 Rotation, Vec3 Minimum, Vec3 Maximum, Vec3 AngularSpring)
{
	public int SourceIndex { get; init; }
	// Preserve raw PMX local axes and units for source comparison.
	public Vec3 SourcePosition { get; init; }
	// Same axes and units as body.Center and source bind positions.
	public Vec3 BindPosition => new Vec3(SourcePosition.X, SourcePosition.Z, SourcePosition.Y) * PmxReader.InchesPerUnit;
	public Vec3 TranslationMinimum { get; init; }
	public Vec3 TranslationMaximum { get; init; }
	// Extent per joint axis in the units of body.Center.
	public Vec3 TranslationRange => (TranslationMaximum - TranslationMinimum) * PmxReader.InchesPerUnit;
	public Vec3 LinearSpring { get; init; }
	public Vec3 SourceAngularSpring { get; init; }

	/// <summary>A joint at a bind position with the same stop on every axis, for parts the author left without physics.</summary>
	public static PmxRigidJoint At(Vec3 position, int a, int b, double stop) =>
		new(0, a, b, Vec3.Zero, new Vec3(-stop, -stop, -stop), new Vec3(stop, stop, stop), Vec3.Zero)
	{
		SourcePosition = new Vec3(position.X, position.Z, position.Y) * (1 / PmxReader.InchesPerUnit),
	};

	public PmxJointMotion MotionFor(int index, PmxRigidBody body, double length)
	{
		static double Bound(double lo, double hi) => lo > hi ? Math.PI : Math.Max(Math.Abs(lo), Math.Abs(hi));
		var angle = Math.Max(Bound(Minimum.X, Maximum.X),
			Math.Max(Bound(Minimum.Y, Maximum.Y), Bound(Minimum.Z, Maximum.Z)));
		var limit = (float)Math.Clamp(angle, .0001, Math.PI / 2);
		var k = (float)Math.Clamp(10 + AngularSpring.Length, 10, 100);
		var drag = -Math.Log(Math.Max(1e-6, 1 - Math.Clamp(body.AngularDamping, 0, 1)));
		var damping = (float)(Math.Sqrt(k) + drag);
		var jiggle = new SourceJiggleBone(
			SourceJiggleBone.Flexible | SourceJiggleBone.AngleConstrained,
			(float)length, 9.81f / .01905f, k, damping, k, damping, 100, 0, limit,
			0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
		return new(body.Mode, Rotation, Minimum, Maximum, AngularSpring, body.AngularDamping, jiggle)
			{ RigidBodyIndex = index };
	}
}

public sealed record PmxPhysicsData(IReadOnlyList<PmxRigidBody> Bodies, IReadOnlyList<PmxRigidJoint> Joints)
{
	public IReadOnlyList<PmxRigidJoint> UnsupportedJoints { get; init; } = [];
	/// <summary>Source bones of neighbouring cloth links whose skin is one connected surface.</summary>
	public IReadOnlyList<(int A, int B)> ClothSeams { get; init; } = [];
}
