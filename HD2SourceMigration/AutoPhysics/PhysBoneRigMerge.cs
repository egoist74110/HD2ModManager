using System.Buffers.Binary;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

internal static class PhysBoneRigMerge
{
	internal static byte[] Merge(IEnumerable<byte[]> oldRigs, IEnumerable<IReadOnlyList<SourceJiggleBoneFact>> generated)
	{
		var result = new List<SourceJiggleBoneFact>();
		var names = new HashSet<uint>();
		foreach (var input in oldRigs.Select(Read).Concat(generated))
		{
			var indices = input.Select((bone, index) => (bone.BoneIndex, Index: result.Count + index))
				.ToDictionary(row => row.BoneIndex, row => row.Index);
			var byIndex = input.ToDictionary(bone => bone.BoneIndex);
			foreach (var bone in input)
			{
				if (!names.Add(Hd2NameHash.Of(bone.BoneName)))
					throw new InvalidDataException($"物理 rig 之间的骨名或哈希冲突：{bone.BoneName}。");
				var parentIndex = -1;
				if (byIndex.TryGetValue(bone.ParentBoneIndex, out var parent))
				{
					if (!parent.BoneName.Equals(bone.ParentName, StringComparison.Ordinal))
						throw new InvalidDataException($"物理 rig 的父索引和父名不一致：{bone.BoneName}。");
					parentIndex = indices[parent.BoneIndex];
				}
				result.Add(bone with { BoneIndex = indices[bone.BoneIndex], ParentBoneIndex = parentIndex });
			}
		}
		return PhysBoneSpringRig.Serialize(result);
	}

	private static IReadOnlyList<SourceJiggleBoneFact> Read(byte[] bytes)
	{
		var bindings = PhysBoneSpringRig.ReadBindings(bytes);
		var stride = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(24));
		if (stride != 148) throw new InvalidDataException("已有 rig 的骨记录含未知扩展，无法无损合并。");
		return bindings.Select((binding, index) =>
		{
			var offset = 32 + index * stride;
			var flags = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 16));
			float At(int field) => BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset + field));
			float P(int parameter) => At(32 + 4 * parameter);
			var parameters = new SourceJiggleBone(flags, P(0), P(1), P(2), P(3), P(4), P(5), P(6), P(7), P(8), P(9),
				P(10), P(11), P(12), P(13), P(14), P(15), P(16), P(17), P(18), P(19), P(20), P(21), P(22), P(23),
				P(24), P(25), P(26), P(27), P(28));
			return new SourceJiggleBoneFact(binding.Index, binding.Name, binding.ParentIndex, binding.ParentName, flags,
				[], new(At(20), At(24), At(28)), parameters);
		}).ToArray();
	}
}
