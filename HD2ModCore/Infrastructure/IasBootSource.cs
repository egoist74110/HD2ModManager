using System.IO.Compression;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModCore.Ias;
using AdaptationPatchTocScanner = HD2ModAdaptation.PatchReconstruction.PatchTocScanner;

namespace HD2ModCore.Infrastructure;

internal static class IasBootSource
{
	internal const ulong StarterId = 0xe0e234fa8b3074dc;
	internal const ulong SolverId = 0xfa6db91342370a87;
	private const string StarterName = "mods/ias_patch/legacy_start";
	private const int MaximumPatchBytes = 8 * 1024 * 1024;
	private const int MaximumStarterBytes = 128 * 1024;
	private static readonly UTF8Encoding StrictUtf8 = new(false, true);

	public static async ValueTask<LuaPatchBlock?> ReadAsync(string patchPath, CancellationToken cancellationToken)
	{
		if (new FileInfo(patchPath).Length > MaximumPatchBytes)
			throw new InvalidDataException("IAS 2.0 引导补丁超出兼容范围。");
		var bytes = await File.ReadAllBytesAsync(patchPath, cancellationToken).ConfigureAwait(false);
		var scanner = new AdaptationPatchTocScanner();
		var entries = scanner.ScanEntries(bytes, patchPath);
		if (!entries.Any(entry => entry.AssetKey == new AssetKey(LuaAssetKeys.LuaTypeId, SolverId))) return null;

		var starter = ReadStarter(bytes, entries);
		if (starter is null)
		{
			// An older import may contain the MDL variant only. Use the installed official
			// starter when its companion MDL patch is exactly the one in the profile.
			var installation = IasOfficialClient.Find()?.Directory;
			if (installation is not null)
				starter = await ReadMatchingInstalledStarterAsync(installation, bytes, scanner, cancellationToken).ConfigureAwait(false);
		}
		if (starter is null)
			throw new InvalidDataException("当前 IAS 2.0 补丁缺少独立启动脚本。请用同版本官方引导包重新导入 IAS。");

		return new LuaPatchBlock("HD2 native IAS startup", WrapStarter(starter));
	}

