using System.Numerics;
using System.Text.Json;
using HD2SourceMigration.AutoPhysics;
using HD2SourceMigration.IasPackaging;
using Xunit;

namespace HD2SourceMigration.Tests;

public sealed class IasAutoStripTests
{
	[Fact]
	public void AlignsAdjacentColumnsAndKeepsTheirEndpoints()
	{
		var left = new GeometryChainBuilder.Chain([Vector3.Zero, Vector3.UnitY], [0f, 1f], 0);
		var right = new GeometryChainBuilder.Chain([Vector3.UnitX, new(1, 0.5f, 0.2f), new(1, 1, 0)], [0f, 0.5f, 1f], 0);
		var result = PatchAutoPhysics.AlignIasStrip(new([left, right], [], 0.001f));

		Assert.All(result.Chains, chain => Assert.Equal([0f, 1f], chain.Fractions));
		Assert.Equal([right.Points[0], right.Points[^1]], result.Chains[1].Points);
	}

	[Fact]
	public void StripWeightsInterpolateBothSidesAndRemainDeterministic()
	{
		static AutoSkinWeights.Influence[] Sample(float across)
			=> PatchAutoPhysics.IasStripBasis([0, 1], [2, 3], [0, 0.5f, 1], across, 0.25f);

		Assert.Equal(new AutoSkinWeights.Influence[] { new(0, 0.25f), new(1, 0.25f), new(2, 0.25f), new(3, 0.25f) }, Sample(0.5f));
		Assert.Equal(Sample(0.35f), Sample(0.35f));
		Assert.InRange(Sample(0.49f).Where(slot => slot.Index >= 2).Sum(slot => slot.Weight), 0.4899f, 0.4901f);
		Assert.InRange(Sample(0.51f).Where(slot => slot.Index >= 2).Sum(slot => slot.Weight), 0.5099f, 0.5101f);
	}

	[Fact]
	public void FullyReleasedBraidUsesBothGuideSegmentsEvenWithFourOriginalInfluences()
	{
		AutoSkinWeights.Influence[] source = [new(1, 0.50f), new(2, 0.25f), new(3, 0.125f), new(4, 0.125f)];
		AutoSkinWeights.Influence[] guide = [new(10, 0.75f), new(11, 0.25f)];
		var layout = new AutoSkinWeights.Layout(0, 1, 4, 2);

		Assert.Equal(source, AutoSkinWeights.BlendGuide(source, guide, 0, layout));
		Assert.Equal(guide, AutoSkinWeights.BlendGuide(source, guide, 1, layout));
		Assert.Equal(0, AutoSkinWeights.GuideTakeover(0.08f, 1));
		Assert.Equal(1, AutoSkinWeights.GuideTakeover(0.34f, 1));
		var transition = AutoSkinWeights.BlendGuide(source, guide, 0.5f, layout);
		Assert.Equal(4, transition.Length);
		Assert.Equal(1, transition.Sum(slot => slot.Weight), 3);
	}

	[Fact]
	public void FittedBraidSharesSectionsAcrossLodsAndKeepsScalpFixed()
	{
		var fractions = Enumerable.Range(0, 17).Select(i => i / 16f).ToArray();
		var axis = new Vector3(0, -0.5f, -1.5f);
		var chain = new GeometryChainBuilder.Chain(fractions.Select(t => t * axis).ToArray(), fractions, 0);
		var vertices = Enumerable.Range(0, 129).Select(i =>
			new AnalysisVertex(axis * (i / 128f) + Vector3.UnitX * 0.02f, Vector3.UnitX, [])).ToArray();
		var skin = Enumerable.Range(0, vertices.Length).ToDictionary(i => i, i =>
			new GeometryChainBuilder.SkinPoint(0, 0, i / 128f, i / 128f, 0, 0.2f, 1));
		GeometryChainBuilder.MeshPlan Lod(int lod) => new(new(lod, "0", "default", vertices, []), skin);
		var source = new GeometryChainBuilder.Result([chain], [Lod(0), Lod(1)], 1e-4f);
		var fit = PatchAutoPhysics.FitBraidGuide(source, Vector3.Zero);

		var guide = Assert.Single(fit.Chains);
		Assert.InRange(guide.Points.Length, 3, chain.Points.Length - 1);
		Assert.Equal(0, guide.Fractions[0]);
		Assert.Equal(1, guide.Fractions[^1]);
		Assert.All(guide.Fractions.Zip(guide.Fractions.Skip(1)), pair => Assert.True(pair.Second > pair.First));
		Assert.All(fit.Meshes, mesh =>
		{
			Assert.Equal(0f, mesh.Skin[0].GuideTakeover);
			Assert.Equal(1f, mesh.Skin[96].GuideTakeover);
		});
		Assert.Equal(fit.Meshes[0].Skin[16].GuideTakeover, fit.Meshes[1].Skin[16].GuideTakeover);
		Assert.Null(skin[16].GuideTakeover);
	}

