namespace HD2SourceModel;

internal sealed partial class PmxReader
{
	private PmxPhysicsData? ReadAccessoryPhysics(SourceBone[] bones, double[] lengths, PmxMaterial[] materials, List<SourceVisibilityOption> options)
	{
		// Geometry-only inputs accepted by older versions can end at the bone table.
		if (Remaining == 0) return null;
		ReadMorphsAndDisplayFrames(materials, options);
		var bodies = new PmxRigidBody[Count(65_536, 69 + globals[5])];
		for (int i = 0; i < bodies.Length; i++)
		{
			Text(); Text();
			var bone = Index(globals[5]);
			var group = reader.ReadByte();
			var mask = reader.ReadUInt16();
			var shape = reader.ReadByte();
			var dimensions = ReadPmxAxes() * InchesPerUnit;
			var center = Vector() * InchesPerUnit;
			var orientation = ReadPmxAxes();
			var mass = Number();
			var linearDamping = Number();
			var damping = Number();
			var restitution = Number();
			var friction = Number();
			var mode = reader.ReadByte();
			if (bone < -1 || bone >= bones.Length || mode > 2) throw new InvalidDataException("PMX 刚体绑定无效。");
			bodies[i] = new(bone, mode, shape, group, mask, dimensions, center, orientation, damping)
				{ Mass = mass, LinearDamping = linearDamping, Restitution = restitution, Friction = friction };
		}

		var legacyAccessories = AccessoryDescendants(bones, includeClothing: false);
		var accessoryBones = AccessoryDescendants(bones, includeClothing: true);
		int count = Count(131_072, 105 + 2 * globals[7]);
		var joints = new List<PmxRigidJoint>();
		var unsupported = new List<PmxRigidJoint>();
		for (int i = 0; i < count; i++)
		{
			Text(); Text();
			var type = reader.ReadByte();
			var a = Index(globals[7]);
			var b = Index(globals[7]);
			var position = ReadPmxAxes();
			var rotation = ReadPmxAxes();
			var translationMin = ReadPmxAxes();
			var translationMax = ReadPmxAxes();
			var min = ReadPmxAxes();
			var max = ReadPmxAxes();
			var linearSpring = ReadPmxAxes();
			var spring = ReadPmxAxes();
			if (a < -1 || b < -1 || a >= bodies.Length || b >= bodies.Length)
				throw new InvalidDataException("PMX 关节刚体索引越界。");
			var joint = new PmxRigidJoint(type, a, b, rotation, min, max, type == 0 ? spring : Vec3.Zero)
			{
				SourceIndex = i, SourcePosition = position, TranslationMinimum = translationMin,
				TranslationMaximum = translationMax, LinearSpring = linearSpring, SourceAngularSpring = spring
			};
			if (type > 1 || a < 0 || b < 0) { unsupported.Add(joint); continue; }
			joints.Add(joint);
			Bind(bodies[a], b);
			Bind(bodies[b], a);

			void Bind(PmxRigidBody parent, int childIndex)
			{
				var child = bodies[childIndex];
				if (child.Mode == 0 || child.Bone < 0 || parent.Bone < 0 || !accessoryBones.Contains(child.Bone))
					return;
				var bone = bones[child.Bone];
				if (bone.ParentIndex != parent.Bone || bone.PmxMotion is not null) return;
				var length = lengths[bone.Index];
				if (length < 1e-5) length = 2 * Vec3.Distance(child.Center, bone.WorldBind.Origin);
				if (length < 1e-5) return;

				var motion = joint.MotionFor(childIndex, child, length);
				bones[bone.Index] = bone with
				{
					Jiggle = legacyAccessories.Contains(bone.Index) ? motion.Jiggle : null,
					PmxMotion = motion,
				};
			}
		}
		return new(bodies, joints) { UnsupportedJoints = unsupported };
	}

	private Vec3 ReadPmxAxes() => new(Number(), Number(), Number());

