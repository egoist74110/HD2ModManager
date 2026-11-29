using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.AutoPhysics;

public static partial class PatchAutoPhysics
{
	private static AutoPhysicsLodResult[] VerifyUnit(UnitMeshModel before, UnitMeshModel expected, UnitMeshModel after,
		Dictionary<int, AutoPhysicsLodResult> counts, IReadOnlyDictionary<int, int> donorByNewBone, bool iasGuide,
		HashSet<(int Mesh, int Vertex)> reskinned)
	{
		if (!after.TransformInfo.NameHashes.SequenceEqual(expected.TransformInfo.NameHashes) ||
			!after.TransformInfo.Entries.SequenceEqual(expected.TransformInfo.Entries) ||
			!after.Materials.SequenceEqual(before.Materials) || before.RawMeshData.Count != after.RawMeshData.Count ||
			!after.TransformInfo.Matrices.Select((item, i) => item.Values.SequenceEqual(expected.TransformInfo.Matrices[i].Values)).All(same => same))
			throw new InvalidDataException("Unit 回读的节点、绑定、材质资源或网格表不一致。");
		UnitTransformInfoAppenderCheck(after.TransformInfo, before.TransformInfo.NameHashes.Count);
		var metrics = new Dictionary<int, AutoPhysicsLodResult>(counts);
		foreach (var raw in before.RawMeshData)
		{
			var result = after.RawMeshData.Single(mesh => mesh.MeshInfoIndex == raw.MeshInfoIndex);
			var target = expected.RawMeshData.Single(mesh => mesh.MeshInfoIndex == raw.MeshInfoIndex);
			if (raw.LodIndex != result.LodIndex || raw.Sections.Count != result.Sections.Count || raw.Vertices.Count != result.Vertices.Count ||
				raw.Sections.Zip(result.Sections).Any(pair => pair.First.MaterialIndex != pair.Second.MaterialIndex ||
					pair.First.MaterialSlotId != pair.Second.MaterialSlotId || !pair.First.Triangles.SequenceEqual(pair.Second.Triangles)) ||
				target.Vertices.Zip(result.Vertices).Any(pair => !pair.First.Data.AsSpan().SequenceEqual(pair.Second.Data)))
				throw new InvalidDataException("Unit 回读的网格拓扑、材质槽或顶点字节不一致。");
			if (!metrics.TryGetValue(raw.LodIndex, out var stat) ||
				raw.Vertices.Count == 0 || !raw.Vertices[0].Components.Any(component => component.Type == 7)) continue;
			var lod = raw.LodIndex;
			var originalPalette = before.BoneInfos[lod];
			var palette = after.BoneInfos[lod];
			var expectedPalette = expected.BoneInfos[lod];
			if (!palette.RealIndices.SequenceEqual(expectedPalette.RealIndices) ||
				palette.BoneMatrices.Count != expectedPalette.BoneMatrices.Count ||
				palette.BoneMatrices.Zip(expectedPalette.BoneMatrices).Any(pair => !pair.First.AsSpan().SequenceEqual(pair.Second)) ||
				palette.Remaps.Count != expectedPalette.Remaps.Count || palette.Remaps.Zip(expectedPalette.Remaps).Any(pair =>
					pair.First.MaterialIndex != pair.Second.MaterialIndex || !pair.First.FakeIndices.SequenceEqual(pair.Second.FakeIndices)))
				throw new InvalidDataException($"LOD {lod} 的 BoneInfo 或材质 remap 回读不一致。");
			var originalSkin = SkinMatrices(before.TransformInfo, originalPalette);
			var finalSkin = SkinMatrices(after.TransformInfo, palette);
			var oldRemaps = originalPalette.Remaps.ToDictionary(remap => (uint)remap.MaterialIndex, remap => remap.FakeIndices);
			var newRemaps = palette.Remaps.ToDictionary(remap => (uint)remap.MaterialIndex, remap => remap.FakeIndices);
			var encoding = AutoSkinWeights.Layout.Read(before.Streams[(int)raw.StreamIndex]);
			foreach (var (i, materials) in MapMaterials(raw))
			{
				var original = raw.Vertices[i];
				var final = result.Vertices[i];
				var xyz = original.Components.First(component => component.Type == 0).FloatValues;
				var position = new Vector3(xyz[0], xyz[1], xyz[2]);
				var changedSupport = iasGuide || reskinned.Contains((raw.MeshInfoIndex, i));
				var originalWeights = AutoSkinWeights.Read(original);
				var finalWeights = AutoSkinWeights.Read(final);
				if (!final.Data.AsSpan().SequenceEqual(original.Data))
				{
					var skinOnly = encoding.Write(original.Data, finalWeights);
					if (!skinOnly.AsSpan().SequenceEqual(final.Data))
						throw new InvalidDataException($"LOD {lod} 顶点 {i} 的 UV、坐标或其他非蒙皮分量发生改变。");
					var error = Math.Abs((float)finalWeights.Sum(slot => (double)slot.Weight) - 1f);
					var weightDelta = Math.Abs(finalWeights.Sum(slot => (double)slot.Weight) - originalWeights.Sum(slot => (double)slot.Weight));
					if (weightDelta > (changedSupport ? encoding.SumTolerance : 0))
						throw new InvalidDataException($"LOD {lod} 顶点 {i} 的权重总量在回读后发生改变。");
					stat = stat with { MaxWeightSumError = Math.Max(stat.MaxWeightSumError, error) };
				}
				foreach (var material in materials)
				{
					if (originalWeights.Length == 0 && finalWeights.Length == 0) continue;
					if (!changedSupport && !final.Data.AsSpan().SequenceEqual(original.Data))
					{
						var oldDonors = DonorTotals(originalWeights, originalPalette, oldRemaps[material]);
						var newDonors = DonorTotals(finalWeights, palette, newRemaps[material]);
						if (!oldDonors.SequenceEqual(newDonors))
							throw new InvalidDataException($"LOD {lod} 顶点 {i} 的原骨动画权重在回读后发生改变。");
					}
					var oldPoint = Skin(position, originalWeights, oldRemaps[material], originalSkin);
					var newPoint = Skin(position, finalWeights, newRemaps[material], finalSkin);
					var delta = Vector3.Distance(oldPoint, newPoint);
					// 捐赠总量精确守恒，残差只来自 float 矩阵和顶点累加。
					var bound = RestTolerance(position, oldPoint, newPoint);
					if (changedSupport)
					{
						// Rendering normalizes half-precision weights. Compare the resulting
						// pose here so permitted encoding roundoff does not look like drift.
						oldPoint /= (float)originalWeights.Sum(slot => (double)slot.Weight);
						newPoint /= (float)finalWeights.Sum(slot => (double)slot.Weight);
						delta = Vector3.Distance(oldPoint, newPoint);
					}
					if (!float.IsFinite(delta) || delta > bound)
						throw new InvalidDataException($"LOD {lod} 顶点 {i} 的静止蒙皮位移 {delta:G9} 超出浮点误差 {bound:G9}。");
					stat = stat with { MaxRestDisplacement = Math.Max(stat.MaxRestDisplacement, delta) };
				}
			}
			metrics[lod] = stat;
		}
		return metrics.Values.OrderBy(lod => lod.Lod).ToArray();

		IEnumerable<(int Bone, double Weight)> DonorTotals(AutoSkinWeights.Influence[] slots, UnitBoneInfo palette,
			IReadOnlyList<uint> remap) => slots.GroupBy(slot =>
			{
				var node = (int)palette.RealIndices[(int)remap[(int)slot.Index]];
				return donorByNewBone.GetValueOrDefault(node, node);
			}).OrderBy(group => group.Key).Select(group => (group.Key, group.Sum(slot => (double)slot.Weight)));
	}