	[Fact]
	public void BroadDrapeAddsTwoSideGuidesOnlyWhenTheMeshAndBoneBudgetSupportThem()
	{
		AnalysisBone[] bones = [new(0, "head", -1, Vector3.Zero), new(1, "neck", -1, -Vector3.UnitZ),
			new(2, "l_shoulder", -1, -Vector3.UnitX), new(3, "r_shoulder", -1, Vector3.UnitX),
			new(4, "l_foot", -1, Vector3.Zero), new(5, "l_ball", 4, Vector3.UnitY)];
		var chain = new GeometryChainBuilder.Chain([Vector3.Zero, -1.5f * Vector3.UnitZ, -2.8f * Vector3.UnitZ, -4 * Vector3.UnitZ, -5 * Vector3.UnitZ], [0f, .3f, .56f, .8f, 1f], 0);
		GeometryChainBuilder.Result Fit(float width, int capacity, bool overShoulder = false)
		{
			var vertices = (from height in Enumerable.Range(0, 41)
				from side in new[] { -width, width }
				from depth in new[] { -1.1f, -1.2f, -1.3f }
				select new AnalysisVertex(new(height == 20 && side < 0 && depth == -1.1f ? -side * 0.2f : side,
					depth, 0.85f - height * 0.10375f), Vector3.UnitY, [])).ToArray();
			var triangles = (from height in Enumerable.Range(0, 40)
				from side in new[] { 0, 3 }
				from depth in new[] { 0, 1 }
				let i = height * 6 + side + depth
				from tri in new[] { new AnalysisTriangle(i, i + 1, i + 6), new(i + 1, i + 7, i + 6) }
				select tri).ToArray();
			if (overShoulder)
			{
				var offset = vertices.Length;
				vertices = [.. vertices, .. vertices.Select(v => v with { Position = v.Position + 3 * Vector3.UnitY })];
				triangles = [.. triangles, .. triangles.Select(t => new AnalysisTriangle(t.A + offset, t.B + offset, t.C + offset))];
			}
			var skin = vertices.Select((_, i) => i).ToDictionary(i => i, i =>
				new GeometryChainBuilder.SkinPoint(0, 0, 0, 0, 0, 0, 1) { GuideTakeover = 0f });
			AnalysisMesh mesh = new(0, "0", "default", vertices, triangles);
			return PatchAutoPhysics.FitUpperHair(new([chain], [new(mesh, skin)], 0.0001f), new("test", bones, [mesh]), capacity);
		}
		var fit = Fit(0.7f, 15);
		Assert.Equal(3, fit.Chains.Length);
		Assert.True(fit.HasUpperHair);
		Assert.All(fit.Chains[1].Points, p => Assert.True(p.X < 0));
		Assert.All(fit.Chains[2].Points, p => Assert.True(p.X > 0));
		var plan = Assert.Single(fit.Meshes);
		Assert.Equal(0f, plan.Skin[0].Span!.Value.Mix);
		Assert.Equal(0, plan.Skin[plan.Skin.Count - 1].Span!.Value.ChainA);
		Assert.Equal(0, plan.Skin[0].SupportBlend);
		Assert.Equal(0, plan.Skin[plan.Skin.Count - 1].SupportBlend);
		var back = plan.Skin[12 * 6];
		Assert.Equal(1f, back.SupportBlend);
		Assert.InRange(back.HeadShare, 0.45f, 0.55f);
		var mid = plan.Skin.Count / 2 - 3;
		Assert.True(plan.Mesh.Vertices[mid].Position.X > 0);
		Assert.Equal(1, plan.Skin[mid].Span!.Value.ChainA);
		Assert.Equal(2, plan.Skin[mid + 3].Span!.Value.ChainA);
		Assert.True(plan.Skin[mid].Span!.Value.NodeA > 0);
		var front = Assert.Single(Fit(0.7f, 15, overShoulder: true).Meshes);
		Assert.Equal(1, front.Skin[front.Skin.Count - 6].Span!.Value.ChainA);
		Assert.Equal(2, front.Skin[front.Skin.Count - 1].Span!.Value.ChainA);
		Assert.False(Fit(0.7f, 14).HasUpperHair);
		Assert.False(Fit(0.10f, 15).HasUpperHair);
	}

	[Fact]
	public void UpperHairMergesSharedGuideSlotsBeforeApplyingTheFourSlotLimit()
	{
		AutoSkinWeights.Influence[] source = [new(1, .5f), new(2, .25f), new(3, .25f)];
		AutoSkinWeights.Influence[] target = [new(1, .5f), new(2, .25f), new(4, .25f)];
		Assert.Equal(new AutoSkinWeights.Influence[] { new(1, .5f), new(2, .25f), new(3, .125f), new(4, .125f) },
			AutoSkinWeights.BlendGuide(source, target, .5f, new(0, 1, 4, 2)));
	}

