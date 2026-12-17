using System.Buffers.Binary;
using System.Numerics;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.AutoPhysics;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class AutoPhysicsTests
{
	[Fact]
	public void SkirtSpansBothLegsAndCorrespondsAcrossLods()
	{
		var unit = Unit(Ring("finest", 2, 0, 0.46f, 0.33f, 0.02f, -0.66f),
			Ring("coarse", 5, 0, 0.45f, 0.33f, 0.02f, -0.61f));
		var part = Assert.Single(PartAnalysis.Analyze(unit));
		Assert.Equal(PartCategory.Skirt, part.Category);
		Assert.Equal(PartConfidence.High, part.Confidence);
		Assert.Equal(new[] { 2, 5 }, part.Lods.Select(lod => lod.Lod));
	}

	[Fact]
	public void ThighGuardDoesNotBecomeSkirt()
	{
		var leg = Ring("leg", 0, 1, 0.14f, 0.13f, 0, -0.75f, -0.27f);
		Assert.DoesNotContain(PartAnalysis.Analyze(Unit(leg)), part => part.Category == PartCategory.Skirt);
	}

	[Fact]
	public void LongSkirtWithLegWeightsIsPreservedForConfirmation()
	{
		var skirt = Ring("long-skirt", 0, 1, 0.49f, 0.40f, 0.02f, -2.15f);
		var unit = Unit(skirt);
		var rightFoot = new AnalysisBone(11, "r_foot", 4, new Vector3(0.25f, -2, 0));
		var part = Assert.Single(PartAnalysis.Analyze(unit with { Bones = [.. unit.Bones, rightFoot] }));
		Assert.Equal(PartCategory.Skirt, part.Category);
		Assert.Equal(PartConfidence.NeedsConfirmation, part.Confidence);
	}

	[Fact]
	public void LongHairAndHelmetShellHaveDifferentFreeSpans()
	{
		var longHair = Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f, depth: -0.14f);
		var helmet = Ring("helmet", 0, 6, 0.19f, 0.17f, 1.96f, 1.64f);
		Assert.Contains(PartAnalysis.Analyze(Unit(longHair)), part => part.Category == PartCategory.LongHair && part.Confidence == PartConfidence.High);
		Assert.DoesNotContain(PartAnalysis.Analyze(Unit(helmet)), part => part.Category == PartCategory.LongHair);
		Assert.DoesNotContain(PartAnalysis.Analyze(Unit(helmet)), part => part.Category == PartCategory.ShortHair);
	}

	[Fact]
	public void DroopingShortHairOnlyRequiresConfirmation()
	{
		var lockOfHair = Ring("lock", 0, 6, 0.07f, 0.025f, 1.80f, 1.53f, across: 0.10f);
		var part = Assert.Single(PartAnalysis.Analyze(Unit(lockOfHair)), part => part.Category == PartCategory.ShortHair);
		Assert.Equal(PartConfidence.NeedsConfirmation, part.Confidence);
	}

	[Fact]
	public void DroopingLockConnectedToHairCapKeepsTheCapFixed()
	{
		var shell = Ring("cap", 0, 6, 0.18f, 0.16f, 1.88f, 1.70f);
		var strand = Ring("strand", 0, 6, 0.045f, 0.025f, 1.65f, 1.53f, across: 0.12f);
		var start = shell.Vertices.Count;
		var attached = shell with
		{
			Vertices = [.. shell.Vertices, .. strand.Vertices],
			Triangles = [.. shell.Triangles, .. strand.Triangles.Select(triangle =>
				new AnalysisTriangle(triangle.A + start, triangle.B + start, triangle.C + start)), new(24, start, start + 1)]
		};
		var part = Assert.Single(PartAnalysis.Analyze(Unit(attached)), part => part.Category == PartCategory.ShortHair);
		Assert.Equal(PartConfidence.NeedsConfirmation, part.Confidence);
		Assert.All(Assert.Single(part.Lods).VertexIndices, vertex => Assert.True(vertex >= start));
	}

	[Fact]
	public void LongLooseCoatHemIsDistinctFromTheTorso()
	{
		var hem = Ring("rear-hem", 0, 0, 0.22f, 0.045f, 0.06f, -0.61f, depth: -0.39f);
		var fitted = Ring("fitted", 0, 0, 0.21f, 0.08f, 0.06f, -0.13f, depth: -0.12f);
		var part = Assert.Single(PartAnalysis.Analyze(Unit(hem, fitted)), part => part.Category == PartCategory.CoatHem);
		Assert.Equal(PartConfidence.NeedsConfirmation, part.Confidence);
		Assert.Equal("rear-hem", Assert.Single(part.Lods).Mesh);
	}

	[Fact]
	public void SeparatedLeftAndRightLocksHaveIndependentRegions()
	{
		var left = Ring("left", 0, 6, 0.05f, 0.04f, 1.84f, 1.20f, across: -0.09f);
		var right = Ring("right", 0, 6, 0.05f, 0.04f, 1.84f, 1.20f, across: 0.09f);
		var parts = PartAnalysis.Analyze(Unit(left, right));
		Assert.Equal(2, parts.Count(part => part.Category == PartCategory.LongHair));
	}

	[Fact]
	public void HeadBoundTuftFollowsOnlyTheTouchingShaft()
	{
		var shaft = Ring("strand", 0, 6, .04f, .03f, 1.80f, 1.10f, .12f, -.20f);
		foreach (var (bone, gap, expected) in new[] { (6, .01f, 96), (5, .01f, 48), (6, .10f, 48) })
		{
			var tuft = Ring("end", 0, bone, .04f, .03f, 1.10f - gap, .85f, .12f, -.20f);
			var n = shaft.Vertices.Count;
			var mesh = shaft with
			{
				Vertices = [.. shaft.Vertices, .. tuft.Vertices],
				Triangles = [.. shaft.Triangles, .. tuft.Triangles.Select(t => new AnalysisTriangle(t.A+n, t.B+n, t.C+n))]
			};
			var part = Assert.Single(PartAnalysis.Analyze(Unit(mesh), detectMixedHair: true), p => p.Category == PartCategory.LongHair);
			Assert.Equal(expected, Assert.Single(part.Lods).Vertices);
		}
	}

	[Fact]
	public void AdjacentDisconnectedStrandsIncludingSeamsMergeBeforeCoverage()
	{
		var a = Ring("a", 0, 6, 0.10f, 0.04f, 1.84f, 1.20f, across: -0.10f);
		var b = Ring("b", 0, 6, 0.10f, 0.04f, 1.84f, 1.20f, across: 0.10f);
		var c = Ring("c", 0, 6, 0.05f, 0.04f, 1.84f, 1.20f, across: 0.24f);
		var unit = Unit(a, b, c);
		var result = PhysicsCoverage.Analyze(unit, []);
		var part = Assert.Single(result.Parts);
		Assert.Equal(PartCategory.LongHair, part.Category);
		Assert.Equal(PartConfidence.High, part.Confidence);
		Assert.Equal(144, part.Lods.Sum(lod => lod.Vertices));
		Assert.Null(result.Conflict);
		Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(result),
			JsonSerializer.SerializeToUtf8Bytes(PhysicsCoverage.Analyze(unit, [])));
	}

	[Fact]
	public void HeadAttachedSheetAndHairStaySeparateWhenLayered()
	{
		var hair = Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f);
		var veil = Ring("veil", 0, 6, 0.37f, 0.015f, 1.84f, 1.10f, depth: 0.1152f);
		var result = PhysicsCoverage.Analyze(Unit(hair, veil), []);
		Assert.Contains(result.Parts, part => part.Category == PartCategory.LongHair);
		Assert.Contains(result.Parts, part => part.Category == PartCategory.Veil);
		Assert.Equal(2, result.Parts.Count);
		Assert.Null(result.Conflict);
		var spacing = Assert.Single(result.HairVeilSpacing);
		Assert.True(spacing.Layered);
		Assert.True(spacing.MinimumVertexDistance > 0);
	}

	[Fact]
	public void RigBonesCanBelongToDifferentUnitsInTheSameMod()
	{
		var body = Unit(Ring("skirt", 0, 9, 0.46f, 0.33f, 0.02f, -0.66f));
		var head = Unit(Ring("hair", 0, 9, 0.13f, 0.10f, 1.84f, 1.20f)) with
		{
			Bones = body.Bones.Select(bone => bone.Index == 9
				? bone with { Name = "hair_dynamic", Hash = Hd2NameHash.Of("hair_dynamic"), Parent = 6 } : bone).ToArray()
		};
		PhysBoneSpringRig.BoneBinding[] rig = [new(1, -1, "skirt_dynamic", "hips"), new(2, -1, "hair_dynamic", "head")];
		var nodes = new[] { body, head }.Select(unit => unit.Bones.Select(bone => bone.Hash!.Value).ToLookup(hash => hash)).ToArray();
		foreach (var unit in new[] { body, head })
		{
			var binding = PhysicsBindings.ResolveLua(unit, [rig], nodes);
			var result = PhysicsCoverage.Analyze(unit, binding.Chains, binding.Unknown);
			Assert.Null(result.Conflict);
			Assert.Equal(CoverageStatus.Covered, Assert.Single(result.Parts).Coverage);
			Assert.Single(Assert.Single(binding.Matches).BonesInOtherUnits);
		}
		Assert.NotNull(PhysicsBindings.ResolveLua(body, [rig]).Unknown);
	}

	[Fact]
	public void GeneratedChainWithFixedBoundaryIsCoveredButAnAuthorChainRemainsAmbiguous()
	{
		var hair = Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f);
		var unit = Unit(hair);
		var name = GeneratedPhysicsIdentity.Name("0123456789abcdef01234567", PartCategory.LongHair, 0, 0);
		foreach (var (boneName, expected) in new[] { (name, PhysicsConclusion.AlreadyCovered), ("ap_author_hair_0_0", PhysicsConclusion.Conflict) })
		{
			var dynamicBone = new AnalysisBone(unit.Bones.Count, boneName, 6, default, Hd2NameHash.Of(boneName));
			var skinned = hair with
			{
				Vertices = hair.Vertices.Select((v, i) => i % 3 == 0
					? v with { Weights = [new(6, 0.75f), new(dynamicBone.Index, 0.25f)] }
					: v).ToArray()
			};
			var derived = unit with { Bones = [.. unit.Bones, dynamicBone], Meshes = [skinned] };
			var rig = PhysicsBindings.ResolveLua(derived, [[new(0, -1, boneName, "head")]]);
			var analysis = PhysicsCoverage.Analyze(derived, rig.Chains, rig.Unknown);
			Assert.Equal(expected, ModPhysicsAnalyzer.Summarize("fixture", "fixture", [analysis], []).Conclusion);
			if (expected == PhysicsConclusion.AlreadyCovered)
				Assert.Equal(CoverageStatus.Covered, Assert.Single(analysis.Parts).Coverage);
		}
	}

	[Fact]
	public void DifferentRigsOnlyConflictWhenTheirDrivenScopesIntersect()
	{
		var unit = Unit(Ring("skirt", 0, 9, 0.46f, 0.33f, 0.02f, -0.66f),
			Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f));
		PhysBoneSpringRig.BoneBinding[] skirt = [new(1, -1, "skirt_dynamic", "hips")];
		PhysBoneSpringRig.BoneBinding[] hair = [new(1, -1, "head", "neck")];
		var disjoint = PhysicsBindings.ResolveLua(unit, [skirt, hair]);
		var crossed = PhysicsBindings.ResolveLua(unit, [skirt, [new(2, -1, "hips", "")]]);
		Assert.Null(PhysicsCoverage.Analyze(unit, disjoint.Chains, disjoint.Unknown).Conflict);
		Assert.NotNull(PhysicsCoverage.Analyze(unit, crossed.Chains, crossed.Unknown).Conflict);
	}

	[Fact]
	public void NativeJiggleMapsThroughBoneTableAndLeavesIndependentHairAvailable()
	{
		Assert.Equal(0xa486d4045106165cUL, NativeSimulation.TypeId);
		var unit = Unit(Ring("chest", 0, 11, 0.27f, 0.07f, 1.36f, 1.10f, depth: 0.29f),
			Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f));
		var dynamic = new AnalysisBone(11, "chest_jiggle", 5, default, Hd2NameHash.Of("chest_jiggle"));
		unit = unit with { Bones = [.. unit.Bones, dynamic] };
		var bones = new UnitBoneNames([dynamic.Hash!.Value], [dynamic.Name]);
		var sm = new byte[76 + 56];
		BinaryPrimitives.WriteUInt32LittleEndian(sm.AsSpan(68), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(sm.AsSpan(72), 76);
		var chains = NativeSimulation.Resolve(sm, bones, unit);
		Assert.Equal(11, Assert.Single(Assert.Single(chains).DrivenBones));
		var result = PhysicsCoverage.Analyze(unit, chains);
		Assert.Equal(CoverageStatus.Covered, result.Parts.Single(part => part.Category == PartCategory.Chest).Coverage);
		Assert.Equal(CoverageStatus.Uncovered, result.Parts.Single(part => part.Category == PartCategory.LongHair).Coverage);
		Assert.Equal(PhysicsConclusion.PartiallyAvailable, ModPhysicsAnalyzer.Summarize("fixture", "fixture", [result], []).Conclusion);
		Assert.Throws<InvalidDataException>(() => NativeSimulation.Resolve(sm[..^1], bones, unit));
		var ambiguous = unit with { Bones = [.. unit.Bones, dynamic with { Index = 12 }] };
		Assert.Throws<InvalidDataException>(() => NativeSimulation.Resolve(sm, bones, ambiguous));
		Assert.Empty(NativeSimulation.Resolve(new byte[76], UnitBoneNames.Empty, unit));
	}

	[Fact]
	public void EmbeddedRigProtectsSkirtAndStillAllowsIndependentHair()
	{
		var skirt = Ring("skirt", 0, 9, 0.46f, 0.33f, 0.02f, -0.66f);
		var hair = Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f, depth: -0.14f);
		var unit = Unit(skirt, hair);
		var rig = Rig();
		var coverage = PhysicsBindings.ResolveLua(unit, [rig]);
		var analyzed = PhysicsCoverage.Analyze(unit, coverage.Chains, coverage.Unknown);
		Assert.Equal(CoverageStatus.Covered, analyzed.Parts.Single(part => part.Category == PartCategory.Skirt).Coverage);
		Assert.Equal(CoverageStatus.Uncovered, analyzed.Parts.Single(part => part.Category == PartCategory.LongHair).Coverage);
		var mod = ModPhysicsAnalyzer.Summarize("fixture", "fixture", [analyzed], []);
		Assert.Equal(PhysicsConclusion.PartiallyAvailable, mod.Conclusion);
		Assert.Equal(1, mod.AutomaticParts);
		var skipped = new List<AutoPhysicsSkip>();
		var selected = Assert.Single(PatchAutoPhysics.SelectForIas(analyzed, skipped));
		Assert.Equal(PartCategory.LongHair, selected.Category);
		Assert.Equal(analyzed.Parts.Single(p => p.Category == PartCategory.Skirt).Id, Assert.Single(skipped).Id);
	}

	[Fact]
	public void PartialExistingCoverageBlocksWholeMod()
	{
		var skirt = Ring("skirt", 0, 0, 0.46f, 0.33f, 0.02f, -0.66f);
		skirt = skirt with { Vertices = skirt.Vertices.Select((vertex, i) => i % 2 == 0 ?
			vertex with { Weights = [new(9, 0.4f), new(0, 0.6f)] } : vertex).ToArray() };
		var hair = Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f, depth: -0.14f);
		var unit = Unit(skirt, hair);
		var coverage = PhysicsBindings.ResolveLua(unit, [Rig()]);
		var report = PhysicsCoverage.Analyze(unit, coverage.Chains, coverage.Unknown);
		Assert.Equal(CoverageStatus.Unknown, report.Parts.Single(part => part.Category == PartCategory.Skirt).Coverage);
		var mod = ModPhysicsAnalyzer.Summarize("fixture", "fixture", [report], []);
		Assert.Equal(PhysicsConclusion.Conflict, mod.Conclusion);
		Assert.True(mod.ConflictSkip);
		Assert.Equal(0, mod.AutomaticParts);
		var skipped = new List<AutoPhysicsSkip>();
		Assert.Empty(PatchAutoPhysics.SelectForIas(report, skipped));
		Assert.Contains(skipped, row => row.Id == report.Parts.Single(p => p.Category == PartCategory.LongHair).Id);
	}

	[Fact]
	public void UncertainLodGeometryDoesNotBlockIndependentHighConfidencePart()
	{
		var skirt = Ring("skirt", 0, 0, 0.46f, 0.33f, 0.02f, -0.66f);
		skirt = skirt with { Vertices = skirt.Vertices.Select((vertex, i) => i % 2 == 0 ?
			vertex with { Weights = [new(9, 0.4f), new(0, 0.6f)] } : vertex).ToArray() };
		var hair = Ring("hair", 0, 6, 0.13f, 0.10f, 1.84f, 1.20f);
		var unit = Unit(skirt, hair, hair with { Lod = 1 });
		var result = PhysicsCoverage.Analyze(unit, [new("管理器 rig", "existing", [9])]);
		var uncertain = result.Parts.Single(part => part.Category == PartCategory.Skirt);
		Assert.Equal(PartConfidence.Uncertain, uncertain.Confidence);
		Assert.Equal(CoverageStatus.Unknown, uncertain.Coverage);
		Assert.Null(result.Conflict);
		Assert.Equal(PhysicsConclusion.PartiallyAvailable, ModPhysicsAnalyzer.Summarize("fixture", "fixture", [result], []).Conclusion);
	}

	[Fact]
	public void ChestAlwaysRequiresConfirmation()
	{
		var chest = Ring("chest", 0, 5, 0.27f, 0.07f, 1.36f, 1.10f, depth: 0.29f);
		var part = Assert.Single(PartAnalysis.Analyze(Unit(chest)));
		Assert.Equal(PartCategory.Chest, part.Category);
		Assert.Equal(PartConfidence.NeedsConfirmation, part.Confidence);
	}

	[Fact]
	public void DynamicAncestorProtectsAWeightedDescendant()
	{
		var unit = Unit(Ring("skirt", 0, 9, 0.46f, 0.33f, 0.02f, -0.66f));
		unit = unit with
		{
			Bones = unit.Bones.Select(bone => bone.Index == 9 ? bone with { Parent = 11 } : bone)
				.Append(new AnalysisBone(11, "unweighted_dynamic", 0, default)).ToArray()
		};
		var report = PhysicsCoverage.Analyze(unit, [new("Source jigglebone", "unweighted_dynamic", [11])]);
		Assert.Equal(CoverageStatus.Covered, Assert.Single(report.Parts).Coverage);
		Assert.Equal(48, Assert.Single(Assert.Single(report.Chains).Lods).Vertices);
	}

	[Fact]
	public void NearlyCoincidentSeamWithExistingWeightsBlocksNewChain()
	{
		var skirt = Ring("skirt", 0, 0, 0.46f, 0.33f, 0.02f, -0.66f);
		var duplicates = skirt.Vertices.Skip(24).Take(3).Select(vertex => vertex with
		{
			Position = vertex.Position + new Vector3(0.0001f, 0, 0),
			Weights = [new(9, 1)]
		}).ToArray();
		var seam = new AnalysisMesh(0, "seam", "default", duplicates, [new(0, 1, 2)]);
		var result = PhysicsCoverage.Analyze(Unit(skirt, seam), [new("管理器 rig", "seam", [9])]);
		Assert.Equal(CoverageStatus.Unknown, Assert.Single(result.Parts).Coverage);
		Assert.NotNull(result.Conflict);
	}

	[Fact]
	public void OverlappingPhysicsSourcesSkipEvenWhenThePartIsAlreadyCovered()
	{
		var unit = Unit(Ring("skirt", 0, 9, 0.46f, 0.33f, 0.02f, -0.66f));
		var report = PhysicsCoverage.Analyze(unit, [new("管理器 rig", "existing", [9]), new("IAS .hd2phys", "overlap", [9])]);
		Assert.Equal(CoverageStatus.Covered, Assert.Single(report.Parts).Coverage);
		Assert.Equal(PhysicsConclusion.Conflict, ModPhysicsAnalyzer.Summarize("fixture", "fixture", [report], []).Conclusion);
	}

	[Fact]
	public void IdenticalInputsProduceIdenticalJsonBytes()
	{
		var unit = Unit(Ring("skirt", 2, 0, 0.46f, 0.33f, 0.02f, -0.66f),
			Ring("lower", 5, 0, 0.43f, 0.30f, 0.02f, -0.61f));
		byte[] Analyze() => JsonSerializer.SerializeToUtf8Bytes(PhysicsCoverage.Analyze(unit, []));
		Assert.Equal(Analyze(), Analyze());
	}

	private static IReadOnlyList<PhysBoneSpringRig.BoneBinding> Rig()
	{
		var parameters = new SourceJiggleBone(0, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1);
		var bytes = PhysBoneSpringRig.Serialize([new(9, "skirt_dynamic", -1, "hips", 0, [], default, parameters)]);
		var container = PhysBoneContainer.Build([new("rig", bytes)]);
		return PhysBoneSpringRig.ReadBindings(Assert.IsType<byte[]>(PhysBoneContainer.ReadRecord(container, "rig")));
	}

	[Fact]
	public void LongHairFitsMoreSegmentsWhenLengthGrowsWithoutExceedingCapacity()
	{
		GeometryChainBuilder.Chain Fit(int rows, int capacity)
		{
			var vertices = Enumerable.Range(0, rows).SelectMany(row => new[] { -0.025f, 0.025f }
				.Select(x => new AnalysisVertex(new(x, 1.7f - row * 0.04f, -0.2f), Vector3.UnitZ, [new(6, 1)]))).ToArray();
			var triangles = Enumerable.Range(0, rows - 1).SelectMany(row => new AnalysisTriangle[]
				{ new(row * 2, row * 2 + 1, row * 2 + 2), new(row * 2 + 1, row * 2 + 3, row * 2 + 2) }).ToArray();
			var mesh = new AnalysisMesh(0, "0", "default", vertices, triangles);
			var lod = new PartLod(0, "0", vertices.Length, Enumerable.Range(0, vertices.Length).ToArray())
				{ FreeVertexIndices = Enumerable.Range(2, vertices.Length - 2).ToArray() };
			var part = new PartCandidate("fixture", PartCategory.LongHair, PartConfidence.High, "", 6, "head", [lod], null);
			return Assert.Single(GeometryChainBuilder.Build(Unit(mesh), part, capacity).Chains);
		}
		var shortChain = Fit(10, 32);
		var longChain = Fit(30, 32);
		Assert.True(longChain.Points.Length > shortChain.Points.Length);
		Assert.All(longChain.Points.Zip(longChain.Points.Skip(1), Vector3.Distance),
			length => Assert.InRange(length, 0.00001f, AutoPhysicsPolicy.LongHairSegmentScale));
		Assert.Equal(3, Fit(30, 3).Points.Length);
		Assert.Equal(longChain.Points, Fit(30, 32).Points);
		Assert.Equal(longChain.Fractions, Fit(30, 32).Fractions);
	}

	private static AnalysisUnit Unit(params AnalysisMesh[] meshes)
	{
		AnalysisBone Bone(int index, string name, int parent, float x, float y, float z = 0) =>
			new(index, name, parent, new Vector3(x, y, z), Hd2NameHash.Of(name));
		return new("fixture", [
			Bone(0, "hips", -1, 0, 0),
			Bone(1, "l_thigh", 0, -0.25f, 0), Bone(2, "r_thigh", 0, 0.25f, 0),
			Bone(3, "l_knee", 1, -0.25f, -1), Bone(4, "r_knee", 2, 0.25f, -1),
			Bone(5, "chest", 0, 0, 1.24f), Bone(6, "head", 7, 0, 1.76f), Bone(7, "neck", 5, 0, 1.53f),
			Bone(8, "l_foot", 3, -0.25f, -2), Bone(9, "skirt_dynamic", 0, 0, -0.18f),
			Bone(10, "l_ball", 8, -0.25f, -2, 0.2f)
		], meshes);
	}

	private static AnalysisMesh Ring(string mesh, int lod, int bone, float width, float depthRadius, float top, float bottom,
		float across = 0, float depth = 0)
	{
		const int steps = 24;
		var vertices = new List<AnalysisVertex>();
		var triangles = new List<AnalysisTriangle>();
		foreach (var height in new[] { top, bottom })
		for (var i = 0; i < steps; i++)
		{
			var a = i * MathF.Tau / steps;
			vertices.Add(new(new(across + MathF.Cos(a) * width, height, depth + MathF.Sin(a) * depthRadius),
				Vector3.Zero, [new(bone, 1)]));
		}
		for (var i = 0; i < steps; i++)
		{
			var next = (i + 1) % steps;
			triangles.Add(new(i, next, i + steps));
			triangles.Add(new(next, next + steps, i + steps));
		}
		return new(lod, mesh, "default", vertices, triangles);
	}
}
