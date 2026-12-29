using System.Buffers.Binary;
using System.Text;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal enum IasLimit : uint { None, Cone, Hinge, Spherical }

internal sealed record IasPhysicsJoint(string Name, int Slot, float Radius, IasLimit Limit,
	float Angle, float SecondAngle, float StiffnessScale, float DampingScale)
{
	internal Vec3 Axis { get; init; }
	internal Vec3 RestHead { get; init; }
	internal byte ReferenceMode { get; init; }
	internal Vec3 Direction { get; init; }
	internal System.Numerics.Quaternion Frame { get; init; }
	internal uint GroupMask { get; init; }
	internal uint CollisionMask { get; init; }
}

internal sealed record IasPhysicsChain(string Name, float Stiffness, float Damping, Vec3 Gravity,
	IReadOnlyList<IasPhysicsJoint> Joints)
{
	internal bool RootSwing { get; init; }
	internal bool LocalBend { get; init; }
	internal bool SegmentContacts { get; init; }
	internal bool SelfContacts { get; init; }
	internal Vec3 Wind { get; init; }
	internal uint GroupMask { get; init; }
	internal uint CollisionMask { get; init; }
}

internal sealed record IasPhysicsCollider(string Name, string? Bone, int Slot, int? SlotB, uint Kind,
	uint GroupMask, uint CollisionMask, Vec3 A, Vec3 B, float Radius)
{
	internal uint Flags { get; init; }
}

internal sealed record IasChainLink(int ChainA, int ChainB, float Coupling, float MaxCorrection, bool Strip,
	IReadOnlyList<IasLinkContact> Contacts);
internal sealed record IasLinkContact(int Joint, uint Group, uint Mask, float Radius);

internal sealed record IasPhysicsSource(ulong UnitId, float FixedStep, IReadOnlyList<IasPhysicsChain> Chains)
{
	internal ulong SkeletonFingerprint { get; init; }
	internal IReadOnlyList<IasPhysicsCollider> Colliders { get; init; } = [];
	internal IReadOnlyList<IasChainLink> Links { get; init; } = [];
}

/// <summary>Reads the HD2PHY1 v1 wire layout. Only fields used by the migration are interpreted.</summary>
internal static class IasPhysicsReader
{
	private const int HeaderSize = 80;
	private const int ChainSize = 120;
	private const int JointSize = 164;
	private const uint PatchSegments = 1 << 13;
	private static readonly UTF8Encoding Utf8 = new(false, true);

