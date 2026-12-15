using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>Recover a weighted static base and subdivide sparse Source swings before retargeting.</summary>
internal static class SourceStrandRefinement
{
	internal static RetargetInputs Apply(RetargetInputs input, HashSet<int> refined, CancellationToken ct,
		ISet<int>? slender = null)
	{
		var source = input.Model.Bones;
		var heads = source.Where(b => string.Equals(b.Name, "ValveBiped.Bip01_Head1", StringComparison.OrdinalIgnoreCase)).ToArray();
		var hips = source.Where(b => string.Equals(b.Name, "ValveBiped.Bip01_Pelvis", StringComparison.OrdinalIgnoreCase)).ToArray();
		if (heads.Length != 1 || hips.Length != 1) return input;
		var head = heads[0];
		double trunk = (head.WorldBind.Origin - hips[0].WorldBind.Origin).Length;
		if (!double.IsFinite(trunk) || trunk < 1e-4) return input;
		// Do not change an explicitly locked axis, a translating base or a rigid rod.
		static bool CanSplit(SourceBone b) => b.Jiggle is
			{ IsFlexible: true, IsRigid: false, HasBaseSpring: false, HasAngleConstraint: true, AngleLimit: > 0 } p &&
			(!p.HasYawConstraint || p.MinYaw < p.MaxYaw && p.MinYaw <= 0 && p.MaxYaw >= 0) &&
			(!p.HasPitchConstraint || p.MinPitch < p.MaxPitch && p.MinPitch <= 0 && p.MaxPitch >= 0);
		var children = source.ToLookup(b => b.ParentIndex);
		var bones = source.ToList();
		var vertices = input.Geometry.Vertices;
		var used = new Dictionary<int, List<int>>();
		for (int i = 0; i < vertices.Count; i++)
		{
			if (i % 4096 == 0) ct.ThrowIfCancellationRequested();
			foreach (var w in vertices[i].Influences())
			{
				if (!used.TryGetValue(w.BoneIndex, out var list)) used[w.BoneIndex] = list = [];
				list.Add(i);
			}
		}
		SourceVertex[]? output = null;
		ILookup<int, int>? islands = null;
		foreach (var first in source.Where(b => b.Jiggle is { IsFlexible: true }))
		{
			ct.ThrowIfCancellationRequested();
			if ((uint)first.ParentIndex >= source.Count) continue;
			var parent = source[first.ParentIndex];
			if (parent.Jiggle != null) continue;
			var ancestor = parent;
			for (int depth = 0; depth < 4 && ancestor != head && (uint)ancestor.ParentIndex < source.Count; depth++)
				ancestor = source[ancestor.ParentIndex];
			if (ancestor != head) continue;

			var chain = new List<SourceBone> { first };
			while (children[chain[^1].Index].ToArray() is [var child] && child.Jiggle is { IsFlexible: true })
				chain.Add(child);
			if (chain.Count < 3 || children[chain[^1].Index].Any() ||
				chain.Any(b => !CanSplit(b) || !used.ContainsKey(b.Index))) continue;
			Vec3 Pos(SourceBone b) => b.WorldBind.Origin;
			var edges = chain.Zip(chain.Skip(1), (a,b) => Pos(b) - Pos(a)).ToArray();
			// A single row of bones can drive a whole hood or a wide curtain of
			// hair. Check the actual skin, not just the line through the pivots.
			if (!IsSlender(chain, vertices, used, ct)) continue;
			if (parent == head) slender?.Add(first.Index);
			bool compact = false, extend = false;
			if (parent == head && edges.All(e => e.Length > .01 * trunk && e.Length < .72 * trunk) &&
				edges.Zip(edges.Skip(1), (a,b) => Vec3.Dot(a.Normalized(), b.Normalized())).All(dot => dot > .5) &&
				input.Geometry.Triangles.Count > 0)
			{
				islands ??= StrandAttachment.Index(input.Geometry, ct);
				if (StrandAttachment.TryRecover(islands, vertices, head, chain, bones.Count, ct, out var root, out var skin))
				{
					output ??= vertices.ToArray();
					foreach (var (index, vertex) in skin) output[index] = vertex;
					bones.Add(root);
					bones[first.Index] = chain[0] = first with { ParentIndex = root.Index };
					used.Add(root.Index, skin.Keys.ToList());
					chain.Insert(0, root);
				}
				// Some compact strips still have a half-link of weighted skin beyond
				// the final pivot. Measure its extent in the last edge's own frame.
				// For a restored proximal link the opposite pattern (a terminal
				// pivot already at the end of the skin) supports interpolation only.
				var end = chain[^1];
				var axis = edges[^1];
				var coverage = used[end.Index].Where(i => vertices[i].Influences()
					.Any(w => w.BoneIndex == end.Index && w.Weight >= .5f))
					.Select(i => Vec3.Dot(vertices[i].Position - Pos(end), axis) / Vec3.Dot(axis, axis))
					.Where(double.IsFinite).Order().ToArray();
				var drop = Pos(chain[0]).Z - Pos(end).Z;
				if (coverage.Length < 16 || drop < .6 * trunk ||
					edges.Any(e => e.Length < .25 * trunk || e.Z >= 0) ||
					edges.Max(e => e.Length) > 2 * edges.Min(e => e.Length)) continue;
				double middle = coverage[coverage.Length / 2], upper = coverage[coverage.Length * 9 / 10];
				var recovered = chain[0].Index >= source.Count;
				// A terminal clump after two spans alone is insufficient evidence
				// of a regular alternating simplification of the whole chain.
				extend = !recovered && edges.Length >= 3 && middle >= .65 && upper is >= .9 and <= 1.5;
				if (!extend && !(recovered && middle >= 0 && upper is > .1 and < .5)) continue;
				compact = true;
			}
			if (!compact && (edges.Any(e => !double.IsFinite(e.Length) || e.Length < .72 * trunk || e.Length > 1.4 * trunk) ||
				edges.Zip(edges.Skip(1), (a,b) => Vec3.Dot(a.Normalized(), b.Normalized())).Any(dot => dot < .7))) continue;

			// A static, weighted stem below the head is common in compressed
			// chains. Never promote the head itself or a shared branch point.
			if (parent != head && children[parent.Index].Count() == 1 && used.ContainsKey(parent.Index) &&
				(Pos(first) - Pos(parent)).Length > .45 * trunk &&
				(Pos(first) - Pos(parent)).Length < 1.5 * trunk &&
				Vec3.Dot((Pos(first) - Pos(parent)).Normalized(), edges[0].Normalized()) > .6)
				chain.Insert(0, parent with { Jiggle = first.Jiggle });

			var original = chain.Select(b => b.Index).ToHashSet();
			var indices = original.SelectMany(id => used[id]).Distinct().ToArray();
			// Vertices shared by independent strands retain their authored blend.
			var nodes = new List<SourceBone> { chain[0] };
			var added = new List<SourceBone>();
			for (int i = 1; i < chain.Count; i++)
			{
				var a = chain[i-1];
				var b = chain[i];
				var edge = Pos(b) - Pos(a);
				var distance = edge.Length;
				var fraction = compact ? .5 : Math.Clamp(1 - .5 * trunk / distance, .3, .5);
				var offset = edge * fraction;
				if (i == 1 && parent.Index == a.Index && edge.Z < -.4 * trunk)
				{
					// The stem curves out from the scalp before hanging down. Sample
					// its own weighted cross-section one half-link above the next pivot.
					var z = Pos(b).Z + .48 * trunk;
					// Sample just below the bend to avoid the scalp attachment fan.
					var section = indices.Where(index => Math.Abs(vertices[index].Position.Z - (z - .04 * trunk)) < trunk * .025 &&
						vertices[index].Influences().Where(w => original.Contains(w.BoneIndex)).Sum(w => w.Weight) > .5)
						.Select(index => vertices[index].Position).ToArray();
					if (section.Length >= 8 && z < Pos(a).Z - trunk * .05)
					{
						var center = new Vec3(section.Select(p => p.X).Order().ElementAt(section.Length / 2),
							section.Select(p => p.Y).Order().ElementAt(section.Length / 2), z);
						var bend = center - Pos(a);
						if (bend.Length < .65 * distance && Vec3.Dot(bend.Normalized(), edge.Normalized()) > .6)
							offset = bend;
					}
				}
				var bind = RetargetMath.Trans(offset) * a.WorldBind;
				var mid = new SourceBone(bones.Count + added.Count, null, a.Index, bind.Inverse(), bind, a.Jiggle, a.Namespace);
				added.Add(mid);
				nodes.Add(mid);
				nodes.Add(b with { ParentIndex = mid.Index });
			}
			if (extend)
			{
				var end = nodes[^1];
				var bind = RetargetMath.Trans(edges[^1] * .5) * end.WorldBind;
				var tail = new SourceBone(bones.Count + added.Count, null, end.Index, bind.Inverse(), bind, end.Jiggle, end.Namespace);
				added.Add(tail);
				nodes.Add(tail);
			}

			// Bone weights are centred on the moving segment, not its pivot.
			// Project only the original strand mass. Other skin channels are immutable.
			var centers = nodes.Select((b,i) => i+1 < nodes.Count ? (Pos(b) + Pos(nodes[i+1])) * .5 :
				Pos(b) + (Pos(b) - Pos(nodes[i-1])) * .5).ToArray();
			var replacements = new Dictionary<int, SourceVertex>();
			var support = new int[nodes.Count];
			foreach (int index in indices)
			{
				ct.ThrowIfCancellationRequested();
				var v = (output ?? vertices)[index];
				var weights = v.Influences().ToArray();
				var other = weights.Where(w => !original.Contains(w.BoneIndex)).ToList();
				if (other.Count > 1 || other.Any(w => w.BoneIndex != head.Index && w.BoneIndex != chain[0].ParentIndex)) continue;
				var mass = weights.Where(w => original.Contains(w.BoneIndex)).Sum(w => w.Weight);
				var best = double.PositiveInfinity;
				int start = 0;
				float t = 0;
				for (int j = 0; j + 1 < centers.Length; j++)
				{
					var axis = centers[j+1] - centers[j];
					var delta = v.Position - centers[j];
					var u = Math.Clamp(Vec3.Dot(delta, axis) / Vec3.Dot(axis, axis), 0, 1);
					var error = (delta - axis * u).Length;
					if (error < best) (best, start, t) = (error, j, (float)u);
				}
				if (!double.IsFinite(best) || best > trunk * .65) continue;
				void Add(int j, float weight)
				{
					if (weight <= 0) return;
					other.Add(new(nodes[j].Index, weight));
					if (weight >= .1f) support[j]++;
				}
				Add(start, mass * (1 - t));
				Add(start+1, mass * t);
				replacements[index] = v with { Weight0 = other[0], Weight1 = other.ElementAtOrDefault(1), Weight2 = other.ElementAtOrDefault(2) };
			}
			if (support.Any(n => n < 3) || replacements.Count < indices.Length * .9) continue;
			output ??= vertices.ToArray();
			foreach (var (i,v) in replacements) output[i] = v;
			bones.AddRange(added);
			foreach (var b in nodes)
			{
				bones[b.Index] = b;
				refined.Add(b.Index);
			}
		}
		return output is null ? input : input with
		{
			Model = input.Model with { Bones = bones },
			Geometry = input.Geometry with { Vertices = output }
		};
	}

