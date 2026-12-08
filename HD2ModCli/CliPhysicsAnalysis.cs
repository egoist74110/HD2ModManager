using System.Text.Json;
using FileDecryptor;
using HD2GameItemAssets;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Infrastructure;
using HD2SourceMigration.AutoPhysics;

namespace HD2ModCli;

internal static class CliPhysicsAnalysis
{
	internal static async Task<int> RunAsync(CliInvocation invocation)
	{
		var args = invocation.Command.Skip(2).Select(Path.GetFullPath).ToArray();
		if (args.Length == 0)
			throw new CliUserException("InvalidArguments", "physics analyze <Mod 目录、VPK/GMA/GLB 或 Patch 路径...> [--json] [--output <JSON 文件>]");
		var analyzer = new ModPhysicsAnalyzer();
		ModPhysicsAnalysis result;
		if (args.Length > 1)
		{
			if (args.Any(path => !File.Exists(path) || !ModPhysicsAnalyzer.IsPatch(path)))
				throw new CliUserException("InvalidArguments", "多个输入必须是现有 Patch 文件。");
			result = await analyzer.AnalyzePatchesAsync("Patch 集合", args[0], args).ConfigureAwait(false);
		}
		else
		{
			result = await AnalyzeNodeAsync(analyzer, args[0]).ConfigureAwait(false);
		}
		if (invocation.Options.Output is { } output)
		{
			if (!Path.GetExtension(output).Equals(".json", StringComparison.OrdinalIgnoreCase))
				throw new CliUserException("InvalidArguments", "分析报告的输出文件后缀必须是 .json。");
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(result), invocation.Options.Overwrite).ConfigureAwait(false);
		}
		else
			CliOutput.WriteJson(result);
		return 0;
	}

	internal static async Task<int> ApplyAsync(CliInvocation invocation)
	{
		if (invocation.Command.Count != 3 || invocation.Options.Output is not { } output)
			throw new CliUserException("InvalidArguments", "physics apply <Mod 目录> --output <新目录> [--parts auto | <部位ID,...>] [--overwrite]");
		var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(invocation.Command[2]));
		if (!Directory.Exists(path) || Directory.Exists(Path.Combine(path, "main")) &&
			Directory.Exists(Path.Combine(path, "companion", "HD2IndependentRig")))
			throw new CliUserException("InvalidArguments", "physics apply 需要现有普通 Patch Mod 目录。");
		var parts = invocation.Options.PhysicsParts;
		HashSet<string>? selection = null;
		if (parts is not null && !parts.Equals("auto", StringComparison.OrdinalIgnoreCase))
		{
			var ids = parts.Split(',', StringSplitOptions.TrimEntries);
			if (ids.Any(id => id.Length == 0 || id.Equals("auto", StringComparison.OrdinalIgnoreCase)))
				throw new CliUserException("InvalidArguments", "--parts 需要 auto 或逗号分隔的完整部位 ID。");
			selection = ids.ToHashSet(StringComparer.Ordinal);
		}
		var patches = Patches(path);
		var analyzer = new ModPhysicsAnalyzer();
		var analysis = await AnalyzeNodeAsync(analyzer, path, retainPatchInputs: true).ConfigureAwait(false);
		var gameData = invocation.Options.GameData ?? CoreServices.CreateGameDataLocator().Locate()?.GameDataDirectory;
		var bodies = gameData is not null && Directory.Exists(gameData) ? new VanillaBodies(gameData) : null;
		var result = await PatchAutoPhysics.ApplyAsync(analysis, patches, output, selection, invocation.Options.Overwrite,
			bodyFallback: ReadBodyFallback).ConfigureAwait(false);
		CliOutput.WriteJson(result);
		return 0;

		async Task<BodyCollision.Capsule[]> ReadBodyFallback(AnalyzedUnit unit, CancellationToken ct)
		{
			var related = await analyzer.ReadRelatedBodiesAsync(analysis.RelatedBodyPatches, unit, ct).ConfigureAwait(false);
			var contacts = BodyCollision.Build(unit, [], related);
			if (contacts.Length > 0 || bodies is null) return contacts;
			return BodyCollision.Build(unit, [], await bodies.ReadAsync(unit, ct).ConfigureAwait(false));
		}
	}

	private sealed class VanillaBodies(string gameData)
	{
		private GameItemAssetRecord[]? kits;
		private readonly GameDataUnitMeshReader reader = new(new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(gameData));

		internal async Task<IReadOnlyList<AnalysisUnit>> ReadAsync(AnalyzedUnit unit, CancellationToken ct)
		{
			var input = unit.PatchInput!;
			var unitId = input.Entry.AssetKey.FileId;
			try
			{
				if (kits is null)
				{
					var path = Path.Combine(gameData, "game", "generated_customization_armor_sets.dl_bin");
					var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
#pragma warning disable CS0618
					var decoded = Decryptor.CreateWithEmbeddedKeys().DecodeData(bytes);
#pragma warning restore CS0618
					kits = CustomizationArmorSetsReader.Read(decoded).Items.Where(item => item.KitType == CustomizationKitType.Armor &&
						item.ArchiveHash != 0).ToArray();
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
			{
				kits = [];
			}
			var matches = kits.Where(kit => kit.Pieces.Any(piece => piece.UnitAsset.NameHash == unitId)).Take(2).ToArray();
			if (matches.Length != 1) return [];
			var kit = matches[0];
			var bodyTypes = kit.Pieces.Where(piece => piece.UnitAsset.NameHash == unitId).Select(piece => piece.BodyType).ToHashSet();
			var patch = Path.GetFileName(input.Entry.SourceFilePath);
			var sourceArchive = patch[..patch.LastIndexOf(".patch_", StringComparison.OrdinalIgnoreCase)];
			var names = input.Geometry.Bones.Where(bone => bone.Hash.HasValue).GroupBy(bone => bone.Hash!.Value)
				.ToDictionary(group => group.Key, group => group.First().Name);
			var bodies = new List<AnalysisUnit>();
			foreach (var group in kit.Pieces.Where(piece => bodyTypes.Contains(piece.BodyType) &&
				piece.Slot is CustomizationKitSlot.Torso or CustomizationKitSlot.Hips or CustomizationKitSlot.LeftLeg or CustomizationKitSlot.RightLeg)
				.GroupBy(piece => piece.Slot).OrderBy(group => group.Key))
			{
				var entries = group.Select(piece => piece.UnitAsset.NameHash).Distinct().ToArray();
				if (entries.Length != 1) continue;
				var key = new AssetKey(PatchUnitMeshReader.UnitTypeId, entries[0]);
				foreach (var archive in new[] { kit.ArchiveHashHex, sourceArchive }.Distinct(StringComparer.OrdinalIgnoreCase))
				{
					try
					{
						var donor = await reader.ReadAsync(archive, key, [kit.ArchiveHashHex, sourceArchive],
							cancellationToken: ct).ConfigureAwait(false);
						bodies.Add(GeometryInputs.Patch(archive + "/" + entries[0].ToString("x16"), donor.Model, names));
						break;
					}
					catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
						NotSupportedException or CoverageAmbiguityException)
					{
						// 原版载体没有可解析网格或 bind，不用其他套装猜测。
					}
				}
			}
			return bodies;
		}
	}

	private static string[] Patches(string directory) => ModNodePayloadLayout.EnumerateEffectiveFilesByName(directory).Values
		.Where(ModPhysicsAnalyzer.IsPatch).Order(StringComparer.Ordinal).ToArray();

	private static async Task<ModPhysicsAnalysis> AnalyzeNodeAsync(ModPhysicsAnalyzer analyzer, string path, bool retainPatchInputs = false)
	{
		if (!Directory.Exists(path) || !retainPatchInputs && Directory.Exists(Path.Combine(path, "main")))
			return await analyzer.AnalyzeAsync(path).ConfigureAwait(false);
		var selected = Patches(path);
		var name = Path.GetFileName(path);
		var root = Path.GetDirectoryName(path);
		var options = new List<ModPhysicsAnalysis>();
		var logical = ModNodeStorageProtocol.TryReadLogicalNodeId(path, out var logicalId);
		Guid.TryParse(ModSettingsFile.TryRead(path)?.Id, out var settingsId);
		var host = logical ? logicalId.Value : settingsId;
		var optionPaths = new List<string>();
		var optionEvidence = new List<string>();
		var bodyEvidence = new List<string>();
		if (root is not null && (logical || File.Exists(Path.Combine(root, "library.json"))))
		{
			var ownHosts = await ReadHostsAsync(path).ConfigureAwait(false);
			foreach (var sibling in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
			{
				var siblingHosts = await ReadHostsAsync(sibling).ConfigureAwait(false);
				if (host != Guid.Empty && siblingHosts.Contains(host)) optionPaths.Add(sibling);
				if (ownHosts.Length == 0) continue;
				var siblingLogical = ModNodeStorageProtocol.TryReadLogicalNodeId(sibling, out var siblingId);
				Guid.TryParse(ModSettingsFile.TryRead(sibling)?.Id, out var siblingSettings);
				if (ownHosts.Contains(siblingLogical ? siblingId.Value : siblingSettings) || siblingHosts.Intersect(ownHosts).Any())
				{
					var related = Patches(sibling);
					optionEvidence.AddRange(related);
					if (retainPatchInputs && !string.Equals(sibling, path, StringComparison.OrdinalIgnoreCase))
						bodyEvidence.AddRange(related);
				}
			}
			optionEvidence.AddRange(optionPaths.SelectMany(Patches));
			foreach (var sibling in optionPaths)
			{
				var option = await analyzer.AnalyzePatchesAsync(Path.GetFileName(sibling), sibling,
					[.. selected, .. Patches(sibling)], optionBoneEvidence: optionEvidence).ConfigureAwait(false);
				options.Add(option);
			}
		}
		if (selected.Length == 0 && options.Count == 0)
			return await analyzer.AnalyzeAsync(path).ConfigureAwait(false);
		var own = await analyzer.AnalyzePatchesAsync(name, path, selected, optionBoneEvidence: optionEvidence,
			retainPatchInputs: retainPatchInputs).ConfigureAwait(false);
		return options.Count == 0 ? own with { RelatedBodyPatches = bodyEvidence } :
			ModPhysicsAnalyzer.Summarize(name, path, own.Units, own.Issues, options, alternativeOptions: true);
	}

	private static async Task<Guid[]> ReadHostsAsync(string directory)
	{
		var metadata = ModNodeStorageProtocol.OptionRelationPath(directory);
		if (!File.Exists(metadata)) return [];
		using var document = JsonDocument.Parse(await File.ReadAllTextAsync(metadata).ConfigureAwait(false));
		return document.RootElement.TryGetProperty("hostModGuids", out var hosts) && hosts.ValueKind == JsonValueKind.Array
			? hosts.EnumerateArray().Select(id => Guid.TryParse(id.GetString(), out var guid) ? guid : Guid.Empty)
				.Where(guid => guid != Guid.Empty).ToArray()
			: [];
	}
}
