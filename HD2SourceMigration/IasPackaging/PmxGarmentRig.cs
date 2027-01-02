using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>
/// 作者没做物理的部位由转换器补：有骨骼没刚体的头发和布料补关节，焊在身体上的悬空下摆补骨骼和权重，
/// 缺碰撞体的身体按蒙皮粗细补胶囊。作者已经让它动的部位不碰，动得好不好由后面的规则和校准处理。
/// </summary>
internal static partial class PmxGarmentRig
{
	internal enum Kind { None, Hair, Cloth, Ornament }
	internal sealed record Report(int Chains, int Columns, int Colliders, bool Unsure = false)
	{
		internal int Authored { get; init; }
		internal int Regions { get; init; }
		internal IReadOnlyList<IasPhysicsRegion> Missed { get; init; } = [];
	}

	private const int Columns = 12;
	private const int Sectors = 24;
	private const double Bend = 36 * Math.PI / 180;
	private const byte BodyGroup = 0, MovingGroup = 14;
	private const string Rig = "ValveBiped.Bip01_";

	private static readonly string[] BodyWords = ["chest", "breast", "bust", "butt", "twist", "corrective", "finger", "tongue", "mouth",
		"eyelid", "eyebrow", "tooth", "teeth", "胸", "乳", "尻", "舌", "指", "捩", "歯", "齿", "目", "眉", "口", "足", "腿", "膝", "ひざ", "ひじ", "腕"];
	private static readonly string[] HairWords = ["hair", "ponytail", "twintail", "braid", "bangs", "ahoge", "髪", "髮", "发", "鬓", "辫", "おさげ"];
	private static readonly string[] ClothWords = ["skirt", "dress", "ribbon", "belt", "cloth", "coat", "cape", "cloak", "mantle", "sleeve", "sash",
		"scarf", "shawl", "veil", "robe", "frill", "qun", "hem", "tie", "裙", "スカート", "リボン", "带", "帯", "帶", "袖", "披", "飘", "飄", "マント", "裾", "纱", "フリル"];
	private static readonly string[] OrnamentWords = ["bowknot", "pendant", "tassel", "earring", "feather", "bow", "耳", "坠", "挂", "流苏", "蝴蝶结"];
	private static readonly string[] ContainerWords = ["main", "root", "base", "all"];

	internal static RetargetInputs Apply(RetargetInputs inputs, out Report report, CancellationToken ct, IReadOnlyList<IasPhysicsRegion>? regions = null)
	{
		report = new(0, 0, 0);
		if (inputs.Model.PmxPhysics is not { } physics) return inputs;
		var state = new State(inputs, physics);
		var missed = new List<IasPhysicsRegion>();
		int authored = regions is { Count: > 0 } ? state.Author(regions, missed, ct) : 0;
		int adopted = state.Adopt();
		int chains = state.InferChains();
		ct.ThrowIfCancellationRequested();
		int columns = state.RigHems(ct);
		report = report with { Unsure = state.Unsure, Regions = authored, Missed = missed, Authored = adopted };
		if (chains + columns + authored + adopted == 0) return inputs;
		int colliders = state.FitBody();
		report = report with { Chains = chains, Columns = columns, Colliders = colliders };
		return state.Finish();
	}

	internal static Kind Classify(string name)
	{
		var tokens = System.Text.RegularExpressions.Regex.Matches(name, "[A-Z]?[a-z]+|[A-Z]+").Select(m => m.Value.ToLowerInvariant()).ToHashSet();
		var lower = name.ToLowerInvariant();
		// Short Latin words appear inside unrelated ones, so they have to stand alone.
		bool Has(string[] words) => words.Any(w => w.All(char.IsAscii) && w.Length < 4 ? tokens.Contains(w) : lower.Contains(w, StringComparison.Ordinal));
		return Has(HairWords) ? Kind.Hair : Has(ClothWords) ? Kind.Cloth : Has(BodyWords) ? Kind.None : Has(OrnamentWords) ? Kind.Ornament : Kind.None;
	}

