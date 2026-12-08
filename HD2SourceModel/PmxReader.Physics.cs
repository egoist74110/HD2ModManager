namespace HD2SourceModel;

internal sealed partial class PmxReader
{
	private sealed record RigidBody(int Bone, byte Mode, float Damping, Vec3 Center);

	private bool ReadAccessoryPhysics(SourceBone[] bones, double[] lengths, PmxMaterial[] materials, List<SourceVisibilityOption> options)
	{
		// Geometry-only inputs accepted by older versions can end at the bone table.
		if (Remaining == 0) return false;
		ReadMorphsAndDisplayFrames(materials, options);
		var bodies = new RigidBody[Count(65_536, 69 + globals[5])];
		for (int i = 0; i < bodies.Length; i++)
		{
			Text(); Text();
			var bone = Index(globals[5]);
			Skip(4 + 12); // collision group, mask, shape, dimensions
			var center = Vector() * InchesPerUnit;
			Skip(12 + 8); // rotation, mass, linear damping
			float damping = Number();
			Skip(8);
			var mode = reader.ReadByte();
			if (bone < -1 || bone >= bones.Length || mode > 2) throw new InvalidDataException("PMX 刚体绑定无效。");
			bodies[i] = new(bone, mode, damping, center);
		}

		var accessoryBones = AccessoryDescendants(bones);
		int count = Count(131_072, 105 + 2 * globals[7]);
		for (int i = 0; i < count; i++)
		{
			Text(); Text();
			var type = reader.ReadByte();
			var a = Index(globals[7]);
			var b = Index(globals[7]);
			Skip(48); // joint transform and translation limits
			var min = Vector();
			var max = Vector();
			Skip(12); // linear spring
			var spring = Vector();
			if (a < -1 || b < -1 || a >= bodies.Length || b >= bodies.Length)
				throw new InvalidDataException("PMX 关节刚体索引越界。");
			if (type > 1 || a < 0 || b < 0) continue;
			Bind(bodies[a], bodies[b]);
			Bind(bodies[b], bodies[a]);

			void Bind(RigidBody parent, RigidBody child)
			{
				if (child.Mode == 0 || child.Bone < 0 || parent.Bone < 0 || !accessoryBones.Contains(child.Bone))
					return;
				var bone = bones[child.Bone];
				if (bone.ParentIndex != parent.Bone || bone.Jiggle is not null) return;
				var length = lengths[bone.Index];
				if (length < 1e-5) length = 2 * Vec3.Distance(child.Center, bone.WorldBind.Origin);
				if (length < 1e-5) return;

				// The runtime uses a swing cone rather than Bullet's rotated per-axis constraint.
				// A zero cone means unlimited in the runtime, hence the small positive floor for a lock.
				static double Bound(double lo, double hi) => lo > hi ? Math.PI : Math.Max(Math.Abs(lo), Math.Abs(hi));
				var angle = Math.Max(Bound(min.X, max.X), Math.Max(Bound(min.Y, max.Y), Bound(min.Z, max.Z)));
				var limit = (float)Math.Clamp(angle, .0001, Math.PI / 2);
				var k = (float)Math.Clamp(10 + (type == 0 ? spring.Length : 0), 10, 100);
				// Bullet retains (1 - damping)^dt of the angular velocity. Convert that
				// fraction to a continuous drag rate; cap a full stop at 1 ppm after 1 s.
				var drag = -Math.Log(Math.Max(1e-6, 1 - Math.Clamp(child.Damping, 0, 1)));
				var damping = (float)(Math.Sqrt(k) + drag);
				// tipMass is acceleration in Source units/s². The Lua solver scales it by 0.01905.
				bones[bone.Index] = bone with { Jiggle = new SourceJiggleBone(
					SourceJiggleBone.Flexible | SourceJiggleBone.AngleConstrained,
					(float)length, 9.81f / .01905f, k, damping, k, damping, 100, 0, limit,
					0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0) };
			}
		}
		return bodies.Any(body => body.Mode != 0 && body.Bone >= 0);
	}

	private static HashSet<int> AccessoryDescendants(SourceBone[] bones)
	{
		var children = bones.ToLookup(b => b.ParentIndex);
		var pending = new Queue<int>(bones.Where(b => b.Name is "ValveBiped.Bip01_Head1"
			or "ValveBiped.Bip01_L_UpperArm" or "ValveBiped.Bip01_R_UpperArm"
			or "ValveBiped.Bip01_L_Forearm" or "ValveBiped.Bip01_R_Forearm"
			or "ValveBiped.Bip01_L_Hand" or "ValveBiped.Bip01_R_Hand").Select(b => b.Index));
		var result = new HashSet<int>();
		while (pending.TryDequeue(out var parent))
			foreach (var child in children[parent])
				if (!child.Name!.StartsWith("ValveBiped.", StringComparison.Ordinal) && result.Add(child.Index))
					pending.Enqueue(child.Index);
		return result;
	}

	private void ReadMorphsAndDisplayFrames(PmxMaterial[] materials, List<SourceVisibilityOption> options)
	{
		var morphs = Count(131_072, 14);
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
			if (type == 8) ReadVisibility(name, count, materials, options);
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
