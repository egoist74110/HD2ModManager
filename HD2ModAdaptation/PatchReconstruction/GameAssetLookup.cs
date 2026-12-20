namespace HD2ModAdaptation.PatchReconstruction;

/// <summary>One sequential operation, one incremental index over loose and bundled base archives.</summary>
public sealed class GameAssetLookup(IGameDataPackageResolver game, IReadOnlySet<ulong> types,
	IPatchTocScanner? scanner = null, IReadOnlySet<AssetKey>? scope = null)
{
	private readonly IPatchTocScanner reader = scanner ?? new PatchTocScanner();
	private readonly Dictionary<AssetKey, PatchTocEntry> first = [];
	private readonly Dictionary<AssetKey, List<PatchTocEntry>> duplicates = [];
	private readonly HashSet<string> scanned = new(StringComparer.OrdinalIgnoreCase);
	private IReadOnlyList<string>? names;
	private int cursor;
	private string? unreadable;

	private async ValueTask ScanAsync(string name, bool required, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		if (scanned.Contains(name) || Path.HasExtension(name)) return;
		try
		{
			var toc = await game.GetPackageTocAsync(name, ct).ConfigureAwait(false);
			if (toc is null)
			{
				if (required) unreadable ??= name;
				return;
			}
			foreach (var entry in reader.ScanEntries(toc.Data, name, toc.UsesSlimEntryOffset))
			{
				if (entry.TocDataSize == 0 || !types.Contains(entry.AssetKey.TypeId) || scope?.Contains(entry.AssetKey) == false) continue;
				if (first.TryAdd(entry.AssetKey, entry)) continue;
				if (!duplicates.TryGetValue(entry.AssetKey, out var list))
					duplicates.Add(entry.AssetKey, list = []);
				list.Add(entry);
			}
			scanned.Add(name);
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
		{
			if (required) unreadable ??= $"{name} ({ex.Message})";
		}
	}

	public static async Task<Dictionary<AssetKey, IReadOnlyList<string>>> FindAllArchivesAsync(
		IGameDataPackageResolver game, IReadOnlySet<AssetKey> keys, CancellationToken ct)
	{
		var lookup = new GameAssetLookup(game, keys.Select(k => k.TypeId).ToHashSet(), scope: keys);
		foreach (var name in await game.GetPackageNamesAsync(ct).ConfigureAwait(false))
			await lookup.ScanAsync(name, true, ct).ConfigureAwait(false);
		if (lookup.unreadable != null)
			throw new InvalidDataException($"游戏归档读取不完整，无法确认全部来源：{lookup.unreadable}。");
		var result = new Dictionary<AssetKey, IReadOnlyList<string>>();
		foreach (var key in keys)
		{
			var sources = new List<string>();
			if (lookup.first.TryGetValue(key, out var entry)) sources.Add(entry.SourceFileName);
			if (lookup.duplicates.TryGetValue(key, out var rest)) sources.AddRange(rest.Select(e => e.SourceFileName));
			result.Add(key, sources.Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
		}
		return result;
	}

	public async ValueTask<PatchTocEntry?> FindAsync(AssetKey key, CancellationToken ct,
		IReadOnlyList<string>? preferred = null)
		=> await LocateAsync(key, preferred, null, ct).ConfigureAwait(false);

	public async ValueTask<byte[]?> ReadAsync(AssetKey key, CancellationToken ct,
		IReadOnlyList<string>? preferred = null) =>
		(await ReadLocatedAsync(key, ct, preferred).ConfigureAwait(false))?.Data;

	public async ValueTask<(PatchTocEntry Entry, byte[] Data)?> ReadLocatedAsync(AssetKey key, CancellationToken ct,
		IReadOnlyList<string>? preferred = null)
	{
		byte[]? result = null;
		var source = await LocateAsync(key, preferred, async entry =>
		{
			var data = await game.GetPackageResourceAsync(entry.SourceFileName, entry.TocDataOffset, entry.TocDataSize, ct).ConfigureAwait(false);
			if (data is null || data.Length < entry.TocDataSize) return false;
			result = data.Length == entry.TocDataSize ? data : data[..checked((int)entry.TocDataSize)];
			return true;
		}, ct).ConfigureAwait(false);
		return source == null ? null : (source, result!);
	}

	// Keep the header and GPU bytes from the same archive, including duplicate candidates.
	public async ValueTask<(byte[] Toc, byte[] Gpu)?> ReadWithGpuAsync(AssetKey key, uint tocSize,
		uint maxGpuSize, CancellationToken ct, IReadOnlyList<string>? preferred = null)
	{
		(byte[] Toc, byte[] Gpu)? result = null;
		await LocateAsync(key, preferred, async entry =>
		{
			if (entry.TocDataSize != tocSize || entry.GpuResourceSize == 0 ||
				entry.GpuResourceSize > maxGpuSize || entry.StreamSize != 0) return false;
			var toc = await game.GetPackageResourceAsync(entry.SourceFileName, entry.TocDataOffset, tocSize, ct).ConfigureAwait(false);
			if (toc?.Length != tocSize) return false;
			var gpu = await game.GetPackageResourceAsync(entry.SourceFileName + ".gpu_resources",
				entry.GpuResourceOffset, entry.GpuResourceSize, ct).ConfigureAwait(false);
			if (gpu?.Length != entry.GpuResourceSize) return false;
			result = (toc, gpu);
			return true;
		}, ct).ConfigureAwait(false);
		return result;
	}

	public async ValueTask<PatchTocEntry?> LocateAsync(AssetKey key, IReadOnlyList<string>? preferred,
		Func<PatchTocEntry, ValueTask<bool>>? accept, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		if (!types.Contains(key.TypeId) || scope?.Contains(key) == false) throw new ArgumentOutOfRangeException(nameof(key));
		string? failed = null;
		async ValueTask<bool> Usable(PatchTocEntry entry)
		{
			if (accept is null) return true;
			try { if (await accept(entry).ConfigureAwait(false)) return true; }
			catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
			{
				failed ??= $"{entry.SourceFileName} ({ex.Message})";
			}
			failed ??= entry.SourceFileName;
			return false;
		}

		if (preferred != null)
		{
			foreach (var name in preferred)
			{
				await ScanAsync(name, false, ct).ConfigureAwait(false);
				if (!first.TryGetValue(key, out var hit)) continue;
				if (!string.Equals(hit.SourceFileName, name, StringComparison.OrdinalIgnoreCase))
					hit = duplicates.GetValueOrDefault(key)?.FirstOrDefault(e => string.Equals(e.SourceFileName, name, StringComparison.OrdinalIgnoreCase));
				if (hit != null && await Usable(hit).ConfigureAwait(false)) return hit;
			}
		}
		var triedFirst = false;
		var next = 0;
		while (true)
		{
			ct.ThrowIfCancellationRequested();
			if (!triedFirst && first.TryGetValue(key, out var hit))
			{
				triedFirst = true;
				if (await Usable(hit).ConfigureAwait(false)) return hit;
			}
			if (duplicates.TryGetValue(key, out var list))
				while (next < list.Count)
				{
					var entry = list[next++];
					if (await Usable(entry).ConfigureAwait(false)) return entry;
				}
			names ??= await game.GetPackageNamesAsync(ct).ConfigureAwait(false);
			if (cursor >= names.Count) break;
			await ScanAsync(names[cursor], true, ct).ConfigureAwait(false);
			cursor++;
		}
		if ((failed ?? unreadable) is { } problem)
			throw new InvalidDataException($"游戏归档读取不完整，无法确认资源 {key.TypeId:x16}/{key.FileId:x16} 是否缺失：{problem}。");
		return null;
	}
}