	/// <summary>
	/// How far each link of a skirt may sink before it meets the skin. The author's colliders are often
	/// thinner than the body, so this looks at the skin itself.
	/// </summary>
	internal static RetargetInputs MeasureRoom(RetargetInputs inputs)
	{
		var bones = inputs.Model.Bones.ToArray();
		int At(string role) => Array.FindIndex(bones, b => b.Name == Rig + role);
		int pelvis = At("Pelvis"), left = At("L_Thigh"), right = At("R_Thigh");
		if (pelvis < 0 || left < 0 || right < 0 || !bones.Any(b => b.PmxMotion?.ClothTip is not null)) return inputs;
		var hip = (bones[left].WorldOrigin + bones[right].WorldOrigin) * .5;
		var body = new bool[bones.Length];
		foreach (var bone in bones)
			for (int at = bone.Index; at >= 0 && bones[at].PmxMotion?.ClothTip is null; at = bones[at].ParentIndex)
				if (at == left || at == right || at == pelvis && bone.Index == pelvis) { body[bone.Index] = true; break; }
		var skin = inputs.Geometry.Vertices.Where(v => v.Influences().Sum(w => body[w.BoneIndex] ? w.Weight : 0) > .9f)
			.Select(v => (P: v.Position, Angle: Angle(v.Position), Radius: Radius(v.Position))).ToArray();
		foreach (var bone in bones.Where(b => b.PmxMotion?.ClothTip is not null).ToArray())
		{
			var tip = bone.PmxMotion!.ClothTip!.Value;
			double height = Math.Max(1, .5 * Vec3.Distance(tip, bone.WorldOrigin)), angle = Angle(tip), radius = Radius(tip);
			// What stands out beyond the cloth is a trim on top of it.
			var behind = skin.Where(s => Math.Abs(s.P.Z - tip.Z) < height && s.Radius < 1.1 * radius
				&& Math.Abs(Math.IEEERemainder(s.Angle - angle, 2 * Math.PI)) < .25).Select(s => s.Radius).Order().ToArray();
			if (behind.Length > 7)
				bones[bone.Index] = bone with { PmxMotion = bone.PmxMotion with { ClothRoom = Math.Max(0, radius - behind[behind.Length * 97 / 100]) } };
		}
		return inputs with { Model = inputs.Model with { Bones = bones } };

		double Angle(Vec3 p) => Math.Atan2(p.X - hip.X, p.Y - hip.Y);
		double Radius(Vec3 p) => Math.Sqrt((p.X - hip.X) * (p.X - hip.X) + (p.Y - hip.Y) * (p.Y - hip.Y));
	}

	private sealed partial class State
	{
		private readonly RetargetInputs inputs;
		private readonly PmxPhysicsData physics;
		private readonly List<SourceBone> bones;
		private readonly List<PmxRigidBody> bodies;
		private readonly List<PmxRigidJoint> joints;
		internal readonly List<(int A, int B)> seams;
		private readonly SourceVertex[] vertices;
		private readonly bool[] owned;
		private Dictionary<int, double> carried = [];
		private ILookup<int, Vec3> main = null!;

		internal State(RetargetInputs inputs, PmxPhysicsData physics)
		{
			this.inputs = inputs;
			this.physics = physics;
			bones = [.. inputs.Model.Bones];
			bodies = [.. physics.Bodies];
			joints = [.. physics.Joints];
			seams = [.. physics.ClothSeams];
			vertices = [.. inputs.Geometry.Vertices];
			owned = new bool[vertices.Length];
			Weigh();
		}

		private void Weigh()
		{
			carried = [];
			foreach (var weight in vertices.SelectMany(v => v.Influences()))
				carried[weight.BoneIndex] = carried.GetValueOrDefault(weight.BoneIndex) + weight.Weight;
			main = vertices.SelectMany(v => v.Influences().Where(w => w.Weight >= .4).Select(w => (w.BoneIndex, v.Position)))
				.ToLookup(p => p.BoneIndex, p => p.Position);
		}

