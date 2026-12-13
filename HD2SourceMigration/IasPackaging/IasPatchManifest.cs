using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;

namespace HD2SourceMigration.IasPackaging;

/// <summary>Resolve author includes before flattening repeated patch filenames.</summary>
public sealed class IasPatchManifest
{
	private sealed record Document(Option[]? Options);
	private sealed record Option(string? Name, string[]? Include, Option[]? SubOptions);
	internal sealed record Choice(string Name, string[] Files);
	internal sealed record Family(string Name, Choice[] Choices);
	internal List<Family> Families { get; } = [];
	internal bool Inferred { get; private init; }
	public IEnumerable<string> DefaultFiles => Families.SelectMany(f => f.Choices[0].Files);
	public Task<IasOrdinaryAppearance> PrepareOrdinaryAsync(string sdk, string gameData, string stage, string name,
		Func<IReadOnlyList<IasStaticChoice>, Task<int[]>> choose, CancellationToken ct) =>
		PatchExtractor.PrepareOrdinaryAsync(this, sdk, gameData, stage, name, choose, ct);

	public static IasPatchManifest? Read(string root, CancellationToken ct)
	{
		if (!Directory.Exists(root)) return null;
		var safe = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
		var path = Directory.EnumerateFiles(root, "manifest.json", safe).FirstOrDefault();
		return (path is null ? null : ReadDeclared(root, path, safe, ct)) ?? Infer(root, safe, ct);
	}

	private static IasPatchManifest? Infer(string root, EnumerationOptions safe, CancellationToken ct)
	{
		safe.RecurseSubdirectories = true;
		var folders = PatchExtractor.OrderedPatchFiles(Directory.EnumerateFiles(root, "*.patch_*", safe))
			.GroupBy(file => Path.GetDirectoryName(file)!, StringComparer.OrdinalIgnoreCase)
			.OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase).ToArray();
		if (folders.Length < 2) return null;
		var scanner = new PatchTocScanner();
		var candidates = new List<(string Key, HashSet<ulong> Units, Choice Choice)>();
		foreach (var folder in folders)
		{
			var resources = new Dictionary<AssetKey, string>();
			foreach (var file in folder)
			{
				ct.ThrowIfCancellationRequested();
				var archive = Path.GetFileName(file)[..16].ToLowerInvariant();
				foreach (var entry in scanner.ScanEntries(File.ReadAllBytes(file), Path.GetFileName(file)))
					resources[entry.AssetKey] = archive;
			}
			if (resources.Count == 0) continue;
			var units = resources.Keys.Where(k => k.TypeId == PatchUnitMeshReader.UnitTypeId).ToArray();
			// Additional textures can differ between looks. Only use the full asset
			// set as a key when there is no model in this directory.
			var scope = units.Length == 0 ? resources.Keys.ToArray() : units;
			var key = string.Join(",", scope.OrderBy(k => k.TypeId).ThenBy(k => k.FileId)
				.Select(k => $"{resources[k]}:{k.TypeId:x16}:{k.FileId:x16}"));
			candidates.Add((key, units.Select(k => k.FileId).ToHashSet(),
				new Choice(Path.GetFileName(folder.Key), folder.ToArray())));
		}
		var groups = candidates.GroupBy(c => c.Key).OrderBy(g => g.Count() > 1).ToArray();
		if (!groups.Any(g => g.First().Units.Count > 0 && g.Count() > 1)) return null;
		var plan = new IasPatchManifest { Inferred = true };
		var controlled = new HashSet<ulong>();
		foreach (var group in groups)
		{
			var ids = group.First().Units;
			if (group.Count() > 1 && ids.Overlaps(controlled)) return null;
			if (group.Count() > 1) controlled.UnionWith(ids);
			var name = ids.Count == 0 ? "材质" : "部位";
			plan.Families.Add(new($"{name} {plan.Families.Count + 1}", group.Select(c => c.Choice).ToArray()));
		}
		return plan;
	}

	private static IasPatchManifest? ReadDeclared(string root, string path, EnumerationOptions safe, CancellationToken ct)
	{
		Document? doc;
		try
		{
			doc = JsonSerializer.Deserialize<Document>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web)
			{
				AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip
			});
		}
		catch (JsonException) { return null; }
		if (doc?.Options is not { } options || !options.Any(o => o?.SubOptions is { Length: > 1 })) return null;
		safe.RecurseSubdirectories = true;
		var files = PatchExtractor.OrderedPatchFiles(Directory.EnumerateFiles(root, "*.patch_*", safe)).ToArray();
		if (files.Length == 0) return null;
		var plan = new IasPatchManifest();
		var scanner = new PatchTocScanner();
		bool hasVariants = false;
		foreach (var option in options)
		{
			ct.ThrowIfCancellationRequested();
			if (option is null) return null;
			var children = option.SubOptions is { Length: > 0 } sub ? sub : [option];
			if (children.Any(c => c is null || c.SubOptions is { Length: > 0 } && c != option)) return null;
			var choices = children.Select(child => new Choice(child.Name ?? "默认",
				Resolve(child == option ? child.Include ?? [] : [.. option.Include ?? [], .. child.Include ?? []]))).ToArray();
			if (choices.All(c => c.Files.Length == 0)) continue;
			if (choices.Any(c => c.Files.Length == 0)) return null;
			plan.Families.Add(new(option.Name ?? "部位", choices));
			if (hasVariants || choices.Length < 2) continue;
			var ids = UnitIds(choices[0]);
			hasVariants = ids.Count > 0 && choices.Skip(1).All(c => UnitIds(c).SetEquals(ids));
		}
		return hasVariants ? plan : null;

		HashSet<ulong> UnitIds(Choice choice) => choice.Files.SelectMany(file =>
		{
			ct.ThrowIfCancellationRequested();
			return scanner.ScanEntries(File.ReadAllBytes(file), Path.GetFileName(file));
		}).Where(e => e.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId).Select(e => e.AssetKey.FileId).ToHashSet();

		string[] Resolve(string[] includes)
		{
			var selected = new List<string>();
			foreach (var include in includes)
			{
				if (string.IsNullOrWhiteSpace(include)) continue;
				var relative = include.Replace('\\', '/');
				if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('/').Contains(".."))
					throw new InvalidDataException($"普通 Mod 的 Include 路径不安全：{include}");
				var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relative, Path.GetFullPath(root)));
				var prefix = target + Path.DirectorySeparatorChar;
				selected.AddRange(files.Where(f => Path.GetFullPath(f).Equals(target, StringComparison.OrdinalIgnoreCase)
					|| Path.GetFullPath(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
			}
			return selected.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
		}
	}
}
