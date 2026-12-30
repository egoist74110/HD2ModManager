using System.IO.Compression;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using static HD2SourceMigration.IasPackaging.IasAssets;

namespace HD2SourceMigration.IasPackaging;

public sealed record IasStaticChoice(int Index, string Title, string[] Labels);
public sealed record IasOrdinaryAppearance(string Model, string? Variants, IReadOnlyList<string> Warnings);

internal static partial class PatchExtractor
{
	/// <summary>
	/// 部件能在游戏里单独切换：各选项除模型外只带骨架资源，且内容一致（作者常把它和模型一起打进每个选项）。
	/// </summary>
	internal static bool OnlyUnitsDiffer(IReadOnlySet<AssetKey> keys,
		Func<IReadOnlyList<Dictionary<AssetKey, RawPatchEntry>>> choices)
	{
		var others = keys.Where(key => key.TypeId != UnitTypeId).ToArray();
		if (others.Length == 0) return true;
		if (others.Any(key => key.TypeId != PatchUnitMeshReader.BoneTypeId)) return false;
		var read = choices();
		return others.All(key => read.All(choice => SamePayload(choice[key], read[0][key])));
	}

	internal static async Task<IasOrdinaryAppearance> PrepareOrdinaryAsync(IasPatchManifest plan, string sdk,
		string gameData, string stage, string name, Func<IReadOnlyList<IasStaticChoice>, Task<int[]>> choose, CancellationToken ct)
	{
		var catalog = new IasPackagingDependencies("", sdk, null).BindingCatalog;
		var targets = ReadBindingTargets(catalog).Values;
		var owned = targets.SelectMany(t => t.OwnedUnits).ToHashSet();
		var scanner = new PatchTocScanner();
		var warnings = new List<string>();
		if (plan.Inferred) warnings.Add("未找到选项清单，已按补丁覆盖范围识别款式，默认使用目录排序首项。");
		var families = new List<IasPatchManifest.Family>();
		var live = new HashSet<int>();
		var fixedChoices = new List<IasStaticChoice>();
		var candidates = new Dictionary<int, HashSet<ulong>>();
		var lastWriter = new Dictionary<ulong, int>();
		foreach (var family in plan.Families)
		{
			var keys = family.Choices.Select(choice => choice.Files.SelectMany(path =>
			{
				ct.ThrowIfCancellationRequested();
				return scanner.ScanEntries(File.ReadAllBytes(path), Path.GetFileName(path)).Select(e => e.AssetKey);
			}).ToHashSet()).ToArray();
			var ids = keys[0].Where(k => k.TypeId == UnitTypeId).Select(k => k.FileId).ToHashSet();
			var allIds = keys.SelectMany(k => k).Where(k => k.TypeId == UnitTypeId).Select(k => k.FileId).ToHashSet();
			if (allIds.Count > 0 && !allIds.Overlaps(owned))
			{
				warnings.Add($"跳过非护甲选项：{family.Name}。");
				continue;
			}
			var index = families.Count;
			families.Add(family);
			foreach (var id in allIds) lastWriter[id] = index;
			if (family.Choices.Length < 2) continue;
			if (ids.Count > 0 && targets.Any(target => ids.IsSubsetOf(target.OwnedUnits)) && keys.All(k => k.SetEquals(keys[0]))
				&& OnlyUnitsDiffer(keys[0], () => family.Choices.Select(choice => ReadModPatchEntries(choice.Files, scanner, ct)).ToArray()))
				candidates[index] = ids;
		}
		for (var index = 0; index < families.Count; index++)
		{
			var family = families[index];
			if (family.Choices.Length < 2) continue;
			if (candidates.TryGetValue(index, out var ids) && ids.All(id => lastWriter[id] == index))
				live.Add(index);
			else fixedChoices.Add(new(index, family.Name, family.Choices.Select(c => c.Name).ToArray()));
		}
		var picks = fixedChoices.Count > 0 ? await choose(fixedChoices).ConfigureAwait(false) : [];
		if (picks.Length != fixedChoices.Count) throw new InvalidDataException("外观选择数量不匹配。");
		for (var i = 0; i < picks.Length; i++)
		{
			var family = families[fixedChoices[i].Index];
			if ((uint)picks[i] >= family.Choices.Length) throw new InvalidDataException("外观选择已失效。");
			families[fixedChoices[i].Index] = family with { Choices = [family.Choices[picks[i]]] };
		}

		var files = families.SelectMany(f => f.Choices[0].Files).ToArray();
		var entries = new Dictionary<AssetKey, RawPatchEntry>();
		foreach (var file in files)
			foreach (var pair in ReadModPatchEntries([file], scanner, ct)) entries[pair.Key] = pair.Value;
		var materials = entries.Values.Where(e => e.TypeId != UnitTypeId).ToArray();
		var used = new HashSet<ulong>();
		var reader = new UnitMaterialReferenceReader();
		void Collect(RawPatchEntry unit)
		{
			foreach (var binding in reader.ReadBindings(unit.TocData)) used.Add(binding.MaterialId);
		}
		foreach (var unit in entries.Values.Where(e => e.TypeId == UnitTypeId)) Collect(unit);
		var groups = new List<object>();
		var variantDir = Directory.CreateDirectory(Path.Combine(stage, "variants")).FullName;
		foreach (var index in live.Order())
		{
			var family = families[index];
			var basis = ReadModPatchEntries(family.Choices[0].Files, scanner, ct);
			if (basis.Any(p => p.Key.TypeId == UnitTypeId && !SamePayload(entries[p.Key], p.Value)))
				throw new InvalidDataException($"「{family.Name}」默认部件被其他分组覆盖，不能安全添加差分。");
			var options = new List<object>();
			for (int i = 1; i < family.Choices.Length; i++)
			{
				var choice = family.Choices[i];
				var units = ReadModPatchEntries(choice.Files, scanner, ct);
				var payloads = new Dictionary<string, string>();
				foreach (var (key, unit) in units.Where(p => p.Key.TypeId == UnitTypeId))
				{
					Collect(unit);
					if (SamePayload(unit, basis[key])) continue;
					var stem = $"{index}-{i}-{unit.FileId:x16}";
					payloads.Add(unit.FileId.ToString("x16"), stem);
					var path = Path.Combine(variantDir, stem);
					await File.WriteAllBytesAsync(path + ".toc", unit.TocData, ct).ConfigureAwait(false);
					await File.WriteAllBytesAsync(path + ".stream", unit.StreamData, ct).ConfigureAwait(false);
					await File.WriteAllBytesAsync(path + ".gpu", unit.GpuData, ct).ConfigureAwait(false);
				}
				if (payloads.Count != 0) options.Add(new { label = choice.Name, payloads });
			}
			if (options.Count > 0) groups.Add(new { label = family.Name, first = family.Choices[0].Name,
				keys = basis.Keys.Where(k => k.TypeId == UnitTypeId).Select(k => k.FileId.ToString("x16")).Order().ToArray(), options });
		}
		await CheckPatchTexturesAsync(materials, used, new GameDataPackageResolver(gameData), warnings, ct).ConfigureAwait(false);
		var edits = materials.Where(e => !ReferenceEquals(entries[new(e.TypeId, e.FileId)], e))
			.ToDictionary(e => new AssetKey(e.TypeId, e.FileId));
		var safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
		var model = Path.Combine(Directory.CreateDirectory(Path.Combine(stage, "input")).FullName,
			(safe.Length > 72 ? safe[..72] : safe) + ".zip");
		using (var zip = ZipFile.Open(model, ZipArchiveMode.Create))
		{
			var next = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (var path in files)
			{
				var archive = Path.GetFileName(path)[..16];
				var n = next.GetValueOrDefault(archive);
				next[archive] = n + 1;
				foreach (var ext in new[] { "", ".gpu_resources", ".stream" })
				{
					if (!File.Exists(path + ext)) continue;
					var dest = zip.CreateEntry($"{archive}.patch_{n}{ext}", CompressionLevel.Fastest);
					await using var output = dest.Open();
					if (ext.Length == 0 && edits.Count > 0)
					{
						var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
						foreach (var e in scanner.ScanEntries(bytes, Path.GetFileName(path)))
							if (edits.TryGetValue(e.AssetKey, out var edit) &&
								bytes.AsSpan((int)e.TocDataOffset, (int)e.TocDataSize).SequenceEqual(entries[e.AssetKey].TocData))
								edit.TocData.CopyTo(bytes, (int)e.TocDataOffset);
						await output.WriteAsync(bytes, ct).ConfigureAwait(false);
					}
					else
					{
						await using var source = File.OpenRead(path + ext);
						await source.CopyToAsync(output, ct).ConfigureAwait(false);
					}
				}
			}
		}
		if (groups.Count == 0) return new(model, null, warnings);
		var spec = Path.Combine(variantDir, "groups.json");
		await File.WriteAllTextAsync(spec, JsonSerializer.Serialize(groups), ct).ConfigureAwait(false);
		return new(model, spec, warnings);
	}
}