		/// <summary>Something hangs below the hip that is neither clearly a leg nor clearly a skirt.</summary>
		internal bool Unsure { get; private set; }

		private SourceBone? Role(string name) => bones.FirstOrDefault(b => b.Name == Rig + name);

		/// <summary>
		/// The author's own dynamic bones and colliders, written the way PMX physics arrives.
		/// Bones taken here count as authored, so the inference below leaves them alone.
		/// </summary>
		internal int Adopt()
		{
			foreach (var collider in inputs.Model.SpringColliders)
				bodies.Add(Capsule(collider.Bone, collider.Start, Vec3.Distance(collider.Start, collider.End) > 1e-3
					? collider.End : collider.Start + new Vec3(0, 0, 1e-2), collider.Radius, 0, BodyGroup));
			var children = bones.ToLookup(b => b.ParentIndex, b => b.Index);
			var weighted = new bool[bones.Count];
			for (int i = 0; i < bones.Count; i++)
				if (carried.GetValueOrDefault(i) > 0)
					for (int at = i; at >= 0 && !weighted[at]; at = bones[at].ParentIndex) weighted[at] = true;
			var held = bodies.Where(b => b.Bone >= 0 && b.Mode != 0).Select(b => b.Bone).ToHashSet();
			int added = 0;
			foreach (var chain in inputs.Model.SpringChains)
			{
				var excluded = chain.Excluded.ToHashSet();
				bool Free(int i) => weighted[i] && !excluded.Contains(i) && !held.Contains(i)
					&& !bones[i].IsPmxHumanoid && bones[i].PmxMotion is null;
				int Depth(int i) => 1 + children[i].Where(Free).Select(Depth).DefaultIfEmpty().Max();
				if (!Free(chain.Root) && !bones[chain.Root].IsPmxHumanoid) continue;
				// A humanoid root, or a root that only forks, stays where the body puts it.
				var starts = bones[chain.Root].IsPmxHumanoid || chain.FixedFork && children[chain.Root].Count(Free) > 1
					? children[chain.Root].Where(Free).ToArray() : [chain.Root];
				var pending = new Queue<int>(starts);
				while (pending.TryDequeue(out int first))
				{
					var path = new List<int> { first };
					while (true)
					{
						var next = children[path[^1]].Where(Free).OrderByDescending(Depth).ThenBy(c => c).ToArray();
						if (next.Length == 0) break;
						foreach (int branch in next.Skip(1)) pending.Enqueue(branch);
						path.Add(next[0]);
					}
					if (bones[first].ParentIndex < 0) continue;
					var points = path.Select(i => bones[i].WorldOrigin).ToList();
					if (chain.Endpoint is { } end) points.Add(points[^1] + end);
					else
					{
						var along = (points.Count > 1 ? points[^1] - points[^2] : points[0] - bones[bones[first].ParentIndex].WorldOrigin).Normalized();
						double reach = main[path[^1]].Select(p => Vec3.Dot(p - points[^1], along)).DefaultIfEmpty().Max();
						points.Add(points[^1] + along * Math.Max(reach, points.Count > 1 ? .5 * Vec3.Distance(points[^1], points[^2]) : 1));
					}
					if (points.Zip(points.Skip(1), Vec3.Distance).Any(d => d < 1e-4)) continue;
					// PhysBone numbers are 0..1 per frame; these are the PMX spring and damping they come closest to.
					double spring = 10 * Math.Clamp(20 * chain.Pull + 10 * chain.Stiffness, 0, 28);
					double damping = 1 - Math.Pow(10, -3 + 2.5 * Math.Clamp(chain.Spring, 0, 1));
					double gravity = Math.Clamp(chain.Gravity, 0, 1) * (1 - .7 * Math.Clamp(chain.GravityFalloff, 0, 1));
					Bind(path, points, false, Math.Min(chain.Limit ?? Math.PI / 2, Math.PI / 2), tuned: (spring, damping, gravity));
					held.UnionWith(path);
					added++;
				}
			}
			return added;
		}

