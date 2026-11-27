using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using HD2SourceMigration.IasConversion;

namespace HD2SourceMigration.AutoPhysics;

internal sealed class IasCoverage
{
	private sealed record Shared(IasPhysicsSource Physics, IasRigProfile Canonical, IasRigProfile Consumer, uint[] Mapping);
	private readonly Dictionary<ulong, IasRigProfile> profiles = [];
	private readonly Dictionary<ulong, IasPhysicsSource> local = [];
	private readonly Dictionary<ulong, Shared> shared = [];
	private readonly HashSet<ulong> poseOnly = [];
	internal IReadOnlyCollection<ulong> Units => local.Keys.Concat(shared.Keys).Concat(poseOnly).Distinct().ToArray();

	internal static IasCoverage Read(string? directory)
	{
		var result = new IasCoverage();
		if (directory is null || !Directory.Exists(directory)) return result;
		var sharedCanonical = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var path in Directory.EnumerateFiles(directory, "*.hd2shared").Order(StringComparer.Ordinal))
		{
			var data = File.ReadAllBytes(path).AsSpan();
			const int header = 148;
			const int referenceSize = 136;
			if (data.Length < header || !data[..8].SequenceEqual("HD2SHR1\0"u8) ||
				U32(data, 12) != header || U32(data, 16) != data.Length ||
				U32(data, 20) != IasRigReader.Crc32(data[header..]))
				throw new InvalidDataException("IAS .hd2shared 文件头、长度或 CRC 不符。");
			var version = U32(data, 8);
			if (version is < 1 or > 3) throw new InvalidDataException("IAS .hd2shared 版本不支持。");
			var canonicalId = BinaryPrimitives.ReadUInt64LittleEndian(data[104..]);
			var hasPhysics = version < 3 || (U32(data, 28) & 1) != 0;
			var hasPose = version == 3 && (U32(data, 28) & 2) != 0;
			var canonicalBytes = Reference(directory, data.Slice(header, referenceSize), out _);
			var consumerBytes = Reference(directory, data.Slice(header + 2 * referenceSize, referenceSize), out _);
			using var canonicalStream = new MemoryStream(canonicalBytes);
			using var consumerStream = new MemoryStream(consumerBytes);
			var canonical = IasRigReader.Read(canonicalStream).GetValueOrDefault(canonicalId)
				?? throw new InvalidDataException("IAS .hd2shared 缺少 canonical 骨架。");
			var consumers = IasRigReader.Read(consumerStream);
			var count = U32(data, 144);
			var cursor = header + (version == 3 ? 4 : 3) * referenceSize;
			IasPhysicsSource? source = null;
			if (hasPhysics)
			{
				var physics = Reference(directory, data.Slice(header + referenceSize, referenceSize), out var name);
				sharedCanonical.Add(name);
				source = IasPhysicsReader.Read(physics);
				if (source.UnitId != canonicalId) throw new InvalidDataException("IAS 共享物理与 canonical Unit 不符。");
			}
			var seen = new HashSet<ulong>();
			for (var i = 0; i < count; i++)
			{
				var row = data[cursor..];
				var unit = BinaryPrimitives.ReadUInt64LittleEndian(row);
				var slots = checked((int)U32(row, 12));
				var consumer = consumers.GetValueOrDefault(unit);
				if (!seen.Add(unit) || consumer is null || consumer.Nodes.Count != slots)
					throw new InvalidDataException("IAS .hd2shared consumer 骨槽数或身份不符。");
				cursor += version >= 2 ? 108 : 68;
				var mapping = new uint[slots];
				for (var s = 0; s < slots; s++, cursor += sizeof(uint))
				{
					var target = mapping[s] = U32(data, cursor);
					if (target != uint.MaxValue && (target >= canonical.Nodes.Count ||
						canonical.Nodes[(int)target].Name != consumer.Nodes[s].Name))
						throw new InvalidDataException("IAS .hd2shared consumer 骨映射不符。");
				}
				if (hasPose) result.poseOnly.Add(unit);
				if (source is not null && !result.shared.TryAdd(unit, new(source, canonical, consumer, mapping)))
					throw new InvalidDataException("IAS Unit 对应多份 .hd2shared。");
			}
			if (cursor != data.Length)
				throw new InvalidDataException("IAS .hd2shared 消费表长度不符。");
		}

