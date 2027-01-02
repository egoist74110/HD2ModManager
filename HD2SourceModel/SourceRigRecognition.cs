namespace HD2SourceModel;

public sealed record SourceRigBoneEvidence(int Index, string SourceName, string AdaptedName, int WeightedVertices);

public sealed record SourceRigPartRecognition(
	string Part, string Label, string ValveName, SourceRigBoneEvidence? SelectedBone,
	int WeightedVertices, IReadOnlyList<SourceRigBoneEvidence> WeightedChildren,
	IReadOnlyList<string> Evidence, IReadOnlyList<string> Reasons)
{
	public bool HighConfidence => Reasons.Count == 0;
	public IReadOnlyList<int> CompetingBones { get; init; } = [];
	public string? Problem => HighConfidence ? null : $"{Label}：{string.Join("，", Reasons)}";
}

public sealed record SourceRigReport(IReadOnlyList<SourceRigPartRecognition> Parts)
{
	public bool HighConfidence => Parts.All(part => part.HighConfidence);
	public string? Problem => HighConfidence ? null : "骨架识别把握不足。"
		+ string.Join("；", Parts.Select(part => part.Problem).OfType<string>()) + "。";

	public void ThrowIfLowConfidence(string? modelPath = null)
	{
		if (Problem is { } problem)
			throw new InvalidDataException(modelPath is null ? problem : $"{modelPath}：{problem}");
	}
}

/// <summary>Validate the required humanoid joints in source bind space (Z up, +X left).</summary>
public static class SourceRigRecognition
{
	internal const string Prefix = "ValveBiped.Bip01_";
	private const double MaxLengthDifference = .15;
	private const double JointEpsilon = 1e-6;
	private static readonly string[] Suffixes = ["Clavicle", "UpperArm", "Forearm", "Hand", "Thigh", "Calf", "Foot"];
	private static readonly string[] Labels = ["锁骨", "上臂", "前臂", "手", "大腿", "小腿", "脚"];
	private static readonly string[] Sides = ["L_", "R_"];
	private static readonly (string Name, string Label)[] Parts =
	[
		("Pelvis", "骨盆"), ("Spine", "脊柱"), ("Head1", "头"),
		.. Suffixes.SelectMany((suffix, i) => Sides.Select((side, s) =>
			(side + suffix, (s == 0 ? "左" : "右") + Labels[i]))),
	];
	private static readonly Dictionary<string, int> PartIndices = Parts.Select((part, i) => (Name: Prefix + part.Name, Index: i))
		.ToDictionary(x => x.Name, x => x.Index, StringComparer.OrdinalIgnoreCase);
	// Some Source rigs keep unweighted Valve feet alongside separately weighted feet.
	private static readonly Dictionary<string, string> FootAliases = new(StringComparer.OrdinalIgnoreCase)
	{
		["L_Foot"] = Prefix + "L_Foot",
		["R_Foot"] = Prefix + "R_Foot",
		["FootL"] = Prefix + "L_Foot",
		["FootR"] = Prefix + "R_Foot",
	};

	public static SourceRigReport Analyze(SourceModelDocument model, SourceGeometry geometry)
	{
		var report = Analyze(model.Bones, geometry.Vertices.SelectMany((vertex, index) =>
			vertex.Influences().Select(weight => (Vertex: index, weight))), bone =>
			bone.Name is { } name ? FootAliases.GetValueOrDefault(name, name) : null, geometry);
		var parts = report.Parts.ToArray();
		foreach (var side in Sides)
		{
			int foot = PartIndices[Prefix + side + "Foot"];
			if (parts[foot - 4].SelectedBone is not { } thigh || parts[foot - 2].SelectedBone is not { } knee ||
				parts[foot].SelectedBone is not { } ankle) continue;
			var support = SourceFootSupport.Measure(model.Bones, geometry, thigh.Index, knee.Index, ankle.Index);
			var part = parts[foot];
			parts[foot] = support is null
				? part with { Reasons = [.. part.Reasons, "髋膝踝顺序或踝部附近的足部蒙皮无法验证"] }
				: part with { Evidence = [.. part.Evidence, $"踝部附近有 {support.VertexCount} 个足部蒙皮顶点，足底高度 {support.SoleZ:F3} 源单位"] };
		}
		return new(parts);
	}

