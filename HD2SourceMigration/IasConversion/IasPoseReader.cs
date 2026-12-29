using System.Buffers.Binary;
using System.Numerics;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal sealed record IasPoseInput(string Bone, string? Reference, Quaternion Neutral);
internal sealed record IasPoseAxis(uint Flags, int SecondaryAxis, IReadOnlyList<Vector4> Curve);
internal sealed record IasPoseRule(string Target, IasPoseInput Primary, IasPoseInput? Secondary,
	int Mode, float Influence, IReadOnlyList<IasPoseAxis> Axes, bool MayDriveSimulated = false);
internal sealed record IasPoseSource(Mat4 Basis, IasRigProfile Profile, IReadOnlyList<IasPoseRule> Rules);

internal static class IasPoseReader
{
	internal static ulong ReadUnit(byte[] data)
	{
		if (data.Length < 120 || Version(data) == 0 ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12)) != 120 ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16)) != data.Length ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20)) != IasRigReader.Crc32(data.AsSpan(120)) ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28)) != 0)
			throw new InvalidDataException("Invalid HD2POSE header or checksum.");
		return BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32));
	}

	private static int Version(ReadOnlySpan<byte> data)
	{
		var version = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
		return version == 1 && data[..8].SequenceEqual("HD2POSE1"u8) ? 1 :
			version == 2 && data[..8].SequenceEqual("HD2POSE2"u8) ? 2 : 0;
	}

	internal static IasPoseSource Read(byte[] data, IasRigProfile profile)
	{
		ReadUnit(data);
		if (!data.AsSpan(40, 32).SequenceEqual(profile.PoseDigest))
			throw new InvalidDataException("HD2POSE1 targets a different rig profile.");
		var extended = Version(data) == 2;
		using var stream = new MemoryStream(data, writable: false);
		using var r = new BinaryReader(stream);
		stream.Position = 24;
		var count = r.ReadInt32();
		if (count is < 1 or > 64) throw new InvalidDataException("Invalid HD2POSE1 rule count.");
		stream.Position = 72;
		var basis = Mat4.FromSource3x4(Enumerable.Range(0, 12).Select(_ => Real()).ToArray());
		var rules = new List<IasPoseRule>();
		var targets = new HashSet<string>(StringComparer.Ordinal);
		for (var i = 0; i < count; i++)
		{
			var source = Name(r.ReadInt32());
			var target = Name(r.ReadInt32());
			var second = r.ReadInt32();
			var reference = Optional(r.ReadInt32());
			var reference2 = Optional(r.ReadInt32());
			var mode = r.ReadInt32();
			var influence = Real();
			var neutral = Rotation();
			var neutral2 = Rotation();
			var ruleVersion = 1u;
			if (extended)
			{
				ruleVersion = r.ReadUInt32();
				// 沿链衰减把同一条规则分摊到多节骨，自有物理没有对应的表达。
				if (r.ReadUInt32() != 0) throw new InvalidDataException($"Unsupported HD2POSE2 chain falloff on {target}.");
				if (ruleVersion is not (1 or 2)) throw new InvalidDataException($"Invalid HD2POSE2 rule version on {target}.");
			}
			if (!targets.Add(target) || mode is < 0 or > 3 || influence is < 0 or > 1)
				throw new InvalidDataException($"Invalid HD2POSE1 rule {i}.");
			var axes = new List<IasPoseAxis>();
			for (var k = 0; k < 3; k++)
			{
				var flags = r.ReadUInt32();
				var secondaryAxis = r.ReadInt32();
				var points = r.ReadInt32();
				if (flags > 3 || secondaryAxis is < 0 or > 2 || points is < 2 or > 256)
					throw new InvalidDataException($"Invalid HD2POSE1 axis on {target}.");
				if (r.ReadUInt32() != 0)
					throw new InvalidDataException(extended ? $"Unsupported HD2POSE2 curve on {target}." : $"Invalid HD2POSE1 axis on {target}.");
				var curve = new List<Vector4>();
				for (var j = 0; j < points; j++)
				{
					var p = new Vector4(Angle(), Angle(), Angle(), Angle());
					if (j > 0 && curve[^1].X >= p.X) throw new InvalidDataException($"Unordered HD2POSE1 curve on {target}.");
					curve.Add(p);
				}
				axes.Add(new(flags, secondaryAxis, curve));
			}
			rules.Add(new(target, new(source, reference, neutral), mode == 0 ? null : new(Name(second), reference2, neutral2), mode, influence, axes, ruleVersion == 2));
		}
		if (stream.Position != stream.Length) throw new InvalidDataException("Trailing HD2POSE1 data.");
		return new(basis, profile, rules);

		string Name(int i) => (uint)i < profile.Nodes.Count ? profile.Nodes[i].Name : throw new InvalidDataException("Invalid HD2POSE1 bone index.");
		string? Optional(int i) => i == -1 ? null : Name(i);
		float Real()
		{
			var v = r.ReadSingle();
			return float.IsFinite(v) ? v : throw new InvalidDataException("Non-finite HD2POSE1 value.");
		}
		float Angle()
		{
			var v = Real();
			return MathF.Abs(v) <= 180 ? v : throw new InvalidDataException("Invalid HD2POSE1 curve angle.");
		}
		Quaternion Rotation()
		{
			var w = Real();
			var q = new Quaternion(Real(), Real(), Real(), w);
			return q.LengthSquared() > 1e-12f ? Quaternion.Normalize(q) : throw new InvalidDataException("Empty HD2POSE1 rotation.");
		}
	}
}
