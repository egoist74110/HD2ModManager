using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal enum IasBoneBudgetOverflow { Unit, SharedBody }
internal sealed record IasBoneBudgetPart(IReadOnlyList<int> Vertices, bool IsHead, int DonorOnlyBones = 0);

internal static class IasSourceBoneBudget
{
	private const int SlotLimit = 256;

	internal static RetargetResult Fit(RetargetResult retarget, SourceGeometry geometry,
		IReadOnlyList<IasBoneBudgetPart> parts, int nativeCount, bool withPhysics, CancellationToken ct)
	{
		var extras = retarget.ExtraBones;
		if (extras.Count == 0)
			return retarget;
		if (nativeCount > SlotLimit)
			throw new InvalidDataException($"IAS 的原生骨架已有 {nativeCount} 骨，无法通过合并附属骨降到 256 骨。");

		// ExtraBoneSubset selects the same ancestry closure when the mesh is written.
		var parents = extras.Select(extra => extra.ParentIndex - nativeCount).ToArray();
		var roots = RootIndices(parents);
		var direct = new List<HashSet<int>>(parts.Count);
		var tipSeeds = new[] { new HashSet<int>(), new HashSet<int>() };
		foreach (var part in parts)
		{
			var weighted = new HashSet<int>();
			foreach (int vertex in part.Vertices)
			{
				foreach (var weight in geometry.Vertices[vertex].Influences())
				{
					if (!retarget.JiggleWeightTargets.TryGetValue(weight.BoneIndex, out int target) || target < nativeCount)
						continue;
					weighted.Add(target - nativeCount);
					if (withPhysics && weight.Weight > 1e-4)
						tipSeeds[part.IsHead ? 1 : 0].Add(target - nativeCount);
				}
			}
			direct.Add(weighted);
		}
		var used = new HashSet<int>();
		var kept = Enumerable.Repeat(true, extras.Count).ToArray();
		foreach (var unit in direct)
			used.UnionWith(FindUsed(unit));
		var families = used.ToLookup(i => roots[i]);
		for (int i = 0; i < kept.Length; i++)
			kept[i] = used.Contains(i);

		var totalChildren = new int[extras.Count];
		foreach (int i in used)
			if (parents[i] >= 0)
				totalChildren[parents[i]]++;

		var skinMass = new double[extras.Count];
		foreach (var vertex in geometry.Vertices)
			foreach (var weight in vertex.Influences())
				if (retarget.JiggleWeightTargets.TryGetValue(weight.BoneIndex, out int target) && target >= nativeCount)
					skinMass[target - nativeCount] += weight.Weight;

		for (int part = 0; part < parts.Count; part++)
		{
			ct.ThrowIfCancellationRequested();
			int extraSlots = SlotLimit - nativeCount - parts[part].DonorOnlyBones;
			if (extraSlots < 0)
				throw new InvalidDataException("IAS 部件的原生骨架与原版附挂骨已超过 256 骨。");
			var active = FindUsed(direct[part]);
			if (withPhysics)
			{
				// A chain used by two parts has to be complete in both Units.
				var requested = active.Select(i => roots[i]).Distinct().ToArray();
				foreach (int root in requested)
					active.UnionWith(families[root].Where(i => kept[i]));
			}
			if (ProfileSlots(active) <= extraSlots)
				continue;

			var leaves = new PriorityQueue<int, (double SkinMass, int Order)>();
			foreach (int i in active)
				if (totalChildren[i] == 0)
					leaves.Enqueue(i, (skinMass[i], i));
			while (ProfileSlots(active) > extraSlots)
			{
				if (!leaves.TryDequeue(out int leaf, out _))
					throw new InvalidDataException("IAS 骨骼超过 256，现有附属骨的父链在各部件间共用，无法继续合并末端。");
				active.Remove(leaf);
				kept[leaf] = false;
				int parent = parents[leaf];
				if (parent < 0)
					continue;
				skinMass[parent] += skinMass[leaf];
				if (--totalChildren[parent] == 0)
					leaves.Enqueue(parent, (skinMass[parent], parent));
			}
		}

		if (kept.All(keep => keep))
			return retarget;
		var remap = new int[extras.Count];
		var fitted = new List<RetargetExtraBone>();
		for (int i = 0; i < extras.Count; i++)
		{
			int parent = parents[i] < 0 ? extras[i].ParentIndex : remap[parents[i]];
			remap[i] = kept[i] ? nativeCount + fitted.Count : parent;
			if (kept[i])
				fitted.Add(extras[i] with { ParentIndex = parent });
		}
		return retarget with
		{
			ExtraBones = fitted,
			JiggleWeightTargets = retarget.JiggleWeightTargets.ToDictionary(kv => kv.Key,
				kv => kv.Value < nativeCount ? kv.Value : remap[kv.Value - nativeCount]),
		};

		int ProfileSlots(HashSet<int> active)
		{
			if (!withPhysics)
				return active.Count;

			// Endpoints are authored for the body and head separately. A shared
			// family can require an endpoint on what's an interior bone elsewhere.
			var tips = new HashSet<int>();
			foreach (var seeds in tipSeeds)
			{
				var chainNodes = FindUsed(seeds);
				var interior = chainNodes.Select(i => parents[i]).ToHashSet();
				tips.UnionWith(chainNodes.Where(i => !interior.Contains(i) && active.Contains(i)));
			}
			return active.Count + tips.Count;
		}

		HashSet<int> FindUsed(IEnumerable<int> weighted)
		{
			var active = new HashSet<int>();
			foreach (int node in weighted)
				for (int i = node; i >= 0; i = parents[i])
					if (kept[i] && !active.Add(i))
						break;
			return active;
		}
	}

	internal static IReadOnlyDictionary<uint, uint[]> CompleteFamilies(IReadOnlyList<RetargetExtraBone> extras, int nativeCount)
	{
		var roots = RootIndices(extras.Select(extra => extra.ParentIndex - nativeCount).ToArray());
		var result = new Dictionary<uint, uint[]>(extras.Count);
		foreach (var family in Enumerable.Range(0, extras.Count).GroupBy(i => roots[i]))
		{
			var hashes = family.Select(i => extras[i].NameHash).ToArray();
			foreach (uint hash in hashes)
				result.Add(hash, hashes);
		}
		return result;
	}

	private static int[] RootIndices(IReadOnlyList<int> parents)
	{
		var roots = new int[parents.Count];
		for (int i = 0; i < roots.Length; i++)
			roots[i] = parents[i] < 0 ? i : roots[parents[i]];
		return roots;
	}
}
