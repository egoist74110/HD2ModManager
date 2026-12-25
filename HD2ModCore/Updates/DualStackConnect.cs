using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;

namespace HD2ModCore.Updates;

// 作用：建立出站连接时像浏览器一样在多个地址之间赛跑：按解析顺序、IPv6/IPv4 交替发起，前一个没在短时间内
// 连上就同时试下一个，先连上的胜出。.NET 默认逐个顺序尝试，遇到不通的 IPv6 会一直卡到连接超时。
// Purpose: Happy-eyeballs style connect for SocketsHttpHandler, so an unreachable IPv6 address cannot use up the whole timeout.
internal static class DualStackConnect
{
	private static readonly TimeSpan Stagger = TimeSpan.FromMilliseconds(250);

	public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
	{
		var endpoint = context.DnsEndPoint;
		var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false);
		var socket = await FirstAsync(Interleave(addresses), async (address, token) =>
		{
			var s = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
			try
			{
				await s.ConnectAsync(address, endpoint.Port, token).ConfigureAwait(false);
				return s;
			}
			catch
			{
				s.Dispose();
				throw;
			}
		}, Stagger, ct).ConfigureAwait(false);
		return new NetworkStream(socket, ownsSocket: true);
	}

	/// <summary>保持解析结果里首选的地址族在前，两族交替。</summary>
	internal static List<IPAddress> Interleave(IReadOnlyList<IPAddress> addresses)
	{
		if (addresses.Count == 0) return new();
		var first = addresses.Where(a => a.AddressFamily == addresses[0].AddressFamily).ToList();
		var other = addresses.Where(a => a.AddressFamily != addresses[0].AddressFamily).ToList();
		return Enumerable.Range(0, Math.Max(first.Count, other.Count))
			.SelectMany(i => first.Skip(i).Take(1).Concat(other.Skip(i).Take(1))).ToList();
	}

	/// <summary>错开发起尝试，返回第一个成功的；其余取消，晚到的成功结果释放掉。全部失败时抛最后一个错误。</summary>
	internal static async Task<T> FirstAsync<TAddress, T>(IReadOnlyList<TAddress> addresses, Func<TAddress, CancellationToken, Task<T>> connect,
		TimeSpan stagger, CancellationToken ct) where T : IDisposable
	{
		using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
		var pending = new List<Task<T>>();
		Exception? error = null;
		var next = 0;
		try
		{
			while (next < addresses.Count || pending.Count > 0)
			{
				ct.ThrowIfCancellationRequested();
				if (next < addresses.Count) pending.Add(connect(addresses[next++], cancel.Token));
				var done = next < addresses.Count
					? await Task.WhenAny(pending.Cast<Task>().Append(Task.Delay(stagger, cancel.Token))).ConfigureAwait(false)
					: await Task.WhenAny(pending).ConfigureAwait(false);
				if (done is not Task<T> attempt) continue;
				pending.Remove(attempt);
				if (attempt.IsCompletedSuccessfully) return attempt.Result;
				error = attempt.Exception?.InnerException ?? error;
			}
			ct.ThrowIfCancellationRequested();
			if (error is not null) ExceptionDispatchInfo.Throw(error);
			throw new SocketException((int)SocketError.HostNotFound);
		}
		finally
		{
			cancel.Cancel();
			foreach (var late in pending)
				_ = late.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; }, TaskScheduler.Default);
		}
	}
}
