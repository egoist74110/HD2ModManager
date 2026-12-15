using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>Infer a missing proximal segment from isolated, anchor-weighted mesh islands.</summary>
internal static class StrandAttachment
{
	internal static ILookup<int, int> Index(SourceGeometry geometry, CancellationToken ct)
	{
		var parent = Enumerable.Range(0, geometry.Vertices.Count).ToArray();
		int Find(int i)
		{
			while (i != parent[i])
			{
				parent[i] = parent[parent[i]];
				i = parent[i];
			}
			return i;
		}
		foreach (var t in geometry.Triangles)
		{
			ct.ThrowIfCancellationRequested();
			parent[Find(t.A)] = Find(t.B);
			parent[Find(t.C)] = Find(t.B);
		}
		return Enumerable.Range(0, parent.Length).ToLookup(Find);
	}

	internal static bool TryRecover(ILookup<int, int> islands, IReadOnlyList<SourceVertex> vertices,
		SourceBone anchor, IReadOnlyList<SourceBone> chain, int index, CancellationToken ct,
		out SourceBone root, out Dictionary<int, SourceVertex> skin)
	{
		root = null!;
		skin = [];
		var first = chain[0];
		var origin = first.WorldBind.Origin;
		var axis = origin - chain[1].WorldBind.Origin;
		double length = axis.Length;
		if (!(length > 1e-6)) return false;
		var ids = chain.Select(b => b.Index).ToHashSet();
		var selected = new List<int>();
		var upstream = new List<(Vec3 Point, double Distance)>();
		foreach (var island in islands)
		{
			ct.ThrowIfCancellationRequested();
			bool shared = false, driven = false, attached = false;
			foreach (int i in island)
			{
				foreach (var w in vertices[i].Influences())
				{
					attached |= w.BoneIndex == anchor.Index;
					driven |= w.BoneIndex == first.Index;
					shared |= w.BoneIndex != anchor.Index && !ids.Contains(w.BoneIndex);
				}
				if (shared) break;
			}
			if (shared || !driven || !attached) continue;
			foreach (int i in island)
			{
				selected.Add(i);
				var v = vertices[i];
				double d = Vec3.Dot(v.Position - origin, axis) / (length * length);
				if (d > .25 && v.Influences().Any(w => w.BoneIndex == anchor.Index && w.Weight > .999f))
					upstream.Add((v.Position, d));
			}
		}
		// Reject ordinary attachment seams and broad scalp regions. The far
		// cross-section must lie within roughly one missing edge of the pivot.
		if (upstream.Count < 16 || upstream.Count < .15 * selected.Count) return false;
		upstream.Sort((a,b) => a.Distance.CompareTo(b.Distance));
		var extent = upstream[upstream.Count * 9 / 10].Distance;
		if (extent is < .5 or > 1.4) return false;
		var end = upstream.Where(p => p.Distance >= extent).Select(p => p.Point).ToArray();
		var center = end.Aggregate(Vec3.Zero, (s,p) => s+p) * (1d / end.Length);
		var offset = center - origin;
		if (offset.Length > 1.5 * length || end.Any(p => (p-center).Length > length * .6)) return false;
		var bind = RetargetMath.Trans(offset) * first.WorldBind;
		root = new SourceBone(index, null, anchor.Index, bind.Inverse(), bind, first.Jiggle, first.Namespace);
		foreach (int i in selected)
		{
			var v = vertices[i];
			var weights = v.Influences().ToList();
			int slot = weights.FindIndex(w => w.BoneIndex == anchor.Index);
			if (slot < 0 || weights.Count >= SourceVertex.MaxInfluences) continue;
			double t = Vec3.Dot(v.Position - origin, offset) / Vec3.Dot(offset, offset);
			if (t < -.75 || t > 1.5) continue;
			// Only split the anchor channel. Existing moving weights are immutable.
			var fraction = Math.Clamp(.6 - .25 * Math.Max(t, 0), 0, .6);
			var w = weights[slot];
			float transfer = w.Weight * (float)fraction;
			weights[slot] = w with { Weight = w.Weight - transfer };
			weights.Add(new(index, transfer));
			skin[i] = v with { Weight0 = weights[0], Weight1 = weights[1], Weight2 = weights.ElementAtOrDefault(2) };
		}
		return skin.Count >= 16;
	}
}
