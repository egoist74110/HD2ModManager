using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

internal static class IasNativeMesh
{
	internal static bool MatchesPublishedLodFamily(UnitMeshModel shell, UnitMeshModel published) =>
		published.UnreversedLodGroupListData.Length > 0 &&
		shell.UnreversedLodGroupListData.AsSpan().SequenceEqual(published.UnreversedLodGroupListData) &&
		shell.Meshes.Select(mesh => (mesh.MeshId, mesh.LodIndex))
			.SequenceEqual(published.Meshes.Select(mesh => (mesh.MeshId, mesh.LodIndex)));

	internal static UnitMeshModel UseFourWeightStreams(UnitMeshModel donor, bool onlyPacked = false, bool singleIndexGroup = false)
	{
		var format = UnitStreamAbiProfiles.GetCanonicalWriterProfile(donor) == UnitStreamAbiProfileKind.LegacyPre10800438
			? 31u : 35u;
		var visualStreams = donor.Meshes.Where(mesh => mesh.LodIndex >= 0 && !mesh.SemanticInfo.IsCullingBody)
			.Select(mesh => (int)mesh.StreamIndex).ToHashSet();
		return donor with
		{
			Streams = donor.Streams.Select(stream =>
			{
				if (!visualStreams.Contains(stream.Index))
					return stream;
				// VPK 写入已有标量权重的外壳时，Canonical 会用完整的 SDK 流布局重建。
				// 只接管会被原样保留的 10:10:10:2 权重，避免改变那些流的 UV 格式。
				if (onlyPacked && !stream.Components.Any(component => component.Type == 7 && component.FormatName == "vec4_1010102"))
					return stream;
				// IAS 原生转换只解码并重建第 0 组骨骼索引。目标外壳的额外槽会重复写入这组索引。
				var components = stream.Components.Where(component => !singleIndexGroup || component.Type != 6 || component.Index == 0)
					.Select(component => component.Type == 7
						? component with { Format = format, FormatName = "vec4_half", Size = 8 }
						: component).ToArray();
				return stream with { Components = components, VertexStride = checked((uint)components.Sum(component => component.Size)) };
			}).ToArray(),
		};
	}

	internal static RetargetedInfluence[] MergeInfluences(IEnumerable<RetargetedInfluence> source)
	{
		var top = source.Where(item => item.Weight > 0 && float.IsFinite(item.Weight))
			.GroupBy(item => item.BoneHash)
			.Select(group => new RetargetedInfluence(group.Key, group.Sum(item => item.Weight)))
			.OrderByDescending(item => item.Weight).ThenBy(item => item.BoneHash).Take(4).ToArray();
		var sum = top.Sum(item => item.Weight);
		if (sum <= 0 || !float.IsFinite(sum))
			throw new InvalidDataException("Vertex has no finite positive native skin weights.");
		return top.Select(item => item with { Weight = item.Weight / sum }).ToArray();
	}