	// Format adapters may supply alternate names and original influences before reducing them.
	internal static SourceRigReport Analyze(IReadOnlyList<SourceBone> bones,
		IEnumerable<(int Vertex, SourceVertexWeight Weight)> influences, Func<SourceBone, string?> candidateName,
		SourceGeometry? geometry = null)
	{
		var hits = new Dictionary<int, HashSet<int>>();
		foreach (var (vertex, weight) in influences)
		{
			if (!(weight.Weight > 0) || !float.IsFinite(weight.Weight) || (uint)weight.BoneIndex >= bones.Count) continue;
			if (!hits.TryGetValue(weight.BoneIndex, out var vertices))
				hits.Add(weight.BoneIndex, vertices = []);
			vertices.Add(vertex);
		}

		var candidates = bones.Select(bone => PartIndex(candidateName(bone))).ToArray();
		var children = bones.ToLookup(bone => bone.ParentIndex);
		// Some rigs place an empty Valve foot at the sole and a separately named
		// deform ankle above it. Resolve before aggregating weights into the calf.
		var inferred = new HashSet<int>();
		foreach (var side in Sides)
		{
			if (geometry is null) break;
			int foot = PartIndices[Prefix + side + "Foot"];
			var named = bones.Where(b => candidates[b.Index] == foot).ToArray();
			if (named.Length != 1 || hits.ContainsKey(named[0].Index)) continue;
			var reference = named[0];
			if (hits.Keys.Any(i => Ancestors(i).Contains(reference.Index))) continue;
			int parent = reference.ParentIndex;
			if ((uint)parent >= bones.Count || candidates[parent] != foot - 2) continue;
			var knee = bones[parent].WorldOrigin;
			var sole = reference.WorldOrigin;
			double length = knee.Z - sole.Z;
			if (!(length > JointEpsilon)) continue;
			var matches = children[parent].Where(b =>
			{
				if (candidates[b.Index] >= 0 || !hits.TryGetValue(b.Index, out var skin)) return false;
				var ankle = b.WorldOrigin;
				if (!(Math.Abs(ankle.Z - sole.Z) <= length * .4 &&
					Math.Abs(ankle.X - sole.X) <= length * .1 && Math.Abs(ankle.Y - sole.Y) <= length * .1)) return false;
				return skin.Any(i =>
				{
					var vertex = geometry.Vertices[i];
					return vertex.Position.Z <= ankle.Z && Vec3.Distance(vertex.Position, sole) <= length * .35 &&
						vertex.Influences().Any(w => w.BoneIndex == b.Index && w.Weight >= .5);
				});
			}).Take(2).ToArray();
			if (matches.Length != 1) continue;
			candidates[matches[0].Index] = foot;
			inferred.Add(matches[0].Index);
		}
		var groups = Enumerable.Range(0, Parts.Length).Select(_ => new List<Candidate>()).ToArray();
		foreach (var bone in bones)
		{
			int part = candidates[bone.Index];
			if (part < 0) continue;
			var weighted = new List<SourceRigBoneEvidence>();
			var vertices = new HashSet<int>(hits.GetValueOrDefault(bone.Index) ?? []);
			var visited = new HashSet<int> { bone.Index };
			var pending = new Stack<SourceBone>(children[bone.Index]);
			while (pending.TryPop(out var child))
			{
				var childPart = candidates[child.Index];
				// Layered spine aliases can still supply skin evidence for the primary spine.
				if (!visited.Add(child.Index) || (childPart >= 0 && (part != 1 || childPart != 1))) continue;
				if (hits.TryGetValue(child.Index, out var childVertices))
				{
					vertices.UnionWith(childVertices);
					weighted.Add(Describe(child, childVertices.Count));
				}
				foreach (var next in children[child.Index]) pending.Push(next);
			}
			groups[part].Add(new(bone, Describe(bone, hits.GetValueOrDefault(bone.Index)?.Count ?? 0), vertices.Count, [.. weighted]));
		}

		var chosen = groups.Select(group => group.OrderByDescending(c => c.WeightedVertices > 0)
			.ThenByDescending(c => PartIndex(c.Bone.Name) >= 0).FirstOrDefault()).ToArray();
		double? midline = chosen[0]?.Bone.WorldOrigin.X;
		var byIndex = groups.SelectMany(group => group).ToDictionary(candidate => candidate.Bone.Index);
		var alternatives = Parts.Select(_ => new HashSet<int>()).ToArray();
		SelectPair(first: 3, count: 4);
		SelectPair(first: 11, count: 3);

		var evidence = Parts.Select(_ => new List<string>()).ToArray();
		var reasons = Parts.Select(_ => new List<string>()).ToArray();
		for (var part = 0; part < Parts.Length; part++)
		{
			if (alternatives[part].Count > 1)
				reasons[part].Add("多条带权骨链同时满足左右位置、层级及骨长，候选为 " +
					string.Join("、", alternatives[part].Select(i => $"{byIndex[i].BoneEvidence.SourceName}[{i}]")));
			if (chosen[part] is not { } candidate)
			{
				reasons[part].Add($"缺少候选骨 {Prefix + Parts[part].Name}");
				continue;
			}
			if (inferred.Contains(candidate.Bone.Index))
				evidence[part].Add("按同侧小腿下的唯一踝部位置和足底蒙皮识别带权脚骨");
			Check(part, candidate.WeightedVertices > 0,
				$"骨及非必需子骨共 {candidate.WeightedVertices} 个带权顶点",
				$"候选骨「{candidate.BoneEvidence.SourceName}」及其非必需子骨没有顶点权重，未找到可通过验证的蒙皮链");
			if (part < 3)
			{
				Check(part, IsFinite(candidate.Bone.WorldOrigin), "绑定位置有效", "绑定位置包含非有限坐标");
				continue;
			}
			var side = Side(part);
			Check(part, OnSide(candidate, side), $"位于骨盆中线的{(side == 0 ? "左" : "右")}侧",
				midline is null ? "缺少骨盆，无法验证左右位置" : "绑定位置在骨盆中线或错误一侧");
			Check(part, Ancestors(candidate.Bone.Index).All(i => candidates[i] < 3 || Side(candidates[i]) == side),
				"祖先链无对侧必需骨", "祖先链经过对侧必需骨");
			if (part is not (3 or 4 or 11 or 12) && chosen[part - 2] is { } parent)
				Check(part, Previous(candidate.Bone.Index, part - 2) == parent.Bone.Index,
					$"位于{Parts[part - 2].Label}下游", $"父子顺序错误，应位于{Parts[part - 2].Label}下游");
		}

		foreach (var part in new[] { 7, 8, 13, 14 })
		{
			if (chosen[part - 2] is not { } start || chosen[part] is not { } joint || chosen[part + 2] is not { } end) continue;
			double angle = Angle(start, joint, end);
			Check(part, angle >= 90, $"绑定折角 {angle:F1}° ≥ 90°",
				double.IsFinite(angle) ? $"绑定折角 {angle:F1}° 小于 90°" : "绑定折角无法计算，关节重合或坐标无效");
		}
		foreach (var part in new[] { 3, 5, 7, 11, 13 })
		{
			if (chosen[part] is not { } l || chosen[part + 1] is not { } r ||
				chosen[part + 2] is not { } lEnd || chosen[part + 3] is not { } rEnd) continue;
			double difference = LengthDifference(l, lEnd, r, rEnd);
			foreach (var index in new[] { part, part + 1 })
				Check(index, difference <= MaxLengthDifference, $"左右对应骨长差 {difference:P1} ≤ 15%",
					double.IsFinite(difference) ? $"左右对应骨长差 {difference:P1} 超过 15%" : "对应骨长无法比较，关节重合或坐标无效");
		}

		return new(Parts.Select((part, i) => new SourceRigPartRecognition(part.Name, part.Label, Prefix + part.Name,
			chosen[i]?.BoneEvidence, chosen[i]?.WeightedVertices ?? 0, chosen[i]?.WeightedChildren ?? [],
			evidence[i], reasons[i]) { CompetingBones = alternatives[i].Count > 1 ? alternatives[i].Order().ToArray() : [] }).ToArray());

		void Check(int part, bool passed, string basis, string reason) =>
			(passed ? evidence[part] : reasons[part]).Add(passed ? basis : reason);

		bool OnSide(Candidate candidate, int side) => midline is { } x && IsFinite(candidate.Bone.WorldOrigin) &&
			(candidate.Bone.WorldOrigin.X - x) * (side == 0 ? 1 : -1) > JointEpsilon;

		IEnumerable<int> Ancestors(int index)
		{
			var seen = new HashSet<int> { index };
			for (int parent = bones[index].ParentIndex; (uint)parent < bones.Count && seen.Add(parent); parent = bones[parent].ParentIndex)
				yield return parent;
		}

		int Previous(int index, int expected)
		{
			foreach (var ancestor in Ancestors(index))
			{
				if (candidates[ancestor] == expected) return ancestor;
				if (candidates[ancestor] >= 0) break;
			}
			return -1;
		}

		void SelectPair(int first, int count)
		{
			var left = Chains(first, count);
			var right = Chains(first + 1, count);
			var leftValid = left.Where(chain => Valid(chain, 0)).ToArray();
			var rightValid = right.Where(chain => Valid(chain, 1)).ToArray();
			bool found = false;
			foreach (var l in leftValid)
			foreach (var r in rightValid)
			{
				if (!Enumerable.Range(0, count - 1).All(i =>
					LengthDifference(l[i], l[i + 1], r[i], r[i + 1]) <= MaxLengthDifference)) continue;
				if (!found)
				{
					Use(l, first);
					Use(r, first + 1);
					found = true;
				}
				for (int i = 0; i < count; i++)
				{
					alternatives[first + i * 2].Add(l[i].Bone.Index);
					alternatives[first + i * 2 + 1].Add(r[i].Bone.Index);
				}
			}
			if (found) return;
			Use(leftValid.FirstOrDefault() ?? left.FirstOrDefault(), first);
			Use(rightValid.FirstOrDefault() ?? right.FirstOrDefault(), first + 1);
		}

		Candidate[][] Chains(int first, int count)
		{
			var result = new List<Candidate[]>();
			foreach (var end in groups[first + (count - 1) * 2])
			{
				var chain = new Candidate[count];
				chain[^1] = end;
				for (int i = count - 2; i >= 0; i--)
				{
					int parent = Previous(chain[i + 1].Bone.Index, first + i * 2);
					if (parent < 0) break;
					chain[i] = byIndex[parent];
				}
				if (chain[0] is not null) result.Add(chain);
			}
			return result.OrderByDescending(chain => chain.Count(c => c.WeightedVertices > 0)).ToArray();
		}

		bool Valid(Candidate[] chain, int side) => chain.All(c => c.WeightedVertices > 0 && OnSide(c, side) &&
			Ancestors(c.Bone.Index).All(i => candidates[i] < 3 || Side(candidates[i]) == side)) &&
			Angle(chain[^3], chain[^2], chain[^1]) >= 90;

		void Use(Candidate[]? chain, int first)
		{
			if (chain is null) return;
			for (var i = 0; i < chain.Length; i++) chosen[first + i * 2] = chain[i];
		}
	}

