using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static class PmxAccessoryRegions
{
	// Group only inferred, detached decorations. A few neck or clavicle weights
	// shouldn't leave a fragment behind when the player switches a necklace off.
	internal static void Refine(SourceGeometry geometry, IReadOnlyList<SourceVisibilityOption> options, BodyRegion[] regions)
	{
		var accessories = options.Where(o => o.InferredPart && o.ExclusiveGroup is null)
			.SelectMany(o => o.Materials).ToHashSet();
		if (accessories.Count == 0) return;
		var vertices = new Dictionary<int, HashSet<int>>();
		var fixedVertices = new HashSet<int>();
		foreach (var t in geometry.Triangles)
		{
			var members = fixedVertices;
			if (accessories.Contains(t.MaterialIndex))
			{
				if (!vertices.TryGetValue(t.MaterialIndex, out members))
					vertices.Add(t.MaterialIndex, members = []);
			}
			members.Add(t.A);
			members.Add(t.B);
			members.Add(t.C);
		}
		foreach (var indices in vertices.Values)
		{
			if (indices.Overlaps(fixedVertices)) continue;
			var votes = indices.GroupBy(i => regions[i]).OrderByDescending(g => g.Count()).ToArray();
			if (votes.Length < 2) continue;
			var slots = votes.Select(g => g.Key).ToHashSet();
			bool arms = slots.Contains(BodyRegion.LeftArm) && slots.Contains(BodyRegion.RightArm);
			bool legs = slots.Contains(BodyRegion.LeftLeg) && slots.Contains(BodyRegion.RightLeg);
			// A central piece can be weighted to both clavicles or both thighs.
			// Never move a pair of sleeves or stockings onto just one limb.
			if (arms && votes[0].Key != BodyRegion.Chest || legs && votes[0].Key != BodyRegion.Hips) continue;
			if (votes[0].Count() * 2 <= indices.Count && (!(arms || legs) || votes[0].Count() == votes[1].Count())) continue;
			foreach (var index in indices) regions[index] = votes[0].Key;
		}
	}
}