	internal static float RestTolerance(Vector3 position, Vector3 before, Vector3 after)
		=> 32 * MathF.ScaleB(1, -23) * Math.Max(1, Math.Max(position.Length(), Math.Max(before.Length(), after.Length())));

	private static void UnitTransformInfoAppenderCheck(UnitTransformInfo transform, int first)
		=> VpkConversion.UnitTransformInfoAppender.AssertLocalAndWorldAgree(transform, first);

	private static Matrix4x4[] SkinMatrices(UnitTransformInfo transform, UnitBoneInfo palette) => palette.RealIndices.Select((index, slot) =>
		MemoryMarshal.Read<Matrix4x4>(palette.BoneMatrices[slot]) * Matrix(transform.Matrices[(int)index].Values)).ToArray();

	private static Vector3 Skin(Vector3 vertex, AutoSkinWeights.Influence[] weights,
		IReadOnlyList<uint> remap, Matrix4x4[] matrices)
	{
		var result = Vector3.Zero;
		foreach (var slot in weights)
			result += Vector3.Transform(vertex, matrices[(int)remap[(int)slot.Index]]) * slot.Weight;
		return result;
	}

	private static async Task VerifyPatchAsync(string original, string output, IReadOnlyList<UnitEdit> edits,
		PatchTocScanner scanner, PatchEntryPayloadReader reader, CancellationToken ct)
	{
		var oldEntries = await scanner.ScanEntriesAsync(original, ct).ConfigureAwait(false);
		var newEntries = await scanner.ScanEntriesAsync(output, ct).ConfigureAwait(false);
		var toc = await File.ReadAllBytesAsync(output, ct).ConfigureAwait(false);
		var edited = edits.ToDictionary(edit => edit.Input.Entry.AssetKey);
		var after = newEntries.ToDictionary(entry => entry.AssetKey);
		var counts = newEntries.GroupBy(entry => entry.AssetKey.TypeId).ToDictionary(group => group.Key, group => group.Count());
		var typeRecords = checked((int)U32(4));
		if (oldEntries.Count != newEntries.Count || typeRecords < counts.Count || U32(8) != after.Count ||
			newEntries.Any(entry => entry.GpuResourceSize != 0 && entry.GpuResourceOffset % 64 != 0))
			throw new InvalidDataException("Patch 条目数、类型数或 GPU 对齐回读失败。");
		var offset = checked((int)((long)newEntries.Min(entry => entry.TocDataOffset) - 80L * after.Count - 32L * typeRecords));
		if (offset is not (60 or 72)) throw new InvalidDataException("Patch 类型表起点无法核实。");
		var seen = new HashSet<ulong>();
		for (var i = 0; i < typeRecords; i++, offset += 32)
		{
			var type = U64(offset + 8);
			if (!seen.Add(type) || U64(offset) != 0 ||
				U64(offset + 16) != (ulong)counts.GetValueOrDefault(type) || U64(offset + 24) != 0x0000004000000010)
				throw new InvalidDataException("Patch 类型表计数或标记回读失败。");
		}
		if (counts.Keys.Any(type => !seen.Contains(type))) throw new InvalidDataException("Patch 类型表缺少已引用类型。");
		foreach (var entry in oldEntries)
		{
			var payload = await reader.ReadPayloadAsync(after[entry.AssetKey], ct).ConfigureAwait(false);
			var prior = await reader.ReadPayloadAsync(entry, ct).ConfigureAwait(false);
			if (edited.TryGetValue(entry.AssetKey, out var edit))
			{
				if (!SamePayload(prior, edit.Input.Payload))
					throw new IOException("源 Unit 在分析之后发生改变，请重新运行 physics apply。");
				if (!payload.TocData.AsSpan().SequenceEqual(edit.Write.TocData) ||
					!payload.GpuResourceData.AsSpan().SequenceEqual(edit.Write.GpuData) ||
					!payload.StreamData.AsSpan().SequenceEqual(edit.Input.Payload.StreamData))
					throw new InvalidDataException("派生 Unit 的 Patch 载荷回读失败。");
				continue;
			}
			if (!SamePayload(prior, payload))
				throw new InvalidDataException($"非目标条目 {entry.AssetKey} 的载荷发生改变。");
		}
		static bool SamePayload(PatchEntryPayload a, PatchEntryPayload b) => a.TocData.AsSpan().SequenceEqual(b.TocData) &&
			a.StreamData.AsSpan().SequenceEqual(b.StreamData) && a.GpuResourceData.AsSpan().SequenceEqual(b.GpuResourceData);
		uint U32(int p) => BinaryPrimitives.ReadUInt32LittleEndian(toc.AsSpan(p));
		ulong U64(int p) => BinaryPrimitives.ReadUInt64LittleEndian(toc.AsSpan(p));
	}
}
