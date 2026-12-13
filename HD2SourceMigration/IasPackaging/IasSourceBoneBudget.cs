using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed class IasUnitRigBudgetException(string message, bool runtimeOverflow = false) : InvalidOperationException(message)
{
	internal bool RuntimeOverflow { get; } = runtimeOverflow;
}

internal enum IasBudgetPass { Original, Runtime, Conservative }

internal sealed record IasBoneBudgetPart(IReadOnlyList<int> Vertices, bool IsHead, int DonorOnlyBones = 0,
	int? RuntimeNativeBones = null)
{
	internal int ExtraCapacity(int nativeCount) => Math.Min(
		IasRigLimits.PaletteSlots - nativeCount - DonorOnlyBones,
		IasRigLimits.RuntimeBones - (RuntimeNativeBones ?? (nativeCount + DonorOnlyBones)));
}

internal static class IasSourceBoneBudget
{
	internal const int SlotLimit = IasRigLimits.RuntimeBones;

	internal static RetargetResult Fit(RetargetResult retarget, SourceGeometry geometry,
		IReadOnlyList<IasBoneBudgetPart> parts, int nativeCount, bool withPhysics, CancellationToken ct,
		int? sharedNativeCount = null, bool preservePhysicsBranches = false)
	{
		var extras = retarget.ExtraBones;
		if (extras.Count == 0)
			return retarget;
		if (nativeCount > IasRigLimits.PaletteSlots)
			throw new InvalidDataException($"IAS 的原生骨架已有 {nativeCount} 个节点，超过骨骼表容量。");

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

		var branchStarts = new HashSet<int>();
		if (withPhysics && preservePhysicsBranches)
		{
			foreach (var seeds in tipSeeds)
			{
				var active = FindUsed(seeds);
				var children = active.ToLookup(i => parents[i]);
				// Retaining each active branch start prevents a sibling chain from
				// becoming the main continuation when shortening its neighbors.
				branchStarts.UnionWith(active.Where(i => parents[i] < 0 || children[parents[i]].Count() > 1));
			}
		}

		var totalChildren = new int[extras.Count];
		foreach (int i in used)
			if (parents[i] >= 0)
				totalChildren[parents[i]]++;

		var skinMass = new double[extras.Count];
		foreach (var vertex in geometry.Vertices)
			foreach (var weight in vertex.Influences())
				if (retarget.JiggleWeightTargets.TryGetValue(weight.BoneIndex, out int target) && target >= nativeCount)
					skinMass[target - nativeCount] += weight.Weight;

		var scopes = new List<(HashSet<int> Bones, int ExtraSlots, bool Shared)>(parts.Count + 1);
		for (int part = 0; part < parts.Count; part++)
		{
			ct.ThrowIfCancellationRequested();
			int extraSlots = parts[part].ExtraCapacity(nativeCount);
			if (extraSlots < 0)
				throw new InvalidDataException("IAS 部件的基础骨骼已超过运行时或骨骼表容量。");
			var active = FindUsed(direct[part]);
			if (withPhysics)
			{
				// A chain used by two parts has to be complete in both Units.
				var requested = active.Select(i => roots[i]).Distinct().ToArray();
				foreach (int root in requested)
					active.UnionWith(families[root].Where(i => kept[i]));
			}
			// The mesh writer checks byte-sized section indices independently.
			scopes.Add((active, extraSlots, false));
		}
		if (withPhysics && tipSeeds[0].Count > 0)
		{
			// Donor-only nodes belong to individual Units, outside the shared rig.
			var body = scopes.Where((_, i) => !parts[i].IsHead).SelectMany(scope => scope.Bones).ToHashSet();
			scopes.Add((body, SlotLimit - (sharedNativeCount ?? nativeCount), true));
		}

		var removed = new List<int>();
		var overflow = OverBudget();
		while (overflow.Count > 0)
		{
			ct.ThrowIfCancellationRequested();
			int leaf = -1;
			int bestCoverage = 0;
			int bestBranchCost = int.MaxValue;
			for (int i = 0; i < extras.Count; i++)
			{
				if (!kept[i] || totalChildren[i] != 0)
					continue;
				int coverage = overflow.Count(scope => scopes[scope].Bones.Contains(i));
				int branchCost = branchStarts.Contains(i) ? 1 : 0;
				if (coverage == 0 || branchCost > bestBranchCost ||
					branchCost == bestBranchCost && (coverage < bestCoverage || coverage == bestCoverage && skinMass[i] >= skinMass[leaf]))
					continue;
				leaf = i;
				bestCoverage = coverage;
				bestBranchCost = branchCost;
			}
			if (leaf < 0)
				throw new InvalidDataException("IAS 骨骼超过 256，现有附属骨的父链在各部件间共用，无法继续合并末端。");
			kept[leaf] = false;
			removed.Add(leaf);
			int parent = parents[leaf];
			if (parent >= 0)
			{
				skinMass[parent] += skinMass[leaf];
				totalChildren[parent]--;
			}
			overflow = OverBudget();
		}

		// Work back through dropped leaves, visiting parents before children.
		for (int i = removed.Count - 1; i >= 0; i--)
		{
			ct.ThrowIfCancellationRequested();
			int node = removed[i];
			if (parents[node] >= 0 && !kept[parents[node]])
				continue;
			kept[node] = true;
			if (OverBudget().Count > 0)
				kept[node] = false;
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

		List<int> OverBudget()
		{
			var bodyTips = Tips(tipSeeds[0]);
			var unitTips = new HashSet<int>(bodyTips);
			unitTips.UnionWith(Tips(tipSeeds[1]));
			var exceeded = new List<int>();
			for (int i = 0; i < scopes.Count; i++)
			{
				var (bones, capacity, shared) = scopes[i];
				var tips = shared ? bodyTips : unitTips;
				int slots = bones.Count(node => kept[node]) + tips.Count(bones.Contains);
				if (slots > capacity)
					exceeded.Add(i);
			}
			return exceeded;
		}

		HashSet<int> Tips(HashSet<int> seeds)
		{
			var chainNodes = FindUsed(seeds);
			var interior = chainNodes.Select(i => parents[i]).ToHashSet();
			chainNodes.ExceptWith(interior);
			return chainNodes;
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

	internal static IReadOnlyDictionary<uint, uint[]> ActiveChains(IReadOnlyList<RetargetExtraBone> extras,
		int nativeCount, IReadOnlySet<uint> domainWeights)
	{
		var active = ExtraBoneSubset.Select(extras, nativeCount, domainWeights).Extras;
		var continuation = Enumerable.Repeat(-1, active.Count).ToArray();
		var roots = new List<int>();
		// Match build_domain_chains: extend through the first active child in export order
		// and give each additional branch its own chain.
		for (int i = 0; i < active.Count; i++)
		{
			int parent = active[i].ParentIndex - nativeCount;
			if (parent < 0 || continuation[parent] >= 0)
				roots.Add(i);
			else
				continuation[parent] = i;
		}

		var result = new Dictionary<uint, uint[]>();
		foreach (int root in roots)
		{
			var chain = new List<uint>();
			for (int i = root; i >= 0; i = continuation[i])
				chain.Add(active[i].NameHash);
			if (!chain.Any(domainWeights.Contains))
				continue;
			var hashes = chain.ToArray();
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
