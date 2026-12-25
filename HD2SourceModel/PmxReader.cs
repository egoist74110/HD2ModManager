using System.Numerics;
using System.Text;

namespace HD2SourceModel;

internal sealed record PmxMaterial(string Name, Vector4 Diffuse, int Texture, bool DoubleSided, int IndexCount);
internal sealed record PmxModel(string Name, SourceBone[] Bones, SourceGeometry Geometry, string[] Textures,
	PmxMaterial[] Materials, int ReducedWeights, bool HasAuthoredPhysics)
{
	public int RepairedFootWeights { get; init; }
	public PmxPhysicsData? Physics { get; init; }
	public IReadOnlyList<SourceVisibilityOption> VisibilityOptions { get; init; } = [];
}

/// <summary>PMX 2.x bind geometry. The destination uses ordinary linear skinning and three source influences.</summary>
internal sealed partial class PmxReader(BinaryReader reader, IReadOnlySet<string>? requestedMorphs = null)
{
	internal Dictionary<string, IReadOnlyDictionary<int, Vec3>> VertexMorphs { get; } = new(StringComparer.Ordinal);
	private int vertexCount;
	internal const double InchesPerUnit = 0.08 / 0.0254;
	private byte[] globals = [];
	private Encoding encoding = Encoding.Unicode;
	private int reducedWeights;
	private sealed record Bone(string Name, string EnglishName, Vec3 Position, int Parent, int Tail, Vec3 Offset);
	private readonly record struct RawVertex(Vec3 Position, Vec3 Normal, float U, float V, SourceVertexWeight[] Weights);

	internal PmxModel Read()
	{
		var name = ReadHeader();
		var rawVertices = new RawVertex[Count(2_000_000, 38)];
		vertexCount = rawVertices.Length;
		for (int i = 0; i < rawVertices.Length; i++) rawVertices[i] = Vertex();
		var indices = new int[Count(12_000_000, globals[2])];
		if (rawVertices.Length == 0 || indices.Length == 0 || indices.Length % 3 != 0)
			throw new InvalidDataException("PMX 缺少完整三角形。");
		for (int i = 0; i < indices.Length; i++)
		{
			var index = Index(globals[2], unsigned: true);
			if ((uint)index >= rawVertices.Length) throw new InvalidDataException("PMX 面引用了不存在的顶点。");
			indices[i] = index;
		}

		var textures = ReadTextureTable();
		var materials = new PmxMaterial[Count(65_536, 78)];
		var triangles = new SourceTriangle[indices.Length / 3];
		int first = 0;
		for (int i = 0; i < materials.Length; i++)
		{
			var material = materials[i] = Material();
			if (material.IndexCount < 0 || material.IndexCount % 3 != 0 || material.IndexCount > indices.Length - first ||
				material.Texture < -1 || material.Texture >= textures.Length)
				throw new InvalidDataException($"PMX 材质「{material.Name}」的贴图或面范围无效。");
			int end = first + material.IndexCount;
			for (; first < end; first += 3)
			{
				// In X/Z/Y space, PMX faces already use the inward order expected by the shared writer.
				triangles[first / 3] = new(indices[first], indices[first + 1], indices[first + 2], i);
			}
		}
		if (first != indices.Length) throw new InvalidDataException("PMX 材质未覆盖全部三角形。");
		var bones = ReadBones(out var lengths, out var grants, out var fixedAxes, out var tails);
		var candidateNames = bones.Select(CandidateName).ToArray();
		var influences = rawVertices.SelectMany((vertex, index) => vertex.Weights.Select(weight => (Vertex: index, weight)));
		var directlyWeighted = influences.Where(item => item.weight.Weight > 0).Select(item => item.weight.BoneIndex).ToHashSet();
		InferMirroredLimbRoles(bones, candidateNames, directlyWeighted, tails);
		InferLegCopyRoles(bones, candidateNames, grants);
		var recognition = SourceRigRecognition.Analyze(bones, influences, bone => candidateNames[bone.Index]);
		if (recognition.Parts.Any(part => part.CompetingBones.Count != 0))
		{
			var superseded = SupersededLegControls(bones, candidateNames, grants, recognition, directlyWeighted);
			if (superseded.Count != 0)
				recognition = SourceRigRecognition.Analyze(bones, influences,
					bone => superseded.Contains(bone.Index) ? null : candidateNames[bone.Index]);
		}
		// Renaming would hide the competing chain from subsequent checks.
		if (recognition.Parts.Any(p => p.CompetingBones.Count != 0)) recognition.ThrowIfLowConfidence(name);
		bones = SourceRigRecognition.ApplySelection(bones, recognition);
		var selected = recognition.Parts.Select(part => part.SelectedBone?.Index).ToHashSet();
		foreach (var bone in bones)
			if (selected.Contains(bone.Index) || IsAdditionalHumanoidRole(bone.Name))
				bones[bone.Index] = bone with { IsPmxHumanoid = true };
		var options = new List<SourceVisibilityOption>();
		var physics = ReadAccessoryPhysics(bones, lengths, materials, options);
		var hasAuthoredPhysics = physics?.Bodies.Any(body => body.Mode != 0 && body.Bone >= 0) == true;
		var drivers = SkinDrivers(bones, candidateNames, grants, fixedAxes);
		var vertices = rawVertices.Select(vertex => BindVertex(vertex, drivers)).ToArray();
		var repaired = RepairCoincidentFootWeights(vertices, triangles, bones);
		var part = new SourceGeometryPart("PMX", name, 0, vertices.Length, 0, triangles.Length) { BodyPartIndex = 0, ModelIndex = 0 };
		return new(name, bones, new(vertices, triangles, [part]), textures, materials, reducedWeights, hasAuthoredPhysics)
			{ RepairedFootWeights = repaired, VisibilityOptions = options, Physics = physics };
	}