	private static async ValueTask<string?> ReadMatchingInstalledStarterAsync(
		string installation, byte[] selectedPatch, AdaptationPatchTocScanner scanner, CancellationToken cancellationToken)
	{
		var path = IasOfficialClient.GamePackage(installation);
		if (!File.Exists(path)) return null;
		using var zip = ZipFile.OpenRead(path);
		var starter = await ReadMatchingStarterAsync(zip, selectedPatch, scanner, cancellationToken).ConfigureAwait(false);
		if (starter is not null || IasPanelSkins.ReadAll(installation).Count == 0) return starter;

		// 带皮肤的 MDL 补丁含有官方写入的目录，必须对照同一客户端的实际导出，不能放宽字节匹配。
		var temp = Directory.CreateTempSubdirectory("ias-mdl-");
		try
		{
			var export = Path.Combine(temp.FullName, "mdl.zip");
			var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), temp.FullName);
			var result = await worker.RunAsync(new("export-official-bootstrap", "", installation, "", temp.FullName,
				export, "", "", Enabled: true), cancellationToken).ConfigureAwait(false);
			if (!result.Success) throw new InvalidDataException(result.Error ?? "无法复核 IAS 面板皮肤引导包。");
			using var exported = ZipFile.OpenRead(export);
			return await ReadMatchingStarterAsync(zip, selectedPatch, scanner, cancellationToken, exported).ConfigureAwait(false);
		}
		finally { IasFileTree.Delete(temp.FullName); }
	}

	internal static async ValueTask<string?> ReadMatchingStarterAsync(ZipArchive zip, byte[] selectedPatch,
		AdaptationPatchTocScanner scanner, CancellationToken cancellationToken, ZipArchive? exportedMdl = null)
	{
		var layout = IasBootstrapLayout.Read(zip);
		var variants = exportedMdl is null ? layout.Mdl : IasBootstrapLayout.Read(exportedMdl).Native;
		string? patch = null;
		foreach (var (name, entry) in variants)
		{
			if (!layout.Mdl.ContainsKey(name) || entry.Length != selectedPatch.Length || !IasBootstrapLayout.IsPatch(name)) continue;
			var mdl = await ReadPatchAsync(entry, cancellationToken).ConfigureAwait(false);
			if (mdl is null || !mdl.AsSpan().SequenceEqual(selectedPatch)) continue;
			if (patch is not null) return null;
			patch = name;
		}
		if (patch is null) return null;
		var native = await ReadPatchAsync(layout.Native[patch], cancellationToken).ConfigureAwait(false);
		return native is null ? null : ReadStarter(native, scanner.ScanEntries(native, patch));
	}

	private static async ValueTask<byte[]?> ReadPatchAsync(ZipArchiveEntry? entry, CancellationToken cancellationToken)
	{
		if (entry is null || entry.Length > MaximumPatchBytes) return null;
		using var stream = entry.Open();
		var data = new byte[checked((int)entry.Length)];
		await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
		return data;
	}

	private static string? ReadStarter(byte[] bytes, IReadOnlyList<PatchTocEntry> entries)
	{
		var starters = entries.Where(entry => entry.AssetKey == new AssetKey(LuaAssetKeys.LuaTypeId, StarterId)).ToArray();
		if (starters.Length == 0) return null;
		var starter = starters[0];
		if (starters.Length != 1 || starter.StreamSize != 0 || starter.GpuResourceSize != 0
			|| starter.TocDataSize > MaximumStarterBytes || starter.TocDataOffset > (ulong)bytes.Length
			|| starter.TocDataSize > (ulong)bytes.Length - starter.TocDataOffset
			|| !Lua51Bytecode.TryUnwrapResource(bytes.AsSpan((int)starter.TocDataOffset, (int)starter.TocDataSize), out var version, out var payload)
			|| version != LuaResourceFormat.LegacySourceVersion)
			throw new InvalidDataException("IAS 2.0 独立启动资源格式无效。");

		var source = StrictUtf8.GetString(payload);
		var lineEnd = source.IndexOf('\n');
		if (lineEnd < 0 || source[..lineEnd].TrimEnd() != "-- HD2-Addon: " + StarterName)
			throw new InvalidDataException("IAS 2.0 独立启动资源声明不匹配。");
		return source;
	}

	private static string WrapStarter(string source)
	{
		var delimiter = "=";
		while (source.Contains("]" + delimiter + "]", StringComparison.Ordinal)) delimiter += "=";
		return $$"""
			do
			local function install_ias()
			    local attach
			    local globals = _G
			    local get = rawget
			    local loader = {after_startup = function(callback)
			        assert(type(callback) == "function" and not attach, "invalid IAS startup callback")
			        attach = callback
			    end}
			    local env = setmetatable({rawget = function(t, k)
			        if t == globals and k == "CowboyBingusModLoader" then return loader end
			        return get(t, k)
			    end}, {__index = globals})
			    local chunk = assert(loadstring([{{delimiter}}[{{source}}
			]{{delimiter}}], "@{{StarterName}}"))
			    setfenv(chunk, env)
			    chunk()
			    assert(attach, "missing IAS startup callback")
			    local previous_init = init
			    local started = false
			    local function start_ias(...)
			        if not started then
			            started = true
			            local ok, err = pcall(attach)
			            if not ok then print("[HD2 IAS] startup: " .. tostring(err)) end
			        end
			        return ...
			    end
			    init = function(...)
			        if type(previous_init) == "function" then return start_ias(previous_init(...)) end
			        return start_ias()
			    end
			end
			local ok, err = pcall(install_ias)
			if not ok then print("[HD2 IAS] registration: " .. tostring(err)) end
			end
			""";
	}
}
