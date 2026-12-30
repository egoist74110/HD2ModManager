using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public sealed class IasMaterialVisibilityTests
{
	[Fact]
	public void CentralOrnamentCanSpanClaviclesButPairedCuffsStaySeparate()
	{
		var geometry = new HD2SourceModel.SourceGeometry([], [new(0, 1, 2, 0), new(2, 3, 0, 0), new(4, 5, 6, 1)], []);
		BodyRegion[] slots = [BodyRegion.Chest, BodyRegion.LeftArm, BodyRegion.Chest, BodyRegion.RightArm,
			BodyRegion.LeftArm, BodyRegion.RightArm, BodyRegion.RightArm];
		PmxAccessoryRegions.Refine(geometry, [new("饰品", [0, 1], null, true) { InferredPart = true }], slots);
		Assert.All(slots.Take(4), region => Assert.Equal(BodyRegion.Chest, region));
		Assert.Equal(BodyRegion.LeftArm, slots[4]);
	}

	[Theory]
	[InlineData(true, false, BodyRegion.Chest)]
	[InlineData(false, false, BodyRegion.LeftArm)]
	[InlineData(true, true, BodyRegion.LeftArm)]
	public void DetachedInferredAccessoryFollowsItsMajoritySlot(bool inferred, bool connected, BodyRegion expected)
	{
		var geometry = new HD2SourceModel.SourceGeometry([], [new(0, 1, 2, 0), new(connected ? 2 : 3, 4, 5, 1)], []);
		BodyRegion[] slots = [BodyRegion.Chest, BodyRegion.Chest, BodyRegion.LeftArm,
			BodyRegion.Head, BodyRegion.Head, BodyRegion.Head];
		PmxAccessoryRegions.Refine(geometry, [new("配件", [0], null, true) { InferredPart = inferred }], slots);
		Assert.Equal(expected, slots[2]);
	}

	[Fact]
	public void PartPresetsWearExactlyTheChosenItemsAndKeepOutfitOptions()
	{
		var plan = new IasMaterialVisibility([
			new("发带", [0], null, true), new("耳饰", [1], null, false), new("别处", [9], null, false),
			new("白帽", [3], "帽子", true), new("黑帽", [4], "帽子", false)
		]);
		var materials = new HashSet<int> { 0, 1, 3, 4, 5 };
		Assert.Equal(["发带", "耳饰"], plan.PartItems(materials).Select(item => item.Name));

		var choices = plan.PresetChoices(BodyRegion.Head, materials,
		[
			new("Head", null, [1]), new("Head", "全戴上", [0, 1]), new("Head", null, []),
			new("Head", "和默认一样", [0]), new("Hips", "别的部位", [1])
		]).ToArray();

		Assert.Equal(["耳饰", "全戴上", "不穿戴", "黑帽"], choices.Select(choice => choice.Name));
		Assert.True(choices[0].Hidden.SetEquals([0, 4, 9]));
		Assert.True(choices[1].Hidden.SetEquals([4, 9]));
		Assert.True(choices[2].Hidden.SetEquals([0, 1, 4, 9]));
		Assert.Equal(3, choices.Count(choice => choice.Preset));
		Assert.Equal(choices.Length, choices.Select(choice => choice.Id).Distinct().Count());
	}

	[Fact]
	public void ChosenOutfitsBecomeOptionsInsideEachPartMenu()
	{
		var visibility = new IasMaterialVisibility([
			new("红", [0], "outfit", true), new("蓝", [2], "outfit", false), new("挂件", [1], null, true),
		]) { WholeLooks = new HashSet<int> { 1 } };
		var materials = new HashSet<int> { 0, 1, 2 };
		IasPartPreset[] presets =
		[
			new("Hips", null, [2], 1, Default: true),
			new("Hips", null, [2], null),
			new("Hips", null, [], 1),
		];
		var fallback = visibility.DefaultHiddenFor(BodyRegion.Hips, materials, presets);
		Assert.Equal([0], fallback.Order());
		Assert.Equal("蓝·默认", visibility.DefaultLabel(BodyRegion.Hips, presets));
		var choices = visibility.PresetChoices(BodyRegion.Hips, materials, presets).ToArray();
		Assert.Equal(["红·默认", "蓝·不穿戴"], choices.Select(choice => choice.Name));
		Assert.All(choices, choice => Assert.False(choice.Exclusive));

		// 旧记录没有默认项，整套外观照旧单独切换。
		var legacy = visibility.PresetChoices(BodyRegion.Hips, materials, [new("Hips", null, [])]).ToArray();
		Assert.Equal(["不穿戴", "蓝"], legacy.Select(choice => choice.Name));
		Assert.True(legacy[1].Exclusive);
	}

	[Fact]
	public void PartPreviewKeepsOnePiecePerPartAndSourceMaterial()
	{
		var vertex = new RetargetedVertex(new(1, 2, 3), new(0, 0, 1), .25f, .5f, []);
		var mesh = new RetargetedMesh([vertex, vertex with { Position = new(4, 5, 6) }, vertex],
			[new(3, [(0, 1, 2)]), new(8, [(2, 1, 0)]), new(3, [(1, 2, 0)])]);
		var preview = IasPartPreview.Build([("Hips", mesh)], new Dictionary<int, ulong> { [3] = 30 });
		Assert.Equal([("Hips", 3), ("Hips", 8)], preview.Pieces);
		Assert.Equal(6, preview.Model.Meshes[0].Indices.Length);
		Assert.Equal(30ul, preview.Model.Meshes[0].MaterialId);
		Assert.Equal((.25f, .5f), preview.Model.Meshes[0].TextureCoordinates[0]);
		Assert.Equal(6, preview.Model.Max.Z);
	}

	[Fact]
	public void PartRecordsCountVisibleMaterialsOnEveryMeshCopy()
	{
		var part = new IasPart("Hips", "腰胯", 10, [0, 1, 2], [2], [new(7, "挂件", false, [1])]);
		Assert.Equal(10, part.Records(part.DefaultWorn));
		Assert.Equal(20, part.Records([7]));
	}

	[Fact]
	public void InferredHiddenAndVisibleAccessoriesDoNotInvertEachOther()
	{
		var plan = new IasMaterialVisibility([
			new("眼镜", [0], null, true) { InferredPart = true },
			new("镜片", [1], null, true) { InferredPart = true },
			new("吊坠", [2], null, false) { InferredPart = true }
		]);
		var choices = plan.SlotChoices(BodyRegion.Head, new HashSet<int> { 0, 1, 2 }).ToArray();
		Assert.True(plan.DefaultHidden.SetEquals([2]));
		Assert.Equal(2, choices.Length);
		Assert.True(choices[0].Hidden.SetEquals([0, 1, 2]));
		Assert.Empty(choices[1].Hidden);
	}

	[Fact]
	public void OneHeadChoiceSwapsMixedDefaultsAndPreservesExclusiveOutfits()
	{
		var plan = new IasMaterialVisibility([
			new("发带", [0], null, true), new("耳饰", [1], null, false),
			new("蝴蝶结", [2], null, true), new("白帽", [3], "帽子", true),
			new("黑帽", [4], "帽子", false)
		]);
		Assert.True(plan.DefaultHidden.SetEquals([1, 4]));
		var choices = plan.SlotChoices(BodyRegion.Head, new HashSet<int> { 0, 1, 2, 3, 4 }).ToArray();
		Assert.Equal(["头部（切换）", "黑帽"], choices.Select(c => c.Name));
		Assert.True(choices[0].Hidden.SetEquals([0, 2, 4]));
		Assert.True(choices[1].Hidden.SetEquals([1, 3]));
		Assert.Equal(4, choices[1].Id);
	}

	[Fact]
	public void SharedMaterialsProduceOneIndependentChoicePerSlot()
	{
		var plan = new IasMaterialVisibility([
			new("左", [0], null, true), new("右", [1], null, true),
			new("两侧", [2, 3], null, true), new("未使用", [9], null, true)
		]);
		var left = Assert.Single(plan.SlotChoices(BodyRegion.LeftLeg, new HashSet<int> { 0, 2 }));
		var right = Assert.Single(plan.SlotChoices(BodyRegion.RightLeg, new HashSet<int> { 1, 2 }));
		Assert.NotEqual(left.Id, right.Id);
		Assert.True(left.Hidden.SetEquals([0, 2, 3]));
		Assert.True(right.Hidden.SetEquals([1, 2, 3]));
		Assert.Empty(plan.DefaultHidden);
		Assert.Empty(plan.SlotChoices(BodyRegion.Head, new HashSet<int> { 4 }));
	}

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
