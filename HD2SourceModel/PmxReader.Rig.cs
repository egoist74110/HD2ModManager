namespace HD2SourceModel;

internal sealed partial class PmxReader
{
	private const string RigPrefix = SourceRigRecognition.Prefix;

	private static void InferMirroredLimbRoles(SourceBone[] bones, string?[] roles, HashSet<int> weighted, int[] tails)
	{
		var pelvis = Array.IndexOf(roles, RigPrefix + "Pelvis");
		if (pelvis < 0 || Array.LastIndexOf(roles, RigPrefix + "Pelvis") != pelvis)
			return;
		double midline = bones[pelvis].WorldOrigin.X;
		var children = bones.ToLookup(bone => bone.ParentIndex);
		Fill("UpperArm", "Clavicle");
		Fill("Forearm", "UpperArm");
		Fill("Hand", "Forearm");
		Fill("Thigh", "Pelvis");
		Fill("Calf", "Thigh");
		Fill("Foot", "Calf");

		void Fill(string joint, string parentJoint)
		{
			FromSide("L_", "R_");
			FromSide("R_", "L_");

			void FromSide(string from, string to)
			{
				var missing = RigPrefix + to + joint;
				if (Array.IndexOf(roles, missing) >= 0)
					return;
				int opposite = Unique(RigPrefix + from + joint);
				string sideOfParent = parentJoint == "Pelvis" ? "" : from;
				string otherParent = parentJoint == "Pelvis" ? "" : to;
				int referenceParent = Unique(RigPrefix + sideOfParent + parentJoint);
				int targetParent = Unique(RigPrefix + otherParent + parentJoint);
				if (opposite < 0 || referenceParent < 0 || targetParent < 0 ||
					!weighted.Contains(opposite))
					return;
				var point = bones[opposite].WorldOrigin;
				var reflected = point with { X = 2 * midline - point.X };
				double length = Vec3.Distance(point, bones[referenceParent].WorldOrigin);
				if (length < 1e-5 || Math.Abs(reflected.X - midline) < 1e-5)
					return;
				var tail = tails[targetParent];
				var candidates = children[targetParent];
				IEnumerable<SourceBone> nearby = tail >= 0 && bones[tail].ParentIndex != targetParent &&
					ReachesParentThroughHelpers(tail, targetParent) ? candidates.Append(bones[tail]) : candidates;
				var matches = nearby.Where(child => weighted.Contains(child.Index) &&
					!KnownRole(child.Index) && Vec3.Distance(child.WorldOrigin, reflected) <= .06 * length).Take(2).ToArray();
				if (matches.Length == 1)
					roles[matches[0].Index] = missing;
			}
		}

		bool KnownRole(int bone) => SourceRigRecognition.IsRequiredRole(roles[bone]) || IsAdditionalHumanoidRole(roles[bone]);

		bool ReachesParentThroughHelpers(int bone, int target)
		{
			for (int parent = bones[bone].ParentIndex; parent >= 0; parent = bones[parent].ParentIndex)
			{
				if (parent == target)
					return true;
				if (KnownRole(parent))
					break;
			}
			return false;
		}

		int Unique(string role)
		{
			int index = Array.IndexOf(roles, role);
			return index == Array.LastIndexOf(roles, role) ? index : -1;
		}
	}

	private static void InferLegCopyRoles(SourceBone[] bones, string?[] roles, RotationGrant[] grants)
	{
		foreach (var bone in bones)
		{
			int original = grants[bone.Index].Bone;
			if (original < 0 || SourceRigRecognition.IsRequiredRole(roles[bone.Index]) ||
				roles[original] is not { } role || !IsLegCopy(bones, grants, bone.Index, role))
				continue;
			roles[bone.Index] = role;
		}
	}

	private static bool IsLegCopy(SourceBone[] bones, RotationGrant[] grants, int index, string role)
	{
		if (role is not (RigPrefix + "L_Thigh" or RigPrefix + "R_Thigh" or RigPrefix + "L_Calf" or
			RigPrefix + "R_Calf" or RigPrefix + "L_Foot" or RigPrefix + "R_Foot"))
			return false;
		var grant = grants[index];
		if (grant.Fraction != 1 || grant.Bone < 0 || grant.Bone == index ||
			Vec3.Distance(bones[index].WorldOrigin, bones[grant.Bone].WorldOrigin) > 1e-5)
			return false;
		int parent = bones[index].ParentIndex;
		int controlParent = bones[grant.Bone].ParentIndex;
		if (role.EndsWith("Thigh", StringComparison.Ordinal))
			return parent >= 0 && parent == controlParent;
		return parent >= 0 && controlParent >= 0 && parent != controlParent &&
			grants[parent] == new RotationGrant(controlParent, 1);
	}

