using System.Numerics;

namespace HD2SourceMigration.AutoPhysics;

using static AutoPhysicsPolicy;

public static class PartAnalysis
{
	private sealed record Region(PartCategory Category, PartConfidence Confidence, int Anchor, AnalysisMesh Mesh,
		int[] Vertices, int[] FreeVertices, Bounds Bounds, Bounds FreeBounds, string Reason);
	private sealed record PartRegion(Region[] Pieces, Bounds Bounds)
	{
		public Region First => Pieces[0];
		public int Lod => First.Mesh.Lod;
	}

	public static IReadOnlyList<PartCandidate> Analyze(AnalysisUnit unit)
		=> Analyze(unit, detectMixedHair: false);

	internal static IReadOnlyList<PartCandidate> Analyze(AnalysisUnit unit, bool detectMixedHair)
	{
		var frame = Frame.Create(unit.Bones, preferBall: detectMixedHair);
		if (frame is null) return [];

		var output = new List<PartCandidate>();
		foreach (var variant in unit.Meshes.GroupBy(mesh => mesh.Variant, StringComparer.Ordinal))
		{
			var regions = variant.SelectMany(mesh => FindRegions(mesh, unit.Bones, frame, detectMixedHair))
				.GroupBy(region => (region.Mesh.Lod, region.Category, region.Anchor))
				.SelectMany(group => Merge(group.ToArray(), frame)).ToList();
			var lods = variant.Select(mesh => mesh.Lod).Distinct().ToArray();
			while (regions.Count > 0)
			{
				var first = regions[0];
				var matches = new List<PartRegion> { first };
				foreach (var lod in lods.Where(lod => lod != first.Lod))
				{
					var others = regions.Where(candidate => candidate.Lod == lod && Similar(first, candidate))
						.OrderBy(candidate => MatchError(first, candidate)).ToArray();
					if (others.Length == 0) continue;
					var best = others[0];
					var error = MatchError(first, best);
					if (others.Skip(1).Any(candidate => MatchError(first, candidate) - error < frame.Scale * LodMatchMargin) ||
						regions.Any(candidate => candidate != first && candidate.Lod == first.Lod &&
							Similar(best, candidate) && MatchError(best, candidate) - error < frame.Scale * LodMatchMargin))
						continue;
					matches.Add(best);
				}
				foreach (var match in matches) regions.Remove(match);
				var confidence = matches.Max(match => match.First.Category == PartCategory.LongHair
					? match.Pieces.Min(piece => piece.Confidence)
					: match.Pieces.Max(piece => piece.Confidence));
				string? rejection = confidence switch
				{
					PartConfidence.NeedsConfirmation => "静态形状无法确定柔性或固定方式，需人工确认。",
					PartConfidence.Uncertain => "自由段或固定边的几何证据不足。",
					_ => null
				};
				if (matches.Count != lods.Length)
				{
					confidence = PartConfidence.Uncertain;
					rejection = "无法在所有视觉 LOD 间建立唯一部位对应。";
				}

				var referenced = matches.SelectMany(match => match.Pieces).GroupBy(piece => (piece.Mesh.Lod, piece.Mesh.Mesh))
					.OrderBy(group => group.Key.Lod).ThenBy(group => group.Key.Mesh, StringComparer.Ordinal)
					.Select(group =>
					{
						var vertices = group.SelectMany(piece => piece.Vertices).Distinct().Order().ToArray();
						return new PartLod(group.Key.Lod, group.Key.Mesh, vertices.Length, vertices)
						{
							FreeVertexIndices = group.SelectMany(piece => piece.FreeVertices).Distinct().Order().ToArray()
						};
					}).ToArray();
				var representative = first.First;
				var anchor = unit.Bones[representative.Anchor];
				var id = FormattableString.Invariant($"{unit.Asset}/{variant.Key}/{representative.Category}/{anchor.Index}/{first.Lod}/{representative.Mesh.Mesh}/{representative.Vertices[0]}");
				output.Add(new(id, representative.Category, confidence, representative.Reason, anchor.Index,
					AnchorName(anchor, representative.Category), referenced, rejection));
			}

			bool Similar(PartRegion a, PartRegion b) => a.First.Category == b.First.Category && a.First.Anchor == b.First.Anchor &&
				Vector3.Distance(a.Bounds.Center, b.Bounds.Center) <= frame.Scale * LodCenterTolerance &&
				Vector3.Distance(a.Bounds.Max - a.Bounds.Min, b.Bounds.Max - b.Bounds.Min) <= frame.Scale * LodSpanTolerance;
		}
		return output.OrderBy(part => part.Id, StringComparer.Ordinal).ToArray();
	}

