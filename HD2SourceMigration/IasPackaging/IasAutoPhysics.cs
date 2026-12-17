using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.AutoPhysics;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static class IasAutoPhysics
{
	private sealed record Unit(JsonNode Row, PatchPhysicsInput Input, AnalyzedUnit Analysis, string Identity);
	private sealed record Edit(Unit Unit, IasAutoEdit Result, UnitMeshModel Model, AnalysisUnit Geometry);

	internal static Dictionary<uint, string> BoneNames(IEnumerable<(uint Hash, string Name)> nodes)
	{
		var names = new Dictionary<uint, string>();
		foreach (var (hash, name) in nodes)
		{
			if (!names.TryAdd(hash, name) && names[hash] != name)
				throw new InvalidDataException($"骨骼哈希 {hash:x8} 对应多个名称，跳过自动补链。");
		}
		return names;
	}

	// The authoring format uses the first driven bone as the chain name and
	// forbids shared driven joints. Only coalesce equivalent definitions.
	internal static bool TryMergeChains(IEnumerable<IasAutoChain> input, out IasAutoChain[] chains)
	{
		chains = [];
		var claimed = new HashSet<string>(StringComparer.Ordinal);
		var unique = new List<IasAutoChain>();
		foreach (var group in input.GroupBy(c => c.Bones[0], StringComparer.Ordinal))
		{
			var chain = group.First();
			if (group.Skip(1).Any(c => !c.Bones.SequenceEqual(chain.Bones) ||
				!c.Radii.SequenceEqual(chain.Radii) || c.Angle != chain.Angle || c.Category != chain.Category ||
				c.HeadGuide != chain.HeadGuide || c.UpperHair != chain.UpperHair ||
				c.FittedGuide != chain.FittedGuide || c.SupportedHair != chain.SupportedHair ||
				c.ExistingSkin != chain.ExistingSkin || c.Column != chain.Column ||
				!c.StripPoints.SequenceEqual(chain.StripPoints) || !c.GuidePoints.SequenceEqual(chain.GuidePoints) ||
				!c.GuideDirections.SequenceEqual(chain.GuideDirections))) return false;
			if (chain.Bones.Any(b => !claimed.Add(b))) return false;
			unique.Add(chain);
		}
		chains = unique.ToArray();
		return true;
	}

	internal static async Task<IasAutoPhysicsResult> ApplyAsync(string input, string raw, string boneHash, bool vpk, CancellationToken ct)
	{
		var manifestPath = Path.Combine(raw, "authored_manifest.json");
		var projectPath = Path.Combine(raw, "authoring_project.json");
		var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false))!;
		var project = JsonNode.Parse(await File.ReadAllTextAsync(projectPath, ct).ConfigureAwait(false))!;
		var shared = project["shared_bones"]!.AsArray();
		var jigglePath = Path.Combine(raw, "jiggle_facts.json");
		var jiggle = File.Exists(jigglePath)
			? JsonNode.Parse(await File.ReadAllTextAsync(jigglePath, ct).ConfigureAwait(false))!.AsArray()
			: new JsonArray();
		var skipped = new List<AutoPhysicsSkip>();
		var added = new List<AutoPhysicsPartResult>();
		var originalUnits = new Dictionary<string, AnalyzedUnit>(StringComparer.OrdinalIgnoreCase);
		if (!vpk)
		{
			var patches = Directory.EnumerateFiles(input).Where(ModPhysicsAnalyzer.IsPatch).ToArray();
			var analysis = await new ModPhysicsAnalyzer(boneHash).AnalyzePatchesAsync(Path.GetFileName(input), input, patches,
				cancellationToken: ct).ConfigureAwait(false);
			if (analysis.ConflictSkip || analysis.Issues.Count > 0)
			{
				skipped.Add(new("Mod", analysis.Reason));
				skipped.AddRange(analysis.Issues.Select(issue => new AutoPhysicsSkip(issue.Input, issue.Reason)));
				skipped.AddRange(analysis.Units.Where(unit => unit.Conflict is not null)
					.Select(unit => new AutoPhysicsSkip(unit.Asset, unit.Conflict!)));
				return new([], skipped);
			}
			originalUnits = analysis.Units.GroupBy(unit => unit.Asset[(unit.Asset.LastIndexOf('/') + 1)..],
				StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1)
				.ToDictionary(group => group.Key, group => group.Single(), StringComparer.OrdinalIgnoreCase);
		}

		var units = new Dictionary<string, List<Unit>>(StringComparer.Ordinal);
		foreach (var domain in new[] { "body", "helmet" })
		{
			units.Add(domain, []);
			if (manifest[domain]?["authoredUnits"] is not JsonArray rows) continue;
			foreach (var row in rows.OfType<JsonObject>())
			{
				ct.ThrowIfCancellationRequested();
				var id = String(row, "nativeUnitIdHex");
				var sourceId = row["sourceUnitIdHex"]?.GetValue<string>() ?? id;
				var asset = $"{String(manifest[domain]!, "archive")}/{id}";
				var slot = String(row, "partSlot");
				try
				{
					var tocPath = String(row, "tocPath");
					var toc = await File.ReadAllBytesAsync(tocPath, ct).ConfigureAwait(false);
					var gpu = await File.ReadAllBytesAsync(String(row, "gpuPath"), ct).ConfigureAwait(false);
					var model = new UnitMeshReader().Read(toc, gpu);
					Dictionary<uint, string> names;
					try
					{
						names = BoneNames(row["snapshotNodes"]!.AsArray().OfType<JsonObject>()
							.Select(node => (node["name_hash"]!.GetValue<uint>(), String(node, "name"))));
					}
					catch (InvalidDataException error)
					{
						skipped.Add(new(asset, error.Message));
						units[domain].Clear();
						break;
					}
					var identity = $"{domain}/{slot}/{(vpk || domain == "helmet" ? "" : sourceId)}";
					var geometry = GeometryInputs.Patch(identity, model, names);
					var original = originalUnits.GetValueOrDefault(sourceId);
					if (!vpk && (original is null || original.Unsupported is not null))
					{
						skipped.Add(new(asset, original?.Unsupported ?? "无法确认此 Unit 的来源物理覆盖。"));
						continue;
					}
					var chains = vpk
						? jiggle.OfType<JsonObject>().Select(j => ("Source jiggle", String(j, "bone"), new[] { String(j, "bone") }))
						: original!.Chains.Select(c => (c.Source, c.Name, c.DrivenNodes.ToArray()));
					var bindings = new List<ExistingChain>();
					foreach (var (source, name, driven) in chains)
					{
						var hashes = driven.Select(n => uint.TryParse(n, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)
							&& n.Length == 8 ? h : Hd2NameHash.Of(n)).ToHashSet();
						var nodes = geometry.Bones.Where(b => hashes.Contains(b.Hash!.Value) || driven.Contains(b.Name))
							.Select(b => b.Index).ToArray();
						if (nodes.Length > 0) bindings.Add(new(source, name, nodes));
					}
					var analysis = PhysicsCoverage.Analyze(geometry, bindings, null, detectMixedHair: true) with { Slot = slot };
					if (analysis.Conflict is { } conflict)
					{
						skipped.Add(new(asset, conflict));
						skipped.Add(new("Mod", "物理覆盖有冲突，整件跳过自动补链。"));
						return new([], skipped);
					}
					var entry = new PatchTocEntry(new(PatchUnitMeshReader.UnitTypeId, ulong.Parse(id, NumberStyles.HexNumber,
						CultureInfo.InvariantCulture)), tocPath, Path.GetFileName(tocPath));
					units[domain].Add(new(row, new(entry, new(entry, toc, [], gpu), model, geometry), analysis, identity));
					if (analysis.Parts.Count == 0) skipped.Add(new(asset, "没有识别到可补的部位。"));
				}
				catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or CoverageAmbiguityException or NotSupportedException)
				{
					skipped.Add(new(asset, ex.Message));
					return new([], skipped);
				}
			}
		}

		var reserved = units.Values.SelectMany(rows => rows.SelectMany(row => row.Input.Model.TransformInfo.NameHashes)).ToHashSet();
		foreach (var (domain, rows) in units)
		{
			if (rows.Count == 0) continue;
			var edits = new List<Edit>();
			var guideBudget = domain == "body" ? SharedGuideBudget(rows, shared) : 256;
			foreach (var unit in rows)
			{
				ct.ThrowIfCancellationRequested();
				var result = PatchAutoPhysics.EditForIas(unit.Identity, unit.Analysis, unit.Input, skipped, new(reserved), guideBudget,
					unit.Row["extraBones"]?.AsArray().Select(b => b!.GetValue<string>()).ToHashSet(StringComparer.Ordinal));
				if (result is null) continue;
				var updated = new UnitMeshReader().Read(result.Write.TocData, result.Write.GpuData);
				Dictionary<uint, string> names;
				try
				{
					names = BoneNames(unit.Input.Geometry.Bones.Select(b => (b.Hash!.Value, b.Name))
						.Concat(result.Chains.SelectMany(chain => chain.Bones).Select(name => (Hd2NameHash.Of(name), name))));
				}
				catch (InvalidDataException error)
				{
					skipped.Add(new(domain, error.Message));
					edits.Clear();
					break;
				}
				var geometry = GeometryInputs.Patch(unit.Identity, updated, names);
				var weighted = WeightedNames(geometry);
				var liveChains = result.Chains.Where(c => c.Bones[..^1].Any(weighted.Contains)).ToArray();
				var chainsByPart = liveChains.ToLookup(chain => chain.PartId);
				var parts = result.Parts.Where(part => chainsByPart.Contains(part.Id)).Select(part => part with
				{
					Chains = chainsByPart[part.Id].Count(),
					DrivenBones = chainsByPart[part.Id].Sum(chain => chain.Bones.Length - 1),
				}).ToArray();
				edits.Add(new(unit, result with { Chains = liveChains, Parts = parts }, updated, geometry));
			}

			if (edits.Count == 0) continue;
			if (domain == "helmet" && (rows.Count != edits.Count ||
				edits.Select(e => string.Join('|', e.Result.Chains.Select(c => string.Join(',', c.Bones)))).Distinct().Count() != 1))
			{
				skipped.Add(new(domain, "官方头盔编译要求各变体提供同一套物理链，当前变体不一致。"));
				continue;
			}
			if (!TryMergeChains(edits.SelectMany(edit => edit.Result.Chains), out var chains))
			{
				skipped.Add(new(domain, "自动物理链的骨骼或参数冲突，保留该部位的原始配置。"));
				continue;
			}
			var colliders = IasAutoPhysicsPresets.BodyColliders(units["body"].Select(u => (u.Input.Geometry, u.Analysis)).ToArray(),
				edits.Select(e => e.Unit.Input.Geometry).ToArray(),
				chains.Any(chain => chain.StripPoints.Length != 0 || chain.GuidePoints.Length != 0),
				chains.All(chain => chain.GuidePoints.Length != 0), chains.Any(c => c.UpperHair));
			if (colliders.Length == 0)
			{
				skipped.Add(new(domain, "缺少所有消费者都能绑定的身体碰撞骨，跳过自动补链。"));
				continue;
			}
			manifest[domain]!["autoChains"] = JsonSerializer.SerializeToNode(chains.Select(chain => IasAutoPhysicsPresets.Chain(chain, colliders)));
			manifest[domain]!["autoColliders"] = JsonSerializer.SerializeToNode(colliders.Select(collider => collider.Authoring()));
			manifest[domain]!["autoChainLinks"] = JsonSerializer.SerializeToNode(IasAutoPhysicsPresets.StripLinks(chains));
			if (domain == "body")
			{
				var poseTargets = new HashSet<string>(StringComparer.Ordinal);
				manifest[domain]!["autoPoseRules"] = JsonSerializer.SerializeToNode(edits.SelectMany(edit =>
				{
					var weighted = WeightedNames(edit.Geometry);
					return IasAutoPhysicsPresets.HairPoseRules(edit.Result.Chains.Where(c => c.SupportedHair && !c.HeadGuide && weighted.Contains(c.Bones[0]) && poseTargets.Add(c.Bones[0])).ToArray(),
						edit.Unit.Input.Geometry, edit.Unit.Input.Model.TransformInfo);
				}).Take(64));
			}
			var published = shared.OfType<JsonObject>().Select(b => String(b, "name")).ToHashSet(StringComparer.Ordinal);
			foreach (var edit in edits)
			{
				await ApplyEdit(edit, shared, published, ct).ConfigureAwait(false);
				added.AddRange(edit.Result.Parts);
			}
			if (domain != "body") continue;
			var changed = edits.ToDictionary(edit => edit.Unit.Row, edit => edit.Model);
			foreach (var row in manifest[domain]!["authoredUnits"]!.AsArray().OfType<JsonObject>())
			{
				var path = String(row, "tocPath") + ".preview.json";
				if (!changed.TryGetValue(row, out var model))
				{
					var toc = await File.ReadAllBytesAsync(String(row, "tocPath"), ct).ConfigureAwait(false);
					var gpu = await File.ReadAllBytesAsync(String(row, "gpuPath"), ct).ConfigureAwait(false);
					model = new UnitMeshReader().Read(toc, gpu, options: UnitMeshReadOptions.StructureOnly);
				}
				await File.WriteAllTextAsync(path, JsonSerializer.Serialize(VpkExtractor.BuildPreviewModel(model)), ct).ConfigureAwait(false);
				row["previewModelPath"] = path;
			}
		}
		await File.WriteAllTextAsync(projectPath, project.ToJsonString(), ct).ConfigureAwait(false);
		await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString(), ct).ConfigureAwait(false);
		return new(added.DistinctBy(part => part.Id).ToArray(), skipped.Distinct().ToArray());
	}

	private static async Task ApplyEdit(Edit edit, JsonArray shared, HashSet<string> published, CancellationToken ct)
	{
		var row = edit.Unit.Row;
		var tocPath = String(row, "tocPath");
		await File.WriteAllBytesAsync(tocPath, edit.Result.Write.TocData, ct).ConfigureAwait(false);
		await File.WriteAllBytesAsync(String(row, "gpuPath"), edit.Result.Write.GpuData, ct).ConfigureAwait(false);
		var info = edit.Model.TransformInfo;
		var snapshots = row["snapshotNodes"]!.AsArray();
		var extras = (row["extraBones"] ??= new JsonArray()).AsArray();
		foreach (var bone in edit.Geometry.Bones.Skip(snapshots.Count))
		{
			var world = Hd2RigReader.FromHd2RowVector(info.Matrices[bone.Index].Values);
			var parent = Hd2RigReader.FromHd2RowVector(info.Matrices[bone.Parent].Values);
			var local = Matrix(parent.Inverse() * world);
			snapshots.Add(JsonSerializer.SerializeToNode(new { name = bone.Name, name_hash = bone.Hash, parent = bone.Parent, world = Matrix(world) }));
			extras.Add(JsonValue.Create(bone.Name));
			if (published.Add(bone.Name))
				shared.Add(JsonSerializer.SerializeToNode(new { name = bone.Name, parent = edit.Geometry.Bones[bone.Parent].Name,
					is_avatar_source = false, rest_local = local, avatar_source_rest_local = local }));
		}
		var added = WeightedNames(edit.Geometry).Intersect(extras.Select(value => value!.GetValue<string>()), StringComparer.Ordinal);
		row["weightedBones"] = JsonSerializer.SerializeToNode(row["weightedBones"]!.AsArray().Select(value => value!.GetValue<string>())
			.Union(added, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
	}

	private static HashSet<string> WeightedNames(AnalysisUnit geometry) => geometry.Meshes.SelectMany(mesh => mesh.Vertices)
		.SelectMany(vertex => vertex.Weights).Select(weight => geometry.Bones[weight.Bone].Name).ToHashSet(StringComparer.Ordinal);

	private static int SharedGuideBudget(List<Unit> units, JsonArray shared)
	{
		var parts = units.Sum(u => PatchAutoPhysics.SelectForIas(u.Analysis, []).Count);
		if (parts == 0) return 0;
		var parents = shared.OfType<JsonObject>().ToDictionary(b => String(b, "name"), b => b["parent"]?.GetValue<string>());
		var needed = new HashSet<string>(StringComparer.Ordinal);
		var targets = units.SelectMany(u => u.Row["weightedBones"]!.AsArray()).Select(v => v!.GetValue<string>())
			.Concat(["hips", "spine", "spine1", "chest", "neck", "l_thigh", "l_knee", "r_thigh", "r_knee",
				"l_clavicle", "r_clavicle", "l_shoulder", "r_shoulder"]);
		foreach (var name in targets)
		{
			var bone = name;
			while (bone is not null && parents.TryGetValue(bone, out var parent) && needed.Add(bone))
				bone = parent;
		}
		return Math.Max(0, 256 - needed.Count) / parts;
	}

	private static string String(JsonNode row, string key) => row[key]!.GetValue<string>();

	private static double[] Matrix(Mat4 m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34];
}
