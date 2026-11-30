using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

internal static class BodyCollision
{
	internal sealed record Capsule(string Bone, Vector3 A, Vector3 B, float Radius);
	internal sealed record Lateral(int Segment, string OtherRoot, int OtherSegment, float Distance);
	internal sealed record Chain(string Root, float Thickness, IReadOnlyList<Capsule> Capsules,
		float[]? Radii = null, IReadOnlyList<Lateral>? Links = null, IReadOnlyList<float[]>? BindDepths = null,
		string? Terminal = null);

	internal static float[][] BindDepths(Vector3[] points, float[] radii, Capsule[] capsules, AnalysisUnit unit, Hd2Rig bind)
	{
		return capsules.Select(capsule =>
		{
			var bone = unit.Bones.First(bone => bone.Name == capsule.Bone);
			var world = bind.Bones[bone.Index].WorldBind;
			var a = ToVector(world.TransformPoint(new(capsule.A.X, capsule.A.Y, capsule.A.Z)));
			var b = ToVector(world.TransformPoint(new(capsule.B.X, capsule.B.Y, capsule.B.Z)));
			var depth = new float[2 * radii.Length];
			for (var i = 0; i < radii.Length; i++)
			{
				depth[2 * i] = Depth(points[i + 1], radii[i]);
				depth[2 * i + 1] = Depth((points[i] + points[i + 1]) * 0.5f, radii[i]);
			}
			return depth;

			float Depth(Vector3 point, float padding)
			{
				var d = capsule.Radius + padding - DistanceToSegment(point, a, b);
				// 只给在静态 bind 中已深度重叠的样点留初始余量。
				return d >= 0.010f ? d : 0;
			}
		}).ToArray();
	}

	internal static float SectionRadius(Vector3[] offsets, Vector3 tangent, bool sheet, float floor, float cap)
	{
		if (offsets.Length == 0) return floor;
		var basis = Vector3.Normalize(Vector3.Cross(tangent, Math.Abs(tangent.Z) < 0.8f ? Vector3.UnitZ : Vector3.UnitX));
		var across = Vector3.Cross(tangent, basis);
		var coordinates = offsets.Select(p => new Vector2(Vector3.Dot(p, basis), Vector3.Dot(p, across))).ToArray();
		var mean = coordinates.Aggregate(Vector2.Zero, (a, b) => a + b) / coordinates.Length;
		double xx = 0, xy = 0, yy = 0;
		foreach (var point in coordinates)
		{
			var d = point - mean;
			xx += d.X * d.X;
			xy += d.X * d.Y;
			yy += d.Y * d.Y;
		}
		var angle = 0.5 * Math.Atan2(2 * xy, xx - yy);
		var normal = new Vector2(-(float)Math.Sin(angle), (float)Math.Cos(angle));
		var flat = Math.Sqrt((xx - yy) * (xx - yy) + 4 * xy * xy) > 0.8 * (xx + yy);
		float[] samples;
		if (sheet || flat)
		{
			var depth = coordinates.Select(v => Vector2.Dot(v, normal)).ToArray();
			var middle = Percentile(depth, 0.5f);
			samples = depth.Select(v => Math.Abs(v - middle)).ToArray();
		}
		else samples = coordinates.Select(v => v.Length()).ToArray();
		return Math.Clamp(Percentile(samples, 0.75f), floor, cap);
	}

	private static readonly (string[] Bone, string[] Child)[] Segments =
	[
		(["hips", "pelvis"], ["spine", "spine1", "l_thigh", "r_thigh"]),
		(["spine", "spine1"], ["spine1", "spine2", "spine3"]),
		(["spine1", "spine2", "spine3"], ["chest", "spine4", "spine2", "spine3"]),
		(["chest", "spine4", "spine2", "spine3"], ["neck", "neck1", "head", "head1"]),
		(["l_thigh"], ["l_calf", "l_shin", "l_knee"]),
		(["r_thigh"], ["r_calf", "r_shin", "r_knee"]),
	];

