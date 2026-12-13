using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Segmentation;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IasBodygroupTests
{
	[Theory]
	[InlineData("⭐光翼")]
	[InlineData("Wings")]
	public void EveryWingChoiceRetainsFixedRightArmAndLeavesEyesIndependent(string name)
	{
		var planner = new IasBodygroups();
		var arm = Mesh(3, 0, 4, BodyRegion.RightArm) with { Kind = MeshGroupKind.BodyPart, SourceVariantCount = 1 };
		var face = Mesh(0, 0, 0) with { Kind = MeshGroupKind.BodyPart, SourceVariantCount = 1 };
		var bound = planner.Bind([Part("脸", "face"), Part(name, "a", "b", ""), Part("眼饰", "frame", "")],
			[face, Mesh(1, 0, 1), Mesh(1, 1, 2), Mesh(2, 0, 3), arm]);
		var eyes = planner.SplitEyewear(bound, _ => true, out _);
		var split = planner.SplitWings(eyes, _ => true, _ => false, out _);
		Assert.Equal([0], split.Where(g => g.Region == BodyRegion.Head).SelectMany(g => g.TriangleIndices));
		Assert.Equal(2, planner.Plan(BodyRegion.TorsoArmor).Count());
		var geometry = new SourceGeometry([], Enumerable.Range(0, 5)
			.Select(i => new SourceTriangle(3 * i, 3 * i + 1, 3 * i + 2, 0)).ToArray(), []);
		var combined = arm with { TriangleIndices = [1, 2, 4] };
		var choices = planner.Plan(BodyRegion.RightArm).Select(v => planner.SelectMesh(combined, v, geometry)).ToArray();
		Assert.Equal(3, choices.Length);
		Assert.Equal([1, 4], choices[0].TriangleIndices);
		Assert.Equal([2, 4], choices[1].TriangleIndices);
		Assert.Equal([4], choices[2].TriangleIndices);
		Assert.Equal(arm.VertexIndices, choices[2].VertexIndices);
	}

	[Fact]
	public void OccupiedMissingOrIncompatibleArmDoesNotConsumeWings()
	{
		var planner = new IasBodygroups();
		var face = Mesh(0, 0, 0) with { Kind = MeshGroupKind.BodyPart, SourceVariantCount = 1 };
		var arm = face with { Region = BodyRegion.RightArm, TriangleIndices = [2] };
		var wing = Mesh(1, 0, 1);
		SourceBodyPart[] parts = [Part("face", "f"), Part("光翼", "w", ""), Part("袖口", "s", "")];
		var bound = planner.Bind(parts, [face, wing]);
		Assert.Same(bound, planner.SplitWings(bound, _ => true, _ => false, out _));
		bound = planner.Bind(parts, [face, wing, arm]);
		Assert.Same(bound, planner.SplitWings(bound, _ => false, _ => false, out _));
		Assert.Same(bound, planner.SplitWings(bound, _ => true, g => g.Region == BodyRegion.RightArm, out _));
		Assert.Same(bound, planner.SplitWings(bound, _ => true, g => g.Region == BodyRegion.Head, out _));
		bound = planner.Bind(parts, [face, wing, arm, Mesh(2, 0, 3, BodyRegion.RightArm)]);
		Assert.Same(bound, planner.SplitWings(bound, _ => true, _ => false, out _));
		Assert.Equal("袖口", planner.SlotName(BodyRegion.RightArm));
		Assert.Equal("光翼", planner.SlotName(BodyRegion.Head));
	}

	[Theory]
	[InlineData("⭐眼饰")]
	[InlineData("Glasses")]
	public void EyewearKeepsItsOwnDefaultAlternateAndBlank(string name)
	{
		var planner = new IasBodygroups();
		var bound = planner.Bind([Part("发型", "long", "short"), Part(name, "frame", "mask", "")],
			[Mesh(0, 0, 0), Mesh(0, 1, 1), Mesh(1, 0, 2), Mesh(1, 1, 3)]);
		var split = planner.SplitEyewear(bound, _ => true, out _);
		Assert.Equal([0, 1], split.Where(g => g.Region == BodyRegion.Head).SelectMany(g => g.TriangleIndices));
		var armor = split.Where(g => g.Region == BodyRegion.TorsoArmor).ToArray();
		Assert.Equal([2, 3], armor.SelectMany(g => g.TriangleIndices));
		var all = armor[0] with { TriangleIndices = [2, 3] };
		var geometry = new SourceGeometry([], [new(0,1,2,0), new(3,4,5,0), new(6,7,8,1), new(9,10,11,1)], []);
		var variants = planner.Plan(BodyRegion.TorsoArmor).Select(v => planner.SelectMesh(all, v, geometry)).ToArray();
		Assert.Equal(3, variants.Length);
		Assert.Equal([2], variants[0].TriangleIndices);
		Assert.Equal([3], variants[1].TriangleIndices);
		Assert.Empty(variants[2].TriangleIndices);
		Assert.Equal(2, planner.Plan(BodyRegion.Head).Count());
	}

	[Fact]
	public void AmbiguousOrAnimatedEyewearStaysOnHead()
	{
		var planner = new IasBodygroups();
		var groups = new[] { Mesh(0, 0, 0), Mesh(1, 0, 1), Mesh(1, 1, 2) };
		var bound = planner.Bind([Part("眼镜", "a", ""), Part("眼饰", "b", "c", "")], groups);
		Assert.Same(bound, planner.SplitEyewear(bound, _ => true, out _));
		bound = planner.Bind([Part("发结", "a", ""), Part("眼饰", "b", "c", "")], groups);
		Assert.Same(bound, planner.SplitEyewear(bound, g => g.SourceModelIndex == 0, out _));
		Assert.Empty(planner.Plan(BodyRegion.TorsoArmor));
	}

	[Fact]
	public void ArmorNeedsTwoOwnedDisjointSlots()
	{
		Dictionary<string, HashSet<ulong>> slots = new() { ["Torso"] = [1], ["Torso_Armor"] = [2] };
		HashSet<ulong> stock = [1, 2, 3];
		Assert.True(VpkExtractor.HasSpareArmor(stock, stock, slots));
		Assert.False(VpkExtractor.HasSpareArmor(stock, new HashSet<ulong> { 2 }, slots));
		Assert.False(VpkExtractor.HasSpareArmor(new HashSet<ulong> { 1 }, stock, slots));
		slots["RightArm"] = [2];
		Assert.False(VpkExtractor.HasSpareArmor(stock, stock, slots));
	}

	[Fact]
	public void BlankAndMaterialSwitchCollapseButAnotherMeshWithSameMaterialSurvives()
	{
		var geometry = new SourceGeometry([], [new(0, 1, 2, 0), new(3, 4, 5, 1), new(6, 7, 8, 1)], []);
		var original = Mesh(0, 0, 0) with { TriangleIndices = [0, 1] };
		IasMaterialChoice[] choices = [new(0, "关", new HashSet<int> { 1 }, false)];
		Assert.True(IasBodygroups.DuplicatesVisibility(Mesh(0, 0, 0), original, geometry, new HashSet<int>(), choices));
		Assert.False(IasBodygroups.DuplicatesVisibility(original with { TriangleIndices = [0, 2] },
			original, geometry, new HashSet<int>(), choices));
	}

	private static SourceBodyPart Part(string name, params string[] models) =>
		new(name, models.Select(m => new SourceBodyPartModel(m, m.Length == 0 ? 0 : 3, 0, [])).ToArray());

	private static MeshGroup Mesh(int part, int model, int triangle, BodyRegion region = BodyRegion.Head) =>
		new("mesh", MeshGroupKind.Component, region, part, 2, [triangle], [triangle * 3, triangle * 3 + 1, triangle * 3 + 2])
			{ SourceModelIndex = model };

	[Fact]
	public void SameMaterialStylesReplaceGeometryAndKeepFixedTriangles()
	{
		var planner = new IasBodygroups();
		var groups = planner.Bind([Part("发型", "original", "", "short_hair.smd", ""), Part("表情", "", "")],
			[Mesh(0, 0, 0), Mesh(0, 2, 1, BodyRegion.Chest)]);
		Assert.All(groups, g => Assert.Equal(BodyRegion.Head, g.Region));
		var geometry = new SourceGeometry([], [new(0, 1, 2, 4), new(3, 4, 5, 4), new(6, 7, 8, 4)], []);
		var all = Mesh(0, 0, 0) with { TriangleIndices = [0, 1, 2] };
		var looks = planner.Plan(BodyRegion.Head).ToArray();
		Assert.Equal(["默认", "发型 · 关闭", "发型 · short hair"], looks.Select(l => l.Name));
		Assert.Equal([0, 2], planner.SelectMesh(all, looks[0], geometry).TriangleIndices);
		Assert.Equal([2], planner.SelectMesh(all, looks[1], geometry).TriangleIndices);
		var alternate = planner.SelectMesh(all, looks[2], geometry);
		Assert.Equal([1, 2], alternate.TriangleIndices);
		Assert.Equal([3, 4, 5, 6, 7, 8], alternate.VertexIndices);
		Assert.Empty(planner.Plan(BodyRegion.Chest));
	}

	[Fact]
	public void BlankDefaultCanLeaveTheEntireSlotEmpty()
	{
		var planner = new IasBodygroups();
		var group = Mesh(0, 1, 0);
		planner.Bind([Part("配饰", "", "on")], [group]);
		var geometry = new SourceGeometry([], [new(0, 1, 2, 0)], []);
		var looks = planner.Plan(BodyRegion.Head).ToArray();
		Assert.Empty(planner.SelectMesh(group, looks[0], geometry).TriangleIndices);
		Assert.Equal([0], planner.SelectMesh(group, looks[1], geometry).TriangleIndices);
	}

	[Fact]
	public void BlankFirstAndBlankLastAreToggledTogether()
	{
		var planner = new IasBodygroups();
		planner.Bind([Part("A", "", "on"), Part("B", "on", "")], [Mesh(0, 1, 0), Mesh(1, 0, 1)]);
		var looks = planner.Plan(BodyRegion.Head).ToArray();
		Assert.Equal(2, looks.Length);
		Assert.Equal(1, Assert.Single(looks[0].Parts).SourceBodyPartIndex);
		Assert.Equal(0, Assert.Single(looks[1].Parts).SourceBodyPartIndex);
	}

	[Fact]
	public void StylesHaveLinearCoverageAndOnlyBoundedPairings()
	{
		var planner = new IasBodygroups();
		var models = Enumerable.Range(0, 7).Select(i => $"style{i}").ToArray();
		var groups = Enumerable.Range(0, 13).Select(i => Mesh(i / 7, i % 7, i)).ToArray();
		planner.Bind([Part("A", models), Part("B", models[..6])], groups);
		var looks = planner.Plan(BodyRegion.Head).ToArray();
		Assert.Equal(12, looks.Count(l => l.Priority < 3));
		Assert.Equal(2, looks.Count(l => l.Priority == 3));
		Assert.Equal(13, looks.SelectMany(l => l.Parts).Distinct().Count());
		Assert.All(looks, l => Assert.Equal(2, l.Parts.Count));
	}

	[Fact]
	public void SingleModelAndEmptyControlsProduceNoExtraChoice()
	{
		var planner = new IasBodygroups();
		var fixedMesh = Mesh(0, 0, 0) with { Kind = MeshGroupKind.BodyPart, SourceVariantCount = 1 };
		Assert.Same(fixedMesh, Assert.Single(planner.Bind([Part("body", "fixed"), Part("face", "", "")], [fixedMesh])));
		Assert.Empty(planner.Plan(BodyRegion.Head));
	}
}
