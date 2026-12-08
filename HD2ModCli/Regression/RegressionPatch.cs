using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2GameItemAssets;
using PatchSidecarKind = HD2ModCore.Domain.PatchSidecarKind;
using PatchFileNameParser = HD2ModCore.Infrastructure.PatchFileNameParser;
using HD2SourceMigration;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed record RegressionPatch(int Units, IReadOnlyDictionary<AssetKey, PatchTocEntry> Entries,
	IReadOnlySet<ulong> UsedMaterials, IReadOnlyList<FinalVertex> Vertices, IReadOnlyList<FinalVertex> Lod0Vertices,
	Vec3? LeftKnee, Vec3? RightKnee, IReadOnlyList<PhysBoneSpringRig.BoneBinding> Springs, IReadOnlySet<string> Bones)
{
	public (LegResult[], WeightResult, PhysicsResult) Measure(bool sourceHasPhysics) =>
		(RegressionMetrics.Legs(Lod0Vertices, LeftKnee, RightKnee), RegressionMetrics.Weights(Vertices),
			RegressionMetrics.Physics(Springs, Bones, sourceHasPhysics));

	public static async Task<RegressionPatch> ReadAsync(string directory, UnitBoneNames knownNames, CancellationToken token)
	{
		if (!Directory.Exists(directory)) throw new InvalidDataException("标准重构建没有产出 Overwrite 生效层。");
		var scanner = new PatchTocScanner();
		var parser = new PatchFileNameParser();
		var patchFiles = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
			.Select(path => (Path: path, Name: parser.TryParse(path, out var info) ? info : null))
			.Where(file => file.Name?.SidecarKind == PatchSidecarKind.Base)
			.OrderBy(file => file.Name!.PatchIndex).ToArray();
		var entries = new Dictionary<AssetKey, PatchTocEntry>();
		foreach (var file in patchFiles)
			foreach (var entry in await scanner.ScanEntriesAsync(file.Path, token).ConfigureAwait(false))
				entries[entry.AssetKey] = entry;

		var reader = new PatchUnitMeshReader();
		var payloadReader = new PatchEntryPayloadReader();
		var effective = entries.Values.ToArray();
		var units = effective.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId).ToArray();
		if (units.Length == 0) throw new InvalidDataException("Overwrite 生效 patch 没有 Unit。");
		var materials = new HashSet<ulong>();
		var vertices = new List<FinalVertex>();
		var lod0 = new List<FinalVertex>();
		var finalBones = new HashSet<string>(StringComparer.Ordinal);
		var finalHashes = new HashSet<uint>();
		Vec3? left = null, right = null;
		var namesById = new Dictionary<ulong, UnitBoneNames>();
		foreach (var entry in units)
		{
			var unit = await reader.ReadCanonicalSourceAsync(entry, effective, cancellationToken: token).ConfigureAwait(false);
			var model = unit.Model;
			finalHashes.UnionWith(model.TransformInfo.NameHashes);
			if (!namesById.TryGetValue(model.BonesRef, out var names))
			{
				names = entries.TryGetValue(new(PatchUnitMeshReader.BoneTypeId, model.BonesRef), out var boneEntry)
					? new UnitBoneNamesReader().Read((await payloadReader.ReadPayloadAsync(boneEntry, token).ConfigureAwait(false)).TocData)
					: UnitBoneNames.Empty;
				// Low-pollution Overwrite can refer to the game's Bones asset
				// without repeating it. The transform hashes still come from the patch.
				names = new UnitBoneNames([.. names.Hashes, .. knownNames.Hashes], [.. names.Names, .. knownNames.Names]);
				namesById.Add(model.BonesRef, names);
			}
			var rig = Hd2RigReader.FromTransformInfo(model.TransformInfo, names);
			foreach (var bone in rig.Bones.Where(bone => bone.Name is not null)) finalBones.Add(bone.Name!);
			var visible = model.RawMeshData.Where(mesh => model.Meshes[mesh.MeshInfoIndex].SemanticInfo.IsVisualMesh &&
				UnitGeometryFactsBuilder.HasRenderableGeometry(mesh)).ToArray();
			var bestLod = visible.Any(mesh => mesh.LodIndex == 0) ? 0 : visible.Select(mesh => mesh.LodIndex).DefaultIfEmpty().Min();
			foreach (var mesh in visible)
			{
				var materialBindings = CanonicalMaterialBindingResolver.Resolve(model, mesh, mesh);
				materials.UnionWith(materialBindings.ResolvedSectionBindings.Select(binding => binding.MaterialId));
				var boneInfo = model.BoneInfos.ElementAtOrDefault(mesh.LodIndex);
				var seen = new HashSet<(uint Vertex, uint Material)>();
				var remaps = boneInfo?.Remaps.ToLookup(remap => (uint)remap.MaterialIndex);
				foreach (var section in mesh.Sections.Where(section => section.Triangles.Count > 0))
				{
					var remap = remaps?[section.MaterialIndex].FirstOrDefault();
					foreach (var triangle in section.Triangles)
					{
						Read(triangle.A);
						Read(triangle.B);
						Read(triangle.C);
					}

					void Read(uint index)
					{
						if (!seen.Add((index, section.MaterialIndex))) return;
						var vertex = ReadVertex(mesh.Vertices[checked((int)index)], boneInfo, remap, rig);
						vertices.Add(vertex);
						if (mesh.LodIndex == bestLod) lod0.Add(vertex);
					}
				}
			}
			if (visible.Length == 0) continue;
			left ??= rig.Bones.FirstOrDefault(bone => bone.Name == "l_knee")?.WorldBind.Origin;
			right ??= rig.Bones.FirstOrDefault(bone => bone.Name == "r_knee")?.WorldBind.Origin;
		}
		if (vertices.Count == 0) throw new InvalidDataException("最终 Unit 没有可解码的可见三角网格。");
		var springs = new List<PhysBoneSpringRig.BoneBinding>();
		foreach (var patch in units.Select(entry => entry.SourceFilePath).Distinct())
		{
			var gpu = patch + ".gpu_resources";
			var container = await PhysBoneCarrier.TryReadContainerFromFileAsync(gpu, token).ConfigureAwait(false);
			if (container is not null && PhysBoneContainer.ReadRecord(container, PhysBoneCarrier.RigRecordName) is { } data)
				springs.AddRange(PhysBoneSpringRig.ReadBindings(data));
		}
		foreach (var spring in springs)
			if (finalHashes.Contains((uint)(StingrayHash.Murmur64A(spring.Name) >> 32)))
				finalBones.Add(spring.Name);
		return new(units.Length, entries, materials, vertices, lod0, left, right, springs, finalBones);
	}

	private static FinalVertex ReadVertex(UnitRawVertexRecord vertex, UnitBoneInfo? info, UnitBoneRemap? remap, Hd2Rig rig)
	{
		var position = vertex.Components.FirstOrDefault(component => component.Type == 0)?.FloatValues;
		if (position is not { Length: >= 3 } || position.Take(3).Any(value => !float.IsFinite(value)))
			throw new InvalidDataException($"最终 Unit 顶点 {vertex.Index} 没有合法位置。");
		var indices = vertex.Components.Where(component => component.Type == 6).SelectMany(component => component.UIntValues).ToArray();
		var weights = vertex.Components.Where(component => component.Type == 7).SelectMany(component => component.FloatValues).ToArray();
		var influences = new FinalInfluence[weights.Length];
		for (var index = 0; index < weights.Length; index++)
		{
			string? name = null;
			if (weights[index] > 0 && index < indices.Length && info is not null && remap is not null &&
				indices[index] < remap.FakeIndices.Count && remap.FakeIndices[(int)indices[index]] < info.RealIndices.Count)
			{
				var transform = info.RealIndices[(int)remap.FakeIndices[(int)indices[index]]];
				if (transform < rig.Bones.Count)
					name = rig.Bones[(int)transform].Name ?? $"#{transform}";
			}
			influences[index] = new(name, weights[index]);
		}
		return new(new(position[0], position[1], position[2]), influences);
	}
}