		foreach (var path in Directory.EnumerateFiles(directory, "*.hd2phys").Order(StringComparer.Ordinal))
		{
			if (sharedCanonical.Contains(Path.GetFileName(path))) continue;
			var physics = IasPhysicsReader.Read(File.ReadAllBytes(path));
			if (!result.local.TryAdd(physics.UnitId, physics))
				throw new InvalidDataException("IAS Unit 对应多份 .hd2phys。");
		}
		foreach (var path in Directory.EnumerateFiles(directory, "*.rigbin").Order(StringComparer.Ordinal))
		{
			if (path.EndsWith(".canonical.rigbin", StringComparison.OrdinalIgnoreCase) ||
				Path.GetFileName(path).Contains(".requires-shared-", StringComparison.OrdinalIgnoreCase)) continue;
			using var stream = File.OpenRead(path);
			foreach (var (id, profile) in IasRigReader.Read(stream))
				if (!result.profiles.TryAdd(id, profile))
					throw new InvalidDataException("IAS Unit 对应多份 rig profile。");
		}
		return result;
	}

	internal (IReadOnlyList<ExistingChain> Chains, string? Unknown) Resolve(ulong id, AnalysisUnit unit)
	{
		var output = new List<ExistingChain>();
		string? unknown = poseOnly.Contains(id) ? "IAS 共享衣物 pose 的驱动范围未解析。" : null;
		if (local.TryGetValue(id, out var physics))
		{
			if (profiles.TryGetValue(id, out var profile))
				Add(physics, profile, (_, node) => [node], "IAS .hd2phys");
			else
				unknown = PhysicsCoverage.Combine(unknown, "IAS .hd2phys 缺少 Unit rig profile。");
		}
		if (shared.TryGetValue(id, out var group))
		{
			var canonicalBones = AsBones(group.Canonical);
			Add(group.Physics, group.Canonical, (i, _) => group.Consumer.Nodes
				.Where((_, j) => group.Mapping[j] != uint.MaxValue &&
					PhysicsCoverage.HasAncestor(canonicalBones, (int)group.Mapping[j], parent => parent == i)),
				"IAS .hd2shared");
		}
		return (output, unknown);

		void Add(IasPhysicsSource source, IasRigProfile canonical,
			Func<int, IasRigNode, IEnumerable<IasRigNode>> consumersFor, string sourceName)
		{
			if (source.SkeletonFingerprint != Fingerprint(canonical))
			{
				unknown = PhysicsCoverage.Combine(unknown, "IAS .hd2phys 与 rig profile 的骨架 fingerprint 不符。");
				return;
			}
			var bySlot = canonical.Nodes.Select((node, index) => (node, index)).ToDictionary(row => row.node.Slot);
			foreach (var chain in source.Chains)
			{
				var driven = new SortedSet<int>();
				foreach (var joint in chain.Joints.Skip(chain.RootSwing ? 0 : 1))
				{
					if (!bySlot.TryGetValue(joint.Slot, out var row) || row.node.Name != joint.Name)
					{
						unknown = PhysicsCoverage.Combine(unknown, $"IAS 物理关节 {joint.Name} 和 profile 不符。");
						continue;
					}
					foreach (var consumer in consumersFor(row.index, row.node).Where(node => (node.Flags & 64) == 0))
					{
						if ((uint)consumer.Slot >= (uint)unit.Bones.Count ||
							unit.Bones[consumer.Slot].Hash != Hd2NameHash.Of(consumer.Name) ||
							unit.Bones.Count(bone => bone.Hash == unit.Bones[consumer.Slot].Hash) != 1)
							unknown = PhysicsCoverage.Combine(unknown, $"IAS 可写骨 {consumer.Name} 无法唯一对应实际 Unit 槽。");
						else driven.Add(consumer.Slot);
					}
				}
				if (driven.Count > 0) output.Add(new(sourceName, chain.Name, driven.ToArray()));
			}
		}
	}

	private static AnalysisBone[] AsBones(IasRigProfile profile) => profile.Nodes.Select((node, index) =>
		new AnalysisBone(index, node.Name, node.Parent, default)).ToArray();

	// HD2PHY1 的 fingerprint 使用按槽排序的骨名和父槽，见 ias_physics/format_v1.py。
	internal static ulong Fingerprint(IasRigProfile profile)
	{
		const ulong offset = 14695981039346656037;
		const ulong prime = 1099511628211;
		var value = offset;
		void Append(ReadOnlySpan<byte> bytes)
		{
			foreach (var item in bytes) value = unchecked((value ^ item) * prime);
		}
		Span<byte> pair = stackalloc byte[8];
		Append("HD2SKEL1\0"u8);
		BinaryPrimitives.WriteInt32LittleEndian(pair, profile.PaletteSlots);
		BinaryPrimitives.WriteInt32LittleEndian(pair[4..], profile.Nodes.Count);
		Append(pair);
		foreach (var node in profile.Nodes.OrderBy(node => node.Slot))
		{
			BinaryPrimitives.WriteInt32LittleEndian(pair, node.Slot);
			BinaryPrimitives.WriteInt32LittleEndian(pair[4..], node.Parent < 0 ? -1 : profile.Nodes[node.Parent].Slot);
			Append(pair);
			Append(Encoding.UTF8.GetBytes(node.Name + "\0"));
		}
		return value;
	}

	private static byte[] Reference(string directory, ReadOnlySpan<byte> row, out string name)
	{
		var end = row[..96].IndexOf((byte)0);
		if (end <= 0) throw new InvalidDataException("IAS 共享引用缺少文件名。");
		name = Encoding.UTF8.GetString(row[..end]);
		if (Path.GetFileName(name) != name || name.Contains(':') || name is "." or "..")
			throw new InvalidDataException("IAS 共享引用不是当前配套内的文件。");
		var bytes = File.ReadAllBytes(Path.Combine(directory, name));
		if (BinaryPrimitives.ReadUInt64LittleEndian(row[96..]) != (ulong)bytes.Length ||
			!SHA256.HashData(bytes).AsSpan().SequenceEqual(row[104..]))
			throw new InvalidDataException("IAS 共享引用的长度或摘要不符。");
		return bytes;
	}

	private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
}