		internal int InferChains()
		{
			var children = bones.ToLookup(b => b.ParentIndex, b => b.Index);
			var held = bodies.Where(b => b.Bone >= 0).Select(b => b.Bone).ToHashSet();
			var weighted = new bool[bones.Count];
			for (int i = 0; i < bones.Count; i++)
				if (carried.GetValueOrDefault(i) > 0)
					for (int at = i; at >= 0 && !weighted[at]; at = bones[at].ParentIndex) weighted[at] = true;

			var kinds = new Kind[bones.Count];
			foreach (var bone in bones)
				if (Free(bone.Index)) kinds[bone.Index] = Classify(bone.OriginalName ?? bone.Name ?? "");
			foreach (var bone in bones)
				if (kinds[bone.Index] != Kind.None && IsContainer(bone)) kinds[bone.Index] = Kind.None;
			foreach (var bone in bones.Where(b => kinds[b.Index] == Kind.None && Free(b.Index)))
				MarkUnnamed(bone);

			int added = 0;
			var strips = new Dictionary<int, (int Strip, int Level)>();
			foreach (var root in bones.Where(b => kinds[b.Index] != Kind.None && (b.ParentIndex < 0 || kinds[b.ParentIndex] == Kind.None)).ToArray())
			{
				if (root.ParentIndex < 0 || !HasHumanAncestor(root.Index)) continue;
				added += Hang(root.Index);
			}
			// Panels of one skirt are held together by their skin, not by names.
			seams.AddRange(PmxClothStrips.Seams(vertices, inputs.Geometry.Triangles, strips));
			return added;

			bool Free(int i) => weighted[i] && !bones[i].IsPmxHumanoid && bones[i].PmxMotion is null && !held.Contains(i);

			bool IsContainer(SourceBone bone)
			{
				var name = (bone.OriginalName ?? bone.Name ?? "").ToLowerInvariant();
				var last = name.Split('_', ' ', '.', '-')[^1];
				return children[bone.Index].Count(weightedChild => weighted[weightedChild]) > 0 && ContainerWords.Contains(last)
					|| carried.GetValueOrDefault(bone.Index) <= 0 && children[bone.Index].Count(c => kinds[c] != Kind.None) > 1;
			}

			// Without a telling name only a clear free-hanging run counts. Fingers and toes hang from hands and feet.
			void MarkUnnamed(SourceBone bone)
			{
				if (bone.ParentIndex < 0 || !bones[bone.ParentIndex].IsPmxHumanoid) return;
				var parent = bones[bone.ParentIndex].Name ?? "";
				if (!new[] { "Head1", "Pelvis", "Spine", "Spine1", "Spine2", "Spine4", "Neck1", "L_Clavicle", "R_Clavicle" }.Any(r => parent == Rig + r)) return;
				var path = new List<int> { bone.Index };
				while (children[path[^1]].Where(Free).ToArray() is [var next]) path.Add(next);
				if (path.Count < 3 || path.Any(i => HasBodyWord(bones[i]))) return;
				var span = bones[path[0]].WorldOrigin - bones[path[^1]].WorldOrigin;
				double length = path.Zip(path.Skip(1), (a, b) => Vec3.Distance(bones[a].WorldOrigin, bones[b].WorldOrigin)).Sum();
				if (length < 4 || span.Z < .7 * length) return;
				foreach (int i in path) kinds[i] = parent == Rig + "Head1" ? Kind.Hair : Kind.Cloth;
			}

			bool HasHumanAncestor(int i)
			{
				for (i = bones[i].ParentIndex; i >= 0; i = bones[i].ParentIndex)
					if (bones[i].IsPmxHumanoid) return true;
				return false;
			}

			int Depth(int i) => 1 + children[i].Where(c => kinds[c] != Kind.None).Select(Depth).DefaultIfEmpty().Max();

			bool Forks(int i)
			{
				var next = children[i].Where(c => kinds[c] != Kind.None).ToArray();
				return next.Length > 1 || next.Any(Forks);
			}

			int Hang(int root)
			{
				int count = added;
				bool forks = Forks(root);
				var pending = new Queue<int>([root]);
				while (pending.TryDequeue(out int first))
				{
					var path = new List<int> { first };
					while (true)
					{
						var next = children[path[^1]].Where(c => kinds[c] != Kind.None).OrderByDescending(Depth).ThenBy(c => c).ToArray();
						if (next.Length == 0) break;
						foreach (int branch in next.Skip(1)) pending.Enqueue(branch);
						path.Add(next[0]);
					}
					var points = path.Select(i => bones[i].WorldOrigin).ToList();
					var along = (points.Count > 1 ? points[^1] - points[^2] : points[0] - bones[bones[first].ParentIndex].WorldOrigin).Normalized();
					double reach = main[path[^1]].Select(p => Vec3.Dot(p - points[^1], along)).DefaultIfEmpty().Max();
					points.Add(points[^1] + along * Math.Max(reach, points.Count > 1 ? .5 * Vec3.Distance(points[^1], points[^2]) : 1));
					double length = points.Zip(points.Skip(1), Vec3.Distance).Sum();
					bool cloth = kinds[first] == Kind.Cloth && path.Count > 1 && points[0].Z - points[^1].Z > .5 * length;
					// A single short bone only holds an ornament in place.
					if (length < 2 || points.Zip(points.Skip(1), Vec3.Distance).Any(d => d < 1e-4)) continue;
					// The rules bend a plain locked lock of hair by themselves. A short piece would stay a fixed
					// ornament, a trunk would count as a mount, and long hair waves only between stops of its own.
					Bind(path, points, cloth, !cloth && (path.Count is < 3 or > 6 || forks) ? Bend / Math.Max(2, path.Count) : 0);
					if (cloth)
						for (int i = 0; i < path.Count; i++) strips[path[i]] = (count, i);
					count++;
				}
				return count - added;
			}
		}

