using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IasSourceBoneBudgetTests
{
	[Fact]
	public void 物理链沿原导出顺序延伸且只纳入域内有权重的分支()
	{
		const int native = 100;
		var extras = new RetargetExtraBone[]
		{
			new("root", 10, 7, Vec3.Zero),
			new("z_first_child", 11, native, Vec3.Zero),
			new("a_side_branch", 12, native, Vec3.Zero),
			new("first_tip_parent", 13, native + 1, Vec3.Zero),
			new("head_only_branch", 14, native, Vec3.Zero),
		};

		var body = IasSourceBoneBudget.ActiveChains(extras, native, new HashSet<uint> { 10, 12, 13 });
		Assert.Equal(new uint[] { 10, 11, 13 }, body[10]);
		Assert.Same(body[10], body[13]);
		Assert.Equal(new uint[] { 12 }, body[12]);
		Assert.False(body.ContainsKey(14));

		var head = IasSourceBoneBudget.ActiveChains(extras, native, new HashSet<uint> { 14 });
		Assert.Equal(new uint[] { 10, 14 }, head[14]);
		Assert.False(head.ContainsKey(13));
	}

	[Fact]
	public void 共享预算允许时先缩短长链再删除整条轻链()
	{
		const int native = 252;
		var result = Input([
			new("long_chain", 10, 7, Vec3.Zero),
			new("long_chain_leaf", 11, native, Vec3.Zero),
			new("light_chain", 12, 7, Vec3.Zero),
		], native);
		var geometry = new SourceGeometry([
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(1, 1), default, default),
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(2, .1f), new(7, .9f), default),
		], [], []);

		var fitted = IasSourceBoneBudget.Fit(result, geometry, [new([0, 1], false)], native, true, default,
			preservePhysicsBranches: true);

		Assert.Equal(new[] { "long_chain", "light_chain" }, fitted.ExtraBones.Select(bone => bone.Name));
		Assert.Equal(native, fitted.JiggleWeightTargets[1]);
		Assert.Equal(native + 1, fitted.JiggleWeightTargets[2]);
	}

	[Fact]
	public void 跨部件共用权重映射并保留主骨和较重的附属骨()
	{
		const int native = 252;
		var extras = new RetargetExtraBone[]
		{
			new("root", 10, 7, new(1, 0, 0)),
			new("light", 11, 252, new(2, 0, 0)),
			new("heavy", 12, 252, new(1, 0, 1)),
			new("another_unit", 13, 9, new(0, 0, 1)),
		};
		var result = Input(extras, native);
		var geometry = new SourceGeometry(
			[
				new(Vec3.Zero, Vec3.Zero, 0, 0, new(0, 1), default, default),
				new(Vec3.Zero, Vec3.Zero, 0, 0, new(1, .1f), new(9, .9f), default),
				new(Vec3.Zero, Vec3.Zero, 0, 0, new(2, 1), default, default),
				new(Vec3.Zero, Vec3.Zero, 0, 0, new(3, 1), default, default),
			], [], []);
		var fitted = IasSourceBoneBudget.Fit(result, geometry, [new([0, 1, 2], false), new([1], false), new([3], true)], native, true, default);

		Assert.Equal(new[] { "root", "heavy", "another_unit" }, fitted.ExtraBones.Select(bone => bone.Name));
		Assert.Equal(new[] { 7, 252, 9 }, fitted.ExtraBones.Select(bone => bone.ParentIndex));
		Assert.Equal(new[] { 252, 252, 253, 254 }, Enumerable.Range(0, 4).Select(i => fitted.JiggleWeightTargets[i]));
		var families = IasSourceBoneBudget.CompleteFamilies(fitted.ExtraBones, native);
		Assert.Equal(new uint[] { 10, 12 }, families[10]);
		Assert.Equal(families[10], families[12]);
		Assert.Equal(new uint[] { 13 }, families[13]);
		Assert.Same(result.Output, fitted.Output);
		Assert.Same(result.Resolved, fitted.Resolved);
	}

	[Fact]
	public void 恰好能容纳附属骨和末端时保留原重定向结果()
	{
		var result = Input([new("leaf", 1, 5, Vec3.Zero)], 254);
		var geometry = new SourceGeometry([new(Vec3.Zero, Vec3.Zero, 0, 0, new(0, 1), default, default)], [], []);
		Assert.Same(result, IasSourceBoneBudget.Fit(result, geometry, [new([0], true)], 254, true, default));
		var withDonorBone = IasSourceBoneBudget.Fit(result, geometry, [new([0], true, DonorOnlyBones: 1)], 254, true, default);
		Assert.Empty(withDonorBone.ExtraBones);
		Assert.Equal(5, withDonorBone.JiggleWeightTargets[0]);
	}

	[Fact]
	public void 一根链分别用于头和身体时计入两端所需末端骨()
	{
		const int native = 253;
		var result = Input([new("root", 1, 5, Vec3.Zero), new("child", 2, native, new(1, 0, 0))], native);
		var geometry = new SourceGeometry(
			[
				new(Vec3.Zero, Vec3.Zero, 0, 0, new(0, 1), default, default),
				new(Vec3.Zero, Vec3.Zero, 0, 0, new(1, 1), default, default),
			], [], []);
		var fitted = IasSourceBoneBudget.Fit(result, geometry, [new([0], true), new([1], false)], native, true, default);
		Assert.Equal("root", Assert.Single(fitted.ExtraBones).Name);
		Assert.All(fitted.JiggleWeightTargets.Values, target => Assert.Equal(native, target));
	}

	[Fact]
	public void 重试同时满足部件和身体共享预算且保留头部附属骨()
	{
		const int native = 250;
		var extras = new RetargetExtraBone[]
		{
			new("body_heavy", 10, 6, Vec3.Zero),
			new("body_light", 11, 6, Vec3.Zero),
			new("other_body_heavy", 12, 7, Vec3.Zero),
			new("other_body_light", 13, 7, Vec3.Zero),
			new("head", 14, 8, Vec3.Zero),
		};
		var result = Input(extras, native);
		var geometry = new SourceGeometry(
		[
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(0, 1), default, default),
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(1, .1f), new(6, .9f), default),
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(2, 1), default, default),
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(3, .2f), new(7, .8f), default),
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(4, .01f), new(8, .99f), default),
		], [], []);
		var parts = new IasBoneBudgetPart[] { new([0, 1], false), new([2, 3], false), new([4], true) };

		var fitted = IasSourceBoneBudget.Fit(result, geometry, parts, native, true, default);

		Assert.Equal(new[] { "body_heavy", "other_body_heavy", "other_body_light", "head" }, fitted.ExtraBones.Select(bone => bone.Name));
		Assert.Equal(6, fitted.JiggleWeightTargets[1]);
		Assert.Same(result, IasSourceBoneBudget.Fit(result, geometry, parts, native, false, default));
		// All four body leaves fit once the two game-only native slots are excluded from the shared rig.
		Assert.Same(result, IasSourceBoneBudget.Fit(result, geometry, parts, native, true, default, sharedNativeCount: 248));
	}

	private static RetargetResult Input(IReadOnlyList<RetargetExtraBone> extras, int native)
	{
		var matrices = new Dictionary<int, Mat4>();
		var bones = new Dictionary<int, int>();
		return new RetargetResult([], [], [], [], matrices, matrices, matrices, bones, bones, [], [],
			new Dictionary<string, double>(), extras, Enumerable.Range(0, extras.Count).ToDictionary(i => i, i => native + i),
			new Dictionary<string, string>(), new RetargetMetrics(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, [], bones));
	}
}
