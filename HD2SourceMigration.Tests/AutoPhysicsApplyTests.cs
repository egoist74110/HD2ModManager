using System.Buffers.Binary;
using System.Numerics;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.AutoPhysics;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class AutoPhysicsApplyTests
{
	private static readonly AutoSkinWeights.Layout HalfEncoding = new(0, 1, 4, 2);

	[Fact]
	public void CapsuleRadiusUsesDominantBodyVerticesAndIgnoresLooseGeometry()
	{
		var a = new AnalysisBone(0, "spine1", 0, Vector3.Zero, 1);
		var b = new AnalysisBone(1, "chest", 0, Vector3.UnitZ, 2);
		var vertices = Enumerable.Range(1, 20).Select(i =>
			new AnalysisVertex(new(i / 100f, 0, 0.5f), Vector3.UnitX, [new(0, 0.6f), new(1, 0.4f)]))
			.Append(new(new(9, 0, 0.5f), Vector3.UnitX, [new(0, 0.1f), new(1, 0.9f)]))
			.Append(new(new(8, 0, 0.5f), Vector3.UnitX, [new(0, 1)])).ToArray();
		var unit = new AnalysisUnit("body", [a, b], [new(0, "0", "0", vertices, [])]);
		var cloth = new PartCandidate("fabric", PartCategory.Skirt, PartConfidence.High, "", 0, a.Name, [new(0, "0", 1, [21])], null);
		var samples = BodyCollision.RadialSamples(unit, a, b, [cloth]);
		Assert.Equal(20, samples.Length);
		Assert.Equal(0.143f, BodyCollision.Percentile(samples, 0.70f), 5);
		Assert.Empty(BodyCollision.RadialSamples(unit, a with { Hash = 7 }, b, [cloth]));
		Assert.True(BodyCollision.BodyTypesCompatible("HelldiverCustomizationBodyType_Any", "HelldiverCustomizationBodyType_Slim"));
		Assert.False(BodyCollision.BodyTypesCompatible("HelldiverCustomizationBodyType_Stocky", "HelldiverCustomizationBodyType_Slim"));
	}

	[Fact]
	public void CollisionSectionRadiusUsesRoundCrossSectionOrSheetNormal()
	{
		Vector3[] tube = [new(0.03f, 0, 0), new(-0.03f, 0, 0), new(0, 0.03f, 0), new(0, -0.03f, 0)];
		Vector3[] sheet = [new(0.2f, 0.002f, 0), new(-0.2f, 0.002f, 0),
			new(0.2f, -0.002f, 0), new(-0.2f, -0.002f, 0)];
		Assert.Equal(0.03f, BodyCollision.SectionRadius(tube, Vector3.UnitZ, false, 0.001f, 0.07f), 6);
		Assert.Equal(0.002f, BodyCollision.SectionRadius(sheet, Vector3.UnitZ, true, 0.001f, 0.07f), 6);
		Assert.Equal(0.002f, BodyCollision.SectionRadius(sheet, Vector3.UnitZ, false, 0.001f, 0.07f), 6);
		Assert.Equal(0.02f, BodyCollision.SectionRadius(tube, Vector3.UnitZ, false, 0.001f, 0.02f), 6);
	}

	[Fact]
	public void CollisionExtensionPreservesLegacyRecordsAndIsDeterministic()
	{
		var p = AutoPhysicsPresets.Create(PartCategory.LongHair, 0.2f, 0.5f, contact: true);
		Assert.Equal(500, p.TipMass);
		var rig = PhysBoneSpringRig.Serialize([new(0, "root", -1, "head", p.Flags, [], new(0, 0, 0), p)]);
		BodyCollision.Chain[] chains = [new("root", 0.02f, [new("spine1", Vector3.Zero, Vector3.UnitZ, 0.13f)])];
		var next = BodyCollision.Append(rig, [], chains);
		Assert.Equal(PhysBoneSpringRig.ReadBindings(rig), PhysBoneSpringRig.ReadBindings(next));
		Assert.True(rig.AsSpan(32).SequenceEqual(next.AsSpan(32, rig.Length - 32)));
		Assert.Empty(BodyCollision.Extension(rig));
		Assert.Equal(next, BodyCollision.Append(rig, [BodyCollision.Extension(next)], []));
	}

	[Fact]
	public void FreeSectionTransfersFourDonorsWithoutChangingTheirWeights()
	{
		AutoSkinWeights.Influence[] old = [new(0, 0.5f), new(1, 0.25f), new(2, 0.125f), new(3, 0.125f)];
		var bases = old.Select(w => new AutoSkinWeights.Influence[] { new(20 + w.Index, 1) }).ToArray();
		var slots = AutoSkinWeights.Donate(old, bases, 1, HalfEncoding);
		Assert.Equal(old.Select(w => w with { Index = w.Index + 20 }), slots);
		var point = new Vector3(0.25f, 0.5f, 0.75f);
		Assert.Equal(old.Aggregate(Vector3.Zero, (sum, w) => sum + point * w.Weight),
			slots.Aggregate(Vector3.Zero, (sum, w) => sum + point * w.Weight));
		Assert.Equal(HalfEncoding.Write(new byte[12], slots),
			HalfEncoding.Write(new byte[12], AutoSkinWeights.Donate(old, bases, 1, HalfEncoding)));
	}

	[Fact]
	public void TransitionSmoothlyApproachesCompleteTakeoverWithinFourSlots()
	{
		AutoSkinWeights.Influence[] old = [new(1, 0.75f), new(2, 0.25f)];
		AutoSkinWeights.Influence[][] bases = [[new(20, 1)], [new(21, 1)]];
		var width = GeometryChainBuilder.TransitionWidth(0.45f, 0.60f);
		Assert.InRange(width / 0.60f, 0.19f, 0.41f);
		var actual = new List<float>();
		for (var i = 0; i <= 100; i++)
		{
			var distance = 0.60f * i / 100;
			var amount = AutoSkinWeights.Smooth(Math.Clamp(distance / width, 0, 1));
			var weights = AutoSkinWeights.Donate(old, bases, amount, HalfEncoding);
			Assert.InRange(weights.Length, 1, 4);
			Assert.Equal(1d, weights.Sum(w => (double)w.Weight));
			var newTotal = weights.Where(w => w.Index >= 20).Sum(w => w.Weight);
			Assert.InRange(newTotal, amount - 0.001f, amount + 0.001f);
			actual.Add(newTotal);
		}
		Assert.Equal(0, actual[0]);
		Assert.All(actual.Skip(50), value => Assert.Equal(1, value));
		Assert.All(actual.Zip(actual.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, -0.001f, 0.08f));
	}

	[Fact]
	public void FullTakeoverPreservesAnEncodedTotalWithASubnormalTail()
	{
		float tail = MathF.ScaleB(1, -24);
		AutoSkinWeights.Influence[] old = [new(0, 0.625f), new(1, 0.25f), new(2, 0.125f), new(3, tail)];
		var slots = AutoSkinWeights.Donate(old, old.Select(_ => new AutoSkinWeights.Influence[] { new(20, 1) }).ToArray(),
			1, HalfEncoding);
		Assert.All(slots, w => Assert.Equal(20u, w.Index));
		var data = HalfEncoding.Write(new byte[12], slots);
		Assert.Equal(old.Sum(w => (double)w.Weight),
			Enumerable.Range(0, 4).Sum(i => (double)BinaryPrimitives.ReadHalfLittleEndian(data.AsSpan(4 + i * 2))));
	}

	[Fact]
	public void WideStripUsesAtMostThreeInfluencesAndCrossesUnequalSegmentKnotsContinuously()
	{
		float[] a = [0, 0.25f, 0.5f, 0.75f, 1];
		float[] b = [0, 0.33f, 0.66f, 1];
		AutoSkinWeights.Influence[] Read(float t) => PatchAutoPhysics.StripBasis(
			[20, 21, 22, 23], [25, 26, 27], a, b, 0.45f, t);
		for (var i = 0; i < 1000; i++)
		{
			var weights = Read(i / 1000f);
			var next = Read((i + 1) / 1000f);
			Assert.InRange(weights.Length, 1, 3);
			Assert.InRange(weights.Sum(w => w.Weight), 0.999999f, 1.000001f);
			var delta = weights.Concat(next).Select(w => w.Index).Distinct().Sum(index => Math.Abs(
				weights.Where(w => w.Index == index).Sum(w => w.Weight) - next.Where(w => w.Index == index).Sum(w => w.Weight)));
			Assert.InRange(delta, 0f, 0.025f);
		}
	}

	[Fact]
	public void AppendedNodesKeepParentClosureAndStableNames()
	{
		var original = Unit();
		var points = new Vector3[] { new(1, 2, 2.9f), new(1, 2.1f, 2.7f), new(1, 2.2f, 2.5f) };
		var geometry = new GeometryChainBuilder.Result([new(points, [0, 0.5f, 1], 0.15f)], [], 0.00005f);
		var part = new PartCandidate("fixture/hair", PartCategory.LongHair, PartConfidence.High, "", 0, "头部 (head)", [], null);
		var result = PatchAutoPhysics.BuildNodes("source identity", part, geometry, original, "head");
		var appended = UnitTransformInfoAppender.Append(original.TransformInfo, result.Extras)!;
		UnitTransformInfoAppender.AssertLocalAndWorldAgree(appended, 1);
		Assert.Equal(new ushort[] { 0, 0, 1, 2 }, appended.Entries.Select(entry => entry.ParentIndex));
		Assert.Equal(2, result.Rig.Length);
		Assert.Equal(new[] { 1, 2 }, Assert.Single(result.Driven));
		for (var i = 0; i < points.Length; i++)
		{
			var world = appended.Matrices[i + 1].Values;
			var actual = new Vector3(world[12], world[13], world[14]);
			Assert.Equal(points[i], actual);
			if (i + 1 == points.Length) continue;
			var child = appended.Matrices[i + 2].Values;
			var tangent = Vector3.Normalize(new Vector3(child[12], child[13], child[14]) - actual);
			Assert.Equal(Vector3.Normalize(points[i + 1] - points[i]), tangent);
		}
		Assert.Equal(PhysBoneSpringRig.Serialize(result.Rig), PhysBoneSpringRig.Serialize(
			PatchAutoPhysics.BuildNodes("source identity", part, geometry, original, "head").Rig));
		Assert.NotEqual(result.Extras[0].NameHash,
			PatchAutoPhysics.BuildNodes("other asset", part, geometry, original, "head").Extras[0].NameHash);
	}

	[Theory]
	[InlineData(PartCategory.LongHair)]
	[InlineData(PartCategory.Skirt)]
	[InlineData(PartCategory.Veil)]
	[InlineData(PartCategory.CapeOrRibbon)]
	[InlineData(PartCategory.Accessory)]
	public void GravityBudgetAccountsForEverySegment(PartCategory category)
	{
		float[] lengths = [0.1f, 0.03f, 0.2f, 0.07f];
		var cumulativeAngle = 0f;
		var displacement = 0f;
		foreach (var length in lengths)
		{
			var p = AutoPhysicsPresets.Create(category, length, 0.1f, lengths.Length);
			Assert.True(p.TipMass > 0);
			cumulativeAngle += MathF.Asin(p.TipMass / (p.YawStiffness * p.Length));
			displacement += 2 * length * MathF.Sin(cumulativeAngle / 2);
		}
		Assert.InRange(displacement, 0, lengths.Sum() * AutoPhysicsPresets.MaxSteadyTipFraction);
	}

	[Fact]
	public void AdjacentWeightsKeepEdgesWithinTenPercentUnderSmallBends()
	{
		float[] fractions = [0, 0.33f, 0.66f, 1];
		var bend = AutoPhysicsPresets.ConeLimit(PartCategory.Veil, 1, false);
		Vector3 Bend(Vector3 point, int index)
		{
			var pivot = new Vector3(0, 0, -0.1f * index);
			return pivot + Vector3.Transform(point - pivot, Quaternion.CreateFromAxisAngle(Vector3.UnitX, bend * index));
		}
		Vector3 Skin(Vector3 point)
		{
			var progress = -point.Z / 0.30f;
			var weights = PatchAutoPhysics.StripBasis([0, 1, 2], [3, 4, 5], fractions, fractions, point.X / 0.04f, progress);
			return weights.Aggregate(Vector3.Zero, (sum, w) => sum + w.Weight * Bend(point, (int)w.Index % 3));
		}
		for (var row = 0; row < 30; row++)
		for (var col = 0; col < 4; col++)
		{
			var a = new Vector3(0.01f * col, 0, -0.01f * row);
			foreach (var delta in new[] { new Vector3(0.01f, 0, 0), new Vector3(0, 0, -0.01f) })
				Assert.InRange(Vector3.Distance(Skin(a), Skin(a + delta)) / delta.Length(), 0.9f, 1.1f);
		}
	}

	[Fact]
	public void RestAndAnAnimatedDonorPreserveSkinOnARebasedBone()
	{
		var donorWorld = Matrix4x4.CreateRotationY(0.73f) * Matrix4x4.CreateTranslation(1, 2, 3);
		var relative = Matrix4x4.CreateTranslation(0.3f, -0.2f, 0.15f);
		var newWorld = relative * donorWorld;
		var donorInverse = Matrix4x4.CreateRotationZ(0.17f) * Matrix4x4.CreateTranslation(0.1f, -0.2f, 0.35f);
		var newInverse = PatchAutoPhysics.NewInverseBind(donorInverse, donorWorld, newWorld);
		var position = new Vector3(0.23f, -0.41f, 0.31f);
		foreach (var pose in new[] { donorWorld, Matrix4x4.CreateRotationX(-0.39f) * Matrix4x4.CreateTranslation(-2, 3, 1) })
		{
			var before = Vector3.Transform(position, donorInverse * pose);
			var after = Vector3.Transform(position, newInverse * relative * pose);
			Assert.InRange(Vector3.Distance(before, after), 0, 0.000001f);
		}
	}

	[Fact]
	public void MergeKeepsOldRecordOrderParametersAndExternalAnchors()
	{
		var p = AutoPhysicsPresets.Create(PartCategory.Skirt, 0.1f, 0.2f);
		SourceJiggleBoneFact Bone(int index, string name, int parent, string parentName) =>
			new(index, name, parent, parentName, p.Flags, [], new(1, 2, 3), p);
		var old = PhysBoneSpringRig.Serialize([Bone(20, "old_root", 2, "hips"), Bone(40, "old_tip", 20, "old_root")]);
		var added = new[] { Bone(20, "new_root", 2, "head"), Bone(30, "new_tip", 20, "new_root") };
		var merged = PhysBoneRigMerge.Merge([old], [added]);
		var bindings = PhysBoneSpringRig.ReadBindings(merged);
		Assert.Equal(new[] { "old_root", "old_tip", "new_root", "new_tip" }, bindings.Select(bone => bone.Name));
		Assert.Equal(new[] { -1, 0, -1, 2 }, bindings.Select(bone => bone.ParentIndex));
		for (var i = 0; i < 2; i++)
			Assert.Equal(old.AsSpan(32 + i * 148 + 16, 132).ToArray(), merged.AsSpan(32 + i * 148 + 16, 132).ToArray());
		Assert.Equal(merged, PhysBoneRigMerge.Merge([old], [added]));
	}

	[Fact]
	public void CompositeBackedInputIsRejectedBeforeWriting()
	{
		var entry = new PatchTocEntry(new(PatchUnitMeshReader.UnitTypeId, 0), "fixture", "fixture");
		var input = new PatchPhysicsInput(entry, new(entry, new byte[128], [], []), Unit() with { CompositeRef = 1, StreamInfoOffset = 0 },
			new("fixture", [], []));
		Assert.Contains("Composite-backed BoneInfo", Assert.Throws<InvalidDataException>(() => PatchAutoPhysics.AssertWritable(input)).Message);
	}

	private static UnitMeshModel Unit() => new(0, 0, 0, 0, 0, 0, 1, 1, 0, 0, UnitCustomizationInfo.Empty,
		[], [], [], [], [], [])
	{
		TransformInfo = new(0, 0, 0, [new([1, 0, 0, 0, 1, 0, 0, 0, 1], [1, 2, 3], [1, 1, 1], 0)],
			[new([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 2, 3, 1])], [new(1, 0)], [Hd2NameHash.Of("head")])
	};
}
