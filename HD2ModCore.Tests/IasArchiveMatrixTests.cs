#if WINDOWS
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasArchiveMatrixTests
{
	[Theory]
	[InlineData("PASS", false, "合成已读取材质来源", "首次成功")]
	[InlineData("PASS", false, "登记前复核 1/2 失败", "恢复后成功")]
	[InlineData("PASS", false, "已减少附属骨，合并权重后重试。", "带降级完成")]
	[InlineData("PASS", false, "已跳过「可选组件」：无法作为开关。", "带降级完成")]
	[InlineData("PASS", true, "合并权重后重试", "预期拒绝")]
	[InlineData("FAIL", true, "合并权重后重试", "意外失败")]
	[InlineData("TIMEOUT", false, "", "意外失败")]
	[InlineData("BLOCKED", false, "", "阻塞")]
	[InlineData("SKIPPED", false, "", "未运行")]
	public void OutcomeKeepsExpectedRejectionSeparateFromFailures(string status, bool reject, string warning, string expected)
	{
		var observed = new IasArchiveRegression.Outcome();
		observed.Observe(warning);
		Assert.Equal(expected, observed.Result(status, reject));
	}

	[Theory]
	[InlineData(5, 2)]
	[InlineData(2, 5)]
	[InlineData(3, 3)]
	public void PairingCoversBothDomainsWithoutRepeatingPairs(int bodyCount, int helmetCount)
	{
		var bodies = Enumerable.Range(0, bodyCount).Select(i => $"b{i}").ToArray();
		var helmets = Enumerable.Range(0, helmetCount).Select(i => $"h{i}").ToArray();
		var pairs = IasArchiveRegression.Pair(bodies, helmets);
		Assert.Equal(Math.Max(bodyCount, helmetCount), pairs.Length);
		Assert.Distinct(pairs);
		Assert.Equal(bodies, pairs.Select(pair => pair.Body).Distinct());
		Assert.Equal(helmets, pairs.Select(pair => pair.Helmet).Distinct());
	}

	[Fact]
	public void EmptyCatalogCannotPass()
	{
		Assert.Throws<InvalidDataException>(() => IasArchiveRegression.Pair([], ["helmet"]));
		Assert.Throws<InvalidDataException>(() => IasArchiveRegression.Pair(["body"], []));
	}

	[Fact]
	public void ShardsPartitionTheWholeCatalog()
	{
		var indices = Enumerable.Range(1, 3).SelectMany(n => IasArchiveRegression.Shard(11, $"{n}/3"));
		Assert.Equal(Enumerable.Range(0, 11), indices.Order());
	}

	[Theory]
	[InlineData("")]
	[InlineData("1,1")]
	[InlineData("-1")]
	[InlineData("0,3")]
	public void InvalidReplayCannotPass(string text) =>
		Assert.Throws<InvalidDataException>(() => IasArchiveRegression.Replay(3, text));

	[Fact]
	public void ReplayKeepsOriginalPairNumbers() =>
		Assert.Equal(new[] { 4, 0, 2 }, IasArchiveRegression.Replay(5, "004, 0, 2"));

	[Theory]
	[InlineData("0/3")]
	[InlineData("2/1")]
	[InlineData("3/4")]
	[InlineData("invalid")]
	public void InvalidShardCannotPass(string shard) =>
		Assert.Throws<InvalidDataException>(() => IasArchiveRegression.Shard(3, shard));
}
#endif