	private static SkinDriver[] ArmTwistDrivers(SourceBone[] bones, RotationGrant[] grants, Vec3[] fixedAxes)
	{
		var drivers = bones.Select(bone => new SkinDriver(bone.Index, -1)).ToArray();
		var roles = bones.Where(bone => bone.IsPmxHumanoid).ToLookup(bone => bone.Name, StringComparer.Ordinal);
		foreach (string side in new[] { "L_", "R_" })
		{
			BindSegment(side + "UpperArm", side + "Forearm");
			BindSegment(side + "Forearm", side + "Hand");
		}
		foreach (var bone in bones)
			if (drivers[bone.Index].Primary == bone.Index)
				drivers[bone.Index] = new(TwistDriver(bones, bone), -1);
		return drivers;

		void BindSegment(string start, string end)
		{
			var from = roles[RigPrefix + start].Take(2).ToArray();
			var to = roles[RigPrefix + end].Take(2).ToArray();
			if (from.Length != 1 || to.Length != 1)
				return;
			var startBone = from[0];
			var endBone = to[0];
			var direction = (endBone.WorldOrigin - startBone.WorldOrigin).Normalized();
			var helpers = bones.Where(bone => bone.ParentIndex == startBone.Index && !bone.IsPmxHumanoid &&
				bone.PmxMotion is null && WithinSegment(bone.WorldOrigin, startBone.WorldOrigin, endBone.WorldOrigin)).ToArray();
			var axialBones = helpers.Where(bone => Math.Abs(Vec3.Dot(fixedAxes[bone.Index].Normalized(), direction)) >= .9)
				.Select(bone => bone.Index).ToHashSet();
			foreach (var bone in helpers)
			{
				var grant = grants[bone.Index];
				if (axialBones.Contains(bone.Index) || (grant.Fraction is > 0 and <= 1 && axialBones.Contains(grant.Bone)))
					drivers[bone.Index] = new(startBone.Index, -1);
			}
		}
	}

	private static void BindLegHelpers(SourceBone[] bones, string?[] roles, RotationGrant[] grants,
		bool[] deform, SkinDriver[] drivers)
	{
		var jointChildren = bones.Where(bone => deform[bone.Index]).ToLookup(bone => bone.ParentIndex);
		var children = bones.ToLookup(bone => bone.ParentIndex);
		foreach (var bone in bones)
		{
			int parent = bone.ParentIndex;
			if (parent < 0 || !deform[parent] || deform[bone.Index] || bone.IsPmxHumanoid ||
				bone.PmxMotion is not null || drivers[bone.Index].Primary != bone.Index)
				continue;
			int proximal = drivers[parent].Primary;
			var grant = grants[bone.Index];
			if (grant.Fraction != 0)
			{
				if (grant.Fraction is > 0 and <= 1 && grant.Bone >= 0 && deform[grant.Bone] &&
					bones[grant.Bone].ParentIndex == parent)
					drivers[bone.Index] = new(proximal, drivers[grant.Bone].Primary, grant.Fraction);
				continue;
			}

			var next = jointChildren[parent].Take(2).ToArray();
			if (next.Length == 1 && WithinSegment(bone.WorldOrigin, bones[parent].WorldOrigin, next[0].WorldOrigin))
			{
				drivers[bone.Index] = new(proximal, -1);
				continue;
			}

			string? toeRole = roles[parent] switch
			{
				RigPrefix + "L_Foot" => RigPrefix + "L_Toe0",
				RigPrefix + "R_Foot" => RigPrefix + "R_Toe0",
				_ => null,
			};
			if (toeRole is null)
				continue;
			foreach (var toe in children[grants[parent].Bone].Where(child => child.Name == toeRole))
			{
				var direction = toe.WorldOrigin - bones[parent].WorldOrigin;
				var offset = bone.WorldOrigin - bones[parent].WorldOrigin;
				double length = direction.Length;
				if (length > 1e-5 && offset.Length >= .65 * length && offset.Length <= 1.18 * length &&
					Vec3.Dot(offset.Normalized(), direction.Normalized()) >= .95)
					drivers[bone.Index] = new(toe.Index, -1);
			}
		}
	}

	private static bool WithinSegment(Vec3 point, Vec3 from, Vec3 to)
	{
		var span = to - from;
		double threshold = span.Length * .12;
		if (threshold < 1e-5)
			return false;
		double along = Vec3.Dot(point - from, span) / Vec3.Dot(span, span);
		return along is > .07 and < .94 && Vec3.Distance(point, from + span * along) <= threshold;
	}
}