	internal string[] ReadTextureReferences(CancellationToken token)
	{
		ReadHeader();
		int vertices = Count(2_000_000, 38);
		for (int i = 0; i < vertices; i++)
		{
			if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
			Skip(32 + 16 * globals[1]);
			int kind = reader.ReadByte();
			int count = InfluenceCount(kind);
			Skip(count * globals[5] + (count == 2 ? 4 : count == 4 ? 16 : 0) + (kind == 3 ? 40 : 4));
		}
		Skip(Count(12_000_000, globals[2]) * globals[2]);
		return ReadTextureTable();
	}

	private string ReadHeader()
	{
		if (!reader.ReadBytes(4).AsSpan().SequenceEqual("PMX "u8) || reader.ReadSingle() is not (2f or 2.1f))
			throw new InvalidDataException("只支持 PMX 2.0/2.1 模型。");
		globals = reader.ReadBytes(reader.ReadByte());
		if (globals.Length < 8 || globals[0] > 1 || globals[1] > 4 || globals.Skip(2).Take(6).Any(v => v is not (1 or 2 or 4)))
			throw new InvalidDataException("PMX 头部索引宽度或编码无效。");
		encoding = globals[0] == 0 ? Encoding.Unicode : Encoding.UTF8;
		var name = Text();
		Text(); Text(); Text();
		return name;
	}

	private string[] ReadTextureTable()
	{
		var textures = new string[Count(65_536, 4)];
		for (int i = 0; i < textures.Length; i++) textures[i] = Text();
		return textures;
	}

	private int Count(int max, int minStride)
	{
		var count = reader.ReadInt32();
		if (count < 0 || count > max || (long)count * minStride > Remaining)
			throw new InvalidDataException("PMX 长度越界。");
		return count;
	}

	private long Remaining => reader.BaseStream.Length - reader.BaseStream.Position;
	private void Skip(int bytes)
	{
		if (bytes > Remaining) throw new EndOfStreamException("PMX 数据截断。");
		reader.BaseStream.Position += bytes;
	}
	private string Text() => encoding.GetString(reader.ReadBytes(Count(4_194_304, 1)));
	private float Number()
	{
		var value = reader.ReadSingle();
		return float.IsFinite(value) ? value : throw new InvalidDataException("PMX 坐标或权重不是有限数。");
	}
	private Vec3 Vector()
	{
		var x = Number();
		var y = Number();
		var z = Number();
		return new(x, z, y);
	}
	private int Index(int size, bool unsigned = false) => size switch
	{
		1 => unsigned ? reader.ReadByte() : reader.ReadSByte(),
		2 => unsigned ? reader.ReadUInt16() : reader.ReadInt16(),
		_ => reader.ReadInt32(),
	};

