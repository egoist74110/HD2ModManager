using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Segmentation;
using HD2SourceModel;
using static HD2SourceMigration.IasPackaging.IasAssets;

namespace HD2SourceMigration.IasPackaging;

internal static partial class PatchExtractor
{
	// Only used after an SDK rejection. Read the actual group remaps across every
	// LOD; do not edit the original Unit, its local indices or its bind transforms.
	private static (HashSet<uint> Weighted, HashSet<uint> Required) RequiredPatchBones(UnitMeshModel model, HashSet<uint> stock)
	{
		var slots = new HashSet<int>();
		var info = model.TransformInfo;
		foreach (var mesh in model.RawMeshData.Where(m => m.Triangles.Count > 0))
		{
			var headers = model.Meshes.Where(h => h.Index == mesh.MeshInfoIndex).ToArray();
			var palettes = model.BoneInfos.Where(b => b.Index == mesh.LodIndex).ToArray();
			if (headers.Length != 1 || palettes.Length != 1 || mesh.LodIndex < 0 ||
				mesh.Sections.Count != headers[0].Sections.Count ||
				mesh.Sections.Sum(s => s.Triangles.Count) != mesh.Triangles.Count)
				throw new InvalidDataException("网格或骨骼组不完整。");
			var sections = mesh.Sections.Zip(headers[0].Sections).Where(p => p.First.Triangles.Count > 0);
			foreach (var group in sections.GroupBy(p => p.Second.GroupIndex))
			{
				var weights = IasNativeMesh.ReadGroupWeights(mesh, palettes[0], group.Key,
					group.SelectMany(p => p.First.Triangles), info.NameHashes.Count);
				foreach (var vertex in weights.Values)
					foreach (var influence in vertex)
						slots.Add(influence.Slot);
			}
		}
		return PatchBoneClosure(info, slots, stock);
	}

	internal static (HashSet<uint> Weighted, HashSet<uint> Required) PatchBoneClosure(
		UnitTransformInfo info, HashSet<int> slots, HashSet<uint> stock)
	{
		if (slots.Count == 0 || info.Entries.Count != info.NameHashes.Count ||
			info.NameHashes.Distinct().Count() != info.NameHashes.Count)
			throw new InvalidDataException("骨骼表缺失或骨骼名称不唯一。");
		var weighted = new HashSet<uint>();
		var required = new HashSet<uint>();
		foreach (var slot in slots)
		{
			var visited = new HashSet<int>();
			for (int index = slot; ; )
			{
				if ((uint)index >= info.NameHashes.Count || !visited.Add(index))
					throw new InvalidDataException("附属骨父链越界或成环。");
				var hash = info.NameHashes[index];
				if (index == slot) weighted.Add(hash);
				if (stock.Contains(hash)) break;
				required.Add(hash);
				var entry = info.Entries[index];
				if (entry.Increment == 0 || index == 0) break;
				index = entry.ParentIndex;
			}
		}
		return (weighted, required);
	}

	// BoneInfo can contain the full avatar palette even on a small accessory.
	// Resolve nonzero vertex weights through the section's own remap. Unknown
	// layouts fall back to the declared palette for capacity accounting.
	private static Dictionary<uint, double>? ActiveBones(UnitMeshModel model)
	{
		var weights = new Dictionary<uint, double>();
		foreach (var mesh in model.RawMeshData.Where(m => m.LodIndex >= 0 && m.Triangles.Count > 0))
		{
			if (mesh.LodIndex >= model.BoneInfos.Count) return null;
			var info = model.BoneInfos[mesh.LodIndex];
			foreach (var section in mesh.Sections)
			{
				var remap = info.Remaps.FirstOrDefault(r => r.MaterialIndex == section.MaterialIndex);
				if (remap is null) return null;
				var used = new HashSet<uint>();
				foreach (var t in section.Triangles)
				{
					used.Add(t.A);
					used.Add(t.B);
					used.Add(t.C);
				}
				foreach (var index in used)
				{
					var data = mesh.Vertices[(int)index].Components;
					var w = data.FirstOrDefault(c => c.Type == 7 && c.Index == 0);
					if (w is null) return null;
					var values = w.FloatValues.Length > 0 ? w.FloatValues : w.UIntValues.Select(x => x / 255f).ToArray();
					if (values.Length == 0 || !data.Any(c => c.Type == 6)) return null;
					foreach (var indices in data.Where(c => c.Type == 6))
					{
						if (indices.UIntValues.Length != values.Length) return null;
						for (int i = 0; i < values.Length; i++)
						{
							if (!float.IsFinite(values[i])) return null;
							if (values[i] <= 0) continue;
							var local = indices.UIntValues[i];
							if (local >= remap.FakeIndices.Count) return null;
							var fake = remap.FakeIndices[(int)local];
							if (fake >= info.RealIndices.Count) return null;
							var real = info.RealIndices[(int)fake];
							if (real >= model.TransformInfo.NameHashes.Count) return null;
							var hash = model.TransformInfo.NameHashes[(int)real];
							weights[hash] = weights.GetValueOrDefault(hash) + values[i];
						}
					}
				}
			}
		}
		return weights.Count == 0 ? null : weights;
	}

