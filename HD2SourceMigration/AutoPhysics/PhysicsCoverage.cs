namespace HD2SourceMigration.AutoPhysics;

public static class PhysicsCoverage
{
	public static AnalyzedUnit Analyze(AnalysisUnit unit, IReadOnlyList<ExistingChain> chains, string? unknown = null)
		=> Analyze(unit, chains, unknown, detectMixedHair: false);

	internal static AnalyzedUnit Analyze(AnalysisUnit unit, IReadOnlyList<ExistingChain> chains, string? unknown, bool detectMixedHair)
	{
		var parts = PartAnalysis.Analyze(unit, detectMixedHair);
		var influences = unit.Bones.Select(bone => chains.Select((chain, index) => (chain, index))
			.Where(item => HasAncestor(unit.Bones, bone.Index, item.chain.DrivenBones.Contains))
			.Select(item => item.index).ToArray()).ToArray();
		var byMesh = unit.Meshes.ToDictionary(mesh => (mesh.Lod, mesh.Mesh));
		var drivenMeshes = unit.Meshes.Select(mesh => new
		{
			Mesh = mesh,
			Vertices = mesh.Vertices.Select(vertex => vertex.Weights.Where(w => w.Weight > 0)
				.SelectMany(weight => influences[weight.Bone]).Distinct().Order().ToArray()).ToArray()
		}).ToArray();
		var seamDistance = PartAnalysis.SeamTolerance(unit);
		var generatedAnchors = chains.Select(chain => GeneratedPhysicsIdentity.Anchor(unit, chain)).ToArray();
		var byPosition = drivenMeshes.GroupBy(row => (row.Mesh.Variant, row.Mesh.Lod)).ToDictionary(group => group.Key,
			group =>
			{
				var seams = new SeamLookup<int[]>(seamDistance);
				foreach (var row in group)
				for (var i = 0; i < row.Vertices.Length; i++)
					if (row.Vertices[i].Length > 0) seams.Add(row.Mesh.Vertices[i].Position, row.Vertices[i]);
				return seams;
			});
		var known = chains.Select((chain, index) =>
		{
			var lods = drivenMeshes.Select(row =>
			{
				var vertices = Enumerable.Range(0, row.Vertices.Length).Where(i => row.Vertices[i].Contains(index)).ToArray();
				return new PartLod(row.Mesh.Lod, row.Mesh.Mesh, vertices.Length, vertices);
			}).Where(lod => lod.Vertices > 0).OrderBy(lod => lod.Lod).ThenBy(lod => lod.Mesh, StringComparer.Ordinal).ToArray();
			return new ChainCoverage(chain.Source, chain.Name, lods.Length > 0 ? CoverageStatus.Covered : CoverageStatus.Unknown,
				lods, lods.Length > 0 ? generatedAnchors[index].HasValue ? "已有自动生成链及有效蒙皮权重。" :
					"有正权重落在动态骨或其后代，保留作者链。" : "未找到受该链影响的蒙皮顶点。")
			{
				DrivenNodes = chain.DrivenBones.Select(i => unit.Bones[i].Name).ToArray(),
				Generated = generatedAnchors[index].HasValue
			};
		}).ToArray();
		if (chains.Select(chain => chain.BindingSource).Distinct(StringComparer.Ordinal).Skip(1).Any() &&
			influences.Concat(drivenMeshes.SelectMany(row => row.Vertices)).Any(ids =>
				ids.Select(i => chains[i].BindingSource).Distinct(StringComparer.Ordinal).Skip(1).Any()))
			unknown = Combine(unknown, "多个物理来源影响同一节点、动态祖先或带权顶点。");

		var drivenByMesh = drivenMeshes.ToDictionary(row => (row.Mesh.Lod, row.Mesh.Mesh), row => row.Vertices);
		var resolved = parts.Select(part =>
		{
			var direct = part.Lods.SelectMany(lod => lod.FreeVertexIndices.Select(i => drivenByMesh[(lod.Lod, lod.Mesh)][i])).ToArray();
			if (direct.Length > 0 && direct.All(ids => ids.Length > 0))
				return part with { Coverage = CoverageStatus.Covered, CoverageReason = "各 LOD 的候选自由段均受已有链影响，保留原部位。" };
			if (unknown is not null) return part with { Coverage = CoverageStatus.Unknown, CoverageReason = unknown };
			var observed = 0;
			var ownOverlap = false;
			var otherOverlap = false;
			foreach (var lod in part.Lods)
			{
				var mesh = byMesh[(lod.Lod, lod.Mesh)];
				var seam = byPosition[(mesh.Variant, mesh.Lod)];
				foreach (var i in lod.VertexIndices)
				{
					var matched = false;
					foreach (var ids in seam.Find(mesh.Vertices[i].Position))
					foreach (var index in ids)
					{
						matched = true;
						ownOverlap |= generatedAnchors[index].HasValue;
						otherOverlap |= !generatedAnchors[index].HasValue;
					}
					if (matched) observed++;
				}
			}
			var anchorDynamic = influences[part.AnchorIndex].Length > 0;
			// 重新识别时固定边、短发或挂件的候选可能切入上一轮已接管的部位。
			// 已生成链接管的区域按覆盖处理，避免将边界误判为第三方链冲突。
			if (ownOverlap && !otherOverlap && !anchorDynamic)
				return part with { Coverage = CoverageStatus.Covered, CoverageReason = "自动生成链已覆盖该区域，保留原固定边及重叠候选。" };
			if (anchorDynamic || observed > 0)
				return part with { Coverage = CoverageStatus.Unknown,
					CoverageReason = $"已有链影响 {observed}/{part.Lods.Sum(lod => lod.Vertices)} 个候选顶点或其接缝副本，或候选锚存在动态祖先，覆盖边界无法确认。" };
			return part with { CoverageReason = "现有动态骨与候选顶点、接缝和锚均无交集。" };
		}).ToArray();
		if (resolved.Any(part => part.Confidence != PartConfidence.Uncertain && part.Coverage == CoverageStatus.Unknown))
			unknown ??= "有候选部位的物理覆盖边界无法确认。";

		// 几何识别候选相交时，两条待补链也会写入同一批顶点。
		var spacing = PartAnalysis.MeasureHairVeils(unit, resolved, byMesh);
		var occupied = new Dictionary<(int Lod, string Variant), SeamLookup<(PartCandidate Part, AnalysisMesh Mesh, int Vertex)>>();
		foreach (var part in resolved.Where(part => part.Confidence != PartConfidence.Uncertain && part.Coverage == CoverageStatus.Uncovered))
		{
			var points = part.Lods.SelectMany(lod => lod.VertexIndices.Select(i => (Mesh: byMesh[(lod.Lod, lod.Mesh)], Index: i)));
			foreach (var (mesh, index) in points)
			{
				if (!occupied.TryGetValue((mesh.Lod, mesh.Variant), out var seams)) continue;
				var point = mesh.Vertices[index];
				// 头纱与长发的独立表面可紧贴或穿插。只有共用同一个网格顶点才判冲突。
				var overlap = seams.Find(point.Position).FirstOrDefault(owner => owner.Mesh == mesh && owner.Vertex == index ||
					!IsHairVeilPair(owner.Part.Category, part.Category) && PartAnalysis.Compatible(point, owner.Mesh.Vertices[owner.Vertex]));
				if (overlap.Part is not null)
					return new(unit.Asset, resolved, known, Combine(unknown, $"待补部位共享顶点或接缝副本（{overlap.Part.Id} 与 {part.Id}）。"))
						{ HairVeilSpacing = spacing };
			}
			foreach (var (mesh, index) in points)
			{
				var key = (mesh.Lod, mesh.Variant);
				if (!occupied.TryGetValue(key, out var seams)) occupied.Add(key, seams = new(seamDistance));
				seams.Add(mesh.Vertices[index].Position, (part, mesh, index));
			}
		}

		return new(unit.Asset, resolved, known, unknown) { HairVeilSpacing = spacing };
	}

	private static bool IsHairVeilPair(PartCategory a, PartCategory b) =>
		a != b && (a is PartCategory.LongHair or PartCategory.Veil) && (b is PartCategory.LongHair or PartCategory.Veil);

	internal static bool HasAncestor(IReadOnlyList<AnalysisBone> bones, int index, Func<int, bool> isMatch)
	{
		for (var depth = 0; depth < bones.Count && (uint)index < (uint)bones.Count; depth++)
		{
			if (isMatch(index)) return true;
			var parent = bones[index].Parent;
			if (index == parent) break;
			index = parent;
		}
		return false;
	}

	internal static string Combine(string? previous, string reason) => previous is null ? reason : previous + " " + reason;
}