		private static bool HasBodyWord(SourceBone bone) =>
			BodyWords.Any(w => (bone.OriginalName ?? bone.Name ?? "").Contains(w, StringComparison.OrdinalIgnoreCase));

		/// <summary>
		/// Hair and ornaments get locked joints, which the existing rules turn into a supported swing.
		/// Cloth ends get marked as strips and hang under real gravity.
		/// </summary>
		private void Bind(IReadOnlyList<int> path, IReadOnlyList<Vec3> points, bool cloth, double stop = 0, double firmness = 1,
			(double Spring, double Damping, double Gravity)? tuned = null)
		{
			int above = -1;
			for (int i = 0; i < path.Count; i++)
			{
				var center = (points[i] + points[i + 1]) * .5;
				double length = Vec3.Distance(points[i], points[i + 1]);
				int self = bodies.Count;
				var capsule = Capsule(path[i], points[i], points[i + 1], Math.Min(.5, .25 * length), 1, MovingGroup);
				bodies.Add(tuned is { } body ? capsule with { AngularDamping = (float)body.Damping } : capsule);
				int parent = above >= 0 ? above : AddAnchor(bones[path[0]].ParentIndex);
				var joint = PmxRigidJoint.At(points[i], parent, self, stop);
				if (tuned is { } rate) joint = joint with { AngularSpring = new(rate.Spring, rate.Spring, rate.Spring) };
				joints.Add(joint);
				var motion = joint.MotionFor(self, bodies[self] with { Center = center }, length);
				bones[path[i]] = bones[path[i]] with
				{
					ParentIndex = i == 0 ? bones[path[i]].ParentIndex : path[i - 1],
					PmxMotion = (cloth ? motion with { ClothTip = points[i + 1] } : motion) with { Firmness = firmness, Gravity = tuned?.Gravity ?? 1 },
				};
				above = self;
			}
		}

		private int AddAnchor(int bone)
		{
			bool moving = bones[bone].PmxMotion is not null;
			int found = bodies.FindIndex(b => b.Bone == bone && (moving || b.Mode == 0));
			if (found >= 0) return found;
			// Collides with nothing. It only gives the first joint a fixed side.
			bodies.Add(new(bone, 0, 0, BodyGroup, 0, new(.1, .1, .1), bones[bone].WorldOrigin, Vec3.Zero, 0));
			return bodies.Count - 1;
		}