	[Theory]
	[InlineData(2, 0.30f)]
	[InlineData(3, 0.48f)]
	[InlineData(4, 0.4375f)]
	public void SupportedHairPreservesEachDonorWhileInterpolatingAdjacentSections(int donors, float mix)
	{
		float[] weights = [0.5f, 0.25f, 0.1875f, 0.0625f];
		var source = weights.Take(donors).Select((w, i) => new AutoSkinWeights.Influence((uint)i, w)).ToArray();
		var pairs = source.Select(s => (s.Index * 2, s.Index * 2 + 1)).ToArray();
		var result = AutoSkinWeights.InterpolateSupports(source, pairs, mix, new(0, 1, 4, 2));
		Assert.InRange(result.Length, donors, 4);
		Assert.All(source, s => Assert.Equal(s.Weight, result.Where(r => r.Index / 2 == s.Index).Sum(r => r.Weight)));
		Assert.InRange(Math.Abs(result.Where(r => r.Index % 2 == 1).Sum(r => r.Weight) -
			source.Sum(s => s.Weight) * mix), 0f, 0.0005f);
	}

	[Fact]
	public void PoseDriversUseOnlyIndependentSupportedRootsAndHaveZeroOutputAtRest()
	{
		AnalysisBone[] bones = [new(0, "chest", -1, Vector3.Zero), new(1, "head", 0, Vector3.UnitZ)];
		var identity = new HD2ModAdaptation.PatchReconstruction.UnitMesh.UnitTransformMatrix(
			[1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
		var bind = HD2ModAdaptation.PatchReconstruction.UnitMesh.UnitTransformInfo.Empty with { Matrices = [identity, identity] };
		var braid = Column(0, 0) with { SupportedHair = true };
		var rules = IasAutoPhysicsPresets.HairPoseRules([braid, Column(1, 1) with { SupportedHair = true, HeadGuide = true }],
			new("hair", bones, []), bind);
		var rule = JsonSerializer.SerializeToElement(Assert.Single(rules));
		Assert.Equal(braid.Bones[0], rule.GetProperty("target").GetString());
		Assert.Equal(1f, rule.GetProperty("neutral")[0].GetSingle());
		Assert.All(rule.GetProperty("axes").EnumerateArray(), axis =>
			Assert.All(axis.GetProperty("points")[1][1].EnumerateArray(), v => Assert.Equal(0f, v.GetSingle())));
	}

	[Fact]
	public void AuthoringUsesGlobalConeAndOnlyFiltersOverlappingCapsule()
	{
		const uint nearLayer = 1u << 20;
		const uint farLayer = 1u << 21;
		var near = new IasAutoPhysicsPresets.BodyCapsule("near", new(0, "hips", -1, Vector3.Zero),
			new(1, "spine", 0, Vector3.UnitY), 0.2f, nearLayer);
		var far = new IasAutoPhysicsPresets.BodyCapsule("far", new(2, "chest", -1, Vector3.UnitX),
			new(3, "neck", 2, Vector3.One), 0.2f, farLayer);
		var author = JsonSerializer.SerializeToElement(IasAutoPhysicsPresets.Chain(Column(0, 0), [near, far]));
		Assert.False(author.GetProperty("local_bend").GetBoolean());
		Assert.Equal(-4, author.GetProperty("gravity")[2].GetSingle());
		var joint = author.GetProperty("joints")[1];
		Assert.Equal(MathF.PI / 12, joint.GetProperty("limit_angle").GetSingle(), 6);
		Assert.True(joint.GetProperty("override_collision_filter").GetBoolean());
		Assert.Equal(farLayer, joint.GetProperty("collision_mask").GetUInt32());
		Assert.False(author.GetProperty("joints")[0].GetProperty("override_collision_filter").GetBoolean());
	}

	[Fact]
	public void LinksAdjacentColumnsOnlyWithinTheirOriginalBoneGroup()
	{
		var first = Column(0, 0);
		var second = Column(0, 1);
		var chains = new[] { Column(1, 1), Column(0, 3), second, first };
		var link = Assert.Single(IasAutoPhysicsPresets.StripLinks(chains));
		var author = JsonSerializer.SerializeToElement(link);
		Assert.Equal(first.Bones[0], author.GetProperty("chain_a").GetString());
		Assert.Equal(second.Bones[0], author.GetProperty("chain_b").GetString());
		Assert.Equal(1, author.GetProperty("flags").GetInt32());
		Assert.Equal(JsonSerializer.Serialize(IasAutoPhysicsPresets.StripLinks(chains)),
			JsonSerializer.Serialize(IasAutoPhysicsPresets.StripLinks(chains.Reverse())));
	}

	private static IasAutoChain Column(int anchor, int column) => new("strip", PartCategory.LongHair,
		[$"root_{anchor}_{column}", $"tip_{anchor}_{column}"], [0.01f], 0)
	{
		Anchor = anchor,
		Column = column,
		StripPoints = [new(column, 1, 0), new(column, 0.5f, 0)],
	};
}
