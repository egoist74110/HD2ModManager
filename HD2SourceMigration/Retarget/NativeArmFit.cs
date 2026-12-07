using HD2SourceModel;

namespace HD2SourceMigration.Retarget;

/// <summary>Fits humanoid skin in bind space. All segment points must use the same world coordinates.</summary>
internal readonly record struct NativeArmFit(Mat4? Upper, Mat4? Forearm)
{
	internal static NativeArmFit Create(Vec3 shoulder, Vec3 elbow, Vec3 wrist, Vec3 shoulderAnchor,
		Vec3 targetElbow, Vec3 targetWrist, Mat4 upperRotation, Mat4 wristRotation) => new(
			Segment(shoulder, elbow, shoulderAnchor, targetElbow, upperRotation),
			Segment(elbow, wrist, targetElbow, targetWrist, wristRotation));

	internal static Vec3 ShoulderAnchor(Vec3 shoulder, Mat4? collarPose, Mat4? armPose) =>
		collarPose is { } collar && armPose is { } arm && arm.TryInvert(out var undoArm)
			? undoArm.TransformPoint(collar.TransformPoint(shoulder)) : shoulder;

	internal static Mat4? Segment(Vec3 start, Vec3 end, Vec3 targetStart, Vec3 targetEnd, Mat4 bindDelta)
	{
		var axis = end - start;
		var lengthSquared = Vec3.Dot(axis, axis);
		if (lengthSquared < 1e-10) return null;
		// Add just enough lengthwise displacement to hit both endpoints. Offsets
		// perpendicular to the bone retain their rotated cross-section (skin and sleeves).
		var rotatedAxis = bindDelta.TransformPoint(axis) - bindDelta.Origin;
		var targetAxis = targetEnd - targetStart;
		if (Vec3.Dot(rotatedAxis, targetAxis) <= 0) return null;
		var correction = targetAxis - rotatedAxis;
		var gradient = axis / lengthSquared;
		var origin = targetStart - (bindDelta.TransformPoint(start) - bindDelta.Origin)
			- correction * Vec3.Dot(gradient, start);
		var frame = new Mat4(
			bindDelta.M11 + correction.X * gradient.X, bindDelta.M12 + correction.X * gradient.Y, bindDelta.M13 + correction.X * gradient.Z, origin.X,
			bindDelta.M21 + correction.Y * gradient.X, bindDelta.M22 + correction.Y * gradient.Y, bindDelta.M23 + correction.Y * gradient.Z, origin.Y,
			bindDelta.M31 + correction.Z * gradient.X, bindDelta.M32 + correction.Z * gradient.Y, bindDelta.M33 + correction.Z * gradient.Z, origin.Z,
			0, 0, 0, 1);
		return frame.TryInvert(out _) ? frame : null;
	}

	internal static bool IsArmBone(string name) => name.Length > 2 && name[..2] is ("l_" or "r_") &&
		(name.AsSpan(2) is "shoulder" or "shoulder_twist" or "elbow" or "hand_twist" or "hand" or
		 "thumb_finger1" or "thumb_finger2" or "thumb_finger3" or
		 "index_finger1" or "index_finger2" or "index_finger3" or
		 "middle_finger1" or "middle_finger2" or "middle_finger3" or
		 "ring_finger1" or "ring_finger2" or "ring_finger3" or
		 "pinky_finger1" or "pinky_finger2" or "pinky_finger3");
}