	private RawVertex Vertex()
	{
		var position = Vector() * InchesPerUnit;
		var normal = Vector();
		var u = Number();
		var v = 1 - Number();
		Skip(16 * globals[1]);
		int kind = reader.ReadByte();
		int count = InfluenceCount(kind);
		var weights = new SourceVertexWeight[4];
		for (int i = 0; i < count; i++) weights[i] = new(Index(globals[5]), 0);
		float first = count == 2 ? Number() : 1;
		for (int i = 0; i < count; i++)
		{
			var w = count == 4 ? Number() : i == 0 ? first : 1 - first;
			if (w < 0 || (w > 0 && weights[i].BoneIndex < 0)) throw new InvalidDataException("无效的 PMX 蒙皮权重。");
			weights[i] = weights[i] with { Weight = w };
		}
		Skip(kind == 3 ? 40 : 4);
		return new(position, normal, u, v, weights);
	}

	private static int InfluenceCount(int kind) => kind switch
	{
		0 => 1, 1 or 3 => 2, 2 or 4 => 4, _ => throw new InvalidDataException("未知 PMX 蒙皮类型。")
	};

	// MMD arm and wrist twist helpers follow the rotation of their own segment.
	// Nearest-joint fallback can put a distal helper across the elbow or wrist.
	private static int TwistDriver(SourceBone[] bones, SourceBone bone)
	{
		var name = (bone.OriginalName ?? bone.Name!).Normalize(NormalizationForm.FormKC);
		if (name.Length < 3 || name[0] is not ('左' or '右')) return bone.Index;
		var stem = char.IsAsciiDigit(name[^1]) ? name[1..^1] : name[1..];
		var segment = stem switch { "腕捩" or "腕捻" => "UpperArm", "手捩" or "手捻" => "Forearm", _ => null };
		if (segment is null) return bone.Index;
		var target = SourceRigRecognition.Prefix + (name[0] == '左' ? "L_" : "R_") + segment;
		for (int parent = bone.ParentIndex; parent >= 0; parent = bones[parent].ParentIndex)
			if (bones[parent].Name == target) return parent;
		return bone.Index;
	}

	private readonly record struct RotationGrant(int Bone, float Fraction);
	private readonly record struct SkinDriver(int Primary, int Secondary, float Fraction = 0);

	private static HashSet<int> SupersededLegControls(SourceBone[] bones, string?[] roles, RotationGrant[] grants,
		SourceRigReport report, HashSet<int> directlyWeighted)
	{
		// A complete PMX leg may have a control chain and a deform chain at the same bind positions.
		// Attached clothing can give both chains skin evidence. Only collapse the pair when the
		// authored rotation grants identify the directly weighted deform joints unambiguously.
		var superseded = new HashSet<int>();
		AddLeg("L_");
		AddLeg("R_");
		return superseded;

		void AddLeg(string side)
		{
			var controls = new List<int>(3);
			int previousDeform = -1;
			foreach (var joint in new[] { "Thigh", "Calf", "Foot" })
			{
				var candidates = report.Parts.Single(part => part.Part == side + joint).CompetingBones;
				if (candidates.Count != 2) return;
				int first = candidates[0];
				int second = candidates[1];
				int deform = DeformControl(first, bones, roles, grants) == second ? first : second;
				int control = DeformControl(deform, bones, roles, grants);
				if (control != (deform == first ? second : first) ||
					!directlyWeighted.Contains(deform))
					return;
				if (previousDeform < 0
					? bones[deform].ParentIndex != bones[control].ParentIndex
					: bones[deform].ParentIndex != previousDeform || bones[control].ParentIndex != controls[^1])
					return;
				controls.Add(control);
				previousDeform = deform;
			}
			superseded.UnionWith(controls);
		}
	}

