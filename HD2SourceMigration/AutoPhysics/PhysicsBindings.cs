using System.Security.Cryptography;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

internal static class PhysicsBindings
{
	internal sealed record Rig(string Digest, IReadOnlyList<PhysBoneSpringRig.BoneBinding> Bones);

	internal static Rig ReadRig(byte[] bytes) => new(Convert.ToHexString(SHA256.HashData(bytes)), PhysBoneSpringRig.ReadBindings(bytes));

	internal static async Task<Rig?> ReadEmbeddedAsync(string sidecar,
		CancellationToken ct)
	{
		if (!File.Exists(sidecar)) return null;
		var bytes = await PhysBoneCarrier.TryReadContainerFromFileAsync(sidecar, ct).ConfigureAwait(false);
		if (bytes is null)
		{
			// 现有 locator 对坏 footer 返回 null。这里保留“容器存在但无法读取”的区别。
			await using var stream = File.OpenRead(sidecar);
			const int footerSize = 56;
			if (stream.Length >= footerSize)
			{
				stream.Position = stream.Length - footerSize;
				var magic = new byte[8];
				await stream.ReadExactlyAsync(magic, ct).ConfigureAwait(false);
				if (magic.AsSpan().SequenceEqual(PhysBoneContainer.FooterMagic))
					throw new InvalidDataException("GPU 侧车有物理 footer，但容器无法读取。");
			}
			return null;
		}
		var rig = PhysBoneContainer.ReadRecord(bytes, PhysBoneCarrier.RigRecordName);
		return rig is null ? null : ReadRig(rig);
	}

	internal static (IReadOnlyList<ExistingChain> Chains, string? Unknown) ResolveLua(AnalysisUnit unit,
		IEnumerable<IReadOnlyList<PhysBoneSpringRig.BoneBinding>> rigs)
	{
		var result = ResolveLua(unit, rigs, [unit.Bones.Select(bone => bone.Hash ?? Hd2NameHash.Of(bone.Name)).ToLookup(hash => hash)]);
		return (result.Chains, result.Unknown);
	}

	internal static (IReadOnlyList<ExistingChain> Chains, string? Unknown, IReadOnlyList<RigMatch> Matches) ResolveLua(
		AnalysisUnit unit, IEnumerable<IReadOnlyList<PhysBoneSpringRig.BoneBinding>> rigs,
		IReadOnlyList<ILookup<uint, uint>> modUnits)
	{
		var byHash = unit.Bones.ToLookup(bone => bone.Hash ?? Hd2NameHash.Of(bone.Name));
		var chains = new List<ExistingChain>();
		var audit = new List<RigMatch>();
		string? unknown = null;
		var rigNumber = 0;
		foreach (var rig in rigs)
		{
			rigNumber++;
			var resolved = new Dictionary<int, int>();
			var local = new List<string>();
			var elsewhere = new List<string>();
			var unassigned = new List<string>();
			foreach (var entry in rig)
			{
				var hashes = BindingHashes(entry.Name);
				var matches = hashes.SelectMany(hash => byHash[hash]).Select(bone => bone.Index).Distinct().ToArray();
				if (matches.Length > 1)
					unknown = PhysicsCoverage.Combine(unknown, $"管理器 rig 骨 {entry.Name} 在同一 Unit 有多解。");
				if (matches.Length != 1)
				{
					if (modUnits.Any(nodes => hashes.Sum(hash => nodes[hash].Count()) == 1)) elsewhere.Add(entry.Name);
					else unassigned.Add(entry.Name);
					continue;
				}
				local.Add(entry.Name);
				if (!resolved.TryAdd(entry.Index, matches[0]))
					unknown = PhysicsCoverage.Combine(unknown, $"管理器 rig 骨下标 {entry.Index} 重复。");
			}
			if (local.Count == 0 && unassigned.Count == 0) continue;
			audit.Add(new(rigNumber, local, elsewhere, unassigned));
			if (unassigned.Count > 0)
				unknown = PhysicsCoverage.Combine(unknown, $"管理器 rig 有 {unassigned.Count} 个骨在本 Mod 的 Unit 或选项中无唯一归属。");
			if (resolved.Count == 0) continue;
			var byIndex = rig.GroupBy(row => row.Index).ToDictionary(group => group.Key, group => group.First());
			var byRoot = rig.Where(row => resolved.ContainsKey(row.Index)).GroupBy(row =>
			{
				for (var depth = 0; depth < rig.Count && row.ParentIndex != row.Index &&
					byIndex.TryGetValue(row.ParentIndex, out var parent); depth++) row = parent;
				return row.Index;
			});
			chains.AddRange(byRoot.Select(group => new ExistingChain("管理器 rig", byIndex[group.Key].Name,
				group.Select(row => resolved[row.Index]).Distinct().Order().ToArray())
			{
				BindingSource = FormattableString.Invariant($"管理器 rig #{rigNumber}")
			}));
			foreach (var row in rig.Where(row => resolved.ContainsKey(row.Index)))
			{
				if (resolved.TryGetValue(row.ParentIndex, out var parent) && parent != resolved[row.Index] &&
					!PhysicsCoverage.HasAncestor(unit.Bones, unit.Bones[resolved[row.Index]].Parent, index => index == parent))
					unknown = PhysicsCoverage.Combine(unknown, $"管理器 rig 骨 {row.Name} 的父链与 Unit 不一致。");
			}
			if (resolved.Values.Distinct().Count() != resolved.Count)
				unknown = PhysicsCoverage.Combine(unknown, "管理器 rig 多个骨映射到同一 Unit 节点。");
		}
		return (chains, unknown, audit);
	}

	private static uint[] BindingHashes(string name)
	{
		var slash = name.IndexOf('/');
		return slash > 1 && name[0] == 'j' && name[1..slash].All(Uri.IsHexDigit)
			? new[] { Hd2NameHash.Of(name), Hd2NameHash.Of(name[(slash + 1)..]) }.Distinct().ToArray()
			: [Hd2NameHash.Of(name)];
	}

	internal static IReadOnlyList<ExistingChain> Source(SourceModelDocument model)
	{
		var facts = SourceModelInspector.JiggleFacts(model);
		var jiggles = facts.ToDictionary(fact => fact.BoneIndex);
		return facts.GroupBy(fact =>
		{
			var root = fact.BoneIndex;
			var current = fact.ParentBoneIndex;
			for (var depth = 0; depth < model.Bones.Count && (uint)current < (uint)model.Bones.Count; depth++)
			{
				if (jiggles.ContainsKey(current)) root = current;
				current = model.Bones[current].ParentIndex;
			}
			return root;
		}).Select(group => new ExistingChain("Source jigglebone", jiggles[group.Key].BoneName,
			group.Select(fact => fact.BoneIndex).Order().ToArray())).ToArray();
	}
}
