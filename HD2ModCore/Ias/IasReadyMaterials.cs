using System.Text.Json.Nodes;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Infrastructure;
using Materials = HD2ModAdaptation.PatchReconstruction.MaterialDependencyResolver;

namespace HD2ModCore.Ias;

public sealed record IasReadyInput(string Path, string? Name, string? Materials = null);

public static class IasReadyMaterials
{
	// 只接受单选项成品和纯材质包。共享归档名不足以证明两包有关联。
	public static async Task<bool> MatchesAsync(string model, string candidate, CancellationToken token)
	{
		try
		{
			if (Includes(model) is null || Includes(candidate) is null) return false;
			var scanner = new PatchTocScanner();
			var provided = new HashSet<ulong>();
			foreach (var file in Patches(candidate, token))
			foreach (var key in await scanner.ScanAssetKeysAsync(file, token).ConfigureAwait(false))
			{
				if (key.TypeId == Materials.MaterialTypeId) provided.Add(key.FileId);
				else if (key.TypeId != Materials.TextureTypeId) return false;
			}
			if (provided.Count == 0) return false;
			var reader = new UnitMaterialReferenceReader();
			var required = new HashSet<ulong>();
			var embedded = new HashSet<ulong>();
			foreach (var file in Patches(model, token))
			{
				var toc = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
				foreach (var entry in scanner.ScanEntries(toc, file))
				{
					if (entry.AssetKey.TypeId == Materials.MaterialTypeId) embedded.Add(entry.AssetKey.FileId);
					if (entry.AssetKey.TypeId != PatchUnitMeshReader.UnitTypeId) continue;
					var bindings = reader.ReadBindings(toc.AsSpan(checked((int)entry.TocDataOffset), checked((int)entry.TocDataSize)));
					foreach (var binding in bindings)
						if (binding.MaterialId != 0) required.Add(binding.MaterialId);
				}
			}
			required.ExceptWith(embedded);
			return required.Overlaps(provided) && !embedded.Overlaps(provided);
		}
		catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException
			or InvalidOperationException or ArgumentException or OverflowException)
		{
			IasTiming.Record($"无法核对 IAS 配套材质：{error.Message}", TimeSpan.Zero);
			return false;
		}
	}

	private static JsonArray? Includes(string root)
	{
		var path = IasFileTree.Under(root, "manifest.json");
		if (!File.Exists(path)) return null;
		var manifest = JsonNode.Parse(File.ReadAllBytes(path));
		return manifest?["Options"] is JsonArray { Count: 1 } options &&
			options[0]?["Include"] is JsonArray { Count: > 0 } includes &&
			includes.All(item => item is JsonValue value && value.TryGetValue<string>(out var pathName) &&
				!string.IsNullOrWhiteSpace(pathName)) ? includes : null;
	}

	private static IEnumerable<string> Patches(string root, CancellationToken token) =>
		(Includes(root) ?? throw new InvalidDataException("IAS 材质选项无效。")).SelectMany(item => IasLibraryScan.ReadFiles(
			IasFileTree.Under(root, item!.GetValue<string>()), token)).Where(IasPackageDetector.IsPatchPayload);

	internal static string Combine(string model, string materials, string work, CancellationToken token)
	{
		var target = Path.Combine(work, Guid.NewGuid().ToString("N"));
		IasFileTree.Copy(model, target);
		var includes = Includes(target) ?? throw new InvalidDataException("IAS 成品选项已更改。");
		// 每个源目录独立列入 Include，保留同名补丁及各自的侧车。重叠 Include 只复制一次。
		var index = 0;
		foreach (var group in Patches(materials, token).Distinct(StringComparer.OrdinalIgnoreCase)
			.GroupBy(path => Path.GetDirectoryName(path)!, StringComparer.OrdinalIgnoreCase))
		{
			index++;
			var folder = index == 1 ? "AttachedMaterials" : $"AttachedMaterials{index}";
			var destination = Path.Combine(target, folder);
			if (Path.Exists(destination)) throw new InvalidDataException("成品包已有同名材质目录。");
			foreach (var patch in group)
			{
				token.ThrowIfCancellationRequested();
				var output = Path.Combine(destination, Path.GetFileName(patch));
				IasFileTree.Copy(patch, output);
				foreach (var suffix in new[] { ".gpu_resources", ".stream" })
					if (File.Exists(patch + suffix)) IasFileTree.Copy(patch + suffix, output + suffix);
			}
			includes.Add(folder);
		}
		if (index == 0) throw new InvalidDataException("配套材质包缺少补丁。");
		File.WriteAllText(Path.Combine(target, "manifest.json"), includes.Root.ToJsonString());
		return target;
	}
}
