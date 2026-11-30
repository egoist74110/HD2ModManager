using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.AutoPhysics;

internal static class NativeSimulation
{
	internal static readonly ulong TypeId = Hd2NameHash.Hash64("state_machine");
	private const int HeaderSize = 76;
	private const int JiggleCountOffset = 68;
	private const int JiggleTableOffset = 72;
	private const int JiggleRecordSize = 56;
	private const string Source = "原生 SM jiggle";

	internal static ExistingChain[] Resolve(ReadOnlySpan<byte> data, UnitBoneNames boneNames, AnalysisUnit unit)
	{
		// 与 SDK state_machine.py 的 ragdoll 表一致。记录内的 64 位字段语义未确认，
		// 骨表下标先映射到 bones 资源的名称哈希，再定位 Unit 节点。
		if (data.Length < HeaderSize) throw new InvalidDataException("SM 头截断。");
		var count = BinaryPrimitives.ReadUInt32LittleEndian(data[JiggleCountOffset..]);
		var offset = BinaryPrimitives.ReadUInt32LittleEndian(data[JiggleTableOffset..]);
		if (count == 0)
		{
			if (offset != 0 && (offset < HeaderSize || offset > data.Length))
				throw new InvalidDataException("SM 空 jiggle 表偏移越界。");
			return [];
		}
		if (offset < HeaderSize || (ulong)offset + (ulong)count * JiggleRecordSize > (ulong)data.Length)
			throw new InvalidDataException("SM jiggle 表越界。");
		if (!boneNames.HasValue) throw new InvalidDataException("缺少 SM 对应的 bones 名称表。");

		var nodesByHash = unit.Bones.ToLookup(bone => bone.Hash ?? Hd2NameHash.Of(bone.Name));
		var chains = new List<ExistingChain>();
		for (var i = 0; i < count; i++)
		{
			var row = data.Slice((int)offset + i * JiggleRecordSize, JiggleRecordSize);
			var index = BinaryPrimitives.ReadUInt32LittleEndian(row);
			if (index >= boneNames.Hashes.Count)
				throw new InvalidDataException($"SM jiggle 骨下标 {index} 超出 bones 名称表。");
			var hash = boneNames.Hashes[(int)index];
			var matches = nodesByHash[hash].ToArray();
			if (matches.Length != 1)
				throw new InvalidDataException($"SM jiggle 骨 {boneNames.Names[(int)index]} ({hash:x8}) 在 Unit 有 {matches.Length} 个匹配。");
			chains.Add(new(Source, boneNames.Names[(int)index], [matches[0].Index]));
		}
		return chains.DistinctBy(chain => chain.DrivenBones[0]).ToArray();
	}
}
