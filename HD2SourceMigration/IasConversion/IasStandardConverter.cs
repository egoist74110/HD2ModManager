using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record IasDependency(ulong Id, string? GameArchive);
public sealed record IasStandardResult(string ModDirectory, int BaseUnits, int OptionUnits,
	IReadOnlyList<IasDependency> ExternalTextures, IReadOnlyList<IasDependency> ExternalMaterials);

public sealed partial class IasStandardConverter(Func<string, uint> boneHash, IasTargetResolver resolveTarget,
	IReadOnlyDictionary<ulong, byte[]> materialTemplates)
{
	private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
	private static readonly PatchTocScanner scanner = new();
	private readonly PatchEntryPayloadReader payloadReader = new();

	public async Task<IasStandardResult> ConvertAsync(string sampleDirectory, string gameData, string outputDirectory,
		CancellationToken cancellationToken = default, bool mergeHelmet = false, string? displayName = null, double modelScale = 1, double headScale = 1, bool enableIasPhysics = false, bool fullBodyOnHelmet = false)
	{
		if (mergeHelmet && fullBodyOnHelmet)
			throw new ArgumentException("只能选择一种头身合并方式。");
		IasModelFit.ValidateScale(modelScale);
		if (headScale is not (>= 0.5 and <= 2)) throw new ArgumentOutOfRangeException(nameof(headScale));
		var sample = Path.GetFullPath(sampleDirectory);
		var output = Path.GetFullPath(outputDirectory);
		var game = Path.GetFullPath(gameData);
		if (IsWithin(output, sample) || IsWithin(output, game))
			throw new ArgumentException("IAS 输出目录必须位于源包和游戏数据目录之外。", nameof(outputDirectory));
		var mod = Path.Combine(output, "mod");
		if (Directory.Exists(mod) || File.Exists(mod))
			throw new IOException($"IAS 输出目录已存在：{mod}。");

		var main = Path.Combine(sample, "main");
		var companion = Path.Combine(sample, "companion", "HD2IndependentRig");
		var plans = IasPackageRoutes.Read(companion);
		if (!Directory.Exists(main))
			throw new InvalidDataException("IAS 包缺少 main 目录。");
		var (patches, textureOptions) = await ReadPatchesAsync(main, cancellationToken).ConfigureAwait(false);

		// 同一归档由较新的补丁覆盖。跨归档的材质 ID 不可静默选取。
		var resources = new Dictionary<AssetKey, PatchTocEntry>();
		foreach (var patch in patches.OrderBy(patch => patch.Number))
			foreach (var entry in patch.Entries.Where(entry => entry.AssetKey.TypeId is
				MaterialDependencyResolver.MaterialTypeId or MaterialDependencyResolver.TextureTypeId))
			{
				if (resources.TryGetValue(entry.AssetKey, out var previous) &&
					!string.Equals(ArchiveName(previous), ArchiveName(entry), StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException($"IAS 主包在不同归档重复定义材质或贴图 {entry.AssetKey.FileId:x16}。");
				resources[entry.AssetKey] = entry;
			}

		var profiles = ReadProfiles(companion, plans.Select(plan => plan.Equipment).ToArray());
		var physicsSources = new Dictionary<ulong, IasPhysicsSource>();
		var sharedPhysics = new Dictionary<ulong, IasPhysicsSource>();
		var physicsNotes = new SortedSet<string>(StringComparer.Ordinal);
		var simulatedChains = new HashSet<IasPhysicsChain>();
		var usedPhysicsSources = new HashSet<ulong>();
		var poseOutputs = new HashSet<IasPoseRule>();
		var physicsProfiles = new Dictionary<ulong, IasRigProfile>(profiles);
		Dictionary<ulong, IasPoseSource> poses = [];
		string? equipmentKey = null;
		// A static full-body helmet keeps the same skin bindings as the animated model.
		// Only the optional runtime program drives these bones after export.
		if (enableIasPhysics || fullBodyOnHelmet)
		{
			poses = ReadPosePrograms(companion, profiles);
			using var equipmentDigest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			foreach (var file in Directory.EnumerateFiles(companion).Where(file =>
				Path.GetExtension(file).ToLowerInvariant() is ".rigbin" or ".hd2phys" or ".hd2pose" or ".hd2shared")
				.OrderBy(Path.GetFileName, StringComparer.Ordinal))
			{
				using var input = File.OpenRead(file);
				equipmentDigest.AppendData(await SHA256.HashDataAsync(input, cancellationToken).ConfigureAwait(false));
			}
			equipmentKey = FormattableString.Invariant($"{Convert.ToHexString(equipmentDigest.GetHashAndReset())}/{modelScale:R}/{headScale:R}");
			foreach (var path in Directory.EnumerateFiles(companion, "*.hd2phys").Order(StringComparer.Ordinal))
			{
				var source = IasPhysicsReader.Read(File.ReadAllBytes(path));
				if (!physicsSources.TryAdd(source.UnitId, source))
					throw new InvalidDataException($"IAS 物理资料重复定义 Unit {source.UnitId:x16}。");
				const string canonicalPhysicsSuffix = ".canonical.hd2phys";
				if (!path.EndsWith(canonicalPhysicsSuffix, StringComparison.OrdinalIgnoreCase))
					continue;
				var stem = path[..^canonicalPhysicsSuffix.Length];
				var canonicalPath = stem + ".canonical.rigbin";
				var consumersPath = stem + ".consumers.rigbin";
				if (!File.Exists(canonicalPath) || !File.Exists(consumersPath))
					throw new InvalidDataException($"IAS 共享物理资料缺少配套骨骼文件：{Path.GetFileName(path)}。");
				using var canonical = File.OpenRead(canonicalPath);
				if (!IasRigReader.Read(canonical).TryGetValue(source.UnitId, out var canonicalProfile))
					throw new InvalidDataException($"IAS 共享物理缺少权威骨骼 Unit {source.UnitId:x16}。");
				physicsProfiles[source.UnitId] = canonicalProfile;
				using var consumers = File.OpenRead(consumersPath);
				foreach (var unit in IasRigReader.Read(consumers).Keys)
					if (!sharedPhysics.TryAdd(unit, source))
						throw new InvalidDataException($"IAS Unit {unit:x16} 属于多份共享物理资料。");
			}
		}

		var resolved = new List<(IasPackagePlan Plan, IasTargetKit Target, Dictionary<ulong, PublishedUnit> Units)>();
		var unitReader = new PatchUnitMeshReader();
		foreach (var plan in plans)
		{
			var routes = plan.Base.Concat(plan.Groups.SelectMany(group => group.Options).SelectMany(option => option.Routes)).ToArray();
			var ids = routes.Select(route => route.Published).Distinct().ToArray();
			var target = await resolveTarget(plan.Equipment, routes.Select(route => route.Source).Distinct().ToArray(), cancellationToken)
				.ConfigureAwait(false);
			var inputs = await ReadPublishedUnitsAsync(plan.Equipment, ids, patches, cancellationToken).ConfigureAwait(false);
			foreach (var (id, input) in inputs)
				if (!input.Hidden && !profiles.ContainsKey(id))
					throw new InvalidDataException($"IAS 可见 Unit {id:x16} 缺少骨骼资料（rigbin）。");
			resolved.Add((plan, target, inputs));
		}

		var merge = mergeHelmet ? BuildHelmetMergePlan(resolved) : null;
		var resolver = new GameDataPackageResolver(game);
		var avatar = await new CanonicalAvatarRigReader(resolver).ReadTransformInfoAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
		var names = profiles.Values.SelectMany(profile => profile.SourceNames).Distinct(StringComparer.Ordinal).ToArray();
		var targetRig = await Hd2RigReader.FromGameAvatarAsync(avatar, new UnitBoneNames(names.Select(boneHash).ToArray(), names),
			resolver, cancellationToken).ConfigureAwait(false);
		var vanilla = new GameDataUnitMeshReader(resolver);
		var units = new Dictionary<(ulong Archive, ulong Unit), GameDataUnitMesh>();
		var usedMaterials = new HashSet<ulong>();
		var staging = Path.Combine(output, $".ias-{Guid.NewGuid():N}");
		Directory.CreateDirectory(staging);
		try
		{
			var package = Path.Combine(staging, "mod");
			var template = Path.Combine(staging, "template");
			var baseCount = 0;
			var optionCount = 0;
			var manifestGroups = new List<IasOptionGroup>();
			if (fullBodyOnHelmet)
			{
				var (body, armor, bodyUnits) = resolved.SingleOrDefault(item => !item.Target.Helmet);
				var (head, helmet, headUnits) = resolved.SingleOrDefault(item => item.Target.Helmet);
				if (body is null || head is null)
					throw new InvalidDataException("头盔带全身需要 IAS 包同时提供身体和头盔。");
				if (armor.BodySlots.Count == 0 || armor.SourceBodySlots.Count == 0 || armor.OriginalBodyArchive is not { } bodyArchive)
					throw new InvalidDataException($"找不到 {armor.Name} 的身体部件或 IAS 原护甲的体型记录。");
				var sourceSlots = armor.SourceBodySlots.ToLookup(slot => slot.Unit);
				baseCount += await WriteRoutesAsync([], armor, bodyUnits, package, additionalHiddenSlots: armor.BodySlots).ConfigureAwait(false);
				var groupNames = body.Groups.Concat(head.Groups).Select(group => group.Name).ToArray();
				var options = new List<IasOption>();
				foreach (var choice in FullBodyChoices(body, head))
				{
					cancellationToken.ThrowIfCancellationRequested();
					var unmapped = choice.Body.FirstOrDefault(route => !sourceSlots.Contains(route.Source) && !bodyUnits[route.Published].Hidden);
					if (unmapped is not null)
						throw new InvalidDataException($"IAS 身体部件 {unmapped.Source:x16} 缺少原护甲的部位和体型记录。");
					var bodyParts = choice.Body.SelectMany(route => sourceSlots[route.Source]
						.Select(slot => new HelmetPart(bodyArchive, route, slot, bodyUnits[route.Published]))).ToArray();
					var hasOptions = groupNames.Length != 0;
					var folder = hasOptions ? $"options/full-body-helmet/{options.Count}" : "";
					var written = await WriteRoutesAsync(choice.Head, helmet, headUnits, Path.Combine(package, folder),
						additionalHiddenSlots: helmet.AdditionalHiddenSlots, bodyOnHelmet: bodyParts).ConfigureAwait(false);
					if (hasOptions)
					{
						options.Add(new(choice.Name, folder, []));
						optionCount += written;
					}
					else baseCount += written;
				}
				if (options.Count != 0) manifestGroups.Add(new(string.Join(" / ", groupNames), options));
			}
			else foreach (var (plan, target, inputs) in resolved)
			{
				if (merge is not null && target.Helmet) continue;
				baseCount += await WriteRoutesAsync(plan.Base, target, inputs, package, merge?.HelmetPlan.Base,
					target.AdditionalHiddenSlots).ConfigureAwait(false);
				foreach (var group in plan.Groups.Where(group => merge?.BodyGroups.Contains(group) != true))
				{
					manifestGroups.Add(group);
					foreach (var option in group.Options)
						optionCount += await WriteOptionAsync(group.Name, option, target, inputs).ConfigureAwait(false);
				}
				if (merge is { Options.Count: > 0 })
				{
					var groupName = string.Join(" / ", merge.BodyGroups.Concat(merge.HelmetPlan.Groups).Select(group => group.Name));
					manifestGroups.Add(new(groupName, merge.Options.Select(option => option.Body).ToArray()));
					foreach (var option in merge.Options)
						optionCount += await WriteOptionAsync(groupName, option.Body, target, inputs, option.Helmet).ConfigureAwait(false);
				}
			}

			async Task<int> WriteOptionAsync(string groupName, IasOption option, IasTargetKit target,
				IReadOnlyDictionary<ulong, PublishedUnit> inputs, IReadOnlyList<IasRoute>? helmetRoutes = null)
			{
				var written = await WriteRoutesAsync(option.Routes, target, inputs,
					Path.Combine(package, option.Folder), helmetRoutes).ConfigureAwait(false);
				return written != 0 ? written : throw new InvalidDataException(
					$"目标装备 {target.Name} 没有对应格子，无法保留选项“{groupName} / {option.Name}”。");
			}

			var (dependencies, externalTextures, externalMaterials) = await ResolveMaterialsAsync(resources, usedMaterials, resolver, cancellationToken).ConfigureAwait(false);
			var sharedResourcePatches = patches.Where(patch =>
				!patch.Entries.Any(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId) &&
				patch.Entries.Any(entry => resources.ContainsKey(entry.AssetKey)))
				.GroupBy(patch => patch.Archive).ToArray();
			var sharedResourcePatch = sharedResourcePatches.Length == 1
				? sharedResourcePatches[0].OrderByDescending(patch => patch.Number).First() : null;
			foreach (var group in dependencies.GroupBy(entry =>
				merge?.BodyArchive.ToString("x16") ?? sharedResourcePatch?.Archive.ToString("x16") ?? ArchiveName(resources[entry.AssetKey])))
			{
				var sourcePath = sharedResourcePatch?.Path ?? resources[group.First().AssetKey].SourceFilePath;
				var number = resolved.Any(item => item.Target.Archive.ToString("x16") == group.Key) ? 2 :
					int.Parse(Path.GetFileName(sourcePath).Split(".patch_")[1], CultureInfo.InvariantCulture);
				await WritePatchAsync(sourcePath, $"{group.Key}.patch_{number}", template, package, group.ToArray(), cancellationToken)
					.ConfigureAwait(false);
			}
			var metadata = await ReadPackageMetadataAsync(sample, main, displayName, cancellationToken).ConfigureAwait(false);
			var textureIncludes = new List<IasOption>();
			foreach (var (patch, optionName) in textureOptions)
			{
				var folder = $"ias_texture_{textureIncludes.Count + 1:D3}";
				var directory = Path.Combine(package, folder);
				Directory.CreateDirectory(directory);
				var archive = merge?.BodyArchive ?? sharedResourcePatch?.Archive ?? patch.Archive;
				// Sectional numbering places the selected texture override above its base resources.
				var file = $"{archive:x16}.patch_{Math.Max(3, patch.Number + 1)}";
				foreach (var extension in new[] { "", ".gpu_resources", ".stream" })
					if (File.Exists(patch.Path + extension))
						File.Copy(patch.Path + extension, Path.Combine(directory, file + extension));
				textureIncludes.Add(new(optionName, folder, []));
			}
			var targets = string.Join(" / ", resolved.Where(item => merge is null || !item.Target.Helmet).Select(item => item.Target.Name).Distinct(StringComparer.Ordinal));
			var manifestName = string.IsNullOrWhiteSpace(targets)
				? $"{metadata.Name}（由 IAS 转换）"
				: $"{metadata.Name} · {targets}（由 IAS 转换）";
			if (fullBodyOnHelmet) manifestName += "（头盔带全身）";
			Directory.CreateDirectory(package);
			string? iconPath = null;
			if (metadata.IconSourcePath is { } iconSource)
			{
				var iconFileName = "icon" + Path.GetExtension(iconSource).ToLowerInvariant();
				File.Copy(iconSource, Path.Combine(package, iconFileName), overwrite: true);
				iconPath = iconFileName;
			}
			await File.WriteAllTextAsync(Path.Combine(package, "manifest.json"), SerializeManifest(manifestName,
				manifestGroups, metadata.Description, iconPath, textureIncludes), cancellationToken).ConfigureAwait(false);
			await File.WriteAllTextAsync(Path.Combine(output, "dependencies.json"), JsonSerializer.Serialize(new
			{
				Materials = usedMaterials.Order().Select(id => id.ToString("x16")),
				PackagedMaterials = dependencies.Where(entry => entry.AssetKey.TypeId == MaterialDependencyResolver.MaterialTypeId)
					.Select(entry => entry.AssetKey.FileId.ToString("x16")),
				PackagedTextures = dependencies.Where(entry => entry.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId)
					.Select(entry => entry.AssetKey.FileId.ToString("x16")),
				ExternalTextures = externalTextures.Select(entry => new { Id = entry.Id.ToString("x16"), entry.GameArchive }),
				ExternalMaterials = externalMaterials.Select(entry => new { Id = entry.Id.ToString("x16"), entry.GameArchive }),
			}, JsonOptions), cancellationToken).ConfigureAwait(false);
			if (enableIasPhysics && (physicsSources.Count > 0 || poses.Count > 0))
			{
				foreach (var source in physicsSources.Values)
					foreach (var chain in source.Chains.Where(chain => !simulatedChains.Contains(chain)))
						physicsNotes.Add($"{source.UnitId:x16} / {chain.Name}：{(usedPhysicsSources.Contains(source.UnitId) ? "当前部件的最终权重和模拟依赖均未选中此链" : "当前装备路由没有使用这份物理源的可见部件")}，未生成此链。");
				foreach (var group in poses.GroupBy(pair => pair.Value))
					foreach (var rule in group.Key.Rules.Where(rule => !poseOutputs.Contains(rule)))
						physicsNotes.Add($"{string.Join("、", group.Select(pair => pair.Key.ToString("x16")))} / {rule.Target}：所有已转换部件均无独立姿态输出骨，规则至多作为其他骨的输入。");
				if (fullBodyOnHelmet) physicsNotes.Add("身体和头部的物理数据随承载人物的头盔一起写入。");
				else physicsNotes.Add("头盔与身体保留独立 Unit。同包、归属明确的分件共享权威链和碰撞体。归属不明时单件求解。不同时间步、接触投影和普通骨架绑定可能产生轨迹差异。");
				await File.WriteAllLinesAsync(Path.Combine(package, "ias-physics-report.txt"), physicsNotes, cancellationToken).ConfigureAwait(false);
			}
			await PublishPackageAsync(package, mod, cancellationToken).ConfigureAwait(false);
			return new(mod, baseCount, optionCount, externalTextures, externalMaterials);

			async Task<int> WriteRoutesAsync(IReadOnlyList<IasRoute> routes, IasTargetKit target,
				IReadOnlyDictionary<ulong, PublishedUnit> inputs, string directory, IReadOnlyList<IasRoute>? helmetRoutes = null,
				IReadOnlyList<IasTargetSlot>? additionalHiddenSlots = null, IReadOnlyList<HelmetPart>? bodyOnHelmet = null)
			{
				var archive = target.Archive.ToString("x16");
				var entries = new List<PatchArchiveAdditionalEntry>();
				var facts = new List<SourceJiggleBoneFact>();
				var writtenPhysics = new HashSet<ulong>();
				var programs = new List<PhysBoneContainer.Entry>();
				var mapped = MapRoutes(routes, target, inputs);
				var heads = bodyOnHelmet is null ? [] : mapped.Values.Select(item =>
					new HelmetPart(target.Archive, item.Route, item.Slot, inputs[item.Route.Published])).ToArray();
				var hosts = heads.GroupBy(part => part.Slot.Body)
					.Select(group => group.OrderBy(part => part.Input.Hidden).ThenBy(part => part.Slot.WriteOrder)
						.ThenBy(part => part.Slot.Unit).First().Slot).ToArray();
				if (hosts.Any(slot => slot.Body == "Any")) hosts = hosts.Where(slot => slot.Body == "Any").ToArray();
				if (bodyOnHelmet is not null && hosts.Length == 0)
					throw new InvalidDataException($"在 {target.Name} 找不到承载全身的头盔部件。");
				var attachments = new List<(IasRoute Route, PatchUnitMesh Mesh)>();
				var mergeNodes = new Dictionary<ulong, uint[]>();
				if (merge is not null && helmetRoutes is not null && mapped.Keys.Any(merge.Hosts.Contains))
				{
					foreach (var (route, slot) in MapRoutes(helmetRoutes, merge.HelmetTarget, merge.HelmetUnits).Values)
					{
						var input = merge.HelmetUnits[route.Published];
						if (!input.Hidden)
							attachments.Add((route, await AuthorAsync(merge.HelmetTarget.Archive, route, slot, input, isHelmet: true).ConfigureAwait(false)));
					}
				}
				foreach (var (route, slot) in mapped.Values.OrderBy(item => item.Slot.WriteOrder).ThenBy(item => item.Slot.Unit))
				{
					var input = inputs[route.Published];
					var donor = await GetDonorAsync(target.Archive, slot.Unit).ConfigureAwait(false);
					var entry = donor.Payload.Entry;
					if (bodyOnHelmet is not null)
					{
						if (!hosts.Contains(slot))
						{
							WriteHidden(donor);
							continue;
						}
						var parts = SelectHelmetParts(heads, slot.Body).OrderBy(part => part.Slot != slot)
							.Concat(SelectHelmetParts(bodyOnHelmet, slot.Body))
							.DistinctBy(part => part.Route.Published).ToArray();
						if (parts.Length == 0)
						{
							WriteHidden(donor);
							continue;
						}
						var anchor = await AuthorAsync(target.Archive, parts[0].Route, slot, parts[0].Input, isHelmet: true).ConfigureAwait(false);
						var fragments = new List<(ulong Source, PatchUnitMesh Mesh)>();
						foreach (var part in parts.Skip(1))
							fragments.Add((part.Slot.Unit, await AuthorAsync(part.Archive, part.Route, part.Slot, part.Input,
								isHelmet: part.Archive == target.Archive).ConfigureAwait(false)));
						var joined = fragments.Count == 0 ? null : AppendParts(anchor, fragments, avatar,
							parts.SelectMany(part => mergeNodes.GetValueOrDefault(part.Route.Published) ?? []).ToHashSet(),
							CanonicalCullingBoundsMode.UnionWithComputed);
						entries.Add(new(donor.AssetKey, joined?.TocData ?? anchor.Payload.TocData, [],
							joined?.GpuResourceData ?? anchor.Payload.GpuResourceData, entry.Unknown1, entry.Unknown2, entry.Unknown3, entry.Unknown4));
						continue;
					}
					var hasAttachments = attachments.Count > 0 && merge!.Hosts.Contains(slot.Unit);
					if (input.Hidden && !hasAttachments)
					{
						WriteHidden(donor);
						continue;
					}
					var model = input.Hidden
						? await AuthorAsync(target.Archive, attachments[0].Route, slot, merge!.HelmetUnits[attachments[0].Route.Published], target.Helmet).ConfigureAwait(false)
						: await AuthorAsync(target.Archive, route, slot, input, target.Helmet).ConfigureAwait(false);
					var toc = model.Payload.TocData;
					var gpu = model.Payload.GpuResourceData;
					if (hasAttachments && (!input.Hidden || attachments.Count > 1))
					{
						var required = attachments.SelectMany(item => mergeNodes.GetValueOrDefault(item.Route.Published) ?? [])
							.Concat(mergeNodes.GetValueOrDefault(route.Published) ?? []).ToHashSet();
						var edit = AppendParts(model, attachments.Skip(input.Hidden ? 1 : 0)
							.Select(item => (item.Mesh.Entry.AssetKey.FileId, item.Mesh)).ToArray(), avatar, required);
						toc = edit.TocData;
						gpu = edit.GpuResourceData;
					}
					entries.Add(new(donor.AssetKey, toc, [], gpu, entry.Unknown1, entry.Unknown2, entry.Unknown3, entry.Unknown4));
				}
				foreach (var slot in additionalHiddenSlots ?? [])
					WriteHidden(await GetDonorAsync(target.Archive, slot.Unit).ConfigureAwait(false));
				if (entries.Count == 0)
					return 0;
				// A full-body IAS package can place every authored Unit in options and leave only the filler in base.
				var templateUnit = mapped.Count == 0 ? inputs.Values.First() : inputs[mapped.Values.First().Route.Published];
				var inputPath = templateUnit.Patch.Path;
				await WritePatchAsync(inputPath, archive + ".patch_0", template, directory, entries, cancellationToken).ConfigureAwait(false);
				if (facts.Count > 0)
					await EmbedPhysicsAsync(Path.Combine(directory, archive + ".patch_0"), facts, programs, cancellationToken).ConfigureAwait(false);
				return entries.Count;

				void WriteHidden(GameDataUnitMesh donor)
				{
					var entry = donor.Payload.Entry;
					var hidden = new CanonicalHiddenUnitBuilder().Build(donor, avatar, minifyCullingMeshes: true).Entry;
					entries.Add(new(donor.AssetKey, hidden.EffectiveTocData, [], hidden.EffectiveGpuData,
						entry.Unknown1, entry.Unknown2, entry.Unknown3, entry.Unknown4));
				}

				async Task<PatchUnitMesh> AuthorAsync(ulong donorArchive, IasRoute route, IasTargetSlot slot, PublishedUnit source, bool isHelmet)
				{
					var donor = await GetDonorAsync(donorArchive, slot.Unit).ConfigureAwait(false);
					var entry = donor.Payload.Entry;
					var sourceUnit = await unitReader.ReadCanonicalSourceAsync(source.Entry, source.Patch.Entries,
						cancellationToken: cancellationToken).ConfigureAwait(false);
					var profile = profiles[route.Published];
					var physicsSource = physicsSources.GetValueOrDefault(route.Published) ?? sharedPhysics.GetValueOrDefault(route.Published);
					if (physicsSource is not null) usedPhysicsSources.Add(physicsSource.UnitId);
					var pose = poses.GetValueOrDefault(route.Published);
					if (physicsSource is null && pose is not null)
						physicsSource = new(route.Published, 1f / 60, []);
					var physics = physicsSource is null ? null :
						new IasPhysicsMigration(physicsSource, route.Published, profile, physicsProfiles[physicsSource.UnitId], modelScale, headScale, pose);
					if (physics is { HasBones: false })
						physics = null;
					var (lods, materials) = ConvertMesh(sourceUnit.Model, profile, physics, route.Published);
					physics?.KeepWeightedChains(lods.Values.SelectMany(mesh => mesh.Vertices)
						.SelectMany(vertex => vertex.Influences).Select(influence => influence.BoneHash).ToHashSet(),
						avatar.NameHashes.Count);
					var program = enableIasPhysics ? physics?.BuildProgram(targetRig, route.Published, physicsNotes, simulatedChains, poseOutputs, equipmentKey) : null;
					var mergePart = merge is not null && (isHelmet || merge.Hosts.Contains(slot.Unit));
					if (enableIasPhysics && (mergePart || bodyOnHelmet is not null) && physics is not null)
						mergeNodes[route.Published] = physics.RequiredPhysicsNodes.ToArray();
					var unitRig = physics?.Append(avatar, lods.Values, compact: isHelmet || mergePart) ??
						(mergePart ? IasPhysicsMigration.Compact(avatar, lods.Values, []) : avatar);
					var shell = IasNativeMesh.UseFourWeightStreams(donor.Model, singleIndexGroup: true);
					var result = new UnitAuthor().Author(new UnitAuthorRequest(shell, donor.Payload.TocData, unitRig,
						lods[0], donor.Model.CustomizationInfo, slot.Unit, materials), lods, preserveAbsentCustomization: true);
					if (!result.IsValid || result.Model!.TransformNameHashes.Count > 256)
						throw new InvalidDataException($"IAS Unit {slot.Cell}/{slot.Body} -> {slot.Unit:x16} ({result.Model?.TransformNameHashes.Count} nodes): {string.Join("; ", result.Diagnostics)}");
					if (enableIasPhysics && physics is not null && writtenPhysics.Add(route.Published))
					{
						physics.AddFacts(facts, targetRig);
						if (program is { } data) programs.Add(data);
					}
					usedMaterials.UnionWith(materials.Values);
					return new(entry, new(entry, result.TocData!, [], result.GpuData!), result.Model!);
				}
			}

			async Task<GameDataUnitMesh> GetDonorAsync(ulong archive, ulong unit)
			{
				if (units.TryGetValue((archive, unit), out var donor)) return donor;
				var key = new AssetKey(PatchUnitMeshReader.UnitTypeId, unit);
				donor = await vanilla.ReadAsync(archive.ToString("x16"), key, cancellationToken: cancellationToken).ConfigureAwait(false);
				units.Add((archive, unit), donor);
				return donor;
			}

			(IReadOnlyDictionary<int, RetargetedMesh>, IReadOnlyDictionary<int, ulong>) ConvertMesh(
				UnitMeshModel model, IasRigProfile profile, IasPhysicsMigration? physics, ulong published)
			{
				try
				{
					return IasNativeMesh.Convert(model, profile, targetRig, avatar, boneHash, physics, modelScale: modelScale, headScale: headScale);
				}
				catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException)
				{
					throw new InvalidDataException($"无法解码 IAS 发布 Unit {published:x16} 的可见网格或骨骼：{error.Message}", error);
				}
			}
		}
		finally
		{
			Directory.Delete(staging, recursive: true);
		}
	}

	private sealed record HelmetMergePlan(ulong BodyArchive, IReadOnlySet<ulong> Hosts, IReadOnlyList<IasOptionGroup> BodyGroups,
		IasPackagePlan HelmetPlan, IasTargetKit HelmetTarget, IReadOnlyDictionary<ulong, PublishedUnit> HelmetUnits,
		IReadOnlyList<(IasOption Body, IReadOnlyList<IasRoute> Helmet)> Options);

	private static HelmetMergePlan BuildHelmetMergePlan(
		IReadOnlyList<(IasPackagePlan Plan, IasTargetKit Target, Dictionary<ulong, PublishedUnit> Units)> resolved)
	{
		var (bodyPlan, body, bodyUnits) = resolved.SingleOrDefault(item => !item.Target.Helmet);
		var (helmetPlan, helmet, helmetUnits) = resolved.SingleOrDefault(item => item.Target.Helmet);
		if (bodyPlan is null || helmetPlan is null)
			throw new InvalidDataException("头盔并进护甲需要包里同时有护甲和头盔。");
		if (!helmetUnits.Values.Any(unit => !unit.Hidden))
			throw new InvalidDataException("头盔并进护甲失败：包里没有可见的头盔 Unit。");
		var defaults = bodyPlan.Base.Concat(bodyPlan.Groups.SelectMany(group => group.Options[0].Routes)).ToArray();
		var bodyRoutes = MapRoutes(defaults, body, bodyUnits);
		var torso = bodyRoutes.Values.Where(item => item.Slot.IsTorso);
		var hosts = torso.GroupBy(item => item.Slot.Body)
			.Select(group => group.OrderBy(item => bodyUnits[item.Route.Published].Hidden)
				.ThenBy(item => item.Slot.WriteOrder).ThenBy(item => item.Slot.Unit).First().Slot)
			.ToArray();
		if (hosts.Any(slot => slot.Body == "Any")) hosts = hosts.Where(slot => slot.Body == "Any").ToArray();
		if (hosts.Length == 0)
			throw new InvalidDataException("头盔并进护甲失败：找不到胸部 Unit。");

		var hostRoutes = hosts.Select(slot => bodyRoutes[slot.Unit].Route).DistinctBy(route => route.Source).ToArray();
		var bodyGroups = bodyPlan.Groups.Where(group => group.Options[0].Routes
			.Any(route => hostRoutes.Any(host => host.Source == route.Source))).ToArray();
		var groups = bodyGroups.Concat(helmetPlan.Groups).ToArray();
		var options = new List<(IasOption, IReadOnlyList<IasRoute>)>();
		if (groups.Length > 0)
		{
			var combinations = groups.Aggregate(new[] { Array.Empty<IasOption>() }.AsEnumerable(),
				(prefixes, group) => prefixes.SelectMany(prefix => group.Options.Select(option => prefix.Append(option).ToArray())));
			foreach (var combination in combinations)
			{
				var armor = Overlay(hostRoutes, combination.Take(bodyGroups.Length).SelectMany(option => option.Routes));
				var head = Overlay(helmetPlan.Base, combination.Skip(bodyGroups.Length).SelectMany(option => option.Routes));
				var option = new IasOption(string.Join(" / ", combination.Select(item => item.Name)),
					"options/helmet-to-armor/" + options.Count.ToString(CultureInfo.InvariantCulture), armor);
				options.Add((option, head));
			}
		}
		return new(body.Archive, hosts.Select(slot => slot.Unit).ToHashSet(), bodyGroups, helmetPlan, helmet, helmetUnits, options);

		static IasRoute[] Overlay(IEnumerable<IasRoute> baseline, IEnumerable<IasRoute> overrides) =>
			baseline.Concat(overrides).GroupBy(route => route.Source).Select(group => group.Last()).ToArray();
	}

	private static Dictionary<ulong, (IasRoute Route, IasTargetSlot Slot)> MapRoutes(
		IReadOnlyList<IasRoute> routes, IasTargetKit target, IReadOnlyDictionary<ulong, PublishedUnit> inputs)
	{
		var mapped = new Dictionary<ulong, (IasRoute Route, IasTargetSlot Slot)>();
		foreach (var route in routes)
		foreach (var slot in target.Match(route.Source, inputs[route.Published].Hidden))
		{
			if (!mapped.TryAdd(slot.Unit, (route, slot)) && mapped[slot.Unit].Route.Published != route.Published)
				throw new InvalidDataException($"多个 IAS Unit 对应目标 {slot.Cell}/{slot.Body} {slot.Unit:x16}，无法同时替换。");
		}
		return mapped;
	}

	internal static PatchUnitMeshEditResult AppendParts(PatchUnitMesh body, IReadOnlyList<(ulong Source, PatchUnitMesh Mesh)> attachments,
		UnitTransformInfo avatar, IReadOnlySet<uint> requiredPhysicsNodes, CanonicalCullingBoundsMode boundsMode = CanonicalCullingBoundsMode.Preserve)
	{
		var anchor = UnitLodFamilySource.ResolveAnchor(body.Model)
			?? throw new InvalidDataException("头身合并失败：承载部件没有可见网格。");
		var inputs = new Dictionary<int, IReadOnlyList<CanonicalDecorationAppendInput>>();
		foreach (var (raw, mesh) in UnitLodFamilySource.ResolveVisibleLodFamily(body.Model, anchor.Mesh))
		{
			var fragments = new List<CanonicalDecorationAppendInput>();
			foreach (var (sourceId, helmet) in attachments)
			{
				var source = UnitLodFamilySource.ResolveVisibleMeshAtLod(helmet.Model, raw.LodIndex)
					?? UnitLodFamilySource.ResolveAnchor(helmet.Model)
					?? throw new InvalidDataException("头身合并失败：附加部件没有可见网格。");
				var fragment = UnitLodFamilySource.CreateFragment(helmet, source.Mesh, source.Raw);
				fragments.Add(new(fragment with { RawMesh = fragment.RawMesh with { LodIndex = raw.LodIndex } }, sourceId));
			}
			inputs.Add(mesh.Index, fragments);
		}
		if (requiredPhysicsNodes.Count > 256)
			throw new InvalidDataException($"头身合并至少需要 {requiredPhysicsNodes.Count} 个物理骨与挂点，超过单个 Unit 的 256 节点上限。可将头盔与护甲分别转换。");

		var append = new CanonicalDecorationUnitAppender().TryAppendLodFamily(body, inputs, avatar,
			allowTargetOwnedBones: true, cullingBounds: boundsMode, maxTransformNodes: 256, requiredPhysicsNodes: requiredPhysicsNodes);
		return append.IsValid && append.Edit is { } edit ? edit :
			throw new InvalidDataException($"头身合并失败：{string.Join("；", append.Diagnostics.Select(item => item.Message))}");
	}

	public static async Task<IReadOnlyList<IasOriginalEquipment>> ReadOriginalEquipmentAsync(string source, CancellationToken ct)
	{
		var plans = IasPackageRoutes.Read(Path.Combine(source, "companion", "HD2IndependentRig"));
		var (patches, _) = await ReadPatchesAsync(Path.Combine(source, "main"), ct).ConfigureAwait(false);
		var equipment = new List<IasOriginalEquipment>();
		foreach (var plan in plans)
		{
			var routes = plan.Base.Concat(plan.Groups.SelectMany(group => group.Options).SelectMany(option => option.Routes)).ToArray();
			var inputs = await ReadPublishedUnitsAsync(plan.Equipment, routes.Select(route => route.Published).Distinct(),
				patches, ct).ConfigureAwait(false);
			equipment.Add(new(plan.Equipment, routes.GroupBy(route => route.Source)
				.ToDictionary(group => group.Key, group => group.All(route => inputs[route.Published].Hidden))));
		}
		return equipment;
	}

	private static async Task PublishPackageAsync(string package, string destination, CancellationToken token)
	{
		// A Windows scanner may briefly keep the last written file open without delete sharing.
		for (var attempt = 0; ; attempt++)
		{
			token.ThrowIfCancellationRequested();
			try
			{
				Directory.Move(package, destination);
				return;
			}
			catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 6 && !Path.Exists(destination) &&
				e is IOException or UnauthorizedAccessException && (e.HResult & 0xffff) is 5 or 32 or 33)
			{
				await Task.Delay(50 << attempt, token).ConfigureAwait(false);
			}
		}
	}

	private static async Task<(List<InputPatch> Patches, List<(InputPatch Patch, string Name)> TextureOptions)> ReadPatchesAsync(
		string main, CancellationToken cancellationToken)
	{
		if (!Directory.Exists(main))
			throw new InvalidDataException("IAS 包缺少 main 目录。");
		var patches = new List<InputPatch>();
		foreach (var path in Directory.EnumerateFiles(main, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
		{
			var split = Path.GetFileName(path).Split(".patch_", StringSplitOptions.None);
			if (split.Length != 2 || split[0].Length != 16 ||
				!ulong.TryParse(split[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var archive) ||
				!int.TryParse(split[1], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
				continue;
			patches.Add(new(path, archive, number, await scanner.ScanEntriesAsync(path, cancellationToken).ConfigureAwait(false)));
		}
		if (patches.Count == 0)
			throw new InvalidDataException("IAS 主包内没有可读的补丁。");

		var variants = new List<(InputPatch, string)>();
		foreach (var group in patches.GroupBy(p => (p.Archive, p.Number)).Where(g => g.Count() > 1).ToArray())
		{
			var bases = group.Where(p => p.Entries.Any(e => e.AssetKey.TypeId == MaterialDependencyResolver.MaterialTypeId)).ToArray();
			var names = await ReadFlatOptionNamesAsync(main, cancellationToken).ConfigureAwait(false);
			var keys = bases.FirstOrDefault()?.Entries.Select(e => e.AssetKey).ToHashSet();
			foreach (var patch in group)
			{
				if (bases.Length == 1 && patch == bases[0]) continue;
				var folder = Path.GetRelativePath(main, Path.GetDirectoryName(patch.Path)!).Replace('\\', '/');
				if (bases.Length != 1 || patch.Entries.Count == 0 ||
					!patch.Entries.All(e => e.AssetKey.TypeId == MaterialDependencyResolver.TextureTypeId && keys!.Contains(e.AssetKey)) ||
					!names.TryGetValue(folder, out var optionName) ||
					patches.Count(other => Path.GetDirectoryName(other.Path) == Path.GetDirectoryName(patch.Path)) != 1)
					throw new InvalidDataException($"IAS 主包包含无法唯一解析的同名补丁 {group.Key.Archive:x16}.patch_{group.Key.Number}（{folder}）。");
				variants.Add((patch, optionName));
			}
		}
		foreach (var (patch, _) in variants) patches.Remove(patch);
		return (patches, variants);
	}

	private static async Task<Dictionary<string, string>> ReadFlatOptionNamesAsync(string main, CancellationToken token)
	{
		var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		var path = Path.Combine(main, "manifest.json");
		if (!File.Exists(path)) return names;
		using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
		var options = Property(manifest.RootElement, "options");
		if (options.ValueKind != JsonValueKind.Array) return names;
		foreach (var option in options.EnumerateArray())
		{
			if (option.ValueKind != JsonValueKind.Object || Property(option, "subOptions").ValueKind == JsonValueKind.Array) continue;
			var include = Property(option, "include");
			if (include.ValueKind == JsonValueKind.Array && include.GetArrayLength() == 1 &&
				include[0].ValueKind == JsonValueKind.String && include[0].GetString() is { } folder &&
				TryGetStringProperty(option, "name") is { } name)
				names.Add(folder.Replace('\\', '/').TrimEnd('/'), name);
		}
		return names;

		static JsonElement Property(JsonElement item, string name) => item.EnumerateObject()
			.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
	}

	private static async Task<Dictionary<ulong, PublishedUnit>> ReadPublishedUnitsAsync(IasEquipment equipment,
		IEnumerable<ulong> ids, IReadOnlyList<InputPatch> patches, CancellationToken cancellationToken)
	{
		var unitReader = new PatchUnitMeshReader();
		var inputs = new Dictionary<ulong, PublishedUnit>();
		foreach (var id in ids)
		{
			var candidates = patches.SelectMany(patch => patch.Entries
				.Where(entry => entry.AssetKey == new AssetKey(PatchUnitMeshReader.UnitTypeId, id))
				.Select(entry => (Patch: patch, Entry: entry))).ToArray();
			var byArchive = candidates.Where(candidate => candidate.Patch.Archive == equipment.Archive).ToArray();
			if (byArchive.Length != 0)
				candidates = byArchive;
			if (candidates.Length == 0 || candidates.Select(candidate => candidate.Patch.Archive).Distinct().Count() != 1)
				throw new InvalidDataException($"IAS 主包缺少发布 Unit {id:x16}，或多个归档同时定义了它。");
			var selected = candidates.OrderByDescending(candidate => candidate.Patch.Number).First();
			var hidden = false;
			// 空壳只有很小的网格。复用几何判定，同时避免为可见的大网格提前解码。
			if (selected.Entry.GpuResourceSize <= 65536)
			{
				var mesh = await unitReader.ReadCanonicalSourceAsync(selected.Entry, selected.Patch.Entries,
					cancellationToken: cancellationToken).ConfigureAwait(false);
				hidden = UnitSourceVisibilityClassifier.Classify(mesh).IsHidden ||
					(mesh.Model.RawMeshData.Count != 0 && mesh.Model.RawMeshData.Where(raw => raw.LodIndex >= 0)
						.All(raw => !UnitGeometryFactsBuilder.HasRenderableGeometry(raw)));
			}
			inputs.Add(id, new(selected.Patch, selected.Entry, hidden));
		}
		return inputs;
	}

	private static async Task EmbedPhysicsAsync(string patchPath, IReadOnlyList<SourceJiggleBoneFact> facts,
		IReadOnlyList<PhysBoneContainer.Entry> programs, CancellationToken cancellationToken)
	{
		var gpuPath = patchPath + ".gpu_resources";
		var prefixLength = new FileInfo(gpuPath).Length;
		var rig = PhysBoneSpringRig.Serialize(facts);
		var container = PhysBoneContainer.Build([new(PhysBoneContainerEmbedder.RigRecordName, rig), .. programs], checked((ulong)prefixLength));
		await PhysBoneCarrier.AppendContainerToFileAsync(gpuPath, container, cancellationToken).ConfigureAwait(false);
		var written = await PhysBoneCarrier.TryReadContainerFromFileAsync(gpuPath, cancellationToken).ConfigureAwait(false);
		if (written is null || !written.AsSpan().SequenceEqual(container))
			throw new InvalidDataException($"Could not verify the physbone container in {gpuPath}.");
	}

	internal static string SerializeManifest(string name, IEnumerable<IasOptionGroup> groups,
		string? description = null, string? iconPath = null, IReadOnlyList<IasOption>? textureOptions = null)
	{
		var manifest = new Dictionary<string, object?>
		{
			["name"] = name,
			["sectionalPatchNumbering"] = "ias-per-archive-v1",
		};
		if (!string.IsNullOrWhiteSpace(description))
			manifest["description"] = description;
		if (!string.IsNullOrWhiteSpace(iconPath))
			manifest["iconPath"] = iconPath;
		manifest["options"] = groups.Select<IasOptionGroup, object>(group =>
		{
			var primary = group.Options[0];
			var subs = new List<object> { new { name = primary.Name } };
			foreach (var secondary in group.Options.Skip(1))
				subs.Add(new { name = secondary.Name, include = new[] { secondary.Folder } });
			return new
			{
				name = group.Name,
				include = new[] { primary.Folder },
				subOptions = subs,
			};
		}).Concat((textureOptions ?? []).Select(option => new { name = option.Name, include = new[] { option.Folder } }));
		return JsonSerializer.Serialize(manifest, JsonOptions);
	}

	private async Task<(IReadOnlyList<PatchArchiveAdditionalEntry>, IReadOnlyList<IasDependency>, IReadOnlyList<IasDependency>)> ResolveMaterialsAsync(
		IReadOnlyDictionary<AssetKey, PatchTocEntry> resources, IReadOnlySet<ulong> usedMaterials,
		GameDataPackageResolver resolver, CancellationToken cancellationToken)
	{
		var references = new StingrayMaterialReferenceReader();
		var textures = new HashSet<ulong>();
		var entries = new List<PatchArchiveAdditionalEntry>();
		var external = new HashSet<AssetKey>();
		var found = new Dictionary<AssetKey, PatchTocEntry>();
		var missing = new List<AssetKey>();
		var defaults = new IasMaterialDefaults();
		using var archives = (await resolver.GetPackageNamesAsync(cancellationToken).ConfigureAwait(false)).GetEnumerator();
		foreach (var (parent, template) in materialTemplates)
		{
			var key = new AssetKey(MaterialDependencyResolver.MaterialTypeId, parent);
			var current = await ReadGameMaterialAsync(key).ConfigureAwait(false);
			if (current is null)
				throw new InvalidDataException($"游戏数据缺少 IAS 默认模板对应的父材质 {parent:x16}。");
			defaults.Add(parent, template, current);
		}

		var pending = new Queue<ulong>(usedMaterials.Order());
		var visited = new HashSet<ulong>();
		while (pending.TryDequeue(out var id))
		{
			if (!visited.Add(id))
				continue;
			var key = new AssetKey(MaterialDependencyResolver.MaterialTypeId, id);
			byte[]? material;
			if (resources.TryGetValue(key, out var source))
			{
				var payload = await payloadReader.ReadPayloadAsync(source, cancellationToken).ConfigureAwait(false);
				material = defaults.Migrate(payload.TocData);
				var missingIds = new HashSet<ulong>();
				foreach (var texId in references.ReadTextureIds(material))
				{
					if (texId == 0)
						continue;
					var texKey = new AssetKey(MaterialDependencyResolver.TextureTypeId, texId);
					if (!resources.ContainsKey(texKey) && await FindGameEntryAsync(texKey).ConfigureAwait(false) is null)
						missingIds.Add(texId);
				}
				if (missingIds.Count > 0)
				{
					var sourceParent = IasMaterialDefaults.ReadParent(material);
					var parentMaterial = sourceParent != 0
						? await ReadGameMaterialAsync(new AssetKey(MaterialDependencyResolver.MaterialTypeId, sourceParent)).ConfigureAwait(false)
						: null;
					var parentSlots = parentMaterial is not null ? IasMaterialDefaults.ReadSlots(parentMaterial) : null;
					material = defaults.MigrateMissing(material, missingIds.Contains, parentSlots);
				}
				entries.Add(ToAddition(payload with { TocData = material }));
			}
			else
			{
				external.Add(key);
				material = await ReadGameMaterialAsync(key).ConfigureAwait(false);
				if (material is null)
				{
					missing.Add(key);
					continue;
				}
			}
			textures.UnionWith(references.ReadTextureIds(material).Where(value => value != 0));
			var parent = IasMaterialDefaults.ReadParent(material);
			if (parent != 0 && parent != id)
				pending.Enqueue(parent);
		}
		foreach (var id in textures.Order())
		{
			var key = new AssetKey(MaterialDependencyResolver.TextureTypeId, id);
			if (resources.TryGetValue(key, out var source))
				entries.Add(ToAddition(await payloadReader.ReadPayloadAsync(source, cancellationToken).ConfigureAwait(false)));
			else
			{
				external.Add(key);
				if (await FindGameEntryAsync(key).ConfigureAwait(false) is null)
					missing.Add(key);
			}
		}

		if (missing.Count > 0)
			throw new InvalidDataException($"IAS 材质链缺少材质或贴图：{string.Join("、", missing.Select(key => $"{key.TypeId:x16}:{key.FileId:x16}"))}。");
		IasDependency[] ExternalOf(ulong type) => external.Where(key => key.TypeId == type).OrderBy(key => key.FileId)
			.Select(key => new IasDependency(key.FileId, found[key].SourceFileName)).ToArray();
		return (entries, ExternalOf(MaterialDependencyResolver.TextureTypeId), ExternalOf(MaterialDependencyResolver.MaterialTypeId));

		async ValueTask<PatchTocEntry?> FindGameEntryAsync(AssetKey key)
		{
			while (!found.ContainsKey(key) && archives.MoveNext())
			{
				var archive = archives.Current;
				var toc = await resolver.GetPackageTocAsync(archive, cancellationToken).ConfigureAwait(false);
				if (toc is null)
					continue;
				foreach (var entry in scanner.ScanEntries(toc.Data, archive, toc.UsesSlimEntryOffset))
					if (entry.AssetKey.TypeId is MaterialDependencyResolver.MaterialTypeId or MaterialDependencyResolver.TextureTypeId)
						found.TryAdd(entry.AssetKey, entry);
			}
			return found.GetValueOrDefault(key);
		}

		async ValueTask<byte[]?> ReadGameMaterialAsync(AssetKey key) =>
			await FindGameEntryAsync(key).ConfigureAwait(false) is { TocDataSize: > 0 } entry
				? await resolver.GetPackageResourceAsync(entry.SourceFileName, entry.TocDataOffset, entry.TocDataSize, cancellationToken)
					.ConfigureAwait(false)
				: null;
	}

	private async Task WritePatchAsync(string samplePatch, string fileName, string templateDirectory, string outputDirectory,
		IReadOnlyList<PatchArchiveAdditionalEntry> entries, CancellationToken cancellationToken)
	{
		Directory.CreateDirectory(templateDirectory);
		var template = Path.Combine(templateDirectory, fileName);
		// Only copy the TOC. No sidecars are available to the writer as retention sources.
		File.Copy(samplePatch, template, overwrite: true);
		var removed = await scanner.ScanEntriesAsync(template, cancellationToken).ConfigureAwait(false);
		await new PatchArchiveWriter().WriteAsync(template, outputDirectory, [], entries, removed,
			preserveOriginalStream: false, cancellationToken: cancellationToken).ConfigureAwait(false);
	}

	private static Dictionary<ulong, IasRigProfile> ReadProfiles(string companion, IReadOnlyList<IasEquipment> equipment)
	{
		var archives = equipment.Where(item => item.Archive != 0).Select(item => item.Archive.ToString("x16")).ToArray();
		var profiles = new Dictionary<ulong, IasRigProfile>();
		foreach (var path in Directory.EnumerateFiles(companion, "*.rigbin").Order(StringComparer.Ordinal))
		{
			var name = Path.GetFileName(path);
			if (!name.EndsWith(".consumers.rigbin", StringComparison.OrdinalIgnoreCase) &&
				!archives.Any(archive => name.EndsWith($".{archive}.rigbin", StringComparison.OrdinalIgnoreCase)) &&
				!(name.Split('.') is [_, var archivePart, "rigbin"] && archivePart.Length == 16 &&
					ulong.TryParse(archivePart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _)))
				continue;
			using var stream = File.OpenRead(path);
			foreach (var (id, profile) in IasRigReader.Read(stream))
				if (!profiles.TryAdd(id, profile))
					throw new InvalidDataException($"IAS 骨骼资料重复定义 Unit {id:x16}。");
		}
		return profiles;
	}

	private static Dictionary<ulong, IasPoseSource> ReadPosePrograms(string directory, Dictionary<ulong, IasRigProfile> profiles)
	{
		var local = new Dictionary<ulong, IasPoseSource>();
		var shared = new Dictionary<ulong, IasPoseSource>();
		foreach (var path in Directory.EnumerateFiles(directory, "*.hd2pose").Order(StringComparer.Ordinal))
		{
			var data = File.ReadAllBytes(path);
			var unit = IasPoseReader.ReadUnit(data);
			if (path.EndsWith(".canonical.hd2pose", StringComparison.OrdinalIgnoreCase))
			{
				using var rig = File.OpenRead(Path.ChangeExtension(path, ".rigbin"));
				using var consumer = File.OpenRead(path[..^".canonical.hd2pose".Length] + ".consumers.rigbin");
				if (!IasRigReader.Read(rig).TryGetValue(unit, out var canonical))
					throw new InvalidDataException($"Missing HD2POSE1 canonical {unit:x16}.");
				var pose = IasPoseReader.Read(data, canonical);
				foreach (var key in IasRigReader.Read(consumer).Keys)
					if (!shared.TryAdd(key, pose)) throw new InvalidDataException($"Duplicate shared HD2POSE1 for {key:x16}.");
			}
			else if (!profiles.TryGetValue(unit, out var profile) || !local.TryAdd(unit, IasPoseReader.Read(data, profile)))
				throw new InvalidDataException($"Missing or duplicated HD2POSE1 profile {unit:x16}.");
		}
		foreach (var (unit, pose) in local) shared[unit] = pose;
		return shared;
	}

	private static string ArchiveName(PatchTocEntry entry) => Path.GetFileNameWithoutExtension(entry.SourceFilePath).ToLowerInvariant();

	internal sealed record PackageMetadata(string Name, string? Description, string? IconSourcePath);

	internal static async Task<PackageMetadata> ReadPackageMetadataAsync(string sample, string main,
		string? preferredName, CancellationToken token)
	{
		var companion = Path.Combine(sample, "companion");
		var (companionName, companionDescription) = await ReadJsonSummaryAsync(Path.Combine(companion, "mod_group.json"), token).ConfigureAwait(false);
		var (mainName, mainDescription, mainIcon) = await ReadMainManifestAsync(main, token).ConfigureAwait(false);
		var name = FirstNonBlank(preferredName, companionName, mainName) ?? "IAS 角色";
		var description = FirstNonBlank(mainDescription, await ReadDescriptionFileAsync(main, token).ConfigureAwait(false), companionDescription);
		var iconSource = ResolveIconSource(main, companion, mainIcon);
		return new(name, description, iconSource);
	}

	private static async Task<(string? Name, string? Description)> ReadJsonSummaryAsync(string path, CancellationToken token)
	{
		if (!File.Exists(path)) return (null, null);
		try
		{
			using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
			if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
			return (TryGetStringProperty(document.RootElement, "name"), TryGetStringProperty(document.RootElement, "description"));
		}
		catch (JsonException) { return (null, null); }
	}

	private static async Task<(string? Name, string? Description, string? IconPath)> ReadMainManifestAsync(string main, CancellationToken token)
	{
		var path = Path.Combine(main, "manifest.json");
		if (!File.Exists(path)) return (null, null, null);
		try
		{
			using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
			if (document.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);
			var root = document.RootElement;
			return (
				TryGetStringProperty(root, "name"),
				TryGetStringProperty(root, "description"),
				FirstNonBlank(TryGetStringProperty(root, "iconPath"), TryGetStringProperty(root, "icon_path")));
		}
		catch (JsonException) { return (null, null, null); }
	}

	private static async Task<string?> ReadDescriptionFileAsync(string main, CancellationToken token)
	{
		var path = Path.Combine(main, "Description.txt");
		if (!File.Exists(path)) return null;
		var text = (await File.ReadAllTextAsync(path, token).ConfigureAwait(false)).Trim();
		return text.Length > 0 ? text : null;
	}

	private static string? ResolveIconSource(string main, string companion, string? manifestIconPath)
	{
		if (!string.IsNullOrWhiteSpace(manifestIconPath))
		{
			var candidate = Path.GetFullPath(Path.Combine(main, manifestIconPath.Replace('/', Path.DirectorySeparatorChar)));
			if (IsWithin(candidate, main) && File.Exists(candidate) && IsSupportedIconExtension(candidate))
				return candidate;
		}
		return FindStandardIconFile(companion) ?? FindStandardIconFile(main);
	}

	private static string? FindStandardIconFile(string directory)
	{
		if (!Directory.Exists(directory)) return null;
		foreach (var ext in SupportedIconExtensions)
		{
			var path = Path.Combine(directory, "icon" + ext);
			if (File.Exists(path)) return path;
		}
		return null;
	}

	private static readonly string[] SupportedIconExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp"];

	private static bool IsSupportedIconExtension(string path) =>
		SupportedIconExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

	private static string? TryGetStringProperty(JsonElement element, string name)
	{
		foreach (var property in element.EnumerateObject())
			if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
				property.Value.ValueKind == JsonValueKind.String &&
				property.Value.GetString() is { } value &&
				!string.IsNullOrWhiteSpace(value))
				return value.Trim();
		return null;
	}

	private static string? FirstNonBlank(params string?[] values) =>
		values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();

	private static PatchArchiveAdditionalEntry ToAddition(PatchEntryPayload payload) =>
		new(payload.Entry.AssetKey, payload.TocData, payload.StreamData, payload.GpuResourceData,
			payload.Entry.Unknown1, payload.Entry.Unknown2, payload.Entry.Unknown3, payload.Entry.Unknown4);

	private static bool IsWithin(string path, string directory)
	{
		var relative = Path.GetRelativePath(directory, path);
		return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
	}

	private sealed record InputPatch(string Path, ulong Archive, int Number, IReadOnlyList<PatchTocEntry> Entries);
	private sealed record PublishedUnit(InputPatch Patch, PatchTocEntry Entry, bool Hidden);
}