	private static int DeformControl(int index, SourceBone[] bones, string?[] roles, RotationGrant[] grants)
	{
		var grant = grants[index];
		return grant.Bone >= 0 && roles[grant.Bone] is { } role && roles[index] == role
			&& IsLegCopy(bones, grants, index, role) ? grant.Bone : -1;
	}

	private static SkinDriver[] SkinDrivers(SourceBone[] bones, string?[] candidateNames, RotationGrant[] grants, Vec3[] fixedAxes)
	{
		var drivers = ArmTwistDrivers(bones, grants, fixedAxes);
		var names = bones.Select(NormalizedBoneName).ToArray();
		var byName = bones.ToLookup(b => b.Name, b => b.Index, StringComparer.Ordinal);
		var deform = new bool[bones.Length];
		foreach (var bone in bones)
		{
			int control = DeformControl(bone.Index, bones, candidateNames, grants);
			var role = candidateNames[bone.Index];
			if (control < 0) continue;
			deform[bone.Index] = true;
			if (bone.Name == role && bones[control].Name != role)
				drivers[control] = new(bone.Index, -1);
			else if (bones[control].Name == role && bone.Name != role)
				drivers[bone.Index] = new(control, -1);
		}
		BindLegHelpers(bones, candidateNames, grants, deform, drivers);
		// Names remain a fallback for files that encode no usable helper geometry.
		foreach (var bone in bones)
		{
			int parent = bone.ParentIndex;
			string name = names[bone.Index];
			if (drivers[bone.Index].Primary != bone.Index || parent < 0 || !deform[parent] || name.Length < 3 || name[0] is not ('左' or '右') ||
				!names[parent].StartsWith(name[0])) continue;
			int proximal = drivers[parent].Primary;
			if (name.StartsWith(names[parent], StringComparison.Ordinal) &&
				int.TryParse(name.AsSpan(names[parent].Length), out _))
				drivers[bone.Index] = new(proximal, -1);
			else if (name[1..] == "足先EX" && names[parent][1..] == "足首D")
				drivers[bone.Index] = new(byName[MappedName(name[..1] + "つま先")].FirstOrDefault(proximal), -1);
			else if (name.Contains("補助", StringComparison.Ordinal))
			{
				var grant = grants[bone.Index];
				if (grant.Fraction is > 0 and <= 1 && grant.Bone >= 0 && names[grant.Bone].StartsWith(name[0]) &&
					bones[grant.Bone].ParentIndex == parent && deform[grant.Bone])
					drivers[bone.Index] = new(proximal, drivers[grant.Bone].Primary, grant.Fraction);
			}
		}
		// Rigid accessories under a superseded control joint move with its
		// selected skin joint. The control's nearest named ancestor can be the pelvis.
		var children = bones.ToLookup(b => b.ParentIndex);
		foreach (var control in bones)
		{
			var target = drivers[control.Index].Primary;
			if (target == control.Index || candidateNames[control.Index] != bones[target].Name ||
				control.Name == bones[target].Name) continue;
			var pending = new Stack<SourceBone>(children[control.Index]);
			while (pending.TryPop(out var child))
			{
				if (candidateNames[child.Index]?.StartsWith(SourceRigRecognition.Prefix, StringComparison.Ordinal) == true ||
					child.Jiggle is not null || grants[child.Index].Fraction != 0 ||
					drivers[child.Index].Primary != child.Index) continue;
				drivers[child.Index] = new(target, -1);
				foreach (var next in children[child.Index]) pending.Push(next);
			}
		}
		return drivers;
	}