	private static IEnumerable<PartRegion> Merge(Region[] regions, Frame frame)
	{
		var used = new bool[regions.Length];
		var category = regions[0].Category;
		var gap = category is PartCategory.LongHair or PartCategory.Veil ? frame.NeckLength * HairMergeFreeGap : frame.Scale * MergeFreeGap;
		for (var i = 0; i < regions.Length; i++)
		{
			if (used[i]) continue;
			used[i] = true;
			var pieces = new List<Region> { regions[i] };
			for (var p = 0; p < pieces.Count; p++)
			for (var j = i + 1; j < regions.Length; j++)
			{
				if (used[j]) continue;
				var separation = pieces[p].FreeBounds.Gap(regions[j].FreeBounds);
				if (separation.Y > frame.Scale * MergeFreeHeightGap || separation.LengthSquared() > gap * gap) continue;
				// 身体中线两侧有明确空隙的发束分别摆动。相接或跨中线的发片仍按原规则合并。
				if (category == PartCategory.LongHair && separation.X > frame.NeckLength * 0.2f)
				{
					var a = pieces[p].FreeBounds;
					var b = regions[j].FreeBounds;
					if ((a.Max.X < 0 && b.Min.X > 0) || (b.Max.X < 0 && a.Min.X > 0)) continue;
				}
				used[j] = true;
				pieces.Add(regions[j]);
			}
			yield return new(pieces.ToArray(), pieces.Select(part => part.Bounds).Aggregate((a, b) => a.Union(b)));
		}
	}

	private static float MatchError(PartRegion a, PartRegion b)
		=> Vector3.Distance(a.Bounds.Min, b.Bounds.Min) + Vector3.Distance(a.Bounds.Max, b.Bounds.Max);

	internal static IReadOnlyList<PartSpacing> MeasureHairVeils(AnalysisUnit unit, IReadOnlyList<PartCandidate> parts,
		IReadOnlyDictionary<(int Lod, string Mesh), AnalysisMesh> byMesh)
	{
		var hair = parts.Where(part => part.Category == PartCategory.LongHair).ToArray();
		var veils = parts.Where(part => part.Category == PartCategory.Veil).ToArray();
		if (hair.Length == 0 || veils.Length == 0 || Frame.Create(unit.Bones) is not { } frame) return [];

		var points = hair.Concat(veils).ToDictionary(part => part.Id, part => part.Lods
			.GroupBy(lod => (lod.Lod, byMesh[(lod.Lod, lod.Mesh)].Variant))
			.ToDictionary(group => group.Key, group => group.SelectMany(lod => lod.VertexIndices
				.Select(i => frame.Project(byMesh[(lod.Lod, lod.Mesh)].Vertices[i].Position))).Distinct().OrderBy(p => p.X).ToArray()));
		var output = new List<PartSpacing>();
		foreach (var strand in hair)
		foreach (var veil in veils)
		foreach (var (key, strandPoints) in points[strand.Id])
		{
			if (!points[veil.Id].TryGetValue(key, out var veilPoints)) continue;
			var a = Bounds.Of(strandPoints);
			var b = Bounds.Of(veilPoints);
			var layered = Overlap(a.Min.X, a.Max.X, b.Min.X, b.Max.X) &&
				Overlap(a.Min.Y, a.Max.Y, b.Min.Y, b.Max.Y) && a.Gap(b).Z <= frame.NeckLength * HairMergeFreeGap;
			var distance = MinimumDistance(strandPoints, veilPoints);
			output.Add(new(strand.Id, veil.Id, key.Lod, distance, distance / frame.Scale, layered));
		}
		return output;

		static bool Overlap(float minA, float maxA, float minB, float maxB)
		{
			var overlap = MathF.Min(maxA, maxB) - MathF.Max(minA, minB);
			return overlap > 0 && overlap >= MathF.Min(maxA - minA, maxB - minB) * LayerMinOverlap;
		}
	}

	private static float MinimumDistance(Vector3[] a, Vector3[] b)
	{
		var best = Vector3.DistanceSquared(a[0], b[0]);
		var start = 0;
		foreach (var point in a)
		{
			var radius = MathF.Sqrt(best);
			while (start < b.Length && b[start].X < point.X - radius) start++;
			for (var i = start; i < b.Length && b[i].X <= point.X + radius; i++)
			{
				best = MathF.Min(best, Vector3.DistanceSquared(point, b[i]));
				if (best == 0) return 0;
			}
		}
		return MathF.Sqrt(best);
	}

	internal static float SeamTolerance(AnalysisUnit unit)
		=> MathF.Max(MinScale, (Frame.Create(unit.Bones)?.Scale ?? MinScale) * SeamDistance);