	/// <summary>Give each selected bone its canonical name without changing indices or weights.</summary>
	public static SourceModelDocument ApplySelection(SourceModelDocument model, SourceRigReport report) =>
		model with { Bones = ApplySelection(model.Bones, report) };

	internal static SourceBone[] ApplySelection(IReadOnlyList<SourceBone> bones, SourceRigReport report)
	{
		var selected = report.Parts.Where(part => part.SelectedBone is not null)
			.ToDictionary(part => part.SelectedBone!.Index, part => part.ValveName);
		return bones.Select(bone =>
		{
			if (selected.TryGetValue(bone.Index, out var name))
				return name == bone.Name ? bone : bone with { Name = name, OriginalName = bone.OriginalName ?? bone.Name };
			if (PartIndex(bone.Name) < 0) return bone;
			var original = bone.OriginalName ?? bone.Name;
			return bone with { Name = PartIndex(original) < 0 ? original : $"source_extra_{bone.Index}", OriginalName = original };
		}).ToArray();
	}

	private sealed record Candidate(SourceBone Bone, SourceRigBoneEvidence BoneEvidence, int WeightedVertices,
		SourceRigBoneEvidence[] WeightedChildren);

	internal static bool IsRequiredRole(string? name) => PartIndex(name) >= 0;