	private SourceVertex BindVertex(RawVertex vertex, SkinDriver[] drivers)
	{
		Span<SourceVertexWeight> weights = stackalloc SourceVertexWeight[8];
		int count = 0;
		foreach (var (bone, weight) in vertex.Weights)
		{
			if (weight == 0) continue;
			if ((uint)bone >= drivers.Length) throw new InvalidDataException("PMX 顶点骨索引越界。");
			var d = drivers[bone];
			AddWeight(weights, ref count, d.Primary, weight * (1 - d.Fraction));
			if (d.Fraction > 0) AddWeight(weights, ref count, d.Secondary, weight * d.Fraction);
		}
		weights[count..].Clear();
		weights[..count].Sort((a, b) => b.Weight.CompareTo(a.Weight));
		if (count > 3) reducedWeights++;
		var total = weights[0].Weight + weights[1].Weight + weights[2].Weight;
		if (!(total > 0)) throw new InvalidDataException("PMX 顶点没有有效权重。");
		for (int i = 0; i < 3; i++) weights[i] = weights[i] with { Weight = weights[i].Weight / total };
		return new(vertex.Position, vertex.Normal, vertex.U, vertex.V, weights[0], weights[1], weights[2]);
	}

	private static void AddWeight(Span<SourceVertexWeight> weights, ref int count, int bone, float weight)
	{
		if (weight <= 0) return;
		for (int i = 0; i < count; i++)
		{
			if (weights[i].BoneIndex != bone) continue;
			weights[i] = new(bone, weights[i].Weight + weight);
			return;
		}
		weights[count++] = new(bone, weight);
	}

	private PmxMaterial Material()
	{
		var name = Text(); Text();
		var diffuse = new Vector4(Number(), Number(), Number(), Number());
		Skip(28);
		var flags = reader.ReadByte();
		Skip(20);
		var texture = Index(globals[3]);
		Skip(globals[3] + 1);
		Skip(reader.ReadByte() == 0 ? globals[3] : 1);
		Text();
		return new(name, diffuse, texture, (flags & 1) != 0, reader.ReadInt32());
	}

	private SourceBone[] ReadBones(out double[] lengths, out RotationGrant[] grants, out Vec3[] fixedAxes, out int[] tails)
	{
		int size = globals[5];
		var bones = new Bone[Count(16_384, 24)];
		grants = new RotationGrant[bones.Length];
		fixedAxes = new Vec3[bones.Length];
		tails = new int[bones.Length];
		for (int i = 0; i < bones.Length; i++)
		{
			var name = Text();
			var englishName = Text();
			var position = Vector() * InchesPerUnit;
			var parent = Index(size);
			Skip(4);
			var flags = reader.ReadUInt16();
			var tail = tails[i] = (flags & 1) != 0 ? Index(size) : -1;
			var offset = (flags & 1) == 0 ? Vector() * InchesPerUnit : Vec3.Zero;
			if ((flags & 0x300) != 0)
			{
				int driver = Index(size);
				float fraction = Number();
				if (driver < -1 || driver >= bones.Length) throw new InvalidDataException("PMX 付与亲骨索引越界。");
				if ((flags & 0x100) != 0) grants[i] = new(driver, fraction);
			}
			if ((flags & 0x400) != 0) fixedAxes[i] = Vector();
			if ((flags & 0x800) != 0) Skip(24);
			if ((flags & 0x2000) != 0) Skip(4);
			if ((flags & 0x20) != 0)
			{
				Skip(size + 8);
				var links = Count(16_384, size + 1);
				for (int j = 0; j < links; j++)
				{
					Skip(size);
					if (reader.ReadByte() != 0) Skip(24);
				}
			}
			if (parent < -1 || parent >= bones.Length || tail < -1 || tail >= bones.Length)
				throw new InvalidDataException("PMX 骨架引用越界。");
			bones[i] = new(name, englishName, position, parent, tail, offset);
		}
		var visited = new byte[bones.Length];
		for (int i = 0; i < bones.Length; i++)
		{
			int p = i;
			while (p >= 0 && visited[p] == 0) { visited[p] = 1; p = bones[p].Parent; }
			if (p >= 0 && visited[p] == 1) throw new InvalidDataException("PMX 骨架父链成环。");
			for (p = i; p >= 0 && visited[p] == 1; p = bones[p].Parent) visited[p] = 2;
		}
		var segmentLengths = new double[bones.Length];
		lengths = segmentLengths;
		return bones.Select((bone, i) =>
		{
			var direction = bone.Tail >= 0 ? bones[bone.Tail].Position - bone.Position : bone.Offset;
			segmentLengths[i] = direction.Length;
			if (direction.Length < 1e-8 && bone.Parent >= 0) direction = bone.Position - bones[bone.Parent].Position;
			var bind = Mat4.FromBoneDirection(bone.Position, direction.Length > 1e-8 ? direction : new Vec3(0, 0, 1));
			var mapped = MappedName(bone.Name);
			if (mapped == bone.Name && bone.EnglishName.Length > 0)
			{
				var english = MappedName(bone.EnglishName);
				if (english != bone.EnglishName) mapped = english;
			}
			return new SourceBone(i, mapped, bone.Parent, bind.Inverse(), bind, null) { OriginalName = bone.Name };
		}).ToArray();
	}

