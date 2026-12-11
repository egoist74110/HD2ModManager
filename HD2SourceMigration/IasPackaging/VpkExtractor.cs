using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

using static HD2SourceMigration.IasPackaging.IasAssets;

namespace HD2SourceMigration.IasPackaging;

internal static class VpkExtractor
{
	// AQ SDK 的角色格子与求生模型分区对应。同一个胸部只写进一个有原版 Unit 的格子。
	private static readonly (BodyRegion Region, string[] Slots)[] RegionSlots =
	[
		(BodyRegion.Head, ["Head"]),
		(BodyRegion.Hips, ["Hips"]),
		(BodyRegion.LeftArm, ["LeftArm"]),
		(BodyRegion.RightArm, ["RightArm"]),
		(BodyRegion.Chest, ["Torso", "Torso_Armor"]),
		(BodyRegion.LeftLeg, ["LeftLeg"]),
		(BodyRegion.RightLeg, ["RightLeg"]),
	];

	public static async Task<IReadOnlyList<string>> RunAsync(IReadOnlyDictionary<string, string> opts,
		IReadOnlyList<string> materialVpks, bool withIasPhysics, string? textureEncodingDevice,
		PackagingTiming timing, CancellationToken cancellationToken, IasPmxPhysicsTrial pmxTrial = IasPmxPhysicsTrial.Automatic,
		bool fitBoneBudget = false, IReadOnlyList<IasPmxAccessory>? pmxAccessories = null)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var vpkPath = opts["--vpk"];
		var gameDataDir = opts["--game-data"];
		var boneHashPath = opts["--bone-hash"];
		var partCatalogPath = opts["--part-catalog"];
		var bindingCatalogPath = opts["--binding-catalog"];
		var bodyArchive = opts["--body-archive"];
		var helmetArchive = opts["--helmet-archive"];
		var l4d2Root = opts.GetValueOrDefault("--l4d2-root");
		var outDir = opts["--out"];

		var partSlots = ReadPartCatalog(partCatalogPath);
		var bindingTargets = ReadBindingTargets(bindingCatalogPath);
		if (!bindingTargets.TryGetValue(bodyArchive, out var bodyTarget) || bodyTarget.Domain != "body")
			throw new ArgumentException($"Unsupported IAS body archive: {bodyArchive}");
		if (!bindingTargets.TryGetValue(helmetArchive, out var helmetTarget) || helmetTarget.Domain != "helmet")
			throw new ArgumentException($"Unsupported IAS helmet archive: {helmetArchive}");

		Directory.CreateDirectory(outDir);

		var resolver = new GameDataPackageResolver(gameDataDir);
		var tocScanner = new PatchTocScanner();
		var unitMeshReader = new GameDataUnitMeshReader(resolver, tocScanner);
		var avatarReader = new CanonicalAvatarRigReader(resolver, tocScanner);

