using System.Text;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModCore.Domain;
using AdaptationPatchEntryPayloadReader = HD2ModAdaptation.PatchReconstruction.PatchEntryPayloadReader;
using AdaptationPatchTocEntry = HD2ModAdaptation.PatchReconstruction.PatchTocEntry;
using AdaptationPatchTocScanner = HD2ModAdaptation.PatchReconstruction.PatchTocScanner;

namespace HD2ModCore.Infrastructure;

internal static class HudBootSources
{
	public const string ResourceName = "mods/hd2modmanager/native_hud";
	internal const ulong HuddleId = 0x6a5c3aadd6a2561d;
	internal const ulong PixelHudId = 0x8b0261eab0e32a48;
	private const int MaximumSourceBytes = 5 * 1024 * 1024;
	private static readonly UTF8Encoding StrictUtf8 = new(false, true);
	private static readonly string[] PixelDisplayModules =
	[
		"mods/hd2demo/ds2_crosshair",
		"mods/hd2demo/ds2_i18n",
		"mods/hd2demo/ds2_persist",
		"mods/hd2demo/ds2_wm_catalog",
	];

	public static bool IsSupported(ulong typeId, ulong fileId)
		=> typeId == LuaAssetKeys.LuaTypeId && fileId is HuddleId or PixelHudId;

	public static async ValueTask<LuaPatchBlock?> BuildAsync(
		IReadOnlyDictionary<ulong, AdaptationPatchTocEntry> entries,
		ICollection<CoreIssue> issues,
		CancellationToken cancellationToken)
	{
		if (entries.Count == 0) return null;
		using var stream = typeof(HudBootSources).Assembly.GetManifestResourceStream("HD2ModCore.NativeHud.lua")
			?? throw new InvalidOperationException("内置 HUD 运行时资源缺失。");
		using var reader = new StreamReader(stream, Encoding.UTF8);
		var runtime = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
		var sources = new StringBuilder();
		foreach (var (fileId, entry) in entries.OrderBy(item => item.Key))
		{
			var name = fileId == HuddleId ? "mods/rosensterner/minimal_hud" : "mods/hd2demo/ds2_hud";
			try
			{
				var source = await ReadSourceAsync(entry, cancellationToken).ConfigureAwait(false);
				var lineEnd = source.IndexOf('\n');
				var firstLine = source[..(lineEnd >= 0 ? lineEnd : source.Length)];
				if (!string.Equals(firstLine.TrimEnd(), $"-- HD2-Addon: {name}", StringComparison.Ordinal))
					throw new InvalidDataException("HUD 入口声明和资产键不一致。");
				var modules = new StringBuilder();
				if (fileId == PixelHudId)
				{
					const string fallback = "\n    return CFG.stub\n";
					var index = source.IndexOf(fallback, StringComparison.Ordinal);
					if (index < 0 || source.IndexOf(fallback, index + fallback.Length, StringComparison.Ordinal) >= 0)
						throw new InvalidDataException("像素 HUD 的数据降级入口与已适配的版本不一致。");
					source = source.Insert(index, "\n    CFG.stub.mission = HD2NativeHudMission\n    CFG.stub.player = HD2NativeHudPlayer\n    CFG.stub.player_ammo = HD2NativeHudPlayer");
					var patchEntries = await new AdaptationPatchTocScanner().ScanEntriesAsync(entry.SourceFilePath, cancellationToken).ConfigureAwait(false);
					foreach (var module in PixelDisplayModules)
					{
						var moduleId = StingrayHash.Murmur64A(module);
						var moduleEntry = patchEntries.FirstOrDefault(candidate => candidate.AssetKey.TypeId == LuaAssetKeys.LuaTypeId
							&& candidate.AssetKey.FileId == moduleId);
						if (moduleEntry is null) continue;
						var moduleSource = await ReadSourceAsync(moduleEntry, cancellationToken).ConfigureAwait(false);
						modules.Append("[\"").Append(module).Append("\"]=").Append(LongString(moduleSource)).AppendLine(",");
					}
					issues.Add(new CoreIssue(CoreIssueSeverity.Info, "PixelHudNativeDataFallback",
						"像素 HUD 从游戏 Lua 读取本地玩家的血量、针剂和手雷。其余依赖 Data Hub 的数据使用模组自带的降级显示。"));
				}
				sources.Append("{id=\"").Append(name).Append("\",source=").Append(LongString(source))
					.Append(",modules={").Append(modules).AppendLine("}},");
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or DecoderFallbackException)
			{
				issues.Add(new CoreIssue(CoreIssueSeverity.Warning, "NativeHudSourceUnavailable",
					$"无法为独占 boot 加载 {name}。{exception.Message}", entry.SourceFilePath));
			}
		}
		if (sources.Length == 0) return null;
		return new LuaPatchBlock("HD2 native HUD runtime",
			"do\nlocal start = assert(loadstring(" + LongString(runtime) + ", \"@" + ResourceName + "\"))()\n"
			+ "start({\n" + sources + "})\nend");
	}

	private static async ValueTask<string> ReadSourceAsync(AdaptationPatchTocEntry entry, CancellationToken cancellationToken)
	{
		if (entry.TocDataSize > MaximumSourceBytes + LuaResourceFormat.PrefixLength || entry.StreamSize != 0 || entry.GpuResourceSize != 0)
			throw new InvalidDataException("HUD Lua 资源大小或布局无效。");
		var resource = await new AdaptationPatchEntryPayloadReader().ReadPayloadAsync(entry, cancellationToken).ConfigureAwait(false);
		return DecodeSource(resource.TocData);
	}

	private static string DecodeSource(byte[] resource)
	{
		if (!Lua51Bytecode.TryUnwrapResource(resource, out var version, out var payload) || version != LuaResourceFormat.SourceVersion)
			throw new InvalidDataException("HUD 入口必须是有效的版本 2 Lua 源码资源。");
		return StrictUtf8.GetString(payload).Replace("\r\n", "\n", StringComparison.Ordinal);
	}

	private static string LongString(string source)
	{
		var delimiter = "=";
		while (source.Contains("]" + delimiter + "]", StringComparison.Ordinal)) delimiter += "=";
		return "[" + delimiter + "[" + source + "\n]" + delimiter + "]";
	}
}
