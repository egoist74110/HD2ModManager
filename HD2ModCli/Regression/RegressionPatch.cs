using HD2ModAdaptation.PatchReconstruction;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2GameItemAssets;
using PatchSidecarKind = HD2ModCore.Domain.PatchSidecarKind;
using PatchFileNameParser = HD2ModCore.Infrastructure.PatchFileNameParser;
using HD2SourceMigration;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed record RegressionPatch(int Units, IReadOnlyDictionary<AssetKey, PatchTocEntry> Entries,
	IReadOnlySet<ulong> UsedMaterials, IReadOnlyList<FinalVertex> Vertices, IReadOnlyList<RegressionSurface> Surfaces,
	IReadOnlyList<PhysBoneSpringRig.BoneBinding> Springs, IReadOnlySet<string> Bones, IReadOnlySet<ulong> PreviewUnits)
{
	/// <param name="requireLayout">普通 Mod 的低污染布局文件必须存在；IAS 主包没有它，此时预览单元为空（即全部可见表面）。</param>
	public static async Task<RegressionPatch> ReadAsync(string directory, UnitBoneNames knownNames, CancellationToken token,
		bool requireLayout = true)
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
		var previewUnits = new HashSet<ulong>();
		var layoutPath = Path.Combine(directory, "low-pollution-layout.json");
		using var layout = JsonDocument.Parse(requireLayout || File.Exists(layoutPath) ? File.ReadAllText(layoutPath) : "{}");
		if (layout.RootElement.TryGetProperty("units", out var unitList))
		{
			var roles = unitList.EnumerateArray().ToLookup(unit => unit.GetProperty("role").GetString());
			var preview = roles["body-arms"].ToArray();
			foreach (var unit in roles["head"].Concat(preview.Length > 0 ? preview : roles["body"].Concat(roles["arms"])))
				if (ulong.TryParse(unit.GetProperty("unit").GetString(), System.Globalization.NumberStyles.HexNumber, null, out var id))
					previewUnits.Add(id);
		}
		// An explicit IAS selection describes one active variant. Evaluate the same Units
		// that will be replayed, excluding dormant variants and unrelated runtime assets.
		if (!requireLayout && File.Exists(layoutPath))
		{
			units = units.Where(unit => previewUnits.Contains(unit.AssetKey.FileId)).ToArray();
			if (units.Length == 0 || units.Length != previewUnits.Count)
				throw new InvalidDataException($"IAS 选定的 Unit 不完整，找到 {units.Length}/{previewUnits.Count}。");
		}
		var materials = new HashSet<ulong>();
		var vertices = new List<FinalVertex>();
		var surfaces = new List<RegressionSurface>();
		var finalBones = new HashSet<string>(StringComparer.Ordinal);
		var finalHashes = new HashSet<uint>();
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
			var poseRig = new RegressionRig(rig, model.TransformInfo);
			foreach (var bone in rig.Bones.Where(bone => bone.Name is not null)) finalBones.Add(bone.Name!);
			var visible = model.RawMeshData.Where(mesh => model.Meshes[mesh.MeshInfoIndex].SemanticInfo.IsVisualMesh &&
				UnitGeometryFactsBuilder.HasRenderableGeometry(mesh)).ToArray();
			var bestLod = visible.Any(mesh => mesh.LodIndex == 0) ? 0 : visible.Select(mesh => mesh.LodIndex).DefaultIfEmpty().Min();
			foreach (var mesh in visible)
			{
				var materialBindings = CanonicalMaterialBindingResolver.Resolve(model, mesh, mesh);
				materials.UnionWith(materialBindings.ResolvedSectionBindings.Select(binding => binding.MaterialId));
				var boneInfo = model.BoneInfos.ElementAtOrDefault(mesh.LodIndex);
				var remaps = boneInfo?.Remaps.ToLookup(remap => (uint)remap.MaterialIndex);
				var bySection = materialBindings.ResolvedSectionBindings.ToDictionary(binding => binding.FinalSectionIndex);
				var world = rig.Bones[(int)model.Meshes[mesh.MeshInfoIndex].TransformIndex].WorldBind;
				var sectionIndex = 0;
				var weighed = new HashSet<(uint Vertex, uint Material)>();
				foreach (var section in mesh.Sections.Where(section => section.Triangles.Count > 0))
				{
					var remap = remaps?[section.MaterialIndex].FirstOrDefault();
					var material = bySection.GetValueOrDefault(sectionIndex++)?.MaterialId ?? 0;
					var points = new List<FinalVertex>();
					var uvs = new List<RegressionUv>();
					var faces = new List<(int A, int B, int C)>();
					var seen = new Dictionary<uint, int>();
					foreach (var triangle in section.Triangles)
					{
						var face = (Read(triangle.A), Read(triangle.B), Read(triangle.C));
						if (mesh.LodIndex == bestLod && face.Item1 != face.Item2 && face.Item1 != face.Item3 && face.Item2 != face.Item3)
							faces.Add(face);
					}
					if (faces.Count > 0)
						surfaces.Add(new(entry.AssetKey.FileId, material, poseRig, [.. points], [.. uvs], [.. faces]));

					int Read(uint index)
					{
						if (seen.TryGetValue(index, out var previous)) return previous;
						var raw = mesh.Vertices[checked((int)index)];
						var vertex = ReadVertex(raw, boneInfo, remap, rig, world);
						if (weighed.Add((index, section.MaterialIndex))) vertices.Add(vertex);
						seen.Add(index, previous = seen.Count);
						if (mesh.LodIndex == bestLod)
						{
							points.Add(vertex);
							var uv = raw.Components.FirstOrDefault(component => component.Type == 4 && component.Index == 0)?.FloatValues;
							uvs.Add(uv is { Length: >= 2 } ? new(uv[0], uv[1]) : default);
						}
						return previous;
					}
				}
			}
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
		return new(units.Length, entries, materials, vertices, surfaces, springs, finalBones, previewUnits);
	}

	private static FinalVertex ReadVertex(UnitRawVertexRecord vertex, UnitBoneInfo? info, UnitBoneRemap? remap, Hd2Rig rig, Mat4 world)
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
			var slot = -1;
			if (weights[index] > 0 && index < indices.Length && info is not null && remap is not null &&
				indices[index] < remap.FakeIndices.Count && remap.FakeIndices[(int)indices[index]] < info.RealIndices.Count)
			{
				var transform = info.RealIndices[(int)remap.FakeIndices[(int)indices[index]]];
				if (transform < rig.Bones.Count)
				{
					slot = (int)transform;
					name = rig.Bones[(int)transform].Name ?? $"#{transform}";
				}
			}
			influences[index] = new(name, weights[index], slot);
		}
		return new(world.TransformPoint(new(position[0], position[1], position[2])), influences);
	}
}

internal sealed class RegressionRig(Hd2Rig rig, UnitTransformInfo info)
{
	public Hd2Rig Rig { get; } = rig;
	public UnitTransformInfo Info { get; } = info;
	/// <summary>IAS 独立骨架：保留自身骨长，只套用原版动作的旋转。普通 Mod 为 null，行为不变。</summary>
	public HD2SourceMigration.IasConversion.IasRigProfile? Independent { get; set; }
	internal HD2SourceMigration.IasConversion.IasFitRig CreateSkin() => new(Info, Independent);
}
internal readonly record struct RegressionUv(float U, float V);
internal sealed record RegressionSurface(ulong Unit, ulong Material, RegressionRig Rig, FinalVertex[] Vertices,
	RegressionUv[] Uvs, (int A, int B, int C)[] Faces);
