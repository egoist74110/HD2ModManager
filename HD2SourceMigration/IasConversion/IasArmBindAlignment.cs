using HD2SourceModel;
using HD2SourceMigration.Retarget;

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
			if (NativeArmFit.IsArmBone(node.Name) && physics?.WeightTarget(node.Slot) is null && avatar.Find(node.Name) is { } target)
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
			var anchor = NativeArmFit.ShoulderAnchor(shoulder.WorldOrigin, standing?.Invoke(side + "clavicle"), standing?.Invoke(shoulder.DisplayName));

			var fit = NativeArmFit.Create(shoulder.WorldOrigin, elbow.WorldOrigin, hand.WorldOrigin, anchor,
				nativeElbow.WorldOrigin, nativeHand.WorldOrigin, upper.Position, wrist.Position);
			SetSegment(profile, shoulder.DisplayName, side + "shoulder_twist", fit.Upper);
			SetSegment(profile, elbow.DisplayName, side + "hand_twist", fit.Forearm);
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

	private void SetSegment(IasRigProfile profile, string name, string twistName, Mat4? segment)
	{
		if (segment is not { } frame) return;
		var inverse = frame.Inverse();
		foreach (var node in profile.Nodes)
			if ((node.Name == name || node.Name == twistName) && framesBySlot.ContainsKey(node.Slot))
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
}
