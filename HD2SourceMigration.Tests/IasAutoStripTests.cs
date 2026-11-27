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