	private static string AnchorName(AnalysisBone anchor, PartCategory category)
		=> anchor.Hash is not null && anchor.Name == anchor.Hash.Value.ToString("x8") ? category switch
		{
			PartCategory.Skirt or PartCategory.Tail or PartCategory.CoatHem => $"骨盆 ({anchor.Name})",
			PartCategory.LongHair or PartCategory.Veil or PartCategory.ShortHair => $"头部 ({anchor.Name})",
			PartCategory.Chest or PartCategory.CapeOrRibbon => $"胸背 ({anchor.Name})",
			_ => anchor.Name
		} : anchor.Name;

	private static IEnumerable<Region> FindRegions(AnalysisMesh mesh, IReadOnlyList<AnalysisBone> bones, Frame frame, bool detectMixedHair)
	{
		var positions = mesh.Vertices.Select(vertex => frame.Project(vertex.Position)).ToArray();
		var semantics = mesh.Vertices.Select(vertex => vertex.Weights
			.GroupBy(weight => frame.Semantic[weight.Bone]).ToDictionary(group => group.Key, group => group.Sum(w => w.Weight))).ToArray();
		bool Has(int index, int anchor) => anchor >= 0 && semantics[index].GetValueOrDefault(anchor) >= SemanticWeight;
		bool HasLeg(int index) => frame.Legs.Any(leg => Has(index, leg));
		float Fraction(int[] indices, Func<int, bool> predicate) => (float)indices.Count(predicate) / indices.Length;

		Region Describe(PartCategory category, PartConfidence confidence, int anchor, int[] indices, Bounds bounds, string reason)
		{
			var free = category switch
			{
				PartCategory.Chest => indices,
				PartCategory.Tail => indices.Where(i => positions[i].Z <= bounds.Max.Z - bounds.Depth * FreeRegionFraction).ToArray(),
				_ => indices.Where(i => positions[i].Y <= bounds.Max.Y - bounds.Height * FreeRegionFraction).ToArray()
			};
			return new(category, confidence, anchor, mesh, indices, free, bounds, Bounds.Of(free, positions), reason);
		}

		if (frame.Pelvis >= 0 && frame.LegSegments.Length == 2)
		{
			foreach (var area in Components(mesh, index => positions[index].Y <= WaistAbove * frame.Scale, frame.Scale))
			{
				var bounds = Bounds.Of(area, positions);
				var hem = area.Where(i => positions[i].Y <= -SkirtHemStart * frame.Scale).ToArray();
				if (hem.Length < MinVertices || bounds.Max.Y < -WaistBelow * frame.Scale ||
					-bounds.Min.Y > SkirtExtendedMaxDrop * frame.Scale || -bounds.Min.Y < SkirtMinDrop * frame.Scale)
					continue;
				var hemBounds = Bounds.Of(hem, positions);
				if (hemBounds.Width < SkirtMinWidth * frame.Scale || hemBounds.Depth < SkirtMinDepth * frame.Scale ||
					MathF.Abs(hemBounds.Center.X) > SkirtCenter * frame.Scale)
					continue;

				var extended = -bounds.Min.Y > SkirtMaxDrop * frame.Scale;
				var legFraction = Fraction(hem, HasLeg);
				var pelvisWeighted = Fraction(hem, i => Has(i, frame.Pelvis)) >= SkirtPelvisFraction &&
					legFraction <= SkirtMaxLegFraction &&
					area.Any(i => positions[i].Y >= -WaistBelow * frame.Scale && Has(i, frame.Pelvis));
				if (pelvisWeighted)
				{
					var segments = extended ? frame.FullLegSegments : frame.LegSegments;
					var clearance = Clearance(hem, segments, SkirtMinClearance);
					var confidence = segments.Length > 0 && clearance >= (extended ? SkirtExtendedHemClearFraction : SkirtClearFraction) ?
						PartConfidence.High : PartConfidence.Uncertain;
					yield return Describe(PartCategory.Skirt, confidence, frame.Pelvis, area, bounds,
						FormattableString.Invariant($"腰线下的骨盆带权布片横跨双腿，裙缘远离腿骨轴的顶点占 {clearance:P0}。"));
				}
				else if (extended && frame.FullLegSegments.Length > 0 && legFraction >= SkirtLegWeightedFraction &&
					area.Any(i => positions[i].Y >= -WaistBelow * frame.Scale && (Has(i, frame.Pelvis) || HasLeg(i))))
				{
					var lower = hem.Where(i => positions[i].Y <= bounds.Min.Y * SkirtLowerBandStart).ToArray();
					if (lower.Length < MinVertices) continue;
					var lowerBounds = Bounds.Of(lower, positions);
					var sideReach = SkirtLowerSideReach * frame.Scale;
					if (lowerBounds.Min.X > -sideReach || lowerBounds.Max.X < sideReach) continue;
					var clearance = Clearance(lower, frame.FullLegSegments, SkirtLegWeightedMinClearance);
					if (clearance < SkirtLegWeightedClearFraction) continue;
					yield return Describe(PartCategory.Skirt, PartConfidence.NeedsConfirmation, frame.Pelvis, area, bounds,
						FormattableString.Invariant($"长下摆伸至双腿外侧，下缘离开完整腿骨轴的顶点占 {clearance:P0}。现有绑权或固定方式需确认。"));
				}
			}

			// 在腰线处分割外套，只把有腰部连接、离开腿部包络的下摆交给后续。
			if (frame.HasForward)
			foreach (var area in Components(mesh, i => positions[i].Y <= WaistAbove * frame.Scale, frame.Scale))
			{
				var bounds = Bounds.Of(area, positions);
				if (bounds.Min.Y > -CoatMinDrop * frame.Scale || bounds.Max.Y < -WaistBelow * frame.Scale) continue;
				var hem = area.Where(i => positions[i].Y <= -SkirtHemStart * frame.Scale && Has(i, frame.Pelvis)).ToArray();
				if (hem.Length < MinVertices || Fraction(area, i => Has(i, frame.Pelvis)) < RegionAnchorFraction ||
					!area.Any(i => positions[i].Y >= -WaistBelow * frame.Scale && Has(i, frame.Pelvis))) continue;
				var hemBounds = Bounds.Of(hem, positions);
				if (hemBounds.Width >= SkirtMinWidth * frame.Scale && hemBounds.Depth >= SkirtMinDepth * frame.Scale &&
					MathF.Abs(hemBounds.Center.X) <= SkirtCenter * frame.Scale) continue;
				if (hemBounds.Center.Z >= 0 || Clearance(hem, frame.LegSegments, SkirtMinClearance) < CoatMinClearFraction) continue;
				yield return Describe(PartCategory.CoatHem, PartConfidence.NeedsConfirmation, frame.Pelvis, area, bounds,
					"过腰的后侧下摆与腰带权区相连，下缘离开腿部包络，外套或燕尾的柔性需确认。");
			}
		}

		float Clearance(int[] indices, (Vector3 Start, Vector3 End)[] segments, float distance) => segments.Length == 0 ? 0 :
			Fraction(indices, i => segments.All(leg =>
				DistanceToSegment(mesh.Vertices[i].Position, leg.Start, leg.End) >= distance * frame.Scale));

		var components = Components(mesh, _ => true, frame.Scale).ToArray();
		var extensions = new HashSet<int>();
		foreach (var area in components)
		{
			if (extensions.Contains(area[0])) continue;
			var bounds = Bounds.Of(area, positions);
			if (detectMixedHair && frame.HasForward && frame.Head >= 0 && frame.NeckLength > MinScale)
			{
				var head = frame.Project(bones[frame.Head].Origin);
				var neck = frame.NeckLength;
				// 发根必须有头骨牵引。下半段允许作者用躯干骨绑权，但形状仍须是后脑延伸的窄长束。
				var upper = area.Where(i => positions[i].Y > head.Y - HairRootBand * neck &&
					positions[i].Z <= head.Z && Vector3.Distance(head, positions[i]) <= HairRootReach * neck).ToArray();
				var lower = area.Where(i => positions[i].Y <= head.Y - HairMinFall * neck).ToArray();
				if (upper.Length >= MinVertices && lower.Length >= MinVertices && Fraction(upper, i => Has(i, frame.Head)) >= RegionAnchorFraction &&
					head.Y - bounds.Min.Y >= HairHighFall * neck && bounds.Max.Y <= head.Y + HairRootAbove * neck &&
					Fraction(lower, i => positions[i].Z <= head.Z - HairRootBand * neck) >= RegionAnchorFraction)
				{
					var upperWidth = Bounds.Of(upper, positions).Width;
					var narrow = bounds.Width <= HairMaxWidth * neck && bounds.Height >= HairMinSlenderness * bounds.Width &&
						upperWidth <= HairMaxWidth * neck;
					var allHead = Fraction(area, i => Has(i, frame.Head)) >= RegionAnchorFraction;
					if (allHead && bounds.Width >= VeilMinWidth * neck && IsHangingSheet(area, bounds))
					{
						yield return Describe(PartCategory.Veil, PartConfidence.NeedsConfirmation, frame.Head, area, bounds,
							"后脑固定的宽片在发根以下保持横向连通，柔性和固定方式需确认。");
						continue;
					}
					if (narrow || allHead && bounds.Width <= 2 * HairMaxWidth * neck &&
						bounds.Height >= 0.75f * bounds.Width && upperWidth <= HairMaxWidth * neck)
					{
						var strand = narrow ? FollowHair(area, lower, head, neck) : area;
						yield return Describe(PartCategory.LongHair, PartConfidence.High, frame.Head, strand, Bounds.Of(strand, positions),
							"发根由头骨固定，细长自由段沿背部延伸，允许末段使用混合骨权重。");
						continue;
					}
				}
			}
			if (frame.Head >= 0 && frame.NeckLength > MinScale && Fraction(area, i => Has(i, frame.Head)) >= RegionAnchorFraction)
			{
				var size = frame.NeckLength;
				var head = frame.Project(bones[frame.Head].Origin);
				var fall = head.Y - bounds.Min.Y;
				var roots = area.Where(i => MathF.Abs(positions[i].Y - head.Y) <= size * HairRootBand).ToArray();
				var headAttached = bounds.Max.Y <= head.Y + HairRootAbove * size &&
					roots.Any(i => Vector3.Distance(head, positions[i]) <= HairRootReach * size);
				if (headAttached && fall >= VeilMinFall * size && bounds.Width >= VeilMinWidth * size &&
					bounds.Width >= bounds.Height * VeilMinWidthToFall && bounds.Depth <= bounds.Width * VeilMaxDepthToWidth)
				{
					yield return Describe(PartCategory.Veil, PartConfidence.NeedsConfirmation, frame.Head, area, bounds,
						"头部带权的宽薄片向下垂落，属于披风/飘带类头纱，柔性需确认。");
					continue;
				}
				if (headAttached && fall >= HairMinFall * size &&
					bounds.Width <= HairMaxWidth * size && bounds.Height >= HairMinSlenderness * bounds.Width &&
					Bounds.Of(roots, positions).Width <= HairMaxRootWidth * size)
				{
					var confidence = fall >= HairHighFall * size ? PartConfidence.High : PartConfidence.NeedsConfirmation;
					yield return Describe(PartCategory.LongHair, confidence, frame.Head, area, bounds,
						"头部带权的窄根连接向下离开头颈包络的细长自由段。");
					continue;
				}
				var hanging = area.Where(i => positions[i].Y < head.Y - ShortHairMinFall * size).ToArray();
				if (headAttached && fall < HairMinFall * size && hanging.Length >= MinVertices &&
					bounds.Width <= ShortHairMaxWidth * size && bounds.Height >= ShortHairMinSlenderness * bounds.Width &&
					Bounds.Of(hanging, positions).Width <= ShortHairMaxWidth * size)
				{
					yield return Describe(PartCategory.ShortHair, PartConfidence.NeedsConfirmation, frame.Head, area, bounds,
						"有单独从头部垂下、伸出头颈包络的窄发束，短发束需确认。");
					continue;
				}
				if (headAttached && hanging.Length >= MinVertices && fall < HairMinFall * size &&
					bounds.Width > ShortHairMaxWidth * size)
				{
					// 连在发帽上的鬓发：在头颈包络下缘分割，分别检查每束的横截面。
					var cut = head.Y - ShortHairMinFall * size / 2;
					var members = area.ToHashSet();
					foreach (var lockOfHair in Components(mesh, i => members.Contains(i) && positions[i].Y <= cut, frame.Scale))
					{
						var strand = Bounds.Of(lockOfHair, positions);
						if (strand.Min.Y > head.Y - ShortHairMinFall * size || strand.Max.Y < cut - HairRootBand * size ||
							Math.Max(strand.Width, strand.Depth) > ShortHairMaxWidth * size ||
							strand.Width * ShortHairMinSlenderness > head.Y - strand.Min.Y)
							continue;
						yield return Describe(PartCategory.ShortHair, PartConfidence.NeedsConfirmation, frame.Head, lockOfHair, strand,
							"短发壳下方只留下窄而独立的垂束；头皮覆盖面留在固定区。");
					}
				}
			}

			if (frame.HasForward && frame.Chest >= 0 && Fraction(area, i => Has(i, frame.Chest)) >= RegionAnchorFraction)
			{
				var chest = frame.Project(bones[frame.Chest].Origin);
				if (bounds.Center.Z - chest.Z >= ChestMinForward * frame.Scale &&
					MathF.Abs(bounds.Center.Y - chest.Y) <= ChestMaxHeightFromAnchor * frame.Scale &&
					bounds.Width >= ChestMinWidth * frame.Scale && bounds.Width <= ChestMaxWidth * frame.Scale &&
					bounds.Height <= ChestMaxHeight * frame.Scale)
				{
					yield return Describe(PartCategory.Chest, PartConfidence.NeedsConfirmation, frame.Chest, area, bounds,
						"胸骨带权曲面位于胸廓前方，胸部始终需人工确认。");
					continue;
				}
				if (bounds.Height >= CapeMinDrop * frame.Scale && chest.Z - bounds.Center.Z >= CapeMinBehind * frame.Scale &&
					bounds.Height >= CapeMinThinness * bounds.Depth && bounds.Max.Y >= chest.Y - WaistAbove * frame.Scale)
				{
					yield return Describe(PartCategory.CapeOrRibbon, PartConfidence.NeedsConfirmation, frame.Chest, area, bounds,
						"胸背锚区后方有向下悬垂的薄长表面。");
					continue;
				}
			}
			if (frame.HasForward && frame.Pelvis >= 0 && Fraction(area, i => Has(i, frame.Pelvis)) >= RegionAnchorFraction &&
				bounds.Min.Z <= -TailMinReach * frame.Scale && bounds.Center.Z <= -TailMinBehind * frame.Scale &&
				bounds.Width <= TailMaxWidth * frame.Scale && area.Any(i => positions[i].Length() <= TailRootReach * frame.Scale))
			{
				yield return Describe(PartCategory.Tail, PartConfidence.NeedsConfirmation, frame.Pelvis, area, bounds,
					"窄长表面从骨盆附近向后伸出，柔性和固定方式需确认。");
				continue;
			}

			var attachment = bones.Where(bone => frame.Semantic[bone.Index] == bone.Index &&
					(bone.Index == frame.Chest || bone.Index == frame.Pelvis || bone.Index == frame.Head))
				.FirstOrDefault(bone => Fraction(area, i => Has(i, bone.Index)) >= RegionAnchorFraction);
			if (attachment is not null && bounds.Height >= AccessoryMinDrop * frame.Scale &&
				bounds.Height <= AccessoryMaxDrop * frame.Scale && bounds.Width <= AccessoryMaxWidth * frame.Scale &&
				bounds.Depth <= AccessoryMaxWidth * frame.Scale &&
				Bounds.Of(area.Where(i => positions[i].Y >= bounds.Max.Y - bounds.Height * AccessoryRootFraction).ToArray(), positions).Width
					<= bounds.Width * FreeRegionFraction)
				yield return Describe(PartCategory.Accessory, PartConfidence.NeedsConfirmation, attachment.Index, area, bounds,
					"小型组件有窄挂点和向下延伸的自由端，静态网格无法确定是否为硬件。");
		}

		int[] FollowHair(int[] area, int[] lower, Vector3 head, float neck)
		{
			// 只拼接有相同辅助绑骨且与发束实际接触的后侧碎片。
			// 腿、头、胸等语义骨本身不能提供两个片段属于同一发束的证据。
			var auxiliary = lower.SelectMany(i => mesh.Vertices[i].Weights)
				.Where(w => frame.Semantic[w.Bone] != w.Bone)
				.GroupBy(w => w.Bone).Where(g => g.Sum(w => w.Weight) >= 0.08f * lower.Length)
				.Select(g => g.Key).ToHashSet();
			// Static meshes may have a disconnected tie and tuft. Require a narrow
			// continuation at the distal seam, on the same side and fully head-bound.
			var shaft = Bounds.Of(area, positions);
			var headOnly = auxiliary.Count == 0;
			if (headOnly && (shaft.Height < HairHighFall * neck ||
				!area.All(i => Has(i, frame.Head)) || shaft.Min.X * shaft.Max.X <= 0)) return area;
			bool MatchesEnd(int[] piece)
			{
				if (!headOnly)
					return piece.Average(i => mesh.Vertices[i].Weights.Where(w => auxiliary.Contains(w.Bone)).Sum(w => w.Weight)) >= 0.16f;
				var tip = Bounds.Of(piece, positions);
				return MathF.Abs(tip.Max.Y - shaft.Min.Y) < .35f * neck &&
					tip.Height <= 2 * neck && Math.Max(tip.Width, tip.Depth) < neck &&
					piece.All(i => Has(i, frame.Head) && positions[i].X * shaft.Center.X > 0);
			}
			var radius = 0.18f * neck;
			var nearby = new SeamLookup<int>(radius);
			var connected = area.ToList();
			foreach (var i in lower) nearby.Add(positions[i], i);
			var pending = components.Where(piece => piece != area && !extensions.Contains(piece[0]) &&
				piece.All(i => positions[i].Y < head.Y - HairRootBand * neck && positions[i].Z < head.Z - HairRootBand * neck) &&
				MatchesEnd(piece)).ToList();
			for (var prior = 0; prior != connected.Count;)
			{
				prior = connected.Count;
				foreach (var piece in pending.ToArray())
				{
					if (piece.Count(i => nearby.Find(positions[i]).Any()) < MinVertices) continue;
					extensions.Add(piece[0]);
					connected.AddRange(piece);
					foreach (var i in piece) nearby.Add(positions[i], i);
					pending.Remove(piece);
				}
			}
			return connected.Order().ToArray();
		}

		bool IsHangingSheet(int[] area, Bounds bounds)
		{
			// 从冠部以下切开图。连续的薄片仍会跨过横截面，贴在一起的发束则会分成窄条。
			var cut = bounds.Max.Y - 0.45f * bounds.Height;
			var hanging = area.Where(i => positions[i].Y <= cut).ToHashSet();
			var span = Bounds.Of(hanging.ToArray(), positions).Width;
			return Components(mesh, hanging.Contains, frame.Scale).Any(strip =>
				strip.Length >= RegionAnchorFraction * hanging.Count &&
				Bounds.Of(strip, positions).Width >= RegionAnchorFraction * span);
		}
	}