	internal static string MappedName(string original)
	{
		var name = original.Normalize(NormalizationForm.FormKC).Trim();
		string? mapped = name switch
		{
			"下半身" => "Pelvis", "上半身" or "上半身1" => "Spine", "上半身2" => "Spine4", "首" => "Neck1", "頭" => "Head1", _ => null,
		};
		if (name.Length > 1 && name[0] is '左' or '右')
		{
			var limb = name[1..];
			string? joint = limb switch
			{
				"肩" => "Clavicle", "腕" => "UpperArm", "ひじ" or "肘" => "Forearm", "手首" => "Hand",
				"足" => "Thigh", "ひざ" or "膝" => "Calf", "足首" => "Foot", "つま先" => "Toe0", _ => null,
			};
			if (joint is null && char.IsAsciiDigit(limb[^1]))
			{
				int finger = limb[..^1] switch { "親指" => 0, "人指" or "人差指" => 1, "中指" => 2, "薬指" => 3, "小指" => 4, _ => -1 };
				int segment = limb[^1] - '0' - (finger == 0 ? 0 : 1);
				if (finger >= 0 && segment is >= 0 and <= 2)
					joint = $"Finger{finger}" + (segment == 0 ? "" : segment.ToString(System.Globalization.CultureInfo.InvariantCulture));
			}
			if (joint is not null) mapped = (name[0] == '左' ? "L_" : "R_") + joint;
		}
		mapped ??= EnglishJoint(name);
		return mapped is null ? original : SourceRigRecognition.Prefix + mapped;
	}

	internal static string? CandidateName(SourceBone bone)
	{
		var name = NormalizedBoneName(bone);
		if (name is "上半身2" or "上半身3") return SourceRigRecognition.Prefix + "Spine";
		if (IsDeformName(name))
		{
			var mapped = MappedName(name[..^1]);
			if (mapped.StartsWith(SourceRigRecognition.Prefix, StringComparison.Ordinal)) return mapped;
		}
		return bone.Name;
	}

	private static string NormalizedBoneName(SourceBone bone) =>
		(bone.OriginalName ?? bone.Name!).Normalize(NormalizationForm.FormKC).Trim();

	private static bool IsDeformName(string name) => name.Length >= 3 && name[0] is '左' or '右' && name.EndsWith('D');

	private static string? EnglishJoint(string name)
	{
		var lower = name.ToLowerInvariant();
		string? side = lower.Length < 3 ? null : lower.StartsWith("l_") || lower.EndsWith("_l") ? "L_"
			: lower.StartsWith("r_") || lower.EndsWith("_r") ? "R_" : null;
		if (side is null) return lower switch { "pelvis" or "lower_body" => "Pelvis", "spine" or "upper_body" => "Spine",
			"neck" => "Neck1", "head" => "Head1", _ => null };
		var stem = lower[1] == '_' ? lower[2..] : lower[..^2];
		var joint = stem switch
		{
			"clavicle" or "shoulder" => "Clavicle", "upperarm" or "upper_arm" or "arm" => "UpperArm",
			"forearm" or "elbow" => "Forearm", "hand" or "wrist" => "Hand",
			"leg" or "thigh" => "Thigh", "knee" or "calf" => "Calf", "ankle" or "foot" => "Foot", "toe" => "Toe0",
			_ => null,
		};
		return joint is null ? null : side + joint;
	}
}