	private static void BindAttachments(List<Look> looks, Dictionary<string, HashSet<ulong>> slots,
		HashSet<ulong> owned, UnitTransformInfo avatar, UnitBoneNames names, List<string> warnings, CancellationToken ct)
	{
		var resolver = new BodyRegionResolver(Hd2RigReader.FromTransformInfo(avatar, names));
		var indices = avatar.NameHashes.Select((hash, i) => (hash, i)).ToLookup(pair => pair.hash, pair => pair.i);
		var known = slots.Values.SelectMany(s => s).ToHashSet();
		foreach (var family in looks.Where(l => l.Units.Count == 1 && l.Units.Keys.All(id => owned.Contains(id) && !known.Contains(id)))
			.GroupBy(l => l.Group).ToArray())
		{
			try
			{
				var decorations = family.Select(l => (Look: l, Mesh: Parse(l.Units.Values.Single()))).ToArray();
				var visible = decorations.Where(d => HasRealGeometry(d.Mesh.Model)).ToArray();
				var region = HostSlot(visible.Select(d => d.Mesh.Model));
				if (!slots.TryGetValue(region, out var hosts))
					throw new InvalidDataException("没有唯一对应的蒙皮部位");
				var host = looks.Where(l => l.Units.Count == 1 && l.Units.Keys.All(id => owned.Contains(id) && hosts.Contains(id))).ToArray();
				if (host.Length == 0 || host.Select(l => l.Group).Distinct().Count() != 1)
					throw new InvalidDataException("没有唯一的主体选项组");
				var merged = new List<Look>();
				var name = $"{host[0].Group} / {family.Key}";
				foreach (var look in host)
					merged.Add(Join(look, decorations[0], look.Id, look.Name));
				foreach (var decoration in decorations.Skip(1))
					merged.Add(Join(host[0], decoration, decoration.Look.Id, $"{family.Key} · {decoration.Look.Name}"));
				looks.RemoveAll(l => host.Contains(l) || family.Contains(l));
				looks.AddRange(merged);
				warnings.Add($"「{family.Key}」与「{host[0].Group}」共用部位，切换其中一组时另一组使用首项。");

				Look Join(Look basis, (Look Look, PatchUnitMesh Mesh) decoration, int id, string label)
				{
					ct.ThrowIfCancellationRequested();
					var entry = basis.Units.Values.Single();
					if (HasRealGeometry(decoration.Mesh.Model))
					{
						var edit = IasStandardConverter.AppendParts(Parse(entry),
							[(decoration.Mesh.Entry.AssetKey.FileId, decoration.Mesh)], avatar, new HashSet<uint>());
						entry = entry with { TocData = edit.TocData, GpuData = edit.GpuResourceData };
					}
					return new(id, name, label, new() { [entry.FileId] = entry }, basis.Inferred);
				}
			}
			catch (InvalidDataException error)
			{
				warnings.Add($"未合并「{family.Key}」：{error.Message}");
			}
		}

		string HostSlot(IEnumerable<UnitMeshModel> models)
		{
			var weights = new Dictionary<uint, double>();
			foreach (var model in models)
			{
				var active = ActiveBones(model) ?? throw new InvalidDataException("无法识别蒙皮权重");
				var total = active.Values.Sum();
				foreach (var (hash, weight) in active)
					weights[hash] = weights.GetValueOrDefault(hash) + weight / total;
			}
			var votes = weights.Where(p => indices[p.Key].Count() == 1)
				.GroupBy(p => resolver.RegionOf(indices[p.Key].Single()))
				.Select(g => (Region: g.Key, Weight: g.Sum(p => p.Value))).OrderByDescending(p => p.Weight).ToArray();
			var half = weights.Values.Sum() / 2;
			if (votes.Length > 0 && votes[0].Weight > half)
				return votes[0].Region == BodyRegion.Chest ? "Torso" : votes[0].Region.ToString();
			// A bilateral attachment can span both thighs and their common hips parent.
			var lower = votes.Where(v => v.Region is BodyRegion.Hips or BodyRegion.LeftLeg or BodyRegion.RightLeg).ToArray();
			if (lower.Length == 3 && lower.Sum(v => v.Weight) > half && lower[0].Region == BodyRegion.Hips)
				return "Hips";
			throw new InvalidDataException("蒙皮没有明确的主部位");
		}

		static PatchUnitMesh Parse(RawPatchEntry raw)
		{
			var toc = FixSelfParentedTransformEntries(raw.TocData);
			var entry = new PatchTocEntry(new(raw.TypeId, raw.FileId), raw.Archive, raw.Archive);
			return new(entry, new(entry, toc, raw.StreamData, raw.GpuData), new UnitMeshReader().Read(toc, raw.GpuData));
		}
	}
}
