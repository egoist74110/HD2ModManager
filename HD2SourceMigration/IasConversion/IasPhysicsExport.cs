using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;

namespace HD2SourceMigration.IasConversion;

public sealed partial class IasPhysicsScene
{
	private IEnumerable<Layer> Changes => Layers.Where(l => l.Payload != null);

	public Task<IReadOnlyDictionary<string, string>> WritePatchesAsync(string stage, CancellationToken ct)
	{
		if (!Improved) throw new InvalidOperationException(PreviewOnlyReason ?? "没有可导出的改动。");
		return WriteProfilesAsync(Changes.Select(l => (l.Part, l.Payload!)).ToArray(), stage, ct);
	}

	internal static async Task<IReadOnlyDictionary<string, string>> WriteProfilesAsync(
		IReadOnlyList<(IasPreviewPart Part, string Payload)> changes, string stage, CancellationToken ct)
	{
		var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var group in changes.GroupBy(l => l.Part.PhysicsEntry!.SourceFilePath))
		{
			var edits = new List<PatchUnitMeshEditResult>();
			var current = await new PatchTocScanner().ScanEntriesAsync(group.Key, ct).ConfigureAwait(false);
			foreach (var layer in group)
			{
				var entry = current.Single(e => e.AssetKey == layer.Part.PhysicsEntry!.AssetKey);
				var payload = await new PatchEntryPayloadReader().ReadPayloadAsync(entry, ct).ConfigureAwait(false);
				if (entry.AssetKey.TypeId != LuaAssetKeys.LuaTypeId || payload.TocData.Length < 8 ||
					BinaryPrimitives.ReadUInt32LittleEndian(payload.TocData.AsSpan(4)) != LuaResourceFormat.LegacySourceVersion ||
					Encoding.UTF8.GetString(payload.TocData, 8, payload.TocData.Length - 8).TrimEnd('\0') != layer.Part.Data.Profile)
					throw new InvalidDataException("原物理资源已变化，请重新测试。");
				var text = Encoding.UTF8.GetBytes(layer.Payload);
				var bytes = new byte[8 + text.Length];
				BinaryPrimitives.WriteInt32LittleEndian(bytes, text.Length);
				BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), LuaResourceFormat.LegacySourceVersion);
				text.CopyTo(bytes, 8);
				edits.Add(new(entry, payload, bytes, payload.GpuResourceData));
			}
			var output = await new PatchArchiveWriter().WriteAsync(group.Key, Path.Combine(stage, Guid.NewGuid().ToString("N")),
				edits, cancellationToken: ct).ConfigureAwait(false);
			foreach (var suffix in new[] { "", ".stream", ".gpu_resources" })
				if (File.Exists(group.Key + suffix) && File.Exists(output.TocFilePath + suffix))
					replacements.Add(group.Key + suffix, output.TocFilePath + suffix);
		}
		if (replacements.Count == 0) throw new InvalidOperationException("没有可导出的改动。");
		foreach (var group in changes.GroupBy(l => l.Part.PhysicsEntry!.SourceFilePath))
		{
			var toc = await new PatchTocScanner().ScanEntriesAsync(replacements[group.Key], ct).ConfigureAwait(false);
			foreach (var change in group)
			{
				var entry = toc.Single(e => e.AssetKey == change.Part.PhysicsEntry!.AssetKey);
				var data = (await new PatchEntryPayloadReader().ReadPayloadAsync(entry, ct).ConfigureAwait(false)).TocData;
				if (data.Length < 8 || BinaryPrimitives.ReadInt32LittleEndian(data) != data.Length - 8 ||
					BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != LuaResourceFormat.LegacySourceVersion ||
					Encoding.UTF8.GetString(data, 8, data.Length-8) != change.Payload)
					throw new InvalidDataException("候选补丁的物理配置回读不一致。");
			}
		}
		return replacements;
	}

	public async Task VerifyArchiveAsync(string path, CancellationToken ct)
	{
		if (!Improved) throw new InvalidOperationException(PreviewOnlyReason ?? "没有可校验的改动。");
		using var zip = ZipFile.OpenRead(path);
		var expected = Changes.ToDictionary(c => c.Part.PhysicsEntry!.AssetKey, c => c.Payload);
		var verified = new HashSet<AssetKey>();
		foreach (var file in zip.Entries.Where(e => e.Name.Contains(".patch_", StringComparison.OrdinalIgnoreCase)
			&& int.TryParse(e.Name.Split('_')[^1], out _)))
		{
			ct.ThrowIfCancellationRequested();
			await using var stream = file.Open();
			var bytes = new byte[checked((int)file.Length)];
			await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
			foreach (var entry in new PatchTocScanner().ScanEntries(bytes, file.FullName))
			{
				if (!expected.TryGetValue(entry.AssetKey, out var text)) continue;
				var offset = checked((int)entry.TocDataOffset);
				var length = checked((int)entry.TocDataSize - 8);
				if (!verified.Add(entry.AssetKey) || BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset)) != length ||
					Encoding.UTF8.GetString(bytes, offset + 8, length) != text)
					throw new InvalidDataException("成品物理回读不一致，已取消导出。");
			}
		}
		if (verified.Count != expected.Count) throw new InvalidDataException("成品缺少候选物理资源。");
	}
}