	internal static IasPhysicsSource Read(ReadOnlySpan<byte> bytes)
	{
		if (bytes.Length < HeaderSize || !bytes[..8].SequenceEqual("HD2PHY1\0"u8) ||
			U32(bytes, 8) != 1 || U32(bytes, 12) != HeaderSize || U32(bytes, 16) != bytes.Length)
			throw new InvalidDataException("Invalid HD2PHY1 v1 header.");

		var unit = BinaryPrimitives.ReadUInt64LittleEndian(bytes[24..]);
		var palette = U32(bytes, 40);
		var bones = U32(bytes, 44);
		var chainCount = U32(bytes, 48);
		var jointCount = U32(bytes, 52);
		var colliders = U32(bytes, 56);
		var links = U32(bytes, 60);
		var contacts = U32(bytes, 64);
		var step = Real(bytes, 68, 1f / 240f, 1f / 15f);
		var features = U32(bytes, 72);
		if (unit == 0 || palette is < 1 or > 4096 || bones is < 1 or > 256 ||
			chainCount is < 1 or > 1024 || jointCount is < 2 or > 8192 ||
			colliders > 1024 || links > 1024 || contacts > 8192 || (features & ~(2047u | PatchSegments)) != 0 || U32(bytes, 76) != 0)
			throw new InvalidDataException("Invalid HD2PHY1 table counts or flags.");
		var jointOffset = HeaderSize + (int)chainCount * ChainSize;
		var expected = jointOffset + jointCount * JointSize + colliders * 188 + links * 32 + contacts * 32
			+ ((features & 1024) != 0 ? jointCount * 8 : 0);
		if (expected != bytes.Length || IasRigReader.Crc32(bytes[HeaderSize..]) != U32(bytes, 20))
			throw new InvalidDataException("HD2PHY1 payload length or CRC32 differs.");

		var chains = new List<IasPhysicsChain>((int)chainCount);
		var names = new HashSet<string>(StringComparer.Ordinal);
		var simulated = new HashSet<int>();
		var drivers = new HashSet<int>();
		var cursor = 0;
		var filterStart = bytes.Length - (int)jointCount * 8;
		for (var i = 0; i < chainCount; i++)
		{
			var record = bytes.Slice(HeaderSize + i * ChainSize, ChainSize);
			var name = Name(record);
			var count = U32(record, 68);
			if (!names.Add(name) || U32(record, 64) != cursor || count is < 2 or > 64 ||
				cursor + count > jointCount)
				throw new InvalidDataException($"Invalid HD2PHY1 chain {name}.");
			var segments = U32(record, 116);
			var firstSegment = segments & 0xff;
			if (segments != 0 && ((features & PatchSegments) == 0 || firstSegment == 0 || segments >> 8 == 0 ||
				firstSegment + (segments >> 8) > count))
				throw new InvalidDataException($"Invalid HD2PHY1 segment range on chain {name}.");
			var joints = new List<IasPhysicsJoint>((int)count);
			var flags = U32(record, 112);
			if ((flags & ~15u) != 0 || (flags & 3) == 2)
				throw new InvalidDataException($"Unknown HD2PHY1 flags on chain {name}.");
			for (var j = 0; j < count; j++, cursor++)
			{
				var joint = bytes.Slice(jointOffset + cursor * JointSize, JointSize);
				var slot = (int)U32(joint, 72);
				var kind = (IasLimit)U32(joint, 80);
				var jointName = Name(joint);
				if (slot < 0 || slot >= palette || kind > IasLimit.Spherical
					|| (j > 0 && !simulated.Add(slot)) || U32(joint, 124) != 0 || U32(joint, 160) != 0)
					throw new InvalidDataException($"Invalid HD2PHY1 joint {jointName} in {name}.");
				if (j == 0 && (flags & 4) == 0)
					drivers.Add(slot);
				if (j == 0 && (flags & 4) != 0 && !simulated.Add(slot))
					throw new InvalidDataException($"Duplicate swinging root {jointName}.");
				var reference = joint[128];
				if (reference > 3 || joint[129] != 0 || BinaryPrimitives.ReadUInt16LittleEndian(joint[130..]) != 0)
					throw new InvalidDataException($"Invalid HD2PHY1 reference on {jointName}.");
				var filter = (features & 1024) == 0 ? default : bytes.Slice(filterStart + cursor * 8, 8);
				if (!filter.IsEmpty && (U32(filter, 0) == 0 && U32(filter, 4) != 0 || j == 0 && U32(filter, 0) != 0))
					throw new InvalidDataException($"Invalid HD2PHY1 collision filter on {jointName}.");
				joints.Add(new(jointName, slot, Real(joint, 76, 0, 10), kind,
					Real(joint, 84, 0, MathF.PI), Real(joint, 88, 0, MathF.PI),
					Real(joint, 104, 0, 100), Real(joint, 108, 0, 100))
				{
					Axis = Vector(joint, 92), RestHead = Vector(joint, 112), ReferenceMode = reference,
					Direction = Vector(joint, 132), Frame = new(Real(joint, 144), Real(joint, 148), Real(joint, 152), Real(joint, 156)),
					GroupMask = filter.IsEmpty ? 0 : U32(filter, 0), CollisionMask = filter.IsEmpty ? 0 : U32(filter, 4),
				});
			}
			chains.Add(new(name, Real(record, 72, 0, 1000), Real(record, 76, 0, 1),
				new(Real(record, 80), Real(record, 84), Real(record, 88)), joints)
			{
				SegmentContacts = (flags & 1) != 0 || segments != 0, SelfContacts = (flags & 2) != 0,
				RootSwing = (flags & 4) != 0, LocalBend = (flags & 8) != 0, Wind = Vector(record, 92),
				GroupMask = U32(record, 104),
				CollisionMask = U32(record, 108),
			});
		}
		if (cursor != jointCount || drivers.Overlaps(simulated))
			throw new InvalidDataException("Invalid HD2PHY1 driver or joint coverage.");
		var shapes = new List<IasPhysicsCollider>((int)colliders);
		var colliderOffset = jointOffset + (int)jointCount * JointSize;
		for (var i = 0; i < colliders; i++)
		{
			var shape = bytes.Slice(colliderOffset + i * 188, 188);
			var slot = BinaryPrimitives.ReadInt32LittleEndian(shape[136..]);
			var kind = U32(shape, 140);
			var slotB = U32(shape, 184);
			var flags = U32(shape, 152);
			if (slot < -1 || slot >= palette || kind > 2 || slotB > palette || (flags & ~7u) != 0 ||
				((flags & 4) != 0) != (slotB != 0) || (slotB != 0 && (kind != 1 || slot < 0 || (flags & 2) != 0)) ||
				((flags & 2) != 0 && (kind == 2 || (flags & 1) != 0)) || (slot < 0) != (shape[64] == 0))
				throw new InvalidDataException("Invalid HD2PHY1 collider binding.");
			shapes.Add(new(Name(shape), shape[64] == 0 ? null : Name(shape[64..]), slot,
				slotB == 0 ? null : (int)slotB - 1, kind, U32(shape, 144), U32(shape, 148),
				new(Real(shape, 156), Real(shape, 160), Real(shape, 164)),
				Vector(shape, 168), Real(shape, 180, 0, 10)) { Flags = U32(shape, 152) });
		}
		var connections = new List<IasChainLink>();
		var linkStart = colliderOffset + (int)colliders * 188;
		var contactStart = linkStart + (int)links * 32;
		var nextContact = 0;
		for (var i = 0; i < links; i++)
		{
			var link = bytes.Slice(linkStart + i * 32, 32);
			var a = U32(link, 0);
			var b = U32(link, 4);
			var count = U32(link, 24);
			if (a >= b || b >= chainCount || U32(link, 16) > 1 || U32(link, 20) != nextContact ||
				count > contacts - nextContact || U32(link, 28) != 0)
				throw new InvalidDataException($"Invalid HD2PHY1 link {i}.");
			var sizeA = chains[(int)a].Joints.Count;
			if ((U32(link, 16) != 0 || count != 0) && sizeA != chains[(int)b].Joints.Count ||
				count != 0 && count != sizeA - 1)
				throw new InvalidDataException($"Incomplete HD2PHY1 strip or contact range on link {i}.");
			var children = new List<IasLinkContact>();
			for (var j = 0; j < count; j++, nextContact++)
			{
				var child = bytes.Slice(contactStart + nextContact * 32, 32);
				if (U32(child, 0) != i || U32(child, 4) != j + 1 || j + 1 >= chains[(int)a].Joints.Count ||
					j + 1 >= chains[(int)b].Joints.Count || U32(child, 20) != 0 || U32(child, 24) != 0 || U32(child, 28) != 0)
					throw new InvalidDataException($"Invalid HD2PHY1 link contact {nextContact}.");
				children.Add(new(j + 1, U32(child, 8), U32(child, 16), Real(child, 12, 0, 10)));
			}
			connections.Add(new((int)a, (int)b, Real(link, 8, 0, 1), Real(link, 12, 0, 10), U32(link, 16) != 0, children));
		}
		if (nextContact != contacts) throw new InvalidDataException("Unclaimed HD2PHY1 link contacts.");
		return new(unit, step, chains)
		{
			SkeletonFingerprint = BinaryPrimitives.ReadUInt64LittleEndian(bytes[32..]),
			Colliders = shapes,
			Links = connections,
		};
	}

	private static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

	private static Vec3 Vector(ReadOnlySpan<byte> data, int offset) => new(Real(data, offset), Real(data, offset + 4), Real(data, offset + 8));

	private static float Real(ReadOnlySpan<byte> data, int offset, float min = -float.MaxValue, float max = float.MaxValue)
	{
		var value = BinaryPrimitives.ReadSingleLittleEndian(data[offset..]);
		return float.IsFinite(value) && value >= min && value <= max ? value
			: throw new InvalidDataException($"Invalid HD2PHY1 float at record offset {offset}.");
	}

	private static string Name(ReadOnlySpan<byte> data)
	{
		var end = data[..64].IndexOf((byte)0);
		if (end < 1)
			throw new InvalidDataException("Invalid HD2PHY1 name.");
		try
		{
			return Utf8.GetString(data[..end]);
		}
		catch (DecoderFallbackException exception)
		{
			throw new InvalidDataException("Invalid HD2PHY1 UTF-8 name.", exception);
		}
	}
}
