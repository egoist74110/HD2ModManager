using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;

namespace HD2ModCore.Ias;

// The socket writer splices one top-level field and repacks the archive. Offsets can
// move, so compare every entry's effective payload, including private GPU programs.
internal static class IasMorphGuard
{
	private static InvalidOperationException Reject() =>
		new("该角色带有形态键，仅支持单独保存装备挂点。无法确认表情绑定未变，已取消保存。");

	internal static async Task<IReadOnlyDictionary<string,string>> VerifySocketsAsync(
		IReadOnlyList<string> patches, IReadOnlyDictionary<string,string> outputs, string stage, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		var candidates = patches.Where(outputs.ContainsKey).ToArray();
		if (candidates.Length != 1) throw Reject();
		var original = candidates[0];
		var candidate = IasFileTree.Under(stage, Path.GetRelativePath(stage, outputs[original]));
		var verified = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase) { [original] = candidate };
		foreach (var suffix in new[] { ".stream", ".gpu_resources" })
		{
			if (!File.Exists(original + suffix))
			{
				if (File.Exists(candidate + suffix) && new FileInfo(candidate + suffix).Length != 0) throw Reject();
				continue;
			}
			if (!outputs.TryGetValue(original + suffix, out var path) ||
				!string.Equals(path, candidate + suffix, StringComparison.OrdinalIgnoreCase)) throw Reject();
			verified.Add(original + suffix, IasFileTree.Under(stage, Path.GetRelativePath(stage, path)));
		}
		if (verified.Count != outputs.Count) throw Reject();

		var scanner = new PatchTocScanner();
		var reader = new PatchEntryPayloadReader();
		var before = await scanner.ScanEntriesAsync(original, ct).ConfigureAwait(false);
		var after = await scanner.ScanEntriesAsync(candidate, ct).ConfigureAwait(false);
		if (before.Count != after.Count) throw Reject();
		bool changed = false;
		foreach (var (a, b) in before.Zip(after))
		{
			ct.ThrowIfCancellationRequested();
			if (a.AssetKey != b.AssetKey || a.StreamSize != b.StreamSize || a.GpuResourceSize != b.GpuResourceSize ||
				a.Unknown1 != b.Unknown1 || a.Unknown2 != b.Unknown2 || a.Unknown3 != b.Unknown3 || a.Unknown4 != b.Unknown4)
				throw Reject();
			var old = await reader.ReadPayloadAsync(a, ct).ConfigureAwait(false);
			var next = await reader.ReadPayloadAsync(b, ct).ConfigureAwait(false);
			if (!old.StreamData.AsSpan().SequenceEqual(next.StreamData) ||
				!old.GpuResourceData.AsSpan().SequenceEqual(next.GpuResourceData)) throw Reject();
			if (old.TocData.AsSpan().SequenceEqual(next.TocData)) continue;
			if (changed || !LuaAssetKeys.IsLuaType(a.AssetKey) ||
				!OnlySockets(Source(old.TocData), Source(next.TocData))) throw Reject();
			changed = true;
		}
		return changed ? verified : throw Reject();
	}

	private static ReadOnlySpan<byte> Source(ReadOnlySpan<byte> payload)
	{
		if (payload.Length is < 8 or > 4194304 ||
			BinaryPrimitives.ReadUInt32LittleEndian(payload) != payload.Length - 8 ||
			BinaryPrimitives.ReadUInt32LittleEndian(payload[4..]) != LuaResourceFormat.LegacySourceVersion ||
			!payload[8..].StartsWith("-- HD2-Addon: mods/ias_port/"u8)) throw Reject();
		return payload[8..].TrimEnd((byte)0);
	}

	// Accept only the compact literal emitted by ias_equipment_edit.py. That writer
	// already checks route coverage and reparses the complete declaration.
	internal static bool OnlySockets(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after)
	{
		var key = ",[\"equipmentSockets\"]="u8;
		var index = after.IndexOf(key);
		if (index < 0 || index != after.LastIndexOf(key) || !IasDeploymentService.HasMorphModel(before) ||
			!AtModelLevel(after[..index]) || before.IndexOf("native_vertex_morph_v1"u8) < 0) return false;
		var end = TableEnd(after[(index + key.Length)..]);
		if (end < 0) return false;
		var suffix = after[(index + key.Length + end)..];
		var oldIndex = before.IndexOf(key);
		if (oldIndex < 0)
			return suffix.StartsWith("}"u8) && before.StartsWith(after[..index]) && before[index..].SequenceEqual(suffix);
		if (oldIndex != index || oldIndex != before.LastIndexOf(key) || !before[..index].SequenceEqual(after[..index])) return false;
		var start = index + key.Length;
		var oldEnd = TableEnd(before[start..]);
		return oldEnd > 0 && before[(start + oldEnd)..].SequenceEqual(suffix);
	}

	private static bool AtModelLevel(ReadOnlySpan<byte> prefix)
	{
		var start = prefix.IndexOf("local model"u8);
		if (start < 0) return false;
		var declaration = prefix[(start + "local model"u8.Length)..].TrimStart((byte)' ');
		if (!declaration.StartsWith("="u8)) return false;
		var body = declaration[1..].TrimStart((byte)' ');
		if (!body.StartsWith("{"u8)) return false;
		int depth = 0;
		bool quoted = false;
		for (int i = 0; i < body.Length; i++)
		{
			char c = (char)body[i];
			if (c == '"') quoted = !quoted;
			else if (quoted && c == '\\') i++;
			else if (!quoted && c == '{') depth++;
			else if (!quoted && c == '}' && --depth == 0) return false;
		}
		return depth == 1 && !quoted;
	}

	private static int TableEnd(ReadOnlySpan<byte> text)
	{
		if (!text.StartsWith("{"u8)) return -1;
		int depth = 0;
		bool quoted = false;
		for (int i = 0; i < text.Length; i++)
		{
			char c = (char)text[i];
			if (c == '"') quoted = !quoted;
			else if (quoted)
			{
				if (!char.IsAsciiLetterOrDigit(c) && c != '_') return -1;
			}
			else if (c == '{') depth++;
			else if (c == '}')
			{
				if (--depth == 0) return i + 1;
			}
			else if (!char.IsAsciiDigit(c) && !"[],=+-.eE".Contains(c)) return -1;
		}
		return -1;
	}
}
