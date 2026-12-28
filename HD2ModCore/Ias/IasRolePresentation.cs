using System.Buffers.Binary;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2ModCore.Localization;

namespace HD2ModCore.Ias;

public sealed record IasRolePresentation(string Name, string? Origin, string? ConverterVersion);

public sealed partial class IasDeploymentService
{
	public const string OrdinaryOrigin = "普通 Mod 补丁";
	public const string ReadyOrigin = "IAS 2.0 成品";
	public const string LibraryExportOrigin = "IAS 角色库导出";

	// 来源名会存盘并参与判断，只在显示时翻译。
	public static string OriginText(string origin) => origin switch
	{
		"IAS 原包" => L.T("IAS 原包"),
		"IAS 成品" => L.T("IAS 成品"),
		"普通 Mod" => L.T("普通 Mod"),
		"求生 VPK" => L.T("求生 VPK"),
		"GMod 散装" => L.T("GMod 散装"),
		"源模型目录" => L.T("源模型目录"),
		_ => origin
	};

	public IasRolePresentation DescribeOfficialRole(LibrarySnapshot snapshot, IasOfficialRole role,
		bool duplicateName, CancellationToken token)
	{
		var name = role.Mod.Metadata.Name;
		var origin = ReadRoleOrigin(role.SourceId);
		var version = ReadConvertedVersion(role.Mod.Id.Value);
		if (!role.Converted || role.SourceId != role.Mod.Id.Value)
			return new(name, origin, version);

		// A ready ZIP is also the storage format for ordinary armor with native variants.
		// Older imports did not record the distinction. Only infer it from an IAS owner.
		try
		{
			if (ModDirectory(snapshot, role.SourceId) is not { } dir) return new(name, origin, version);
			if (duplicateName && ReadTitle(dir) is { } title) name = title;
			if (origin is null or ReadyOrigin)
			{
				if (ReadField(dir, "ias2-export.json", "source_format") == "character_library")
					origin = LibraryExportOrigin;
				else if (IsOrdinaryOwner(snapshot, role.Mod, token))
					origin = OrdinaryOrigin;
			}
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
			or JsonException or ArgumentException or OverflowException)
		{
			IasTiming.Record($"无法读取 IAS 角色显示信息：{e.Message}", TimeSpan.Zero);
		}
		return new(name, origin, version);
	}

	private static string? ReadTitle(string directory)
	{
		var title = ReadField(directory, "manifest.json", "Name")?.Trim();
		if (title?.EndsWith(" Patch", StringComparison.OrdinalIgnoreCase) == true) title = title[..^6].TrimEnd();
		return string.IsNullOrWhiteSpace(title) ? null : title;
	}

	private static string? ReadField(string directory, string file, string key)
	{
		var path = IasFileTree.Under(directory, file);
		if (!File.Exists(path)) return null;
		using var stream = File.OpenRead(path);
		if (stream.Length > 4 * 1024 * 1024) return null;
		using var doc = JsonDocument.Parse(stream);
		return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var value) &&
			value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	public async Task<string[]> ReadPhysicsPatchesAsync(Guid source, CancellationToken token)
		=> (await ReadPhysicsSourceAsync(source, token).ConfigureAwait(false)).Files;

	public async Task<string> ExportPhysicsCopyAsync(Guid source, string directory,
		IReadOnlyDictionary<string, string> replacements, CancellationToken ct)
	{
		var snapshot = await LoadModsAsync(ct).ConfigureAwait(false);
		var role = ReadOfficialRoles(snapshot, ct).Single(r => r.Converted && r.SourceId == source);
		return await new ModExporter(_paths).ExportPhysicsCopyAsync(role.Mod.Id, snapshot, directory, replacements, ct)
			.ConfigureAwait(false);
	}

	private bool IsOrdinaryOwner(LibrarySnapshot snapshot, ModNode root, CancellationToken token)
	{
		var scripts = ReadOwnerScripts(snapshot, root, token).Take(2).ToArray();
		return scripts.Length == 1 && HasOrdinaryModel(scripts[0]);
	}

	internal static bool HasMorphModel(ReadOnlySpan<byte> script) =>
		script.IndexOf("native_vertex_morph_v1"u8) >= 0 ||
		(script.IndexOf("local model"u8) >= 0 && script.IndexOf("[\"morph\"]"u8) >= 0);

	private IEnumerable<byte[]> ReadOwnerScripts(LibrarySnapshot snapshot, ModNode root, CancellationToken token)
	{
		foreach (var id in IasLibraryScan.PackagedOptions(snapshot, root).Prepend(root.Id))
		{
			if (ModDirectory(snapshot, id.Value) is not { } directory) continue;
			foreach (var file in IasLibraryScan.ReadFiles(directory, token).Where(IasPackageDetector.IsPatchPayload))
			{
				token.ThrowIfCancellationRequested();
				using var stream = File.OpenRead(file);
				// Read only the TOC tables and small Lua entries, never mesh or GPU payloads.
				var header = new byte[12];
				if (stream.ReadAtLeast(header, header.Length, false) != header.Length) continue;
				long size = 72 + 32L * BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4))
					+ 80L * BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
				if (size > stream.Length || size > 8 * 1024 * 1024) continue;
				var tables = new byte[(int)size];
				stream.Position = 0;
				stream.ReadExactly(tables);
				foreach (var entry in new PatchTocScanner().ScanEntries(tables, file))
				{
					if (entry.AssetKey.TypeId != LuaAssetKeys.LuaTypeId || entry.TocDataSize is <= 8 or > 4194304 ||
						entry.TocDataOffset > (ulong)stream.Length || entry.TocDataSize > (ulong)stream.Length - entry.TocDataOffset) continue;
					stream.Position = (long)entry.TocDataOffset + 8;
					var script = new byte[entry.TocDataSize - 8];
					stream.ReadExactly(script);
					if (!script.AsSpan().StartsWith("-- HD2-Addon: mods/ias_port/"u8)) continue;
					yield return script;
				}
			}
		}
	}

	internal static bool HasOrdinaryModel(ReadOnlySpan<byte> script) =>
		script.IndexOf("local model={[\"schema\"]="u8) >= 0 &&
		script.IndexOf("[\"rig\"]=\"legacy\",[\"model\"]={[\"id\"]=\"ordinary_"u8) >= 0 &&
		script.IndexOf("[\"ordinaryReplacement\"]=true"u8) >= 0;
}