	internal static IEnumerable<int[]> Components(AnalysisMesh mesh, Func<int, bool> include, float scale)
	{
		var parent = new int[mesh.Vertices.Count];
		Array.Fill(parent, -1);
		var included = Enumerable.Range(0, parent.Length).Select(include).ToArray();
		int Root(int i)
		{
			while (parent[i] != i)
			{
				parent[i] = parent[parent[i]];
				i = parent[i];
			}
			return i;
		}
		void Link(int a, int b)
		{
			if (parent[a] >= 0 && parent[b] >= 0) parent[Root(b)] = Root(a);
		}

		foreach (var triangle in mesh.Triangles)
		{
			var (a, b, c) = triangle;
			if (included[a] && parent[a] < 0) parent[a] = a;
			if (included[b] && parent[b] < 0) parent[b] = b;
			if (included[c] && parent[c] < 0) parent[c] = c;
			Link(a, b);
			Link(a, c);
			Link(b, c);
		}
		var seams = new SeamLookup<int>(MathF.Max(MinScale, scale * SeamDistance));
		for (var i = 0; i < parent.Length; i++)
		{
			if (parent[i] < 0) continue;
			var vertex = mesh.Vertices[i];
			foreach (var j in seams.Find(vertex.Position))
				if (Root(i) != Root(j) && Compatible(vertex, mesh.Vertices[j])) Link(i, j);
			seams.Add(vertex.Position, i);
		}
		return Enumerable.Range(0, parent.Length).Where(i => parent[i] >= 0).GroupBy(Root)
			.Where(group => group.Count() >= MinVertices).Select(group => group.ToArray());
	}