	private static HashSet<int> AccessoryDescendants(SourceBone[] bones, bool includeClothing)
	{
		var children = bones.ToLookup(b => b.ParentIndex);
		var pending = new Queue<int>(bones.Where(b => b.IsPmxHumanoid && (b.Name is "ValveBiped.Bip01_Head1"
			or "ValveBiped.Bip01_L_UpperArm" or "ValveBiped.Bip01_R_UpperArm"
			or "ValveBiped.Bip01_L_Forearm" or "ValveBiped.Bip01_R_Forearm"
			or "ValveBiped.Bip01_L_Hand" or "ValveBiped.Bip01_R_Hand"
			|| includeClothing && b.Name is "ValveBiped.Bip01_Pelvis" or "ValveBiped.Bip01_Spine"
				or "ValveBiped.Bip01_Spine4" or "ValveBiped.Bip01_Neck1"
				or "ValveBiped.Bip01_L_Thigh" or "ValveBiped.Bip01_R_Thigh")).Select(b => b.Index));
		var result = new HashSet<int>();
		while (pending.TryDequeue(out var parent))
			foreach (var child in children[parent])
				if (!child.IsPmxHumanoid && result.Add(child.Index))
					pending.Enqueue(child.Index);
		return result;
	}

	private static bool IsAdditionalHumanoidRole(string? name)
	{
		if (name is "ValveBiped.Bip01_Neck1" or "ValveBiped.Bip01_Spine4" or
			"ValveBiped.Bip01_L_Toe0" or "ValveBiped.Bip01_R_Toe0")
			return true;
		if (name is null || !(name.StartsWith("ValveBiped.Bip01_L_Finger", StringComparison.Ordinal) ||
			name.StartsWith("ValveBiped.Bip01_R_Finger", StringComparison.Ordinal)))
			return false;
		return name.AsSpan("ValveBiped.Bip01_L_Finger".Length) is
			[>= '0' and <= '4'] or [>= '0' and <= '4', '1' or '2'];
	}

	private void ReadMorphsAndDisplayFrames(PmxMaterial[] materials, List<SourceVisibilityOption> options)
	{
		var morphs = Count(131_072, 14);
		var remainingDeltas = 1_000_000;
		for (int i = 0; i < morphs; i++)
		{
			var name = Text(); Text(); Skip(1);
			var type = reader.ReadByte();
			var stride = type switch
			{
				0 or 9 => globals[6] + 4, 1 => globals[2] + 12, 2 => globals[5] + 28,
				>= 3 and <= 7 => globals[2] + 16, 8 => globals[4] + 113, 10 => globals[7] + 25,
				_ => throw new InvalidDataException("未知 PMX 变形类型。"),
			};
			var count = Count(12_000_000, stride);
			if (type == 1 && requestedMorphs?.Contains(name) == true)
			{
				if (count > vertexCount || count > remainingDeltas)
					throw new InvalidDataException("PMX 顶点变形数量超限。");
				remainingDeltas -= count;
				var deltas = new Dictionary<int, Vec3>(count);
				for (int j = 0; j < count; j++)
				{
					var index = Index(globals[2], unsigned: true);
					if ((uint)index >= vertexCount || !deltas.TryAdd(index, Vector() * InchesPerUnit))
						throw new InvalidDataException($"PMX 变形「{name}」顶点编号无效。");
				}
				if (!VertexMorphs.TryAdd(name, deltas))
					throw new InvalidDataException($"PMX 顶点变形重名「{name}」。");
			}
			else if (type == 8) ReadVisibility(name, count, materials, options);
			else Skip(count * stride);
		}

		var frames = Count(65_536, 13);
		for (int i = 0; i < frames; i++)
		{
			Text(); Text(); Skip(1);
			var elements = Count(131_072, 2);
			for (int j = 0; j < elements; j++)
				Skip(reader.ReadByte() switch { 0 => globals[5], 1 => globals[6], _ => throw new InvalidDataException("未知 PMX 显示项。") });
		}
	}
}
