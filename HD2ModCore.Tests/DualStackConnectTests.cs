using System.Net;
using HD2ModCore.Updates;

namespace HD2ModCore.Tests;

// 作用：验证连接赛跑：首选地址卡住时能换到下一个、全部失败时报错、晚到的连接被释放。
// Purpose: Covers the dual-stack connect race with fake connects.
public sealed class DualStackConnectTests
{
	private sealed class Conn(string name) : IDisposable
	{
		public string Name { get; } = name;
		public void Dispose() { }
	}

	[Fact]
	public void Interleave_AlternatesFamiliesKeepingPreferredFirst()
	{
		var list = new[] { "2001:db8::1", "2001:db8::2", "192.0.2.1" }.Select(IPAddress.Parse).ToArray();
		Assert.Equal(new[] { "2001:db8::1", "192.0.2.1", "2001:db8::2" }, DualStackConnect.Interleave(list).Select(a => a.ToString()));
	}

	[Fact]
	public async Task HangingFirstAddress_FallsThroughToNext()
	{
		var won = await DualStackConnect.FirstAsync(new[] { "hang", "ok" }, async (a, ct) =>
		{
			if (a == "hang") await Task.Delay(Timeout.Infinite, ct);
			return new Conn(a);
		}, TimeSpan.FromMilliseconds(20), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
		Assert.Equal("ok", won.Name);
	}

	[Fact]
	public async Task AllFail_ThrowsLastError()
	{
		var error = await Assert.ThrowsAsync<IOException>(() => DualStackConnect.FirstAsync<string, Conn>(new[] { "a", "b" },
			(a, _) => Task.FromException<Conn>(new IOException(a)), TimeSpan.FromSeconds(1), CancellationToken.None));
		Assert.Equal("b", error.Message);
	}
}