		private static PmxRigidBody Capsule(int bone, Vec3 a, Vec3 b, double radius, byte mode, byte group)
		{
			var axis = (b - a).Normalized();
			// PMX capsules stand along their own Y axis, in X/Z/Y space.
			var raw = new Vec3(axis.X, axis.Z, axis.Y);
			var rotation = new Vec3(Math.Acos(Math.Clamp(raw.Y, -1, 1)), Math.Atan2(raw.X, raw.Z), 0);
			return new(bone, mode, 2, group, mode == 0 ? ushort.MaxValue : (ushort)(1 << BodyGroup),
				new(radius, Vec3.Distance(a, b), radius), (a + b) * .5, rotation, .5f);
		}

		internal int RigHems(CancellationToken ct)
		{
			if (Role("Pelvis") is not { } pelvis || Role("L_Thigh") is not { } left || Role("R_Thigh") is not { } right
				|| Role("L_Calf") is not { } leftKnee || Role("R_Calf") is not { } rightKnee || Role("Head1") is not { } head)
				return 0;
			var hip = (left.WorldOrigin + right.WorldOrigin) * .5;
			double thigh = hip.Z - (leftKnee.WorldOrigin.Z + rightKnee.WorldOrigin.Z) * .5;
			double half = .5 * Math.Abs(left.WorldOrigin.X - right.WorldOrigin.X);
			if (thigh < 1e-3 || half < 1e-3) return 0;

			var hanging = new HashSet<int>();
			foreach (var bone in bones.Where(b => b.PmxMotion is not null))
				if (bone.PmxMotion!.ClothTip is not null || bone.ParentIndex >= 0 && bones[bone.ParentIndex].PmxMotion is not null
					|| bones.Any(b => b.ParentIndex == bone.Index && b.PmxMotion is not null)) hanging.Add(bone.Index);
			var above = new HashSet<int>();
			foreach (var bone in bones.OrderBy(b => b.Index))
				for (int at = bone.Index; at >= 0; at = bones[at].ParentIndex)
					if (at == head.Index || (bones[at].Name ?? "").EndsWith("UpperArm", StringComparison.Ordinal)) { above.Add(bone.Index); break; }

			var legs = new HashSet<int>();
			var feet = new Dictionary<int,double>();
			int leftFoot = Role("L_Foot")?.Index ?? -1, rightFoot = Role("R_Foot")?.Index ?? -1;
			foreach (var bone in bones)
				for (int at = bone.Index; at >= 0; at = bones[at].ParentIndex)
				{
					if (at == leftFoot || at == rightFoot)
						feet.TryAdd(bone.Index, at == leftFoot ? leftKnee.WorldOrigin.Z : rightKnee.WorldOrigin.Z);
					if (at == left.Index || at == right.Index) { legs.Add(bone.Index); break; }
				}

			double Share(int v, HashSet<int> set) => vertices[v].Influences().Where(w => set.Contains(w.BoneIndex)).Sum(w => (double)w.Weight);
			double Radius(Vec3 p) => Math.Sqrt((p.X - hip.X) * (p.X - hip.X) + (p.Y - hip.Y) * (p.Y - hip.Y));
			double Angle(Vec3 p) => (Math.Atan2(p.X - hip.X, p.Y - hip.Y) / (2 * Math.PI) + 1) % 1;

			var pieces = Pieces();
			double line = hip.Z - .08 * thigh;
			var garment = new List<int[]>();
			var rest = new List<int[]>();
			foreach (var piece in pieces)
			{
				ct.ThrowIfCancellationRequested();
				if (piece.Count(v => owned[v]) > .5 * piece.Length) continue;
				// A broad sole can cover enough polar sectors to look like a skirt.
				// Compare each foot with its own knee. The other leg may be bent.
				if (feet.Count > 0 && piece.Sum(v => vertices[v].Influences()
					.Where(w => feet.TryGetValue(w.BoneIndex, out var knee) && vertices[v].Position.Z < knee)
					.Sum(w => (double)w.Weight)) > .5 * piece.Length) continue;
				// Hanging arms bring the cuffs of a one-piece dress below the hip.
				var low = piece.Where(v => vertices[v].Position.Z < line && Share(v, above) < .2).ToArray();
				if (piece.Length < 60 || low.Length < 24) { rest.Add(piece); continue; }
				var radii = low.Select(v => Radius(vertices[v].Position)).Order().ToArray();
				int covered = low.Select(v => (int)(Angle(vertices[v].Position) * Sectors)).Distinct().Count();
				// Legs, tights and briefs come close to the middle between the legs. A free hem goes around both.
				bool around = radii[radii.Length / 50] >= .75 * half;
				if (!around || covered < Sectors / 4)
				{
					double drop = hip.Z - low.Min(v => vertices[v].Position.Z);
					Unsure |= around && covered >= Sectors / 8 && drop > .3 * thigh && low.Sum(v => Share(v, hanging)) < .1 * low.Length
						&& low.Sum(v => Share(v, legs)) < .3 * low.Length;
					rest.Add(piece);
					continue;
				}
				if (low.Sum(v => Share(v, hanging)) > .4 * low.Length) continue;
				garment.Add(piece);
			}
			if (garment.Count == 0) return 0;

			var sheet = new Sheet(this, hip, _ => pelvis, thigh, half, hip.Z + .22 * thigh, above, 1);
			var cloth = garment.SelectMany(p => p).Where(v => Share(v, above) < .2).Select(v => vertices[v].Position).ToArray();
			if (!sheet.Lay(cloth, Columns / 3, hanging: true)) return 0;

			foreach (int v in garment.SelectMany(p => p))
				if (!owned[v]) vertices[v] = sheet.Hang(vertices[v], vertices[v].Position);
			// Buttons and trims on the hem move with it as one rigid piece.
			var trunk = bones.Where(b => b.Name is Rig + "Pelvis" || (b.Name ?? "").StartsWith(Rig + "Spine", StringComparison.Ordinal)).Select(b => b.Index).ToHashSet();
			foreach (var piece in rest)
			{
				if (piece.Any(v => owned[v] || vertices[v].Position.Z > sheet.Root || Share(v, above) > .05) || piece.Sum(v => Share(v, trunk)) < .6 * piece.Length) continue;
				var middle = piece.Aggregate(Vec3.Zero, (sum, v) => sum + vertices[v].Position) * (1.0 / piece.Length);
				var surface = cloth.Where(p => Math.Abs(p.Z - middle.Z) < .1 * thigh && Math.Abs(Sheet.Wrap(Angle(p) - Angle(middle))) < 1.0 / Sectors).ToArray();
				if (surface.Length == 0 || Radius(middle) < .85 * surface.Average(Radius)) continue;
				foreach (int v in piece) vertices[v] = sheet.Hang(vertices[v], middle);
			}
			return sheet.Count;

		}

