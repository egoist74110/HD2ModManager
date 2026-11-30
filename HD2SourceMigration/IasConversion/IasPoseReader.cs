using System.Buffers.Binary;
using System.Numerics;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal sealed record IasPoseInput(string Bone, string? Reference, Quaternion Neutral);
internal sealed record IasPoseAxis(uint Flags, int SecondaryAxis, IReadOnlyList<Vector4> Curve);
internal sealed record IasPoseRule(string Target, IasPoseInput Primary, IasPoseInput? Secondary,
	int Mode, float Influence, IReadOnlyList<IasPoseAxis> Axes);
internal sealed record IasPoseSource(Mat4 Basis, IasRigProfile Profile, IReadOnlyList<IasPoseRule> Rules);

internal static class IasPoseReader
{
	internal static ulong ReadUnit(byte[] data)
	{
		if (data.Length < 120 || !data.AsSpan(0, 8).SequenceEqual("HD2POSE1"u8) ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)) != 1 ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12)) != 120 ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16)) != data.Length ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20)) != IasRigReader.Crc32(data.AsSpan(120)) ||
			BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(28)) != 0)
			throw new InvalidDataException("Invalid HD2POSE1 v1 header or checksum.");
		return BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(32));
	}

	internal static IasPoseSource Read(byte[] data, IasRigProfile profile)
	{
		ReadUnit(data);
		if (!data.AsSpan(40, 32).SequenceEqual(profile.PoseDigest))
			throw new InvalidDataException("HD2POSE1 targets a different rig profile.");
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
			if (!targets.Add(target) || mode is < 0 or > 3 || influence is < 0 or > 1)
				throw new InvalidDataException($"Invalid HD2POSE1 rule {i}.");
			var axes = new List<IasPoseAxis>();
			for (var k = 0; k < 3; k++)
			{
				var flags = r.ReadUInt32();
				var secondaryAxis = r.ReadInt32();
				var points = r.ReadInt32();
				if (flags > 3 || secondaryAxis is < 0 or > 2 || points is < 2 or > 256 || r.ReadUInt32() != 0)
					throw new InvalidDataException($"Invalid HD2POSE1 axis on {target}.");
				var curve = new List<Vector4>();
				for (var j = 0; j < points; j++)
				{
					var p = new Vector4(Angle(), Angle(), Angle(), Angle());
					if (j > 0 && curve[^1].X >= p.X) throw new InvalidDataException($"Unordered HD2POSE1 curve on {target}.");
					curve.Add(p);
				}
				axes.Add(new(flags, secondaryAxis, curve));
			}
			rules.Add(new(target, new(source, reference, neutral), mode == 0 ? null : new(Name(second), reference2, neutral2), mode, influence, axes));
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