	// Parent-first import order. A wearable may contain its own humanoid hierarchy.
	// Only demote a conflicting alias when there is a matching clean candidate
	// under the main pelvis. Independent rigs remain subject to ambiguity checks.
	internal static bool[] AccessoryAliases(IReadOnlyList<(int Parent, string? Role)> nodes)
	{
		var nested = new bool[nodes.Count];
		var pelvis = new bool[nodes.Count];
		var branch = new int[nodes.Count];
		var clean = new HashSet<string>(StringComparer.Ordinal);
		for (int i = 0; i < nodes.Count; i++)
		{
			var (parent, role) = nodes[i];
			int part = PartIndex(role);
			int ancestor = parent < 0 ? -1 : branch[parent];
			// The head and paired limbs are separate branches. Never restart an
			// arm, leg or torso farther down a different limb (even via helpers).
			nested[i] = parent >= 0 && (nested[parent] ||
				(ancestor >= 2 && part >= 0 && !Continues(ancestor, part)));
			branch[i] = part >= 2 ? part : ancestor;
			pelvis[i] = part == 0 || (parent >= 0 && pelvis[parent]);
			if (pelvis[i] && !nested[i] && role != null) clean.Add(role);
		}
		for (int i = 0; i < nodes.Count; i++)
			nested[i] &= nodes[i].Role is { } role && clean.Contains(role);
		return nested;

		static bool Continues(int previous, int next) => previous == next ||
			(previous >= 3 && next > previous && Side(previous) == Side(next) &&
			 (previous < 11) == (next < 11));
	}

