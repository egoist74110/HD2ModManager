using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal sealed record IasFitSkin(IasFitRig Rig, IReadOnlyList<(int Slot, float Weight)>[] Weights);

internal sealed class IasFitRig
{
	private readonly Mat4[] bind;
	// IAS copies these poses from the avatar, so the pelvis sinks with each step. Every other joint keeps its bone length.
	private static readonly uint[] Anchors = [Hd2NameHash.Of("root"), Hd2NameHash.Of("boss")];
	private readonly uint[] hashes;
	private readonly int[] parents;
	private readonly int[] order;
	private readonly bool independent;

	internal int Slot(string name) => Array.IndexOf(hashes, Hd2NameHash.Of(name));
	internal int Count => bind.Length;
	internal Mat4 Bind(int slot) => bind[slot];
	internal uint Hash(int slot) => hashes[slot];
	internal int Parent(int slot) => parents[slot];

	internal IasFitRig(UnitTransformInfo info, IasRigProfile? profile)
	{
		bind = info.Matrices.Select(m => Hd2RigReader.FromHd2RowVector(m.Values)).ToArray();
		hashes = info.NameHashes.ToArray();
		parents = info.Entries.Select((e, i) => e.ParentIndex < i ? (int)e.ParentIndex : -1).ToArray();
		independent = profile is not null;
		order = profile?.Nodes.Select(n => n.Slot).ToArray() ?? Enumerable.Range(0, bind.Length).ToArray();
		if (profile is not null)
			foreach (var node in profile.Nodes)
				parents[node.Slot] = node.Parent < 0 ? -1 : profile.Nodes[node.Parent].Slot;
	}

	internal Mat4[] Palette(IReadOnlyDictionary<uint, Mat4> avatar, bool preserveLengths = false)
	{
		var palette = Enumerable.Repeat(Mat4.Identity, bind.Length).ToArray();
		foreach (var slot in order)
		{
			var parent = parents[slot];
			var inherited = parent < 0 ? Mat4.Identity : palette[parent];
			if (!avatar.TryGetValue(hashes[slot], out var delta)) { palette[slot] = inherited; continue; }
			if ((!independent && !preserveLengths) || parent < 0 || Anchors.Contains(hashes[slot])) { palette[slot] = delta; continue; }
			// Preserve IAS bone lengths. Apply the avatar world rotation about the IAS joint
			// carried by its posed parent, including custom nodes between semantic joints.
			var offset = inherited.TransformPoint(bind[slot].Origin) - delta.TransformPoint(bind[slot].Origin);
			palette[slot] = new(delta.M11, delta.M12, delta.M13, delta.M14 + offset.X,
				delta.M21, delta.M22, delta.M23, delta.M24 + offset.Y,
				delta.M31, delta.M32, delta.M33, delta.M34 + offset.Z, 0, 0, 0, 1);
		}
		return palette;
	}
}
