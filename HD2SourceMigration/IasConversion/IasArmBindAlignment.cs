using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal sealed class IasArmBindAlignment
{
	private readonly Dictionary<int, (Mat4 Position, Mat4 Normal)> framesBySlot = [];

	internal IasArmBindAlignment(IasRigProfile profile, IReadOnlyList<Hd2RigBone> source, Hd2Rig avatar,
		IasPhysicsMigration? physics = null, Func<string, Mat4?>? standing = null)
	{
		for (var i = 0; i < profile.Nodes.Count; i++)
		{
			var node = profile.Nodes[i];
			if (IsArmBone(node.Name) && physics?.WeightTarget(node.Slot) is null && avatar.Find(node.Name) is { } target)
			{
				var bind = source[i].WorldBind;
				var delta = target.WorldBind * bind.Inverse();
				framesBySlot.Add(node.Slot, (delta, delta.Inverse().Transposed()));
			}
		}
		foreach (var side in new[] { "l_", "r_" })
		{
			var shoulder = source.FirstOrDefault(b => b.Name == side + "shoulder");
			var elbow = source.FirstOrDefault(b => b.Name == side + "elbow");
			var hand = source.FirstOrDefault(b => b.Name == side + "hand");
			if (shoulder is null || elbow is null || hand is null ||
				avatar.Find(elbow.DisplayName) is not { } nativeElbow || avatar.Find(hand.DisplayName) is not { } nativeHand ||
				!framesBySlot.TryGetValue(profile.Nodes[shoulder.Index].Slot, out var upper) ||
				!framesBySlot.TryGetValue(profile.Nodes[hand.Index].Slot, out var wrist))
				continue;

			// In idle the shoulder seam must follow the model's clavicle, while the wrist
			// must still reach the avatar grip. Undo the arm pose to bake that seam into bind space.
			var anchor = shoulder.WorldOrigin;
			if (standing?.Invoke(side + "clavicle") is { } collarPose && standing(shoulder.DisplayName) is { } armPose &&
				armPose.TryInvert(out var undoArm))
				anchor = undoArm.TransformPoint(collarPose.TransformPoint(anchor));

			FitSegment(profile, shoulder, elbow, side + "shoulder_twist", anchor, nativeElbow.WorldOrigin, upper.Position);
			FitSegment(profile, elbow, hand, side + "hand_twist", nativeElbow.WorldOrigin, nativeHand.WorldOrigin, wrist.Position);
		}
		foreach (var node in profile.Nodes)
		{
			if (node.Parent < 0 || profile.IsSemantic(node) || physics?.WeightTarget(node.Slot) is not null ||
				framesBySlot.ContainsKey(node.Slot))
				continue;
			if (framesBySlot.TryGetValue(profile.Nodes[node.Parent].Slot, out var inherited))
				framesBySlot[node.Slot] = inherited;
		}
	}

	private void FitSegment(IasRigProfile profile, Hd2RigBone start, Hd2RigBone end, string twistName,
		Vec3 targetStart, Vec3 targetEnd, Mat4 bindDelta)
	{
		var axis = end.WorldOrigin - start.WorldOrigin;
		var lengthSquared = Vec3.Dot(axis, axis);
		if (lengthSquared < 1e-10) return;
		// Add just enough lengthwise displacement to hit both endpoints. Offsets
		// perpendicular to the bone retain their rotated cross-section (skin and sleeves).
		var rotatedAxis = bindDelta.TransformPoint(axis) - bindDelta.Origin;
		var targetAxis = targetEnd - targetStart;
		if (Vec3.Dot(rotatedAxis, targetAxis) <= 0) return;
		var correction = targetAxis - rotatedAxis;
		var gradient = axis / lengthSquared;
		var origin = targetStart - (bindDelta.TransformPoint(start.WorldOrigin) - bindDelta.Origin)
			- correction * Vec3.Dot(gradient, start.WorldOrigin);
		var frame = new Mat4(
			bindDelta.M11 + correction.X * gradient.X, bindDelta.M12 + correction.X * gradient.Y, bindDelta.M13 + correction.X * gradient.Z, origin.X,
			bindDelta.M21 + correction.Y * gradient.X, bindDelta.M22 + correction.Y * gradient.Y, bindDelta.M23 + correction.Y * gradient.Z, origin.Y,
			bindDelta.M31 + correction.Z * gradient.X, bindDelta.M32 + correction.Z * gradient.Y, bindDelta.M33 + correction.Z * gradient.Z, origin.Z,
			0, 0, 0, 1);
		if (!frame.TryInvert(out var inverse)) return;
		foreach (var node in profile.Nodes)
			if ((node.Name == start.Name || node.Name == twistName) && framesBySlot.ContainsKey(node.Slot))
				framesBySlot[node.Slot] = (frame, inverse.Transposed());
	}

	internal (Vec3 Position, Vec3 Normal) Transform(Vec3 position, Vec3 normal,
		IReadOnlyList<(int Slot, float Weight)> weights)
	{
		var positionDelta = Vec3.Zero;
		var normalDelta = Vec3.Zero;
		var total = 0.0;
		var affected = false;
		foreach (var (slot, weight) in weights)
		{
			total += weight;
			if (!framesBySlot.TryGetValue(slot, out var frame))
				continue;
			affected = true;
			positionDelta += (frame.Position.TransformPoint(position) - position) * weight;
			var transformedNormal = frame.Normal.TransformPoint(normal) - frame.Normal.Origin;
			normalDelta += (transformedNormal - normal) * weight;
		}

		// 躯干和物理槽位保留单位变换，肩部交界沿原有混权过渡。
		if (!affected)
			return (position, normal);
		var blendedNormal = normal + (normalDelta / total);
		return (position + (positionDelta / total), blendedNormal.Length > 1e-10 ? blendedNormal.Normalized() : normal);
	}

	// HD2 的 shoulder/elbow 分别是上臂和前臂，hand_twist 隶属 elbow。
	// 锁骨保留源位置，避免它的混权把绑定差值带到衣身和头颈。
	internal static bool IsArmBone(string name) => name.Length > 2 && name[..2] is ("l_" or "r_") &&
		(name.AsSpan(2) is "shoulder" or "shoulder_twist" or "elbow" or "hand_twist" or "hand" or
		 "thumb_finger1" or "thumb_finger2" or "thumb_finger3" or
		 "index_finger1" or "index_finger2" or "index_finger3" or
		 "middle_finger1" or "middle_finger2" or "middle_finger3" or
		 "ring_finger1" or "ring_finger2" or "ring_finger3" or
		 "pinky_finger1" or "pinky_finger2" or "pinky_finger3");
}
