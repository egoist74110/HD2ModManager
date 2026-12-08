using System.Text.Json;
using HD2ModCore.Updates;

namespace HD2ModCore.Ias;

public sealed record IasInstallerRelease(string Version, ReleaseAsset Installer, string? Notes = null)
{
	private const string Repository = "Estecsky/HD2-Integrated-Armor-System";
	private const string LatestUrl = $"https://api.github.com/repos/{Repository}/releases/latest";

	public static async Task<IasInstallerRelease> GetLatestAsync(FetchFn fetch, CancellationToken token)
	{
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(TimeSpan.FromSeconds(30));
		try
		{
			using var response = await fetch(LatestUrl, null, timeout.Token).ConfigureAwait(false);
			response.EnsureSuccessStatusCode();
			await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
			using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
			var root = document.RootElement;
			var tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
			var version = tag.Length > 0 && tag[0] is 'V' or 'v' ? tag[1..] : tag;
			if (!IasPaths.IsVersion(version) || root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
				throw new InvalidDataException("IAS 官方最新版本信息无效。");

			var name = $"HD2-IAS_{version}_Setup_x64.exe";
			var url = $"https://github.com/{Repository}/releases/download/{tag}/{name}";
			foreach (var asset in root.GetProperty("assets").EnumerateArray())
			{
				if (asset.GetProperty("name").GetString() != name) continue;
				var digest = asset.GetProperty("digest").GetString();
				var size = asset.GetProperty("size").GetInt64();
				if (asset.GetProperty("browser_download_url").GetString() != url || size <= 0 ||
					!ReleaseJson.IsSha256Digest(digest))
					throw new InvalidDataException("IAS 官方安装器的下载地址或校验信息无效。");
				var notes = root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String ? body.GetString()?.Trim() : null;
				if (notes is { Length: > 8000 }) notes = notes[..8000] + "…";
				return new(version, new(name, url, digest, size), string.IsNullOrEmpty(notes) ? null : notes);
			}
			throw new InvalidDataException($"IAS {version} 尚未提供 Windows x64 安装器。");
		}
		catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
		{
			throw new TimeoutException("查询 IAS 官方版本超时。", exception);
		}
		catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
		{
			throw new InvalidDataException("无法读取 IAS 官方发布信息。", exception);
		}
	}
}