	private static bool IsSlender(IReadOnlyList<SourceBone> chain, IReadOnlyList<SourceVertex> vertices,
		Dictionary<int, List<int>> used, CancellationToken ct)
	{
		var chord = chain[^1].WorldBind.Origin - chain[0].WorldBind.Origin;
		if (!(chord.Length > 1e-6)) return false;
		var axis = chord.Normalized();
		var ids = chain.Select(b => b.Index).ToHashSet();
		var center = Vec3.Zero;
		double mass = 0, axial = 0, total = 0;
		int count = 0;
		foreach (var index in ids.SelectMany(id => used[id]).Distinct())
		{
			if (count % 1024 == 0) ct.ThrowIfCancellationRequested();
			var v = vertices[index];
			var w = v.Influences().Where(x => ids.Contains(x.BoneIndex)).Sum(x => x.Weight);
			if (w < .1) continue;
			var delta = v.Position - center;
			var scale = mass * w / (mass + w);
			mass += w;
			center += delta * (w / mass);
			double span = Vec3.Dot(delta, axis);
			axial += scale * span * span;
			total += scale * Vec3.Dot(delta, delta);
			count++;
		}
		// The RMS spread along the strand must be at least twice its
		// transverse spread. Ratios are independent of source units.
		return count >= 16 && double.IsFinite(total) && axial > 0 && total - axial < .25 * axial;
	}
}
