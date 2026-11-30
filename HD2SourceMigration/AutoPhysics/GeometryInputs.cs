using System.Numerics;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

internal sealed class CoverageAmbiguityException(string message) : Exception(message);

internal static class GeometryInputs
{
	internal static AnalysisUnit Patch(string asset, UnitMeshModel model, IReadOnlyDictionary<uint, string> knownNames)
	{
		var rig = Hd2RigReader.FromTransformInfo(model.TransformInfo);
		var bones = rig.Bones.Select(bone =>
		{
			var hash = model.TransformInfo.NameHashes[bone.Index];
			return new AnalysisBone(bone.Index, knownNames.GetValueOrDefault(hash, hash.ToString("x8")),
				bone.ParentIndex, ToVector(bone.WorldOrigin), hash);
		}).ToArray();
		var meshes = new List<AnalysisMesh>();
		foreach (var raw in model.RawMeshData.OrderBy(raw => raw.LodIndex).ThenBy(raw => raw.MeshInfoIndex))
		{
			var mesh = model.Meshes[raw.MeshInfoIndex];
			if (!mesh.SemanticInfo.IsVisualMesh || raw.Vertices.Count == 0) continue;
			if (!raw.Vertices[0].Components.Any(component => component.Type is 6 or 7)) continue;
			if ((uint)raw.LodIndex >= (uint)model.BoneInfos.Count || mesh.TransformIndex >= rig.Bones.Count)
				throw new InvalidDataException("蒙皮网格没有可用的 palette 或网格 bind。");

			var bind = rig.Bones[(int)mesh.TransformIndex].WorldBind;
			var palette = model.BoneInfos[raw.LodIndex];
			var remaps = palette.Remaps.ToDictionary(remap => (uint)remap.MaterialIndex, remap => remap.FakeIndices);
			var materials = CanonicalVertexMaterialResolver.Resolve(raw);
			if (!materials.IsValid) throw new InvalidDataException("三角面顶点索引越界。");
			var triangles = raw.Sections.SelectMany(section => section.Triangles)
				.Select(triangle => new AnalysisTriangle((int)triangle.A, (int)triangle.B, (int)triangle.C)).ToArray();
			if (triangles.Length == 0) continue;
			foreach (var section in raw.Sections)
			foreach (var triangle in section.Triangles)
			{
				CheckRemap(triangle.A, section.MaterialIndex);
				CheckRemap(triangle.B, section.MaterialIndex);
				CheckRemap(triangle.C, section.MaterialIndex);
			}

			var vertices = raw.Vertices.Select((vertex, index) =>
			{
				var xyz = vertex.Components.First(component => component.Type == 0).FloatValues;
				var position = ToVector(bind.TransformPoint(new(xyz[0], xyz[1], xyz[2])));
				if (!float.IsFinite(position.LengthSquared())) throw new InvalidDataException("网格顶点 bind 坐标无效。");
				if (!materials.TryGetMaterial((uint)index, out var material))
					return new AnalysisVertex(position, Vector3.Zero, []);
				var weights = vertex.Components.First(component => component.Type == 7).FloatValues;
				var indices = vertex.Components.First(component => component.Type == 6).UIntValues;
				if (weights.Length == 0 || weights.Length != indices.Length || !remaps.TryGetValue(material, out var remap))
					throw new InvalidDataException("无法解析顶点权重或材质 remap。");
				var resolved = new List<AnalysisWeight>(weights.Length);
				for (var i = 0; i < weights.Length; i++)
				{
					if (!float.IsFinite(weights[i]) || weights[i] < 0) throw new InvalidDataException("顶点权重无效。");
					if (weights[i] == 0) continue;
					resolved.Add(new(RealIndex(remap, indices[i]), weights[i]));
				}
				var normal = vertex.Components.FirstOrDefault(component => component.Type == 1)?.FloatValues;
				var direction = normal is { Length: >= 3 } ?
					ToVector(bind.TransformPoint(new(normal[0], normal[1], normal[2])) - bind.Origin) : Vector3.Zero;
				if (direction != Vector3.Zero) direction = Vector3.Normalize(direction);
				return new AnalysisVertex(position, direction, resolved.ToArray());
			}).ToArray();
			meshes.Add(new(raw.LodIndex, raw.MeshInfoIndex.ToString(System.Globalization.CultureInfo.InvariantCulture), "default", vertices, triangles));

			void CheckRemap(uint vertex, uint sectionMaterial)
			{
				if (!materials.TryGetMaterial(vertex, out var owner) || owner == sectionMaterial) return;
				if (!remaps.TryGetValue(owner, out var ownerRemap) || !remaps.TryGetValue(sectionMaterial, out var sectionRemap))
					throw new CoverageAmbiguityException("跨材质共用顶点缺少蒙皮 remap。");
				var weights = raw.Vertices[(int)vertex].Components.First(c => c.Type == 7).FloatValues;
				var fake = raw.Vertices[(int)vertex].Components.First(c => c.Type == 6).UIntValues;
				if (weights.Zip(fake).Any(pair => pair.First > 0 && RealIndex(ownerRemap, pair.Second) != RealIndex(sectionRemap, pair.Second)))
					throw new CoverageAmbiguityException("跨材质共用顶点的正权重映射到不同的真实骨。");
			}

			int RealIndex(IReadOnlyList<uint> remap, uint fake)
			{
				if (fake >= remap.Count || remap[(int)fake] >= palette.RealIndices.Count ||
					palette.RealIndices[(int)remap[(int)fake]] >= bones.Length)
					throw new InvalidDataException("正权重不能映射到真实骨下标。");
				return (int)palette.RealIndices[(int)remap[(int)fake]];
			}
		}
		return new(asset, bones, meshes);
	}

	internal static AnalysisUnit Source(string asset, SourceModelDocument model, IReadOnlyList<(int Lod, SourceGeometry Geometry)> geometries)
	{
		var bones = model.Bones.Select(bone => new AnalysisBone(bone.Index, bone.DisplayName, bone.ParentIndex, ToVector(bone.WorldOrigin))).ToArray();
		var meshes = new List<AnalysisMesh>();
		foreach (var (lod, geometry) in geometries)
		foreach (var part in geometry.Parts)
		{
			var variant = FormattableString.Invariant($"{part.BodyPartIndex}:{part.ModelIndex}");
			var triangles = geometry.Triangles.Skip(part.TriangleStart).Take(part.TriangleCount)
				.Select(triangle => new AnalysisTriangle(triangle.A - part.VertexStart, triangle.B - part.VertexStart,
					triangle.C - part.VertexStart)).ToArray();
			var referenced = new bool[part.VertexCount];
			foreach (var triangle in triangles)
				referenced[triangle.A] = referenced[triangle.B] = referenced[triangle.C] = true;
			var vertices = geometry.Vertices.Skip(part.VertexStart).Take(part.VertexCount).Select((vertex, index) =>
			{
				var weights = referenced[index]
					? vertex.Influences().Select(weight => new AnalysisWeight(weight.BoneIndex, weight.Weight)).ToArray()
					: [];
				if (weights.Any(weight => (uint)weight.Bone >= (uint)bones.Length || !float.IsFinite(weight.Weight)))
					throw new InvalidDataException("Source 顶点含有无效骨权重。");
				return new AnalysisVertex(ToVector(vertex.Position), ToVector(vertex.Normal), weights);
			}).ToArray();
			if (triangles.Length > 0) meshes.Add(new(lod, variant, variant, vertices, triangles));
		}
		return new(asset, bones, meshes);
	}

	private static Vector3 ToVector(Vec3 v) => new((float)v.X, (float)v.Y, (float)v.Z);
}