	internal static (IReadOnlyDictionary<int, RetargetedMesh> Meshes, IReadOnlyDictionary<int, ulong> Materials)
		Convert(UnitMeshModel model, IasRigProfile profile, Hd2Rig target, UnitTransformInfo avatar,
			Func<string, uint> hash, IasPhysicsMigration? physics = null, bool alignArms = true, double modelScale = 1, double headScale = 1)
	{
		var transform = model.TransformInfo;
		var byPaletteSlot = profile.Nodes.Select((node, index) => (node.Slot, index)).ToDictionary(item => item.Slot, item => item.index);
		var sourceBones = profile.Nodes.Select((node, index) =>
		{
			var stored = Hd2RigReader.FromHd2RowVector(transform.Matrices[node.Slot].Values);
			if (transform.NameHashes[node.Slot] != hash(node.Name) ||
				(stored.Origin - node.World.Origin).Length > 0.0001)
				throw new InvalidDataException($"Rig profile and Unit bind differ at {node.Name} ({node.Slot}).");
			return new Hd2RigBone(index, node.Name, node.Parent, IasModelFit.ScaleBind(stored, modelScale));
		}).ToArray();
		var headFit = new IasHeadFit(sourceBones, headScale);
		sourceBones = sourceBones.Select(headFit.MoveBone).ToArray();
		var semanticBySlot = new Dictionary<int, int>();
		var resolved = sourceBones.Where(bone => target.Find(bone.DisplayName) is not null)
			.ToDictionary(bone => bone.Index, bone => target.Find(bone.DisplayName)!.Index);
		physics?.Plan(sourceBones, target, resolved);
		var standing = target.StandingPose;
		var armAlignment = alignArms ? new IasArmBindAlignment(profile, sourceBones, target, physics,
			standing is null ? null : name => standing.TryGetValue(hash(name), out var pose) ? pose : null) : null;
		var materials = new List<ulong>();
		var meshes = new Dictionary<int, RetargetedMesh>();
		foreach (var lod in model.RawMeshData.Where(mesh => mesh.LodIndex >= 0 &&
			mesh.Sections.Any(section => section.Triangles.Count > 0)).GroupBy(mesh => mesh.LodIndex))
		{
			var sourceVertices = new List<SourceVertex>();
			var sourceWeights = new List<SourceVertexWeight[]>();
			var rawWeights = physics is null && armAlignment is null ? null : new List<IReadOnlyList<(int Slot, float Weight)>>();
			var surfaceComponents = new List<UnitVertexComponentValue[]>();
			var buckets = new Dictionary<int, List<(int A, int B, int C)>>();
			foreach (var mesh in lod)
			{
				var meshInfo = FindUnique(model.Meshes, info => info.Index == mesh.MeshInfoIndex, "网格索引");
				if (mesh.Sections.Count != meshInfo.Sections.Count)
					throw new InvalidDataException($"IAS 网格 {mesh.MeshInfoIndex}（LOD {mesh.LodIndex}）的段记录与几何段数量不一致。");
				var visibleSections = mesh.Sections.Zip(meshInfo.Sections, (raw, header) => (Raw: raw, header.GroupIndex))
					.Where(section => section.Raw.Triangles.Count > 0).ToArray();
				var materialBindings = CanonicalMaterialBindingResolver.Resolve(model, mesh, mesh);
				// 剔除代理可出现在不同 LOD。只有全部段使用未绑定的默认槽时，材质解析才会成功且返回空绑定。
				if (meshInfo.SemanticInfo.IsCullingBody && materialBindings.IsValid && materialBindings.ResolvedSectionBindings.Count == 0)
					continue;
				if (!materialBindings.IsValid || materialBindings.ResolvedSectionBindings.Count != visibleSections.Length)
					throw new InvalidDataException($"IAS 网格 {mesh.MeshInfoIndex}（LOD {mesh.LodIndex}）的 {visibleSections.Length} 个可见段只有 "
						+ $"{materialBindings.ResolvedSectionBindings.Count} 个材质绑定。{string.Join(" / ", materialBindings.Diagnostics)}");
				var toWorld = Hd2RigReader.FromHd2RowVector(transform.Matrices[(int)meshInfo.TransformIndex].Values);
				var normalToWorld = toWorld.Inverse().Transposed();
				var boneInfo = FindUnique(model.BoneInfos, info => info.Index == mesh.LodIndex, $"LOD {mesh.LodIndex} 骨骼表");
				var verticesByGroup = new Dictionary<uint, Dictionary<uint, int>>();
				// 叠层材质可以复用骨骼组。同一顶点下标也可以在不同组里按不同骨骼解码。
				foreach (var boneGroup in visibleSections.GroupBy(section => section.GroupIndex, section => section.Raw))
				{
					var triangles = boneGroup.SelectMany(section => section.Triangles);
					var weightsByVertex = ReadGroupWeights(mesh, boneInfo, boneGroup.Key, triangles,
						Math.Min(transform.Matrices.Count, transform.NameHashes.Count));
					var vertices = new Dictionary<uint, int>(weightsByVertex.Count);
					verticesByGroup.Add(boneGroup.Key, vertices);
					foreach (var (index, weights) in weightsByVertex)
					{
						var vertex = mesh.Vertices[(int)index];
						var position = Vector(Component(vertex, 0).FloatValues);
						var normal = Vector(Component(vertex, 1).FloatValues);
						var uv = Component(vertex, 4).FloatValues;
						vertices.Add(index, sourceVertices.Count);
						var worldPos = toWorld.TransformPoint(position) * modelScale;
						if (headFit.Active)
						{
							var dominant = weights.MaxBy(item => item.Weight);
							worldPos = headFit.Position(worldPos, byPaletteSlot[dominant.Slot]);
						}
						sourceVertices.Add(new(worldPos,
							(normalToWorld.TransformPoint(normal) - normalToWorld.Origin).Normalized(), uv[0], uv[1], default, default, default));
						surfaceComponents.Add(vertex.Components.Where(item => item.Type is 4 or 5).ToArray());
						rawWeights?.Add(weights);
						sourceWeights.Add(FoldVertexWeights(weights, byPaletteSlot, semanticBySlot, profile));
					}
				}
				foreach (var binding in materialBindings.ResolvedSectionBindings)
				{
					var section = visibleSections[binding.FinalSectionIndex];
					var id = binding.MaterialId;
					var materialIndex = materials.IndexOf(id);
					if (materialIndex < 0)
					{
						materialIndex = materials.Count;
						materials.Add(id);
					}
					if (!buckets.TryGetValue(materialIndex, out var triangles))
						buckets[materialIndex] = triangles = [];
					var vertices = verticesByGroup[section.GroupIndex];
					triangles.AddRange(section.Raw.Triangles.Select(face => (vertices[face.A], vertices[face.B], vertices[face.C])));
				}
			}

			if (sourceVertices.Count == 0)
				continue;
			var trianglesForRetarget = buckets.SelectMany(pair => pair.Value.Select(face =>
				new SourceTriangle(face.A, face.B, face.C, pair.Key))).ToArray();
			var geometry = new SourceGeometry(sourceVertices, trianglesForRetarget, []);
			var positions = sourceVertices.Select(vertex => vertex.Position).ToArray();
			var group = new MeshGroup("IAS", MeshGroupKind.BodyPart, default, 0, 1, [],
				Enumerable.Range(0, sourceVertices.Count).ToArray());
			var normals = RetargetedMeshBuilder.ComputeFinalNormals(group, geometry, positions, buckets.Values);
			var output = new RetargetedVertex[sourceVertices.Count];
			for (var i = 0; i < output.Length; i++)
			{
				RetargetedInfluence NativeInfluence(SourceVertexWeight item)
				{
					var name = sourceBones[item.BoneIndex].DisplayName;
					if (!resolved.TryGetValue(item.BoneIndex, out var targetIndex) ||
						target.Bones[targetIndex].Name != name)
						throw new InvalidDataException($"Native avatar is missing weighted IAS semantic bone {name}.");
					return new RetargetedInfluence(avatar.NameHashes[targetIndex], item.Weight);
				}
				var influences = MergeInfluences(sourceWeights[i].Select(NativeInfluence));
				if (physics is not null && rawWeights is not null && rawWeights[i].Any(item => physics.WeightTarget(item.Slot).HasValue))
				{
					var remaining = rawWeights[i].Where(item => !physics.WeightTarget(item.Slot).HasValue).ToArray();
					var physical = rawWeights[i].Where(item => physics.WeightTarget(item.Slot).HasValue)
						.Select(item => new RetargetedInfluence(physics.WeightTarget(item.Slot)!.Value, item.Weight));
					influences = MergeInfluences(physical.Concat(FoldVertexWeights(remaining, byPaletteSlot,
						semanticBySlot, profile).Select(NativeInfluence)));
				}
				// 使用原始槽位区分随手臂变形的袖子和保留独立绑定的物理链。
				var (position, normal) = armAlignment?.Transform(positions[i], normals[i], rawWeights![i])
					?? (positions[i], normals[i]);
				output[i] = new(position, normal, sourceVertices[i].U, sourceVertices[i].V, influences)
				{
					NativeSurfaceComponents = surfaceComponents[i],
				};
			}
			var sections = buckets.Select(pair => new RetargetedSection(pair.Key, pair.Value)).ToArray();
			if (armAlignment is not null)
				NativeHandFit.Apply(output, sections, i => positions[i], avatar);
			NativeJointSkin.Apply(output, sections, avatar, target.SkinReviewPoses);
			RetargetedMesh[] visible = [new(output, sections)];
			NativeLegFit.Apply(visible, avatar, target.SkinReviewPoses);
			meshes.Add(lod.Key, visible[0]);
		}
		if (!meshes.ContainsKey(0))
			throw new InvalidDataException("IAS Unit is missing a visual LOD0.");
		return (meshes, materials.Select((id, index) => (id, index)).ToDictionary(pair => pair.index, pair => pair.id));
	}

