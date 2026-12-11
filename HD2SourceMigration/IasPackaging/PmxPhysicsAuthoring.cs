using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static class PmxPhysicsAuthoring
{
	// Some PMX exports put a whole strip under one skeleton parent. Only extend a
	// known chain along a real joint which descends mostly vertically in bind pose.
	public static SourceModelDocument Prepare(SourceModelDocument model, bool inferFlatStrips)
	{
		var bones = model.Bones.ToArray();
		if (inferFlatStrips && model.PmxPhysics is { } physics)
		{
			var occupied = bones.Where(b => b.PmxMotion is not null && b.ParentIndex >= 0
				&& bones[b.ParentIndex].PmxMotion is not null).Select(b => b.ParentIndex).ToHashSet();
			var edges = new List<(int Upper, int Lower, int Body, PmxRigidJoint Joint, double Score, double Length)>();
			foreach (var joint in physics.Joints)
			{
				var a = physics.Bodies[joint.A];
				var b = physics.Bodies[joint.B];
				if (a.Bone < 0 || b.Bone < 0 || a.Mode == 0 || b.Mode == 0)
					continue;
				var upper = bones[a.Bone];
				var lower = bones[b.Bone];
				var body = joint.B;
				if (upper.WorldBind.Origin.Z < lower.WorldBind.Origin.Z)
				{
					(upper, lower) = (lower, upper);
					body = joint.A;
				}
				if (upper.ParentIndex < 0 || upper.ParentIndex != lower.ParentIndex
					|| lower.PmxMotion is not null || lower.Name?.StartsWith("ValveBiped.", StringComparison.Ordinal) == true)
					continue;
				var delta = upper.WorldBind.Origin - lower.WorldBind.Origin;
				var length = delta.Length;
				if (length > 1e-5 && delta.Z >= .8 * length)
					edges.Add((upper.Index, lower.Index, body, joint, delta.Z / length, length));
			}
			foreach (var edge in edges.OrderByDescending(e => bones[e.Upper].WorldBind.Origin.Z)
				.ThenByDescending(e => e.Score).ThenBy(e => e.Length))
			{
				if (bones[edge.Upper].PmxMotion is null || bones[edge.Lower].PmxMotion is not null
					|| !occupied.Add(edge.Upper))
					continue;
				var body = physics.Bodies[edge.Body];
				var bone = bones[edge.Lower];
				var length = 2 * Vec3.Distance(body.Center, bone.WorldBind.Origin);
				bones[edge.Lower] = bone with
				{
					ParentIndex = edge.Upper,
					PmxMotion = edge.Joint.MotionFor(edge.Body, body, length > 1e-5 ? length : edge.Length),
				};
			}
		}

		return model with { Bones = bones.Select(bone => bone.PmxMotion is { } motion
			? bone with { Jiggle = motion.Jiggle } : bone).ToArray() };
	}

	public static object Export(SourceModelDocument model, RetargetResult retarget, Hd2Rig rig,
		IReadOnlyDictionary<int, Mat4> customWorld, IReadOnlyDictionary<int, Func<Vec3, Vec3>> pointPoses,
		IasPmxPhysicsTrial mode)
	{
		var physics = model.PmxPhysics;
		var simulated = retarget.ExtraBones.Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
		var bones = model.Bones.Where(b => b.PmxMotion is { RigidBodyIndex: >= 0 } && simulated.Contains(b.DisplayName))
			.ToDictionary(b => b.PmxMotion!.RigidBodyIndex, b => b.DisplayName);
		var filters = bones.Select(pair =>
		{
			var body = physics!.Bodies[pair.Key];
			return new { bone = pair.Value, body.Group, body.Mask };
		});
		var joints = (mode == IasPmxPhysicsTrial.Strips ? physics?.Joints : null)
			?.Where(j => bones.ContainsKey(j.A) && bones.ContainsKey(j.B))
			.Select(j => new[] { bones[j.A], bones[j.B] }) ?? [];

		var colliders = new List<object>();
		for (var index = 0; index < (physics?.Bodies.Count ?? 0); index++)
		{
			var body = physics!.Bodies[index];
			if (body.Mode != 0 || body.Group > 15 || body.Mask == 0
				|| !retarget.PmxBodyTransforms.TryGetValue(body.Bone, out var transform)
				|| !retarget.Resolved.TryGetValue(body.Bone, out var anchor)
				|| retarget.Hops.GetValueOrDefault(body.Bone, -1) != 0
				|| rig.Bones[anchor].Name is not { } name
				|| !customWorld.TryGetValue(anchor, out var anchorWorld))
				continue;

			var (axis, halfLength, radius) = Capsule(body);
			if (!(radius > 0) || !double.IsFinite(radius + halfLength))
				continue;
			var rotation = RetargetMath.RotAxisAngle(new(0, 1, 0), body.Rotation.Y)
				* RetargetMath.RotAxisAngle(new(1, 0, 0), body.Rotation.X)
				* RetargetMath.RotAxisAngle(new(0, 0, 1), body.Rotation.Z);
			Vec3 MapDirection(Vec3 direction)
			{
				var raw = rotation.Transform(direction);
				return new(raw.X, raw.Z, raw.Y);
			}
			var pose = pointPoses.GetValueOrDefault(anchor);
			Vec3 World(Vec3 point)
			{
				var p = transform.TransformPoint(point);
				return pose is null ? p : pose(p);
			}
			var offset = MapDirection(axis) * halfLength;
			var perpendicular = Math.Abs(axis.X) > .5 ? new Vec3(0, 1, 0) : new Vec3(1, 0, 0);
			var center = World(body.Center);
			var restA = World(body.Center - offset);
			var restB = World(body.Center + offset);
			var inverse = anchorWorld.Inverse();
			var scaledRadius = Math.Min(
				Vec3.Distance(center, World(body.Center + MapDirection(perpendicular) * radius)),
				Vec3.Distance(center, World(body.Center + MapDirection(Vec3.Cross(axis, perpendicular)) * radius)));
			if (!(scaledRadius is > 0 and <= 10))
				continue;
			colliders.Add(new
			{
				name = $"pmx_body_{index}", bone = name, kind = halfLength > 0 ? "CAPSULE" : "SPHERE",
				a = Values(inverse.TransformPoint(restA)), b = Values(inverse.TransformPoint(restB)),
				restA = Values(restA), restB = Values(restB),
				radius = scaledRadius, sourceShape = body.Shape, body.Group, body.Mask,
			});
		}
		return new { colliders, filters, joints, nativeHeadMotion = mode == IasPmxPhysicsTrial.Automatic };
	}

	private static (Vec3 Axis, double HalfLength, double Radius) Capsule(PmxRigidBody body)
	{
		var size = body.Dimensions;
		if (body.Shape == 0) return (new(0, 1, 0), 0, size.X);
		if (body.Shape == 2) return (new(0, 1, 0), Math.Max(0, size.Y) * .5, size.X);
		if (body.Shape != 1) return default;

		// Fit an inscribed capsule along the box's longest half extent.
		if (size.X >= Math.Max(size.Y, size.Z))
			return (new(1, 0, 0), size.X - Math.Min(size.Y, size.Z), Math.Min(size.Y, size.Z));
		if (size.Y >= size.Z)
			return (new(0, 1, 0), size.Y - Math.Min(size.X, size.Z), Math.Min(size.X, size.Z));
		return (new(0, 0, 1), size.Z - Math.Min(size.X, size.Y), Math.Min(size.X, size.Y));
	}

	internal static Mat3 JointRotation(Vec3 angles) =>
		RetargetMath.RotAxisAngle(new(0, 0, 1), angles.Z)
		* RetargetMath.RotAxisAngle(new(0, 1, 0), angles.Y)
		* RetargetMath.RotAxisAngle(new(1, 0, 0), angles.X);

	private static double[] Values(Vec3 value) => [value.X, value.Y, value.Z];
}