	internal static Capsule[] Build(AnalyzedUnit driven, IReadOnlyList<AnalyzedUnit> units, IReadOnlyList<AnalysisUnit> vanilla)
	{
		var target = driven.PatchInput!;
		var bind = Hd2RigReader.FromTransformInfo(target.Model.TransformInfo);
		var result = new List<Capsule>(Segments.Length);
		var used = new HashSet<int>();
		foreach (var (parentNames, childNames) in Segments)
		{
			var parent = Find(target.Geometry, parentNames, bone => !used.Contains(bone.Index));
			if (parent is null) continue;
			var child = Find(target.Geometry, childNames, node => node.Index != parent.Index && Descends(node, parent, target.Geometry));
			if (child is null || Vector3.DistanceSquared(parent.Origin, child.Origin) < 1e-8f) continue;

			// 优先使用当前 Unit 的躯干，再使用同载体的身体 Unit。跨载体变体缺少可靠归属。
			var candidates = units.Where(row => row.PatchInput is not null &&
				string.Equals(row.PatchInput.Entry.SourceFilePath, target.Entry.SourceFilePath, StringComparison.OrdinalIgnoreCase) &&
				IsBodySlot(row.Slot) &&
				BodyTypesCompatible(target.Model.CustomizationInfo.BodyType, row.PatchInput.Model.CustomizationInfo.BodyType) &&
				// 裙子可以占腿槽。该 Unit 剩余的固定裙腰仍是布料，不能当成人体样本。
				(!ReferenceEquals(row, driven) || IsTorso(row.Slot) || !row.Parts.Any(part => part.Category == PartCategory.Skirt)))
				.OrderByDescending(row => ReferenceEquals(row, driven));
			var samples = candidates.Select(row => RadialSamples(row.PatchInput!.Geometry, parent, child, row.Parts))
				.FirstOrDefault(values => values.Length >= 12);
			if (samples is null)
			{
				// 同组体型都匹配近似相同的 bind 时，取匹配表面的较大分位半径。
				samples = vanilla.Select(body => RadialSamples(body, parent, child, []))
					.Where(values => values.Length >= 12).MaxBy(values => Percentile(values, 0.70f));
			}
			if (samples is null) continue;
			var radius = Percentile(samples, 0.70f);
			if (radius <= 0 || !float.IsFinite(radius)) continue;
			var local = bind.Bones[parent.Index].WorldBind.Inverse();
			var a = local.TransformPoint(new(parent.Origin.X, parent.Origin.Y, parent.Origin.Z));
			var b = local.TransformPoint(new(child.Origin.X, child.Origin.Y, child.Origin.Z));
			result.Add(new(parent.Name, ToVector(a), ToVector(b), radius));
			used.Add(parent.Index);
		}
		return result.ToArray();
	}

	internal static bool IsBodySlot(string? slot) => slot is not null &&
		(IsTorso(slot) ||
		 slot.EndsWith("_Hip", StringComparison.OrdinalIgnoreCase) ||
		 slot.EndsWith("_LeftLeg", StringComparison.OrdinalIgnoreCase) ||
		 slot.EndsWith("_RightLeg", StringComparison.OrdinalIgnoreCase));

	private static bool IsTorso(string? slot) => slot?.EndsWith("_Torso", StringComparison.OrdinalIgnoreCase) == true;

	internal static bool BodyTypesCompatible(string target, string donor) =>
		Any(target) || Any(donor) || string.Equals(target, donor, StringComparison.OrdinalIgnoreCase);

	private static bool Any(string body) => body.Length == 0 || body.EndsWith("_Any", StringComparison.OrdinalIgnoreCase);