	internal static Dictionary<uint, IReadOnlyList<(int Slot, float Weight)>> ReadGroupWeights(UnitRawMeshData mesh,
		UnitBoneInfo info, uint group, IEnumerable<UnitTriangleIndices> triangles, int transformCount)
	{
		var context = $"网格 {mesh.MeshInfoIndex}（LOD {mesh.LodIndex}）骨骼组 {group}";
		var remap = FindUnique(info.Remaps, item => item.MaterialIndex == group, $"{context} 的映射");
		var weights = new Dictionary<uint, IReadOnlyList<(int Slot, float Weight)>>();
		foreach (var triangle in triangles)
		{
			AddVertex(triangle.A);
			AddVertex(triangle.B);
			AddVertex(triangle.C);
		}
		FillUnweightedVertices(mesh, triangles, weights, context);
		return weights;

		void AddVertex(uint index)
		{
			if (weights.ContainsKey(index))
				return;
			if (index >= mesh.Vertices.Count)
				throw new InvalidDataException($"IAS {context} 引用了越界顶点 {index}。");
			weights.Add(index, DecodeWeights(mesh.Vertices[(int)index], info, remap, transformCount, context));
		}
	}

	private static IReadOnlyList<(int Slot, float Weight)> DecodeWeights(UnitRawVertexRecord vertex,
		UnitBoneInfo info, UnitBoneRemap remap, int transformCount, string context)
	{
		var indices = Component(vertex, 6).UIntValues;
		var component = Component(vertex, 7);
		var weights = component.FloatValues.Length > 0 ? component.FloatValues : component.UIntValues.Select(weight => weight / 255f).ToArray();
		if (weights.Length is 0 or > 4 || weights.Length > indices.Length)
			throw new InvalidDataException($"IAS {context} 的顶点 {vertex.Index} 权重数量与索引数量不匹配。");
		var result = new List<(int Slot, float Weight)>(weights.Length);
		for (var i = 0; i < weights.Length; i++)
		{
			if (weights[i] <= 0 || !float.IsFinite(weights[i]))
				continue;
			var index = indices[i];
			if (index >= remap.FakeIndices.Count)
				throw new InvalidDataException($"IAS {context} 的顶点 {vertex.Index} 引用了越界骨骼索引 {index}。");
			var paletteIndex = remap.FakeIndices[(int)index];
			if (paletteIndex >= info.RealIndices.Count)
				throw new InvalidDataException($"IAS {context} 的顶点 {vertex.Index} 引用了越界调色板索引 {paletteIndex}。");
			var slot = info.RealIndices[(int)paletteIndex];
			if (slot >= transformCount)
				throw new InvalidDataException($"IAS {context} 的顶点 {vertex.Index} 引用了越界骨骼变换 {slot}。");
			result.Add(((int)slot, weights[i]));
		}
		return result;
	}

