using System.Diagnostics;

namespace HD2ModCore.Updates;

/// <summary>一个下载来源的实测速度。<paramref name="Id"/> 为空串表示 GitHub 直连；速度 0 表示没测通。</summary>
public sealed record SourceSpeed(string Id, string Host, double BytesPerSecond);

public sealed record SpeedTestReport(DateTimeOffset At, List<SourceSpeed> Results)
{
	/// <summary>最快且测通的来源；全部失败时为 null。同速时保持测试顺序（直连优先）。</summary>
	public SourceSpeed? Fastest() => Results.Where(r => r.BytesPerSecond > 0).OrderByDescending(r => r.BytesPerSecond).FirstOrDefault();
}

// 作用：实测各下载来源（GitHub 直连、内置镜像、自定义镜像）的下载速度。逐个测，避免互相抢带宽；
// 每个来源下载同一个发布包的开头一段，读到的数据直接丢弃。
// Purpose: Measures real download speed of each source, one at a time, over the first part of the same release asset.
public static class SourceSpeedTest
{
	public const string DirectHost = "GitHub 直连";
	public const int DefaultSampleBytes = 4 * 1024 * 1024;
	/// <summary>少于这么多数据不算测通（错误页、被掐断的连接）。</summary>
	public const int MinBytes = 64 * 1024;
	public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(8);

	public static async Task<List<SourceSpeed>> RunAsync(string url, FetchFn direct, FetchFn raw, IEnumerable<Mirror> mirrors,
		CancellationToken ct, int sampleBytes = DefaultSampleBytes, TimeSpan? timeout = null)
	{
		var sources = new[] { (Id: string.Empty, Host: DirectHost, Fetch: direct) }
			.Concat(mirrors.Select(m => (m.Id, m.Host, Fetch: UpdateMirrors.Wrap(m, raw))));
		var results = new List<SourceSpeed>();
		foreach (var source in sources)
		{
			ct.ThrowIfCancellationRequested();
			var speed = await MeasureAsync(source.Fetch, url, sampleBytes, timeout ?? DefaultTimeout, ct).ConfigureAwait(false);
			results.Add(new SourceSpeed(source.Id, source.Host, speed));
		}
		return results;
	}

	private static async Task<double> MeasureAsync(FetchFn fetch, string url, int sampleBytes, TimeSpan timeout, CancellationToken ct)
	{
		using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
		cts.CancelAfter(timeout);
		var watch = Stopwatch.StartNew();
		long received = 0;
		var elapsed = TimeSpan.Zero;
		try
		{
			using var response = await fetch(url, new Dictionary<string, string> { ["Range"] = $"bytes=0-{sampleBytes - 1}" }, cts.Token).ConfigureAwait(false);
			if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType == "text/html") return 0;
			await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
			var buffer = new byte[64 * 1024];
			while (received < sampleBytes)
			{
				var read = await stream.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
				if (read == 0) break;
				received += read;
				elapsed = watch.Elapsed;
			}
		}
		catch (Exception e) when (e is not OutOfMemoryException)
		{
			ct.ThrowIfCancellationRequested();
			// 超时或中途断开：按已经收到的部分算，慢的来源也能参与排序。
		}
		return received < MinBytes ? 0 : received / Math.Max(elapsed.TotalSeconds, 0.001);
	}
}