		/// <summary>Connected surfaces of one material. Split normals and UVs do not separate them.</summary>
		private List<int[]> Pieces()
		{
			var parent = Enumerable.Range(0, vertices.Length).ToArray();
			int Find(int i)
			{
				while (parent[i] != i) i = parent[i] = parent[parent[i]];
				return i;
			}
			var welded = new Dictionary<(long, long, long, int), int>();
			var used = new HashSet<int>();
			foreach (var triangle in inputs.Geometry.Triangles)
			{
				int first = Weld(triangle.A), second = Weld(triangle.B), third = Weld(triangle.C);
				parent[Find(second)] = Find(first);
				parent[Find(third)] = Find(first);

				int Weld(int v)
				{
					used.Add(v);
					var p = vertices[v].Position;
					var key = ((long)Math.Round(p.X * 500), (long)Math.Round(p.Y * 500), (long)Math.Round(p.Z * 500), triangle.MaterialIndex);
					if (welded.TryGetValue(key, out int other)) parent[Find(v)] = Find(other);
					else welded.Add(key, v);
					return v;
				}
			}
			return used.GroupBy(Find).OrderBy(g => g.Key).Select(g => g.ToArray()).ToList();
		}

		/// <summary>Capsules along the limbs and trunk, as wide as the skin around them, where the author has none.</summary>
		internal int FitBody()
		{
			int added = 0;
			var children = bones.ToLookup(b => b.ParentIndex, b => b.Index);
			foreach (var (from, to) in new[] { ("L_Thigh", "L_Calf"), ("R_Thigh", "R_Calf"), ("L_Calf", "L_Foot"), ("R_Calf", "R_Foot"),
				("L_UpperArm", "L_Forearm"), ("R_UpperArm", "R_Forearm"), ("L_Forearm", "L_Hand"), ("R_Forearm", "R_Hand") })
			{
				if (Role(from) is not { } bone || Role(to) is not { } end || Covered(bone.Index)) continue;
				var axis = end.WorldOrigin - bone.WorldOrigin;
				var radii = main[bone.Index].Select(p => p - bone.WorldOrigin).Select(p => (T: Vec3.Dot(p, axis) / Vec3.Dot(axis, axis), P: p))
					.Where(s => s.T is > .15 and < .85).Select(s => (s.P - axis * s.T).Length).Order().ToArray();
				if (radii.Length < 12) continue;
				// The lower part of the range stays inside sleeves and trouser legs.
				bodies.Add(Capsule(bone.Index, bone.WorldOrigin, end.WorldOrigin, radii[radii.Length / 3], 0, BodyGroup));
				added++;
			}
			foreach (var name in new[] { "Pelvis", "Spine4", "Head1" })
			{
				if (Role(name) is not { } bone || Covered(bone.Index)) continue;
				var skin = main[bone.Index].ToArray();
				if (skin.Length < 24) continue;
				double Middle(Func<Vec3, double> of, double at) { var v = skin.Select(of).Order().ToArray(); return v[(int)((v.Length - 1) * at)]; }
				var centre = new Vec3(bone.WorldOrigin.X, .5 * (Middle(p => p.Y, .2) + Middle(p => p.Y, .8)), .5 * (Middle(p => p.Z, .1) + Middle(p => p.Z, .9)));
				double depth = .5 * (Middle(p => p.Y, .85) - Middle(p => p.Y, .15)), width = Middle(p => Math.Abs(p.X - centre.X), .7);
				if (!(depth > .5)) continue;
				var reach = new Vec3(Math.Max(.1, width - depth), 0, 0);
				bodies.Add(Capsule(bone.Index, centre - reach, centre + reach, depth, 0, BodyGroup));
				added++;
			}
			return added;

			// The author may have put the shape on a helper of the same limb.
			bool Covered(int bone) => bodies.Any(b => b.Mode == 0 && b.Mask != 0 && b.Bone >= 0
				&& (b.Bone == bone || children[bone].Contains(b.Bone) && !bones[b.Bone].IsPmxHumanoid));
		}

		internal RetargetInputs Finish()
		{
			// The author's own body shapes may exclude the group of the new parts.
			for (int i = 0; i < bodies.Count; i++)
				if (bodies[i] is { Mode: 0, Mask: not 0 } body)
					bodies[i] = body with { Mask = (ushort)(body.Mask | 1 << MovingGroup) };
			for (int i = physics.Bodies.Count; i < bodies.Count; i++)
				if (bodies[i].Mode != 0) bodies[i] = bodies[i] with { Mask = (ushort)(ushort.MaxValue & ~(1 << MovingGroup)) };
			return inputs with
			{
				Model = inputs.Model with
				{
					Bones = bones,
					PmxPhysics = physics with { Bodies = bodies, Joints = joints, ClothSeams = seams.Distinct().ToArray() },
				},
				Geometry = inputs.Geometry with { Vertices = vertices },
			};
		}
	}
}