	private static void FillUnweightedVertices(UnitRawMeshData mesh, IEnumerable<UnitTriangleIndices> triangles,
		Dictionary<uint, IReadOnlyList<(int Slot, float Weight)>> weights, string context)
	{
		var empty = weights.Where(pair => pair.Value.Count == 0).Select(pair => pair.Key).ToHashSet();
		if (empty.Count == 0)
			return;
		var nearest = new Dictionary<uint, (uint Neighbor, double Distance)>();
		var positions = weights.Keys.ToDictionary(index => index,
			index => Vector(Component(mesh.Vertices[(int)index], 0).FloatValues));
		var weighted = weights.Keys.Where(index => !empty.Contains(index)).ToArray();
		foreach (var triangle in triangles)
		{
			Consider(triangle.A, triangle.B);
			Consider(triangle.A, triangle.C);
			Consider(triangle.B, triangle.A);
			Consider(triangle.B, triangle.C);
			Consider(triangle.C, triangle.A);
			Consider(triangle.C, triangle.B);
		}
		foreach (var index in empty)
		{
			if (!nearest.TryGetValue(index, out var best))
			{
				foreach (var candidate in weighted)
					Consider(index, candidate);
				if (!nearest.TryGetValue(index, out best))
					throw new InvalidDataException($"IAS {context} 的顶点 {index} 缺少可用于补足权重的同组顶点。");
			}
			weights[index] = weights[best.Neighbor];
		}

		void Consider(uint vertex, uint neighbor)
		{
			if (!empty.Contains(vertex) || empty.Contains(neighbor))
				return;
			var difference = positions[vertex] - positions[neighbor];
			var distance = Vec3.Dot(difference, difference);
			if (!nearest.TryGetValue(vertex, out var current) || distance < current.Distance)
				nearest[vertex] = (neighbor, distance);
		}
	}