		var stockAvatarTransform = await timing.MeasureAsync("读取游戏骨架",
			async () => await avatarReader.ReadTransformInfoAsync(cancellationToken: cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
		var boneNames = SourceRetargetPipeline.ReadBoneHash(boneHashPath);
		var nameByHash = BuildHashLookup(boneNames);
		var rig = Hd2RigReader.FromTransformInfo(stockAvatarTransform, boneNames);

		// 自包含来源（GLB / PMX / FBX / VRM / Unity 包 / VRChat zip）：只开一次档案，模型和材质都从这一份读，
		// 与普通 Mod 路径（CliApplication.ConvertVpkAsync）同一规则；.vpk / .gma 仍走原来的按路径打开。
		using var embedded = SourceAssetArchive.IsEmbeddedCharacterPath(vpkPath)
			? timing.Measure("打开来源包", () => SourceAssetArchive.OpenEmbeddedCharacter(vpkPath, opts.GetValueOrDefault("--model-stem"))) : null;
		var inputs = embedded is null
			? SourceRetargetPipeline.LoadSource(vpkPath, opts.GetValueOrDefault("--model-stem"), timing.Record)
			: SourceRetargetPipeline.LoadSource(embedded, vpkPath, opts.GetValueOrDefault("--model-stem"), timing.Record);

		var authoredPmxPhysics = withIasPhysics && embedded is PmxAssetArchive;
		if (pmxTrial == IasPmxPhysicsTrial.Automatic && (!authoredPmxPhysics || inputs.Model.PmxPhysics is null))
			pmxTrial = IasPmxPhysicsTrial.Off;
		if (pmxTrial != IasPmxPhysicsTrial.Off && !authoredPmxPhysics)
			throw new ArgumentException("PMX 碰撞试验需要 PMX 来源。");
		var sourceInputs = inputs;
		inputs = PreparePmx(inputs);
		var customSolution = timing.Measure("几何重定向",
			() => CustomProportionRetarget.Solve(inputs, rig, authoredPmxPhysics, pmxTrial));
		var iasRetarget = customSolution.Retarget;
		var customAvatarTransform = BuildAvatar(customSolution);
		var extraBaseCount = customAvatarTransform.Matrices.Count;
		var regionGroups = timing.Measure("几何分区", () => Segment(inputs, iasRetarget));
		// 导出身体与头盔的原版资源，供 AQSDK 查表。
		var stockBodyDir = Path.Combine(outDir, "stock_body");
		var stockHelmetDir = Path.Combine(outDir, "stock_helmet");
		var stockBodyManifest = await timing.MeasureAsync("读取原版身体归档",
			() => DumpStockArchiveAsync(resolver, tocScanner, bodyArchive, stockBodyDir, cancellationToken, inventoryOnly: true)).ConfigureAwait(false);
		var stockHelmetManifest = await timing.MeasureAsync("读取原版头盔归档",
			() => DumpStockArchiveAsync(resolver, tocScanner, helmetArchive, stockHelmetDir, cancellationToken, inventoryOnly: true)).ConfigureAwait(false);
		int collapsedExtras = 0;
		string? skirtDiagnostic = null;
		if (fitBoneBudget)
		{
			var donorCounts = new Dictionary<BodyRegion, int>();
			var expander = new CanonicalTransformInfoExpander();
			foreach (var (region, slots) in RegionSlots)
			{
				if (!regionGroups.ContainsKey(region))
					continue;
				bool isHead = region == BodyRegion.Head;
				var archive = isHead ? helmetArchive : bodyArchive;
				var stock = isHead ? stockHelmetManifest.UnitIds : stockBodyManifest.UnitIds;
				var owned = isHead ? helmetTarget.OwnedUnits : bodyTarget.OwnedUnits;
				var (_, units) = ResolvePartUnits(region, slots, archive, stock, owned, partSlots);
				int donorOnlyBones = 0;
				foreach (ulong unit in units)
				{
					var donor = await unitMeshReader.ReadAsync(archive, new AssetKey(PatchUnitMeshReader.UnitTypeId, unit),
						dependencyArchiveNames: null, allowGlobalDependencySearch: true, cancellationToken).ConfigureAwait(false);
					var palette = expander.Expand(donor.Model, [], customAvatarTransform, includeAvatarSkeleton: true).TransformInfo;
					donorOnlyBones = Math.Max(donorOnlyBones, palette.Matrices.Count - extraBaseCount);
				}
				donorCounts.Add(region, donorOnlyBones);
			}
			var fitted = Fit(inputs, customSolution, regionGroups);
			if (embedded is PmxAssetArchive && PmxSkirtBudget.Recognize(sourceInputs.Model) is { } skirt)
			{
				var originalMerges = skirt.CountWeightedMerges(inputs.Geometry, iasRetarget, fitted, extraBaseCount);
				for (int columns = skirt.SourceColumns - 1; originalMerges.Skirt > 0 && columns >= 2; columns--)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var candidate = PreparePmx(skirt.Apply(sourceInputs, columns));
					var solution = CustomProportionRetarget.Solve(candidate, rig, authoredPmxPhysics, pmxTrial);
					var groups = Segment(candidate, solution.Retarget);
					if (groups.Keys.Any(region => !donorCounts.ContainsKey(region)))
						continue;
					var candidateFit = Fit(candidate, solution, groups);
					var merges = skirt.CountWeightedMerges(candidate.Geometry, solution.Retarget, candidateFit, extraBaseCount);
					if (merges.Skirt > 0 || merges.Other > originalMerges.Other)
						continue;
					inputs = candidate;
					customSolution = solution;
					customAvatarTransform = BuildAvatar(solution);
					iasRetarget = solution.Retarget;
					regionGroups = groups;
					fitted = candidateFit;
					skirtDiagnostic = $"裙摆按骨骼预算由 {skirt.SourceColumns} 列减为 {columns} 列，保留每列纵向层级和网格。";
					break;
				}
			}
			collapsedExtras = iasRetarget.ExtraBones.Count - fitted.ExtraBones.Count;
			iasRetarget = fitted;

			RetargetResult Fit(RetargetInputs candidate, CustomProportionSolution solution, IReadOnlyDictionary<BodyRegion, MeshGroup> groups)
			{
				var parts = RegionSlots.Where(slot => groups.ContainsKey(slot.Region)).Select(slot =>
					new IasBoneBudgetPart(groups[slot.Region].VertexIndices, slot.Region == BodyRegion.Head, donorCounts[slot.Region])).ToArray();
				int sharedNativeCount = withIasPhysics && solution.Retarget.ExtraBones.Count > 0
					? CountSharedNativeBones(opts.GetValueOrDefault("--avatar-source"), customAvatarTransform, solution, candidate.Geometry, groups)
					: extraBaseCount;
				return IasSourceBoneBudget.Fit(solution.Retarget, candidate.Geometry, parts, extraBaseCount, withIasPhysics,
					cancellationToken, sharedNativeCount);
			}
		}

		RetargetInputs PreparePmx(RetargetInputs candidate) => authoredPmxPhysics
			? candidate with { Model = PmxPhysicsAuthoring.Prepare(candidate.Model, pmxTrial == IasPmxPhysicsTrial.Strips) }
			: candidate;

		Dictionary<BodyRegion, MeshGroup> Segment(RetargetInputs candidate, RetargetResult retarget) =>
			BuildMergedRegionGroups(SourceSegmentation.Split(candidate.Model, candidate.Geometry,
				new BodyRegionResolver(rig), retarget.Resolved).Groups);

		UnitTransformInfo BuildAvatar(CustomProportionSolution solution)
		{
			// Apply BatchTool's grip coordinate solve before checking bind matrices.
			var world = new Dictionary<int, Mat4>(solution.CustomWorldByIndex);
			SolveGripBones(rig, world);
			var transform = BuildCustomTransformInfo(stockAvatarTransform, world);
			UnitTransformInfoAppender.AssertLocalAndWorldAgree(transform, fromIndex: 0, tolerance: 1e-3f);
			return transform;
		}

		var allExtrasWithTips = new List<RetargetExtraBone>(iasRetarget.ExtraBones);
		var tipBoneByJiggleName = new Dictionary<string, RetargetExtraBone>(StringComparer.Ordinal);
		var tipOwners = authoredPmxPhysics || fitBoneBudget
			? ChainTipOwners(regionGroups, inputs.Geometry, iasRetarget, extraBaseCount) : null;
		for (var eIdx = 0; withIasPhysics && eIdx < iasRetarget.ExtraBones.Count; eIdx++)
		{
			var eb = iasRetarget.ExtraBones[eIdx];
			if (tipOwners is not null && !tipOwners.Contains(eb.NameHash))
				continue;
			var tipName = MakeSafeTipName(eb.Name);
			var tipWorld = customSolution.JiggleTipWorldByBoneName[eb.Name];
			var tipBone = new RetargetExtraBone(
				Name: tipName,
				NameHash: Hd2NameHash.Of(tipName),
				ParentIndex: extraBaseCount + eIdx,
				WorldOrigin: tipWorld,
				AnchorIndex: eb.AnchorIndex);
			allExtrasWithTips.Add(tipBone);
			tipBoneByJiggleName[eb.Name] = tipBone;
		}

		// 登记摆动骨和末端骨的名称，供导出快照时查找。
		foreach (var extra in allExtrasWithTips)
		{
			nameByHash[extra.NameHash] = extra.Name;
		}

		if (withIasPhysics)
		{
			var jiggleFacts = SourceModelInspector.JiggleFacts(inputs.Model);
			// 导出 IAS .hd2phys 编译所需的摆动骨事实。
			var exportedJiggleRows = BuildJiggleExportRows(jiggleFacts, iasRetarget, fullTransformBaseCount: extraBaseCount,
				tipBoneByJiggleName, authoredPmxPhysics ? inputs.Model.Bones : []);
			await File.WriteAllTextAsync(
				Path.Combine(outDir, "jiggle_facts.json"),
				JsonSerializer.Serialize(exportedJiggleRows, new JsonSerializerOptions { WriteIndented = true }), cancellationToken).ConfigureAwait(false);
			if (customSolution.PmxPhysics is { } physics)
				await File.WriteAllTextAsync(Path.Combine(outDir, "pmx_physics.json"),
					JsonSerializer.Serialize(physics), cancellationToken).ConfigureAwait(false);
		}

		// 沿用现有流程生成 VPK 材质和 BC7 贴图。
		var texconvPath = opts["--texconv"];
		var templates = Hd2MaterialTemplateLibrary.Locate()
			?? throw new InvalidOperationException("Could not locate Hd2MaterialTemplateLibrary.");
		var pak01 = l4d2Root is null ? null : Path.Combine(l4d2Root, "pak01_dir.vpk");
		var warnings = new List<string>();
		if (skirtDiagnostic is not null)
			warnings.Add(skirtDiagnostic);
		if (fitBoneBudget && collapsedExtras > 0)
			warnings.Add($"模型超出 IAS 的 256 骨上限，已减少 {collapsedExtras} 根附属骨，保留主骨架和网格，合并权重后重试。");
		else if (fitBoneBudget && skirtDiagnostic is null)
			warnings.Add("模型超出 IAS 的 256 骨上限，使用必要的物理链末端节点重新打包。");
		warnings.AddRange(inputs.Model.Diagnostics.Where(diagnostic => diagnostic.Code == "PMX_TEXTURE_MISSING")
			.Select(diagnostic => diagnostic.Message));
		var switchPaths = VpkImportPlanner.FindComponentSwitches(materialVpks)
			.Select(item => item.VpkPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var path in materialVpks.Where(switchPaths.Contains))
			warnings.Add($"已跳过组件开关包「{Path.GetFileName(path)}」：当前 IAS 转换无法生成对应的隐藏选项。");
		var materialLayers = materialVpks.Where(path => !switchPaths.Contains(path)
			&& !path.Equals(vpkPath, StringComparison.OrdinalIgnoreCase))
			.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
		foreach (var layer in materialLayers)
		{
			var selected = layer.Last();
			foreach (var path in layer.Distinct(StringComparer.OrdinalIgnoreCase)
				.Where(path => !path.Equals(selected, StringComparison.OrdinalIgnoreCase)))
				warnings.Add($"合成未使用材质来源「{path}」：普通导入平铺来源时由同文件名的「{selected}」覆盖。");
		}
		var layers = materialLayers.Select(layer => layer.Last()).Prepend(vpkPath)
			.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
		// 普通导入按文件名升序部署，后层覆盖；材质索引先命中优先，因此倒序读。
		var matSources = layers.Reverse();
		if (pak01 is not null)
			matSources = matSources.Append(pak01);
		var readSources = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
		using var accessories = new IasPmxAccessories(vpkPath, embedded as PmxAssetArchive, pmxAccessories ?? [],
			regionGroups, inputs.Model.MaterialPaths.Count);
		var accessoryMaterials = accessories.MaterialPaths;
		var materialPaths = inputs.Model.MaterialPaths.Concat(accessoryMaterials).ToArray();
		var matSource = embedded is not null
			? timing.Measure("索引来源包材质与贴图", () => SourceMaterialSource.ScopeEmbedded(embedded, vpkPath, accessories.Archives))
			: timing.Measure("索引 VPK 材质与贴图", () => SourceMaterialSource.Open(matSources,
				materialVpks.Count == 0 ? null : path => readSources.TryAdd(path, 0)));
		warnings.AddRange(matSource.Failures.Select(failure => $"无法索引材质来源：{failure}"));
		long bc7Ticks = 0;
		int bc7Count = 0;
		var encoder = await Bc7Encoder.CreateAsync(texconvPath, textureEncodingDevice, cancellationToken,
			onWarning: warnings.Add, temporaryRoot: outDir, recordBc7: elapsed =>
		{
			Interlocked.Add(ref bc7Ticks, elapsed.Ticks);
			Interlocked.Increment(ref bc7Count);
		}).ConfigureAwait(false);
		// 与普通 Mod 路径一致：PMX 的抖动透明默认点阵密度为 1.0；自包含来源没有 VMT，不设模型 alpha 几何。
		var matConverter = new SourceMaterialConverter(matSource, encoder, templates,
			ditherDensity: embedded is PmxAssetArchive ? 1.0 : 0.75);
		if (embedded is null)
			matConverter.SetModelAlphaGeometry(inputs.Geometry, inputs.Model.MaterialPaths);

		// EyeUv 只改变顶点 UV。先分区，材质转换只处理本次会写入的默认 bodygroup。
		var requiredMaterialIndices = RegionSlots.Where(slot => regionGroups.ContainsKey(slot.Region))
			.SelectMany(slot => regionGroups[slot.Region].TriangleIndices)
			.Select(index => inputs.Geometry.Triangles[index].MaterialIndex)
			.Concat(Enumerable.Range(inputs.Model.MaterialPaths.Count, accessoryMaterials.Count))
			.Distinct().Order().ToArray();

		var matOutDir = Path.Combine(outDir, "materials_patch");
		Directory.CreateDirectory(matOutDir);
		var assembler = new VpkPatchAssembler();
		var matPkgResult = await timing.MeasureAsync("材质与贴图转换",
			async () => await assembler.AssembleAsync(
			plans: [],
			retarget: null,
			geometry: inputs.Geometry,
			avatarTransformInfo: null,
			headerTemplateTocData: stockBodyManifest.TocBytes,
			outputDirectory: matOutDir,
			patchFileName: null,
			modelKey: embedded is null ? Path.GetFileNameWithoutExtension(vpkPath) : Path.GetFileName(inputs.ModelStem),
			cancellationToken: cancellationToken,
			sourceMaterialNames: materialPaths,
			materialConverter: matConverter,
			materialPackFileName: $"{bodyArchive}.patch_1",
			materialSourceIndices: requiredMaterialIndices).ConfigureAwait(false)).ConfigureAwait(false);
		timing.Record($"BC7 编码（{bc7Count} 次，并发累计）", TimeSpan.FromTicks(bc7Ticks));
		if (!matPkgResult.IsValid)
			throw new InvalidOperationException($"VPK 材质包生成失败：{string.Join("；", matPkgResult.Diagnostics)}");

		var materialIdsBySourceMaterial = matPkgResult.Materials
			.Where(material => material.SourceMaterialIndex >= 0 && material.Emitted && material.MaterialId != 0)
			.ToDictionary(material => material.SourceMaterialIndex, material => material.MaterialId);
		var missing = requiredMaterialIndices.Where(index => !materialIdsBySourceMaterial.ContainsKey(index)).ToArray();
		if (missing.Length != 0)
			throw new InvalidDataException($"IAS 网格缺少随包材质：{string.Join("、", missing.Select(index =>
				(uint)index < materialPaths.Length ? materialPaths[index] : $"#{index}"))}。");

		// 沿用 VpkPatchAssembler 的眼睛 UV 重投影口径。
		var (geometry, _) = timing.Measure("眼睛 UV 投影",
			() => EyeUv.Reproject(inputs.Geometry, inputs.Model.MaterialPaths, matConverter.ResolveEyeColorSource, null));

		var fullCustomTransform = UnitTransformInfoAppender.Append(customAvatarTransform, allExtrasWithTips)!;
		UnitTransformInfoAppender.AssertLocalAndWorldAgree(fullCustomTransform, extraBaseCount);

		var authoredUnitsDir = Path.Combine(outDir, "units_authored");
		var pointUnitsDir = Path.Combine(outDir, "units_point");
		Directory.CreateDirectory(authoredUnitsDir);
		Directory.CreateDirectory(pointUnitsDir);
		var completeExtraFamilies = fitBoneBudget && withIasPhysics
			? IasSourceBoneBudget.CompleteFamilies(iasRetarget.ExtraBones, extraBaseCount) : null;

		var unitsStart = System.Diagnostics.Stopwatch.GetTimestamp();
		// V 方向：自包含来源（GLB/PMX/FBX/VRM 等）的 UV 与引擎贴图行序相反，写几何时翻 UV（不翻图片）。
		// 与普通 Mod 路径一致：flipVForUnit = IsEmbeddedCharacterPath。
		var flipV = FlipsV(vpkPath);
		var bodyUnitsMeta = await BuildDomainUnitsAsync(
			domain: "BODY",
			archiveName: bodyArchive,
			stockUnitIds: stockBodyManifest.UnitIds,
			ownedEquipmentUnits: bodyTarget.OwnedUnits,
			partSlots: partSlots,
			regionGroups: regionGroups,
			geometry: geometry,
			iasRetarget: iasRetarget,
			customAvatarTransform: customAvatarTransform,
			fullCustomTransform: fullCustomTransform,
			extraBaseCount: extraBaseCount,
			tipBoneByJiggleName: tipBoneByJiggleName,
			completeExtraFamilies: completeExtraFamilies,
			fitBoneBudget: fitBoneBudget,
			accessories: accessories,
			materialIdsBySourceMaterial: materialIdsBySourceMaterial,
			unitMeshReader: unitMeshReader,
			nameByHash: nameByHash,
			authoredDir: authoredUnitsDir,
			pointDir: pointUnitsDir,
			withPreviewGeometry: withIasPhysics && tipBoneByJiggleName.Count > 0,
			flipV: flipV,
			cancellationToken: cancellationToken).ConfigureAwait(false);

		var helmetUnitsMeta = await BuildDomainUnitsAsync(
			domain: "HELMET",
			archiveName: helmetArchive,
			stockUnitIds: stockHelmetManifest.UnitIds,
			ownedEquipmentUnits: helmetTarget.OwnedUnits,
			partSlots: partSlots,
			regionGroups: regionGroups,
			geometry: geometry,
			iasRetarget: iasRetarget,
			customAvatarTransform: customAvatarTransform,
			fullCustomTransform: fullCustomTransform,
			extraBaseCount: extraBaseCount,
			tipBoneByJiggleName: tipBoneByJiggleName,
			completeExtraFamilies: completeExtraFamilies,
			fitBoneBudget: fitBoneBudget,
			accessories: accessories,
			materialIdsBySourceMaterial: materialIdsBySourceMaterial,
			unitMeshReader: unitMeshReader,
			nameByHash: nameByHash,
			authoredDir: authoredUnitsDir,
			pointDir: pointUnitsDir,
			withPreviewGeometry: false,
			flipV: flipV,
			cancellationToken: cancellationToken).ConfigureAwait(false);
		timing.Record("编写身体与头盔 Unit", System.Diagnostics.Stopwatch.GetElapsedTime(unitsStart));

		// 生成 AQSDK 的骨架 profile 编译所需的 authoring_project.json。
		var authoringProject = BuildAuthoringProject(stockAvatarTransform, fullCustomTransform, nameByHash);
		await File.WriteAllTextAsync(
			Path.Combine(outDir, "authoring_project.json"),
			JsonSerializer.Serialize(authoringProject, new JsonSerializerOptions { WriteIndented = true }), cancellationToken).ConfigureAwait(false);

		var summaryManifest = new
		{
			vpkPath,
			modelStem = inputs.ModelStem,
			bodyArchive,
			helmetArchive,
			materialPackTocPath = matPkgResult.MaterialPackPath,
			materialCount = matPkgResult.MaterialCount,
			textureCount = matPkgResult.TextureCount,
			body = bodyUnitsMeta,
			helmet = helmetUnitsMeta,
		};
		await File.WriteAllTextAsync(
			Path.Combine(outDir, "authored_manifest.json"),
			JsonSerializer.Serialize(summaryManifest, new JsonSerializerOptions { WriteIndented = true }), cancellationToken).ConfigureAwait(false);
		if (layers.Length > 1)
		{
			warnings.Add($"「{Path.GetFileName(vpkPath)}」材质按普通导入默认顺序合成（从低到高优先级）："
				+ $"{string.Join(" → ", layers.Select(Path.GetFileName))}。");
			foreach (var path in layers.Where(path => !path.Equals(vpkPath, StringComparison.OrdinalIgnoreCase)))
				warnings.Add(readSources.ContainsKey(path)
					? $"合成已读取材质来源「{Path.GetFileName(path)}」。"
					: $"合成未读取材质来源「{Path.GetFileName(path)}」：模型未引用其中可用的资源，或同名资源已被后层覆盖。");
		}
		return [.. warnings, .. matPkgResult.Warnings];

	}

	/// <summary>一个 Unit 该带的末端骨名：只含它已选中的合成骨各自的末端骨。</summary>
	internal static IReadOnlyList<string> TipNamesForSelectedExtras(
		IEnumerable<string> selectedExtraNames,
		IReadOnlyDictionary<string, RetargetExtraBone> tipBoneByJiggleName) =>
		selectedExtraNames
			.Where(tipBoneByJiggleName.ContainsKey)
			.Select(name => tipBoneByJiggleName[name].Name)
			.Distinct(StringComparer.Ordinal)
			.ToArray();

	/// <summary>写 Unit 几何时是否翻 V：与普通 Mod 路径同一规则（自包含来源翻，.vpk/.gma 不翻）。</summary>
	internal static bool FlipsV(string sourcePath) => SourceAssetArchive.IsEmbeddedCharacterPath(sourcePath);

	private static void SolveGripBones(Hd2Rig stockRig, Dictionary<int, Mat4> customWorld)
	{
		var byName = stockRig.Bones
			.Where(b => b.HasName)
			.ToDictionary(b => b.Name!, b => b, StringComparer.Ordinal);

		(Vec3 Origin, Mat3 Frame, double ForwardLen, double WidthLen) PalmFrame(Func<int, Mat4> worldOf, string side)
		{
			var hand = byName[$"{side}_hand"];
			var landmarks = new[]
			{
				byName[$"{side}_index_finger1"],
				byName[$"{side}_middle_finger1"],
				byName[$"{side}_ring_finger1"],
				byName[$"{side}_pinky_finger1"],
			};
			var origin = worldOf(hand.Index).Origin;
			var center = Vec3.Zero;
			foreach (var lm in landmarks)
				center += worldOf(lm.Index).Origin;
			center /= landmarks.Length;

			var forward = center - origin;
			var width = worldOf(landmarks[0].Index).Origin - worldOf(landmarks[^1].Index).Origin;
			var fLen = forward.Length;
			var wLen = width.Length;
			if (fLen <= 1e-6 || wLen <= 1e-6)
				throw new InvalidOperationException($"Degenerate palm landmarks on {side}_hand.");

			forward = forward.Normalized();
			width -= forward * Vec3.Dot(width, forward);
			width = width.Normalized();
			var normal = Vec3.Cross(forward, width).Normalized();
			width = Vec3.Cross(normal, forward).Normalized();

			// 列的次序为前向、宽度方向、法向，与 rigging.py:793 一致。
			var rot = new Mat3(
				forward.X, width.X, normal.X,
				forward.Y, width.Y, normal.Y,
				forward.Z, width.Z, normal.Z);
			return (origin, rot, fLen, wLen);
		}

		Mat4? desiredAttachR = null;

		foreach (var side in new[] { "l", "r" })
		{
			var attachName = $"attach_hand_{side}";
			if (!byName.TryGetValue(attachName, out var attachBone))
				continue;

			var (refOrigin, refFrame, refForward, refWidth) = PalmFrame(idx => stockRig.Bones[idx].WorldBind, side);
			var (dstOrigin, dstFrame, dstForward, dstWidth) = PalmFrame(idx => customWorld[idx], side);

			var refAttachPos = stockRig.Bones[attachBone.Index].WorldBind.Origin;
			var refOffset = refFrame.Transposed().Transform(refAttachPos - refOrigin);
			var scaleX = dstForward / refForward;
			var scaleY = dstWidth / refWidth;
			var scaleZ = Math.Sqrt(scaleX * scaleY);
			var scaledOffset = new Vec3(refOffset.X * scaleX, refOffset.Y * scaleY, refOffset.Z * scaleZ);
			var newHead = dstOrigin + dstFrame.Transform(scaledOffset);

			var curMat = customWorld[attachBone.Index];
			var delta = newHead - curMat.Origin;
			var updated = RetargetMath.Trans(delta) * curMat;
			customWorld[attachBone.Index] = updated;
			if (side == "r")
				desiredAttachR = updated;
		}

		if (desiredAttachR is { } attachR
			&& byName.TryGetValue("attach_hand_r", out var refAttachRBone)
			&& byName.TryGetValue("weapon_aim", out var aimBone))
		{
			var aimLocal = stockRig.Bones[refAttachRBone.Index].WorldBind.Inverse() * stockRig.Bones[aimBone.Index].WorldBind;
			var aimFull = attachR * aimLocal;
			var curAim = customWorld[aimBone.Index];
			var deltaAim = aimFull.Origin - curAim.Origin;
			customWorld[aimBone.Index] = RetargetMath.Trans(deltaAim) * curAim;
		}

	}

	private static UnitTransformInfo BuildCustomTransformInfo(
		UnitTransformInfo stockAvatar,
		IReadOnlyDictionary<int, Mat4> customWorldByIndex)
	{
		var count = stockAvatar.Matrices.Count;
		var locals = new List<UnitLocalTransform>(count);
		var matrices = new List<UnitTransformMatrix>(count);
		var entries = new List<UnitTransformEntry>(stockAvatar.Entries);
		var hashes = new List<uint>(stockAvatar.NameHashes);

		for (var i = 0; i < count; i++)
		{
			var worldCol = customWorldByIndex[i];
			var parentIdx = entries[i].ParentIndex;
			var isRoot = i == 0 || parentIdx == i || entries[i].Increment == 0;
			var localCol = isRoot ? worldCol : customWorldByIndex[parentIdx].Inverse() * worldCol;

			locals.Add(new UnitLocalTransform(
				[
					(float)localCol.M11, (float)localCol.M21, (float)localCol.M31,
					(float)localCol.M12, (float)localCol.M22, (float)localCol.M32,
					(float)localCol.M13, (float)localCol.M23, (float)localCol.M33,
				],
				[(float)localCol.M14, (float)localCol.M24, (float)localCol.M34],
				[1f, 1f, 1f],
				stockAvatar.LocalTransforms[i].Padding));

			matrices.Add(new UnitTransformMatrix(
			[
				(float)worldCol.M11, (float)worldCol.M21, (float)worldCol.M31, 0f,
				(float)worldCol.M12, (float)worldCol.M22, (float)worldCol.M32, 0f,
				(float)worldCol.M13, (float)worldCol.M23, (float)worldCol.M33, 0f,
				(float)worldCol.M14, (float)worldCol.M24, (float)worldCol.M34, 1f,
			]));
		}

		return new UnitTransformInfo(
			stockAvatar.Reserved0,
			stockAvatar.Reserved1,
			stockAvatar.Reserved2,
			locals,
			matrices,
			entries,
			hashes);
	}

	private static Dictionary<BodyRegion, MeshGroup> BuildMergedRegionGroups(
		IReadOnlyList<MeshGroup> splitGroups)
	{
		var byRegion = new Dictionary<BodyRegion, (List<int> Tris, SortedSet<int> Verts)>();
		foreach (var group in splitGroups)
		{
			// L4D2 互斥 bodygroup 保留默认模型（索引 0）。
			if (group.Kind == MeshGroupKind.Component && group.SourceVariantCount > 1 && group.SourceModelIndex > 0)
				continue;
			if (!byRegion.TryGetValue(group.Region, out var bucket))
			{
				bucket = ([], new SortedSet<int>());
				byRegion[group.Region] = bucket;
			}
			bucket.Tris.AddRange(group.TriangleIndices);
			foreach (var vIdx in group.VertexIndices)
				bucket.Verts.Add(vIdx);
		}

		var result = new Dictionary<BodyRegion, MeshGroup>();
		foreach (var (region, bucket) in byRegion)
		{
			var distinctTris = bucket.Tris.Distinct().OrderBy(t => t).ToArray();
			if (distinctTris.Length == 0)
				continue;
			result[region] = new MeshGroup(
				Name: region.ToString(),
				Kind: MeshGroupKind.BodyPart,
				Region: region,
				SourceBodyPartIndex: 0,
				SourceVariantCount: 1,
				TriangleIndices: distinctTris,
				VertexIndices: bucket.Verts.ToArray());
		}

		return result;
	}

	private static int CountSharedNativeBones(string? avatarSource, UnitTransformInfo avatar, CustomProportionSolution solution,
		SourceGeometry geometry, IReadOnlyDictionary<BodyRegion, MeshGroup> groups)
	{
		int nativeCount = avatar.NameHashes.Count;
		if (avatarSource is null || !File.Exists(avatarSource))
			return nativeCount;

		// The SDK's shared profile uses its public animation channels plus the
		// actual Unit/physics dependencies, not every helper in the game avatar.
		using var channels = JsonDocument.Parse(File.ReadAllBytes(avatarSource));
		var nativeByHash = avatar.NameHashes.Select((hash, index) => (hash, index)).ToDictionary(pair => pair.hash, pair => pair.index);
		var native = new HashSet<int>();
		foreach (var channel in channels.RootElement.GetProperty("source_bones").EnumerateArray())
			AddNative(channel.GetProperty("name").GetString()!);
		if (solution.PmxPhysics is { } pmx)
			foreach (var collider in JsonSerializer.SerializeToElement(pmx).GetProperty("colliders").EnumerateArray())
				AddNative(collider.GetProperty("bone").GetString()!);

		var retarget = solution.Retarget;
		var fullAvatar = UnitTransformInfoAppender.Append(avatar, retarget.ExtraBones)!;
		var extraAnchors = new Dictionary<uint, int>(retarget.ExtraBones.Count);
		var anchors = new int[retarget.ExtraBones.Count];
		for (int i = 0; i < anchors.Length; i++)
		{
			var extra = retarget.ExtraBones[i];
			anchors[i] = extra.ParentIndex < nativeCount ? extra.ParentIndex : anchors[extra.ParentIndex - nativeCount];
			extraAnchors.TryAdd(extra.NameHash, anchors[i]);
		}
		foreach (var (region, group) in groups)
		{
			if (region == BodyRegion.Head)
				continue;
			var mesh = RetargetedMeshBuilder.Build(group, geometry, retarget, fullAvatar);
			foreach (uint hash in CollectWeightedBoneHashes(mesh))
			{
				if (nativeByHash.TryGetValue(hash, out int index) || extraAnchors.TryGetValue(hash, out index))
					AddAncestors(index);
			}
		}
		return native.Count;

		void AddNative(string name)
		{
			if (nativeByHash.TryGetValue(Hd2NameHash.Of(name), out int index))
				AddAncestors(index);
		}

		void AddAncestors(int index)
		{
			while (index >= 0 && native.Add(index))
			{
				var entry = avatar.Entries[index];
				if (entry.Increment == 0 || entry.ParentIndex == index)
					break;
				index = checked((int)entry.ParentIndex);
			}
		}
	}

	private static HashSet<uint> ChainTipOwners(IReadOnlyDictionary<BodyRegion, MeshGroup> groups,
		SourceGeometry geometry, RetargetResult retarget, int extraBaseCount)
	{
		// An interior bone already has an endpoint. Adding a second invisible endpoint
		// to every physical bone consumes the IAS rig budget on long skirts.
		var result = new HashSet<uint>();
		foreach (var domain in groups.GroupBy(group => group.Key == BodyRegion.Head))
		{
			var active = new HashSet<int>();
			foreach (var index in domain.SelectMany(group => group.Value.VertexIndices).Distinct())
			{
				var vertex = geometry.Vertices[index];
				foreach (var weight in new[] { vertex.Weight0, vertex.Weight1, vertex.Weight2 })
				{
					if (weight.Weight <= 1e-4 || !retarget.JiggleWeightTargets.TryGetValue(weight.BoneIndex, out var node))
						continue;
					while (node >= extraBaseCount && active.Add(node))
						node = retarget.ExtraBones[node - extraBaseCount].ParentIndex;
				}
			}
			var interior = active.Select(i => retarget.ExtraBones[i - extraBaseCount].ParentIndex).ToHashSet();
			result.UnionWith(active.Where(i => !interior.Contains(i))
				.Select(i => retarget.ExtraBones[i - extraBaseCount].NameHash));
		}
		return result;
	}

	private static async Task<object> BuildDomainUnitsAsync(
		string domain,
		string archiveName,
		IReadOnlySet<ulong> stockUnitIds,
		IReadOnlySet<ulong> ownedEquipmentUnits,
		IReadOnlyDictionary<string, HashSet<ulong>> partSlots,
		IReadOnlyDictionary<BodyRegion, MeshGroup> regionGroups,
		SourceGeometry geometry,
		RetargetResult iasRetarget,
		UnitTransformInfo customAvatarTransform,
		UnitTransformInfo fullCustomTransform,
		int extraBaseCount,
		IReadOnlyDictionary<string, RetargetExtraBone> tipBoneByJiggleName,
		IReadOnlyDictionary<uint, uint[]>? completeExtraFamilies,
		bool fitBoneBudget,
		IasPmxAccessories accessories,
		IReadOnlyDictionary<int, ulong> materialIdsBySourceMaterial,
		GameDataUnitMeshReader unitMeshReader,
		IReadOnlyDictionary<uint, string> nameByHash,
		string authoredDir,
		string pointDir,
		bool withPreviewGeometry,
		bool flipV,
		CancellationToken cancellationToken)
	{
		var authoredRecords = new List<object>();
		var coveredNativeIds = new HashSet<ulong>();

		foreach (var (region, slots) in RegionSlots)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if ((region == BodyRegion.Head) != (domain == "HELMET"))
				continue;
			if (!regionGroups.TryGetValue(region, out var meshGroup))
				continue;
			var (slotName, matchingNatives) = ResolvePartUnits(region, slots, archiveName, stockUnitIds, ownedEquipmentUnits, partSlots);

			var builtMesh = RetargetedMeshBuilder.Build(meshGroup, geometry, iasRetarget, fullCustomTransform, flipVForUnit: flipV);
			var uvNorm = UvTileNormalizer.Apply(builtMesh);
			builtMesh = uvNorm.Mesh;
			string? accessory = accessories.Name(region);
			var withAccessory = accessories.WithAccessory(region, builtMesh, customAvatarTransform, iasRetarget.Metrics.Scale);

			var unitTransformInfo = customAvatarTransform;
			var selectedExtraNames = new List<string>();
			var selectedTipNames = new List<string>();
			if (iasRetarget.ExtraBones.Count > 0)
			{
				var selection = ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount, builtMesh);
				if (completeExtraFamilies is not null)
				{
					var required = selection.Extras.SelectMany(extra => completeExtraFamilies[extra.NameHash]).Distinct().ToArray();
					selection = ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount, required);
				}
				selectedExtraNames.AddRange(selection.Extras.Select(e => e.Name));
				if (!fitBoneBudget && fullCustomTransform.Matrices.Count <= 256)
				{
					// 在 IAS 256 节点限制内时，每个 Unit 都保留完整的共享链。
					unitTransformInfo = fullCustomTransform;
					// 末端骨只跟这个 Unit 真正带的合成骨走：官方 2.0 转换器要求一条链在一个 Unit 里
					// 要么整条都在、要么一根都不在，给没带链的 Unit 单留末端骨会让整包转换失败。
					selectedTipNames.AddRange(TipNamesForSelectedExtras(selection.Extras.Select(e => e.Name), tipBoneByJiggleName));
				}
				else
				{
					var combinedExtras = new List<RetargetExtraBone>(selection.Extras);
					for (var sIdx = 0; sIdx < selection.Extras.Count; sIdx++)
					{
						var sel = selection.Extras[sIdx];
						if (tipBoneByJiggleName.TryGetValue(sel.Name, out var tipTemplate))
						{
							var remappedTip = tipTemplate with { ParentIndex = extraBaseCount + sIdx };
							combinedExtras.Add(remappedTip);
							selectedTipNames.Add(remappedTip.Name);
						}
					}
					unitTransformInfo = UnitTransformInfoAppender.Append(customAvatarTransform, combinedExtras)!;
					UnitTransformInfoAppender.AssertLocalAndWorldAgree(unitTransformInfo, extraBaseCount);
				}
			}
			if (fitBoneBudget && unitTransformInfo.Matrices.Count > 256)
				throw new InvalidDataException($"IAS {slotName} 部件重试后仍需 {unitTransformInfo.Matrices.Count} 骨，超过 256 骨上限。");

			var variants = withAccessory is null ? new[] { builtMesh } : new[] { builtMesh, withAccessory };

			foreach (var nativeId in matchingNatives)
			{
				var donorRead = await unitMeshReader.ReadAsync(
					archiveName,
					new AssetKey(PatchUnitMeshReader.UnitTypeId, nativeId),
					dependencyArchiveNames: null,
					allowGlobalDependencySearch: true,
					cancellationToken: cancellationToken).ConfigureAwait(false);

				var customization = donorRead.Model.CustomizationInfo;
				var author = new UnitAuthor();
				// 同一接缝可能跨多个 Unit。统一用半精度四槽，避免某个外壳
				// 沿用 10:10:10:2 权重并在编码时丢掉第四根骨的影响。
				var donor = IasNativeMesh.UseFourWeightStreams(donorRead.Model, onlyPacked: true);
				for (int variant = 0; variant < variants.Length; variant++)
				{
					var variantMesh = variants[variant];
					var weightedNames = CollectWeightedBoneHashes(variantMesh)
						.Select(h => nameByHash.TryGetValue(h, out var n) ? n : h.ToString(CultureInfo.InvariantCulture))
						.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
					var authored = author.Author(new UnitAuthorRequest(
						donor,
						donorRead.Payload.TocData,
						unitTransformInfo,
						variantMesh,
						customization,
						nativeId,
						materialIdsBySourceMaterial), null, preserveAbsentCustomization: true);

					if (!authored.IsValid || authored.TocData is null || authored.GpuData is null || authored.Model is null)
					{
						var message = $"Failed to author {domain} slot {slotName} (0x{nativeId:x16}): {string.Join("; ", authored.Diagnostics)}";
						if (authored.BoneIndexCapacityExceeded)
							throw new IasUnitRigBudgetException(message);
						throw new InvalidOperationException(message);
					}

					var fixedToc = FixSelfParentedTransformEntries(authored.TocData);
					var reReadModel = new UnitMeshReader().Read(fixedToc, authored.GpuData, options: UnitMeshReadOptions.StructureOnly);
					if (fitBoneBudget && reReadModel.TransformInfo.Matrices.Count > 256)
						throw new InvalidDataException($"IAS {slotName} 部件写入后仍需 {reReadModel.TransformInfo.Matrices.Count} 骨，超过 256 骨上限。");
					VerifyVisualMaterials(reReadModel, variantMesh, materialIdsBySourceMaterial, nativeId);
					var decId = nativeId.ToString(CultureInfo.InvariantCulture);
					var fileStem = variant == 0 ? decId : $"{decId}.accessory";
					var tocFile = Path.Combine(authoredDir, $"{fileStem}.toc");
					var gpuFile = Path.Combine(authoredDir, $"{fileStem}.gpu");
					await File.WriteAllBytesAsync(tocFile, fixedToc, cancellationToken).ConfigureAwait(false);
					await File.WriteAllBytesAsync(gpuFile, authored.GpuData, cancellationToken).ConfigureAwait(false);

					var snapshotNodes = BuildSnapshotNodes(reReadModel.TransformInfo, nameByHash);
					string? previewModelPath = null;
					if (withPreviewGeometry)
					{
						previewModelPath = Path.Combine(authoredDir, $"{fileStem}.preview.json");
						await File.WriteAllTextAsync(previewModelPath, JsonSerializer.Serialize(BuildPreviewModel(reReadModel)),
							cancellationToken).ConfigureAwait(false);
				}
				coveredNativeIds.Add(nativeId);
				authoredRecords.Add(new
				{
					partSlot = slotName,
					nativeUnitIdDecimal = decId,
					nativeUnitIdHex = nativeId.ToString("x16", CultureInfo.InvariantCulture),
					tocPath = tocFile,
					gpuPath = gpuFile,
					vertexCount = variantMesh.VertexCount,
					triangleCount = variantMesh.TriangleCount,
					accessory,
					accessoryEnabled = variant != 0,
					extraBones = selectedExtraNames.Concat(selectedTipNames).ToArray(),
					weightedBones = weightedNames,
					snapshotNodes,
					previewModelPath,
				});
				}
			}
		}

		// 把该装备剩余的原版 Unit 转成 IAS 单顶点占位 Unit。
		var cleanupCandidates = stockUnitIds.Intersect(ownedEquipmentUnits).Except(coveredNativeIds).OrderBy(x => x).ToArray();
		var pointRecords = new List<object>();
		foreach (var nativeId in cleanupCandidates)
		{
			var donorRead = await unitMeshReader.ReadAsync(
				archiveName,
				new AssetKey(PatchUnitMeshReader.UnitTypeId, nativeId),
				dependencyArchiveNames: null,
				allowGlobalDependencySearch: true,
				cancellationToken: cancellationToken).ConfigureAwait(false);

			var (ptToc, ptGpu) = BuildIasPointUnit(donorRead.Model, donorRead.Payload.TocData);
			var decId = nativeId.ToString(CultureInfo.InvariantCulture);
			var tocFile = Path.Combine(pointDir, $"{decId}.toc");
			var gpuFile = Path.Combine(pointDir, $"{decId}.gpu");
			await File.WriteAllBytesAsync(tocFile, ptToc, cancellationToken).ConfigureAwait(false);
			await File.WriteAllBytesAsync(gpuFile, ptGpu, cancellationToken).ConfigureAwait(false);

			pointRecords.Add(new
			{
				nativeUnitIdDecimal = decId,
				nativeUnitIdHex = nativeId.ToString("x16", CultureInfo.InvariantCulture),
				tocPath = tocFile,
				gpuPath = gpuFile,
			});
		}

		return new
		{
			archive = archiveName,
			stockUnitIdsDecimal = stockUnitIds.OrderBy(x => x).Select(x => x.ToString(CultureInfo.InvariantCulture)).ToArray(),
			authoredUnits = authoredRecords,
			pointUnits = pointRecords,
		};
	}

	private static (string Slot, ulong[] Units) ResolvePartUnits(BodyRegion region, string[] slots,
		string archiveName, IReadOnlySet<ulong> stockUnitIds, IReadOnlySet<ulong> ownedEquipmentUnits,
		IReadOnlyDictionary<string, HashSet<ulong>> partSlots)
	{
		foreach (var slot in slots)
		{
			if (!partSlots.TryGetValue(slot, out var units))
				continue;
			var matching = stockUnitIds.Intersect(units).Intersect(ownedEquipmentUnits).Order().ToArray();
			if (matching.Length != 0)
				return (slot, matching);
		}
		throw new InvalidDataException($"IAS 底子归档 {archiveName} 缺少可接收 {region} 几何的格子（{string.Join("、", slots)}）。");
	}

	private static void VerifyVisualMaterials(UnitMeshModel unit, RetargetedMesh source,
		IReadOnlyDictionary<int, ulong> materialIds, ulong unitId)
	{
		var bindings = unit.Materials.GroupBy(binding => binding.SectionId)
			.ToDictionary(group => group.Key, group => group.Select(binding => binding.MaterialId).Distinct().ToArray());
		foreach (var mesh in unit.Meshes.Where(mesh => mesh.LodIndex >= 0))
		{
			var sections = mesh.Sections.Where(section => section.NumIndices != 0).ToArray();
			if (sections.Length != source.Sections.Count)
				throw new InvalidDataException($"IAS Unit {unitId:x16} 的网格 {mesh.Index} 读回段数和源网格不符。");
			for (var i = 0; i < sections.Length; i++)
			{
				var index = source.Sections[i].SourceMaterialIndex;
				if (!materialIds.TryGetValue(index, out var expected) ||
					!bindings.TryGetValue(sections[i].MaterialSlotId, out var actual) || actual.Length != 1 || actual[0] != expected)
					throw new InvalidDataException($"IAS Unit {unitId:x16} 的网格 {mesh.Index} 第 {i} 段材质与源索引 {index} 不符。");
			}
		}
	}

	private static HashSet<uint> CollectWeightedBoneHashes(RetargetedMesh mesh)
	{
		var set = new HashSet<uint>();
		foreach (var v in mesh.Vertices)
		{
			foreach (var inf in v.Influences)
			{
				if (inf.Weight > 1e-4f)
					set.Add(inf.BoneHash);
			}
		}

		return set;
	}

	// 将回读的 Unit 表映射到 AQSDK 预览编译器读取的字段，无需 Blender。
	internal static object BuildPreviewModel(UnitMeshModel model) => new
	{
		TransformInfo = new
		{
			TransformMatrices = model.TransformInfo.Matrices.Select(matrix => new { v = matrix.Values }),
			TransformEntries = model.TransformInfo.Entries.Select(entry => new { ParentBone = entry.ParentIndex }),
		},
		MeshInfoArray = model.Meshes.Select(mesh => new
		{
			mesh.LodIndex, mesh.StreamIndex, mesh.Sections,
		}),
		StreamInfoArray = model.Streams.Select(stream => new
		{
			IndexBuffer_Type = stream.IndexBufferType,
			stream.VertexStride, stream.IndexBufferOffset, stream.VertexBufferOffset,
		}),
		BoneInfoArray = model.BoneInfos.Select(info => new
		{
			info.RealIndices,
			Remaps = info.Remaps.Select(remap => remap.FakeIndices),
			Bones = info.BoneMatrices.Select(matrix => new
			{
				v = Enumerable.Range(0, 16).Select(i => BinaryPrimitives.ReadSingleLittleEndian(matrix.AsSpan(i * sizeof(float)))),
			}),
		}),
	};

	private static List<object> BuildSnapshotNodes(UnitTransformInfo info, IReadOnlyDictionary<uint, string> nameByHash)
	{
		var nodes = new List<object>(info.NameHashes.Count);
		for (var i = 0; i < info.NameHashes.Count; i++)
		{
			var hash = info.NameHashes[i];
			var name = nameByHash.TryGetValue(hash, out var known) ? known : hash.ToString(CultureInfo.InvariantCulture);
			var v = info.Matrices[i].Values;
			var world3x4 = new[]
			{
				v[0], v[4], v[8], v[12],
				v[1], v[5], v[9], v[13],
				v[2], v[6], v[10], v[14],
			};
			var rawParent = (int)info.Entries[i].ParentIndex;
			var parent = i == 0 || info.Entries[i].Increment == 0 || rawParent == i ? -1 : rawParent;
			nodes.Add(new
			{
				name,
				name_hash = hash,
				parent,
				world = world3x4,
			});
		}

		return nodes;
	}

	private static object BuildAuthoringProject(
		UnitTransformInfo stockAvatar,
		UnitTransformInfo fullCustomTransform,
		IReadOnlyDictionary<uint, string> nameByHash)
	{
		static double[] ToMat34(Mat4 m) =>
		[
			m.M11, m.M12, m.M13, m.M14,
			m.M21, m.M22, m.M23, m.M24,
			m.M31, m.M32, m.M33, m.M34,
		];

		var stockCount = stockAvatar.NameHashes.Count;
		var stockWorld = new Mat4[stockCount];
		for (var i = 0; i < stockCount; i++)
			stockWorld[i] = Hd2RigReader.FromHd2RowVector(stockAvatar.Matrices[i].Values);

		var totalCount = fullCustomTransform.NameHashes.Count;
		var customWorld = new Mat4[totalCount];
		for (var i = 0; i < totalCount; i++)
			customWorld[i] = Hd2RigReader.FromHd2RowVector(fullCustomTransform.Matrices[i].Values);

		string NameOf(int idx)
		{
			var h = fullCustomTransform.NameHashes[idx];
			return nameByHash.TryGetValue(h, out var n) ? n : h.ToString(CultureInfo.InvariantCulture);
		}

		var sharedBones = new List<object>(totalCount);
		for (var i = 0; i < totalCount; i++)
		{
			var entry = fullCustomTransform.Entries[i];
			var hasParent = i > 0 && entry.Increment != 0 && entry.ParentIndex != i;
			var parentIdx = hasParent ? (int)entry.ParentIndex : -1;
			var parentName = parentIdx >= 0 ? NameOf(parentIdx) : null;

			var curLocal = parentIdx < 0 ? customWorld[i] : customWorld[parentIdx].Inverse() * customWorld[i];
			var stockLocal = i < stockCount
				? (parentIdx < 0 ? stockWorld[i] : stockWorld[parentIdx].Inverse() * stockWorld[i])
				: curLocal;

			sharedBones.Add(new
			{
				name = NameOf(i),
				parent = parentName,
				is_avatar_source = i < stockCount,
				rest_local = ToMat34(curLocal),
				avatar_source_rest_local = ToMat34(stockLocal),
			});
		}

		return new
		{
			schema = "HD2PhysBoneAuthoringProject1",
			shared_bones = sharedBones,
			chains = Array.Empty<object>(),
			colliders = Array.Empty<object>(),
		};
	}
	private static string MakeSafeTipName(string boneName)
	{
		const string suffix = "_HD2PB_Tip";
		var utf8 = System.Text.Encoding.UTF8.GetBytes(boneName);
		var maxStem = 63 - suffix.Length;
		var stem = utf8.Length <= maxStem
			? boneName
			: System.Text.Encoding.UTF8.GetString(utf8, 0, maxStem);
		return stem + suffix;
	}

	private static List<object> BuildJiggleExportRows(
		IReadOnlyList<SourceJiggleBoneFact> jiggleFacts,
		RetargetResult retarget,
		int fullTransformBaseCount,
		IReadOnlyDictionary<string, RetargetExtraBone> tipBoneByJiggleName,
		IReadOnlyList<SourceBone> pmxBones)
	{
		var factByName = jiggleFacts.ToDictionary(f => f.BoneName, f => f, StringComparer.Ordinal);
		var pmxByName = pmxBones.Where(bone => bone.PmxMotion is not null).ToDictionary(bone => bone.DisplayName,
			bone => bone.PmxMotion!, StringComparer.Ordinal);
		var rows = new List<object>(retarget.ExtraBones.Count);
		foreach (var extra in retarget.ExtraBones)
		{
			string parentName;
			if (extra.ParentIndex < fullTransformBaseCount)
			{
				parentName = "unknown";
				if (factByName.TryGetValue(extra.Name, out var f0)
					&& retarget.JiggleAnchors.TryGetValue(f0.ParentName, out var anchored))
				{
					parentName = anchored;
				}
			}
			else
			{
				parentName = retarget.ExtraBones[extra.ParentIndex - fullTransformBaseCount].Name;
			}

			var p = factByName.TryGetValue(extra.Name, out var fact) ? fact.Parameters : null;
			var rawStiff = p is null
				? 100f
				: Math.Max(Math.Max(p.YawStiffness, p.PitchStiffness), p.BaseStiffness > 0 ? p.BaseStiffness : 80f);
			var rawDamp = p is null
				? 4f
				: Math.Max(Math.Max(p.YawDamping, p.PitchDamping), p.BaseDamping > 0 ? p.BaseDamping : 3f);
			var angleLimRad = p is not null && p.HasAngleConstraint && p.AngleLimit > 0.01f
				? Math.Clamp((double)p.AngleLimit, 0.05, 1.40)
				: Math.PI / 6.0;

			rows.Add(new
			{
				bone = extra.Name,
				parentInExtra = extra.ParentIndex >= fullTransformBaseCount ? parentName : null,
				tipBone = tipBoneByJiggleName.GetValueOrDefault(extra.Name)?.Name,
				sourceStiffness = rawStiff,
				sourceDamping = rawDamp,
				sourceAngularDamping = p is { IsFlexible: true } ? Math.Max(p.YawDamping, p.PitchDamping) : (float?)null,
				angleLimitRad = Math.Round(angleLimRad, 5),
				pmxJoint = pmxByName.TryGetValue(extra.Name, out var motion) ? ExportPmxJoint(motion, extra.SourceAxes) : null,
				flags = fact?.FlagNames ?? [],
			});
		}

		return rows;
	}

	private static object ExportPmxJoint(PmxJointMotion motion, Mat3 axes)
	{
		// Bullet's PMX constraint frame uses XYZ Euler angles with Rz * Ry * Rx.
		var q = PmxPhysicsAuthoring.JointRotation(motion.Rotation);
		Vec3 Map(Vec3 axis)
		{
			var raw = q.Transform(axis);
			// The PMX reader exchanges up and depth. Rotation axes change sign under reflection.
			return axes.Transform(new(-raw.X, -raw.Z, -raw.Y)).Normalized();
		}
		static double[] Values(Vec3 v) => [v.X, v.Y, v.Z];
		return new
		{
			mode = motion.BodyMode,
			minimum = Values(motion.Minimum), maximum = Values(motion.Maximum),
			axes = new[] { Values(Map(new(1, 0, 0))), Values(Map(new(0, 1, 0))), Values(Map(new(0, 0, 1))) },
			angularSpring = Values(motion.Spring), angularDamping = motion.AngularDamping,
		};
	}
}