	internal static bool Compatible(AnalysisVertex a, AnalysisVertex b)
		=> (a.Normal == Vector3.Zero || b.Normal == Vector3.Zero || Vector3.Dot(a.Normal, b.Normal) >= SeamNormalDot)
			&& a.Weights.Concat(b.Weights).Select(weight => weight.Bone).Distinct().Sum(bone => MathF.Abs(
				a.Weights.Where(w => w.Bone == bone).Sum(w => w.Weight) -
				b.Weights.Where(w => w.Bone == bone).Sum(w => w.Weight))) <= SeamWeightDelta;

	private static float DistanceToSegment(Vector3 point, Vector3 start, Vector3 end)
	{
		var axis = end - start;
		var lengthSquared = axis.LengthSquared();
		return lengthSquared <= MinScale * MinScale ? Vector3.Distance(point, start) :
			Vector3.Distance(point, start + axis * Math.Clamp(Vector3.Dot(point - start, axis) / lengthSquared, 0, 1));
	}

	private readonly record struct Bounds(Vector3 Min, Vector3 Max)
	{
		public float Width => Max.X - Min.X;
		public float Height => Max.Y - Min.Y;
		public float Depth => Max.Z - Min.Z;
		public Vector3 Center => (Min + Max) / 2;
		public Bounds Union(Bounds other) => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));
		public Vector3 Gap(Bounds other) => Vector3.Max(Vector3.Zero, Vector3.Max(Min - other.Max, other.Min - Max));
		public static Bounds Of(int[] indices, Vector3[] positions)
		{
			var min = positions[indices[0]];
			var max = min;
			foreach (var index in indices)
			{
				min = Vector3.Min(min, positions[index]);
				max = Vector3.Max(max, positions[index]);
			}
			return new(min, max);
		}

		public static Bounds Of(Vector3[] points)
		{
			var min = points[0];
			var max = min;
			foreach (var point in points)
			{
				min = Vector3.Min(min, point);
				max = Vector3.Max(max, point);
			}
			return new(min, max);
		}
	}

	internal sealed record Frame(int Pelvis, int Head, int Chest, int[] Legs, int[] Semantic,
		(Vector3 Start, Vector3 End)[] LegSegments, (Vector3 Start, Vector3 End)[] FullLegSegments,
		Vector3 Origin, Vector3 Up, Vector3 Across, Vector3 Forward,
		bool HasForward, float Scale, float NeckLength)
	{
		public Vector3 Project(Vector3 p)
		{
			var relative = p - Origin;
			return new(Vector3.Dot(relative, Across), Vector3.Dot(relative, Up), Vector3.Dot(relative, Forward));
		}

		public static Frame? Create(IReadOnlyList<AnalysisBone> bones, bool preferBall = false)
		{
			int Find(params string[] aliases)
			{
				var matches = bones.Where(bone => aliases.Any(alias => bone.Name.Equals(alias, StringComparison.OrdinalIgnoreCase) ||
					bone.Name.EndsWith("Bip01_" + alias, StringComparison.OrdinalIgnoreCase) ||
					bone.Hash == Hd2NameHash.Of(alias))).Select(bone => bone.Index).Distinct().ToArray();
				return matches.Length == 1 ? matches[0] : -1;
			}
			int Prefer(int preferred, int fallback) => preferred >= 0 ? preferred : fallback;
			var pelvis = Find("hips", "Pelvis");
			var head = Find("head", "Head1");
			var neck = Find("neck", "Neck1");
			var chest = Prefer(Find("chest", "Spine4"), Prefer(Find("spine2"), Find("Spine2", "Spine1")));
			var left = Find("l_knee", "L_Calf");
			var right = Find("r_knee", "R_Calf");
			var thighL = Find("l_thigh", "L_Thigh");
			var thighR = Find("r_thigh", "R_Thigh");
			var sideL = Prefer(left, Find("l_shoulder", "L_UpperArm"));
			var sideR = Prefer(right, Find("r_shoulder", "R_UpperArm"));
			Vector3 At(int i) => bones[i].Origin;
			var neckLength = head >= 0 && neck >= 0 ? Vector3.Distance(At(head), At(neck)) : 0;
			var hasLegs = left >= 0 && right >= 0 && pelvis >= 0;
			var origin = pelvis >= 0 ? At(pelvis) : head >= 0 ? At(head) : Vector3.Zero;
			var vertical = hasLegs ? origin - (At(left) + At(right)) / 2 :
				neckLength > MinScale ? At(head) - At(neck) : Vector3.Zero;
			if (vertical.Length() <= MinScale) return null;
			var up = Vector3.Normalize(vertical);
			var lateral = sideL >= 0 && sideR >= 0 ? At(sideR) - At(sideL) : Vector3.Zero;
			lateral -= up * Vector3.Dot(lateral, up);
			if (lateral.Length() <= MinScale)
			{
				// 只有头颈的 Unit 用顶点投影前需要一个正交基。此轴不提供前后语义。
				var axis = MathF.Abs(up.X) < MathF.Abs(up.Y) ? Vector3.UnitX : Vector3.UnitY;
				lateral = Vector3.Cross(up, axis);
			}
			var across = Vector3.Normalize(lateral);
			var forward = Vector3.Cross(across, up);
			var foot = Find("l_foot", "L_Foot");
			var rightFoot = Find("r_foot", "R_Foot");
			var toe = preferBall ? Prefer(Find("l_ball"), Find("l_toe", "L_Toe0")) : Find("l_ball", "l_toe", "L_Toe0");
			var footDirection = foot >= 0 && toe >= 0 ? Vector3.Dot(forward, At(toe) - At(foot)) : 0;
			if (footDirection < 0) forward = -forward;
			var legs = new[] { left, right, thighL, thighR }.Where(i => i >= 0).Distinct().ToArray();
			var anchors = legs.Concat(new[] { pelvis, head, neck, chest }).Where(i => i >= 0).ToHashSet();
			var semantic = bones.Select(bone =>
			{
				var current = bone.Index;
				for (var n = 0; n < bones.Count && (uint)current < (uint)bones.Count; n++)
				{
					if (anchors.Contains(current)) return current == neck && head >= 0 ? head : current;
					var parent = bones[current].Parent;
					if (parent == current) break;
					current = parent;
				}
				return -1;
			}).ToArray();
			(Vector3 Start, Vector3 End)[] legSegments = hasLegs
				? [(At(Prefer(thighL, pelvis)), At(left)), (At(Prefer(thighR, pelvis)), At(right))] : [];
			return new(pelvis, head, chest, legs, semantic, legSegments,
				hasLegs && foot >= 0 && rightFoot >= 0
					? [.. legSegments, (At(left), At(foot)), (At(right), At(rightFoot))] : [],
				origin, up, across, forward, MathF.Abs(footDirection) > MinScale, vertical.Length(), neckLength);
		}
	}
}