	internal static UnitVertexComponentValue Component(UnitRawVertexRecord vertex, uint type) =>
		FindUnique(vertex.Components, item => item.Type == type && item.Index == 0, "顶点流字段");

	private static T FindUnique<T>(IEnumerable<T> values, Func<T, bool> matches, string field) where T : class
	{
		T? result = null;
		foreach (var value in values)
		{
			if (!matches(value))
				continue;
			if (result is not null)
				throw new InvalidDataException($"IAS Unit 的{field}重复。");
			result = value;
		}
		return result ?? throw new InvalidDataException($"IAS Unit 缺少{field}。");
	}

	private static Vec3 Vector(IReadOnlyList<float> values) => new(values[0], values[1], values[2]);

	internal static SourceVertexWeight[] FoldVertexWeights(
		IReadOnlyList<(int Slot, float Weight)> weights,
		IReadOnlyDictionary<int, int> byPaletteSlot,
		IDictionary<int, int> semanticBySlot,
		IasRigProfile profile)
	{
		var resolved = new List<SourceVertexWeight>(weights.Count);
		foreach (var item in weights)
		{
			if (!byPaletteSlot.TryGetValue(item.Slot, out var nodeIndex))
				throw new InvalidDataException($"Weighted palette slot {item.Slot} is absent from the rig.");
			if (!semanticBySlot.TryGetValue(item.Slot, out var semantic))
			{
				semantic = profile.ResolveSemanticNode(nodeIndex);
				semanticBySlot.Add(item.Slot, semantic);
			}
			resolved.Add(new(semantic, item.Weight));
		}
		return resolved.GroupBy(item => item.BoneIndex)
			.Select(group => new SourceVertexWeight(group.Key, group.Sum(item => item.Weight))).ToArray();
	}
}
