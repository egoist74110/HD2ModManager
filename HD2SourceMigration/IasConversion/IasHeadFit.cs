using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

// Match the global head control: scale dominant head descendants about the neck/head seam.
internal sealed class IasHeadFit
{
	private readonly HashSet<int> subtree = [];
	private readonly Vec3 pivot;
	private readonly double scale;
	internal bool Active => subtree.Count != 0;
	internal double LengthScale(int index) => subtree.Contains(index) ? scale : 1;

	internal IasHeadFit(IReadOnlyList<Hd2RigBone> bones, double scale)
	{
		this.scale = scale;
		if (scale == 1 || bones.FirstOrDefault(b => b.Name == "head") is not { } head) return;
		var neck = bones.FirstOrDefault(b => b.Name == "neck");
		pivot = neck is null ? head.WorldOrigin : (head.WorldOrigin + neck.WorldOrigin) * 0.5;
		foreach (var bone in bones)
			if (bone.Index == head.Index || subtree.Contains(bone.ParentIndex)) subtree.Add(bone.Index);
	}

	internal Vec3 Position(Vec3 point, int index) => subtree.Contains(index) ? pivot + (point - pivot) * scale : point;

	internal Hd2RigBone MoveBone(Hd2RigBone bone)
	{
		if (!subtree.Contains(bone.Index)) return bone;
		var p = Position(bone.WorldOrigin, bone.Index);
		var m = bone.WorldBind;
		return bone with { WorldBind = new(m.M11, m.M12, m.M13, p.X, m.M21, m.M22, m.M23, p.Y,
			m.M31, m.M32, m.M33, p.Z, m.M41, m.M42, m.M43, m.M44) };
	}
}