	private static AnalysisBone? Find(AnalysisUnit unit, string[] names, Func<AnalysisBone, bool>? filter = null)
		=> names.SelectMany(name => unit.Bones.Where(bone => bone.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
			.FirstOrDefault(bone => filter is null || filter(bone));

	private static bool Descends(AnalysisBone node, AnalysisBone parent, AnalysisUnit unit)
	{
		for (var depth = 0; depth < unit.Bones.Count && (uint)node.Parent < (uint)unit.Bones.Count; depth++)
		{
			if (node.Parent == parent.Index) return true;
			if (node.Parent == node.Index) break;
			node = unit.Bones[node.Parent];
		}
		return false;
	}

	internal static float[] RadialSamples(AnalysisUnit geometry, AnalysisBone parent, AnalysisBone child,
		IReadOnlyList<PartCandidate> parts)
	{
		var donorParent = geometry.Bones.FirstOrDefault(bone => bone.Hash == parent.Hash);
		var donorChild = geometry.Bones.FirstOrDefault(bone => bone.Hash == child.Hash);
		if (donorParent is null || donorChild is null) return [];
		var length = Vector3.Distance(parent.Origin, child.Origin);
		// 共享骨名之外再核对 bind。变体尺寸不同或骨段不重合时不得借用。
		if (Vector3.Distance(parent.Origin, donorParent.Origin) > length * 0.15f ||
			Vector3.Distance(child.Origin, donorChild.Origin) > length * 0.15f) return [];
		var excluded = parts.Where(part => AutoPhysicsPresets.UsesSuspendedCenterline(part.Category))
			.SelectMany(part => part.Lods).Where(lod => lod.Lod == 0).ToLookup(lod => lod.Mesh);
		return geometry.Meshes.Where(mesh => mesh.Lod == 0).SelectMany(mesh =>
		{
			var removed = excluded[mesh.Mesh].SelectMany(lod => lod.VertexIndices).ToHashSet();
			return mesh.Vertices.Where((vertex, index) => !removed.Contains(index) &&
				vertex.Weights.Sum(weight => weight.Bone == donorParent.Index ? weight.Weight : 0) >= 0.5f);
		}).Select(vertex => vertex.Position).Distinct()
			.Select(point => DistanceToSegment(point, donorParent.Origin, donorChild.Origin)).ToArray();
	}

	internal static float DistanceToSegment(Vector3 point, Vector3 a, Vector3 b)
	{
		var offset = b - a;
		var t = offset == Vector3.Zero ? 0 : Math.Clamp(Vector3.Dot(point - a, offset) / offset.LengthSquared(), 0, 1);
		return Vector3.Distance(point, a + t * offset);
	}

	internal static float Percentile(float[] samples, float fraction)
	{
		Array.Sort(samples);
		var index = fraction * (samples.Length - 1);
		var lo = (int)index;
		return samples[lo] + (samples[(int)MathF.Ceiling(index)] - samples[lo]) * (index - lo);
	}

	// 扩展位于 v2 名字表尾部。所有原名偏移和骨记录保持原样。
	internal static byte[] Append(byte[] rig, IEnumerable<byte[]> previous, IEnumerable<Chain> chains)
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream, Encoding.UTF8);
		writer.Write(rig);
		foreach (var payload in previous) writer.Write(payload);
		foreach (var chain in chains)
		{
			Name(chain.Root);
			writer.Write(chain.Thickness);
			writer.Write((byte)(chain.Capsules.Count + (chain.Radii is null ? 0 : 128)));
			foreach (var capsule in chain.Capsules)
			{
				Name(capsule.Bone);
				Vector(capsule.A);
				Vector(capsule.B);
				writer.Write(capsule.Radius);
			}
			if (chain.Radii is not { } radii) continue;
			writer.Write(checked((byte)radii.Length));
			foreach (var radius in radii) writer.Write(radius);
			foreach (var depths in chain.BindDepths!)
			foreach (var depth in depths) writer.Write(depth);
			writer.Write(checked((ushort)(chain.Links?.Count ?? 0)));
			foreach (var link in chain.Links ?? [])
			{
				writer.Write(checked((byte)(link.Segment + 1)));
				Name(link.OtherRoot);
				writer.Write(checked((byte)(link.OtherSegment + 1)));
				writer.Write(link.Distance);
			}
			Name(chain.Terminal!);
		}
		if (stream.Length == rig.Length) return rig;
		var output = stream.ToArray();
		BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(28), rig.Length);
		BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(20), output.Length - BinaryPrimitives.ReadInt32LittleEndian(output.AsSpan(16)));
		return output;

		void Name(string name)
		{
			var bytes = Encoding.UTF8.GetBytes(name);
			writer.Write(checked((byte)bytes.Length));
			writer.Write(bytes);
		}
		void Vector(Vector3 v)
		{
			writer.Write(v.X);
			writer.Write(v.Y);
			writer.Write(v.Z);
		}
	}

	internal static byte[] Extension(byte[] rig)
	{
		var start = BinaryPrimitives.ReadInt32LittleEndian(rig.AsSpan(28));
		if (start == 0) return [];
		if (start <= BinaryPrimitives.ReadInt32LittleEndian(rig.AsSpan(16)) || start >= rig.Length)
			throw new InvalidDataException("rig 碰撞表偏移无效。");
		return rig[start..];
	}

	private static Vector3 ToVector(Vec3 p) => new((float)p.X, (float)p.Y, (float)p.Z);
}