	// A helper may own all skin weights. Resolve aliases before choosing orientation,
	// without removing nodes or moving any weights. Parent indices precede children.
	internal static HashSet<int> DuplicateAliases(IReadOnlyList<(int Parent, string? Role, bool Weighted)> nodes)
	{
		var live = nodes.Select(node => node.Weighted).ToArray();
		for (int i = nodes.Count - 1; i >= 0; i--)
			if (nodes[i].Parent >= 0 && live[i]) live[nodes[i].Parent] = true;

		var roles = Enumerable.Range(0, nodes.Count)
			.Where(i => nodes[i].Role?.StartsWith(Prefix, StringComparison.Ordinal) == true)
			.ToLookup(i => nodes[i].Role![Prefix.Length..], StringComparer.Ordinal);
		var excluded = new HashSet<int>();
		var heads = roles["Head1"].Where(i => live[i]).ToArray();
		var trunk = heads.Length == 1 ? Parents(heads[0]).ToHashSet() : [];
		foreach (var group in roles)
		{
			if (group.Count() < 2) continue;
			var name = group.Key;
			var candidates = group.Where(i => live[i]).ToArray();
			if (candidates.Length == 0) candidates = group.ToArray();
			if (name is "Pelvis" or "Spine" or "Spine1" or "Spine2" or "Spine4" or "Neck1")
			{
				var connected = group.Where(trunk.Contains).ToArray();
				if (connected.Length != 0) candidates = connected;
			}
			else if (name.StartsWith("L_", StringComparison.Ordinal) || name.StartsWith("R_", StringComparison.Ordinal))
			{
				var driver = name[2..] switch
				{
					"Toe0" => "Foot",
					var part when part.StartsWith("Finger", StringComparison.Ordinal) => "Hand",
					_ => null
				};
				if (driver != null)
				{
					var anchors = roles[name[..2] + driver].Where(i => live[i]).ToHashSet();
					var connected = group.Where(i => Parents(i).Any(anchors.Contains)).ToArray();
					if (connected.Length != 0)
					{
						var weighted = connected.Where(i => live[i]).ToArray();
						candidates = weighted.Length != 0 ? weighted : connected;
					}
				}
			}
			// The public paired-limb solver compares complete chains, not individual joints.
			if (candidates.Length > 1 && (name is "Pelvis" or "Spine" or "Head1" ||
				name is "Neck1" or "Spine1" or "Spine2" or "Spine4" ||
				name.Contains("_Finger", StringComparison.Ordinal) || name.EndsWith("_Toe0", StringComparison.Ordinal)))
				throw new InvalidDataException($"骨架识别把握不足。{name} 存在多条候选骨链，无法唯一确定关节：{string.Join("、", candidates)}。");
			excluded.UnionWith(group.Except(candidates));
		}
		return excluded;

		IEnumerable<int> Parents(int index)
		{
			for (int i = nodes[index].Parent; i >= 0; i = nodes[i].Parent) yield return i;
		}
	}

	private static int PartIndex(string? name) => name is null ? -1 : PartIndices.GetValueOrDefault(name, -1);
	private static int Side(int part) => (part - 3) % 2;
	private static bool IsFinite(Vec3 p) => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z);
	private static SourceRigBoneEvidence Describe(SourceBone bone, int count) =>
		new(bone.Index, bone.OriginalName ?? bone.DisplayName, bone.DisplayName, count);

	private static double Angle(Candidate start, Candidate joint, Candidate end)
	{
		var a = start.Bone.WorldOrigin - joint.Bone.WorldOrigin;
		var b = end.Bone.WorldOrigin - joint.Bone.WorldOrigin;
		if (a.Length <= JointEpsilon || b.Length <= JointEpsilon) return double.NaN;
		return Math.Acos(Math.Clamp(Vec3.Dot(a, b) / (a.Length * b.Length), -1, 1)) * (180 / Math.PI);
	}

	private static double LengthDifference(Candidate left, Candidate leftEnd, Candidate right, Candidate rightEnd)
	{
		double l = Vec3.Distance(left.Bone.WorldOrigin, leftEnd.Bone.WorldOrigin);
		double r = Vec3.Distance(right.Bone.WorldOrigin, rightEnd.Bone.WorldOrigin);
		return Math.Min(l, r) <= JointEpsilon ? double.NaN : Math.Abs(l - r) / Math.Max(l, r);
	}
}
