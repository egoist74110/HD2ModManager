using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public sealed class IasMaterialVisibilityTests
{
	[Fact]
	public void ReorderingSwitchSourcesPreservesRetryIdsAndDefaultState()
	{
		VpkComponentSwitch[] switches = [new("b.vpk", "袖口", ["sleeve"]), new("a.vpk", "帽子", ["hat"])];
		static IasMaterialVisibility Plan(VpkComponentSwitch[] inputs) =>
			new(IasMaterialVisibility.FromSwitches(["hat", "sleeve"], inputs).ToArray());
		var before = Plan(switches);
		var after = Plan([.. switches.Reverse()]);
		Assert.Empty(before.DefaultHidden);
		Assert.Empty(after.DefaultHidden);
		Assert.Equal(before.Choices().Select(c => (c.Id, c.Name)), after.Choices().Select(c => (c.Id, c.Name)));
		Assert.True(after.Choices().Single(c => c.Id == 1).Hidden.SetEquals([1]));
	}

	[Fact]
	public void VpkSwitchesHideOnlyMatchingSlotsAndCollapseDuplicates()
	{
		var options = IasMaterialVisibility.FromSwitches(["a/ear", "body", @"b\EAR.vmt"],
			[new("a", "附加材质A 兽耳", ["ear"]), new("b", "重复", ["EAR"]), new("c", "无关", ["tail"])]);
		var plan = new IasMaterialVisibility(options.ToArray());
		Assert.Empty(plan.DefaultHidden);
		var choice = Assert.Single(plan.Choices());
		Assert.Equal("兽耳（关）", choice.Name);
		Assert.True(choice.Hidden.SetEquals([0, 2]));
	}

	[Fact]
	public void ExclusiveOutfitsAndAccessoryOptionsUseTheSourceDefaults()
	{
		var plan = new IasMaterialVisibility([
			new("红金旗袍", [1, 2, 5], "切换旗袍", true),
			new("蓝金旗袍", [3, 4, 5], "切换旗袍", false),
			new("披帛", [2, 4], null, true),
			new("耳饰", [6], null, false),
		]);

		Assert.Equal("红金旗袍", plan.DefaultNameFor([1, 2, 3]));
		Assert.Equal("耳饰（关）", plan.DefaultNameFor([3]));
		Assert.Null(plan.DefaultNameFor([2, 3]));
		Assert.Equal([3, 4, 6], plan.DefaultHidden.Order());
		var choices = plan.Choices().ToArray();
		Assert.Equal(["蓝金旗袍", "披帛（关）", "耳饰（开）"], choices.Select(choice => choice.Name));
		Assert.Equal([1, 2, 6], choices[0].Hidden.Order());
		Assert.Equal([2, 3, 4, 6], choices[1].Hidden.Order());
		Assert.Equal([3, 4], choices[2].Hidden.Order());
	}

	[Fact]
	public void DefaultEnabledZipperOffersAnOffChoiceAndKeepsSharedVertices()
	{
		var plan = new IasMaterialVisibility([new("前拉链", [7], null, true)]);
		var template = new RetargetedVertex(default, new(0, 0, 1), 0, 0, []);
		var mesh = new RetargetedMesh([template, template with { U = .3f }, template with { U = .6f }, template with { U = 1 }],
			[new(7, [(0, 1, 2)]), new(8, [(3, 2, 1)])]);

		Assert.Equal("前拉链（开）", plan.DefaultNameFor([0]));
		Assert.Same(mesh, IasMaterialVisibility.Apply(mesh, plan.DefaultHidden));
		var choice = Assert.Single(plan.Choices());
		Assert.Equal("前拉链（关）", choice.Name);
		var filtered = IasMaterialVisibility.Apply(mesh, choice.Hidden);
		Assert.Equal([1f, .6f, .3f], filtered.Vertices.Select(vertex => vertex.U));
		var section = Assert.Single(filtered.Sections);
		Assert.Equal(8, section.SourceMaterialIndex);
		Assert.Equal((0, 1, 2), Assert.Single(section.Triangles));
		Assert.Empty(IasMaterialVisibility.Apply(mesh, new HashSet<int> { 7, 8 }).Vertices);
		Assert.Equal(2, mesh.TriangleCount);
	}
}
