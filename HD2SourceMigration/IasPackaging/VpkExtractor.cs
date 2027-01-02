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
	private static readonly JsonSerializerOptions JiggleJson = new(JsonSerializerDefaults.Web);
	internal sealed class MissingSlotException(string archive, string message) : InvalidOperationException(message)
	{
		public string Archive { get; } = archive;
	}
	// AQ SDK 的角色格子与求生模型分区对应。同一个胸部只写进一个有原版 Unit 的格子。
	private static readonly (BodyRegion Region, string[] Slots)[] RegionSlots =
	[
		(BodyRegion.Head, ["Head"]),
		(BodyRegion.Hips, ["Hips"]),
		(BodyRegion.LeftArm, ["LeftArm"]),
		(BodyRegion.RightArm, ["RightArm"]),
		(BodyRegion.Chest, ["Torso", "Torso_Armor"]),
		(BodyRegion.TorsoArmor, ["Torso_Armor"]),
		(BodyRegion.LeftLeg, ["LeftLeg"]),
		(BodyRegion.RightLeg, ["RightLeg"]),
	];

	public static async Task<IReadOnlyList<string>> RunAsync(IReadOnlyDictionary<string, string> opts,
		IReadOnlyList<string> materialVpks, bool withIasPhysics, string? textureEncodingDevice,
		PackagingTiming timing, CancellationToken cancellationToken, IasPmxPhysicsTrial pmxTrial = IasPmxPhysicsTrial.Automatic,
		IasBudgetPass budgetPass = IasBudgetPass.Original, IReadOnlyList<IasPmxAccessory>? pmxAccessories = null,
		IReadOnlySet<int>? includedVisibilityChoices = null, Dictionary<int, string>? availableChoices = null,
		bool autoFitEquipment = true, IReadOnlyList<IasPhysicsRegion>? physicsRegions = null,
		IasPartMenuChooser? partMenu = null, IProgress<string>? progress = null)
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
		progress?.Report(SourceAssetArchive.IsBlendPath(vpkPath) ? "正在读取 Blender 工程并准备模型。" : "正在读取源模型。");
		using var embedded = SourceAssetArchive.IsEmbeddedCharacterPath(vpkPath)
			? timing.Measure("打开来源包", () => SourceAssetArchive.OpenEmbeddedCharacter(vpkPath, opts.GetValueOrDefault("--model-stem"), iasVariants: true,
				cancellationToken: cancellationToken, progress: progress)) : null;
		var inputs = embedded is null
			? SourceRetargetPipeline.LoadSource(vpkPath, opts.GetValueOrDefault("--model-stem"), timing.Record)
			: SourceRetargetPipeline.LoadSource(embedded, vpkPath, opts.GetValueOrDefault("--model-stem"), timing.Record);

		var jiggleChains = withIasPhysics ? opts.GetValueOrDefault("--jiggle-chains") : null;
		// Avatar, VRM and GLB sources carry no physics this converter reads. They go through the same
		// identification and region generation as PMX, starting from an empty physics set.
		var inferred = withIasPhysics && jiggleChains is null && embedded is AvatarAssetArchive or GlbAssetArchive
			&& !inputs.Model.JiggleBones.Any();
		if (inferred)
			inputs = inputs with { Model = inputs.Model with
			{
				Bones = [.. inputs.Model.Bones.Select(bone => bone with
					{ IsPmxHumanoid = bone.Name?.StartsWith("ValveBiped.", StringComparison.Ordinal) == true })],
				PmxPhysics = new([], []),
			} };
		var authoredPmxPhysics = withIasPhysics && embedded is PmxAssetArchive || inferred;
		if (jiggleChains is not null)
			inputs = inputs with { Model = IasJiggleChains.Apply(inputs.Model, jiggleChains) };
		var panels = (embedded as AvatarAssetArchive)?.DoubleSidedPanels;
		var twoSided = opts.GetValueOrDefault("--two-sided-materials");
		if (twoSided is not null || panels is { Count: > 0 })
			inputs = inputs with { Geometry = IasTwoSidedMaterials.Apply(inputs.Geometry, inputs.Model.MaterialPaths, twoSided, panels) };
		if (opts.GetValueOrDefault("--mesh-switches") is { } meshSwitches)
		{
			var switched = IasMeshSwitches.Apply(inputs.Model, inputs.Geometry, meshSwitches);
			inputs = inputs with { Model = switched.Model, Geometry = switched.Geometry };
		}
		var sourceJiggle = withIasPhysics && (embedded is null || jiggleChains is not null) && inputs.Model.JiggleBones.Any();
		if (pmxTrial == IasPmxPhysicsTrial.Automatic && (!authoredPmxPhysics || inputs.Model.PmxPhysics is null))
			pmxTrial = IasPmxPhysicsTrial.Off;
		if (pmxTrial != IasPmxPhysicsTrial.Off && !authoredPmxPhysics)
			throw new ArgumentException("PMX 碰撞试验需要 PMX 来源。");
		var refined = new HashSet<int>();
		var slender = new HashSet<int>();
		if (sourceJiggle && budgetPass == IasBudgetPass.Original)
			inputs = SourceStrandRefinement.Apply(inputs, refined, cancellationToken, slender);
		var garments = new PmxGarmentRig.Report(0, 0, 0);
		if (pmxTrial == IasPmxPhysicsTrial.Automatic)
		{
			inputs = PmxClothStrips.Apply(inputs, cancellationToken);
			inputs = PmxGarmentRig.Apply(inputs, out garments, cancellationToken, physicsRegions);
			inputs = PmxClothLayers.Apply(inputs, out int layered, cancellationToken);
			if (layered > 0) timing.Record($"里层布料跟随外层：{layered} 列", TimeSpan.Zero);
			inputs = PmxGarmentRig.MeasureRoom(inputs);
			if (garments.Regions > 0) timing.Record($"按选区生成物理：{garments.Regions} 处", TimeSpan.Zero);
			if (garments.Chains + garments.Columns > 0)
				timing.Record($"补齐物理：骨链 {garments.Chains}，下摆 {garments.Columns} 列，身体碰撞 {garments.Colliders}", TimeSpan.Zero);
		}
		var sourceInputs = inputs;
		var skirtGeometry = embedded is PmxAssetArchive || inferred
			? PmxSkirtAnalysis.Analyze(sourceInputs.Model, sourceInputs.Geometry)
			: PmxSkirtAnalysis.Empty;
		inputs = PreparePmx(inputs);
		var customSolution = timing.Measure("几何重定向",
			() => CustomProportionRetarget.Solve(inputs, rig, stockAvatarTransform.NameHashes, authoredPmxPhysics, pmxTrial, sourceJiggle));
		var iasRetarget = customSolution.Retarget;
		var customAvatarTransform = BuildAvatar(customSolution);
		var extraBaseCount = customAvatarTransform.Matrices.Count;
		var bodygroups = new IasBodygroups();
		string? eyeMessage = null;
		string? wingMessage = null;
		var switches = VpkImportPlanner.FindComponentSwitches(materialVpks);
		// 导出身体与头盔的原版资源，供 AQSDK 查表。
		var stockBodyDir = Path.Combine(outDir, "stock_body");
		var stockHelmetDir = Path.Combine(outDir, "stock_helmet");
		progress?.Report("正在读取原版护甲和头盔。");
		var stockBodyManifest = await timing.MeasureAsync("读取原版身体归档",
			() => DumpStockArchiveAsync(resolver, tocScanner, bodyArchive, stockBodyDir, cancellationToken, inventoryOnly: true)).ConfigureAwait(false);
		var stockHelmetManifest = await timing.MeasureAsync("读取原版头盔归档",
			() => DumpStockArchiveAsync(resolver, tocScanner, helmetArchive, stockHelmetDir, cancellationToken, inventoryOnly: true)).ConfigureAwait(false);
		var regionGroups = timing.Measure("几何分区", () => Segment(inputs, iasRetarget));
		bool fitBoneBudget = budgetPass != IasBudgetPass.Original;
		int collapsedExtras = 0;
		string? skirtDiagnostic = null;
		if (fitBoneBudget)
		{
			var channels = budgetPass == IasBudgetPass.Runtime
				? ReadRuntimeChannels(opts.GetValueOrDefault("--avatar-source")) : null;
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
			var skirts = PmxSkirtBudget.Recognize(sourceInputs.Model, skirtGeometry);
			var fitted = Fit(inputs, customSolution, regionGroups);
			foreach (var skirt in skirts)
			{
				var originalMerges = skirt.CountWeightedMerges(inputs.Geometry, iasRetarget, fitted, extraBaseCount);
				for (int columns = skirt.SourceColumns - 1; originalMerges.Skirt > 0 && columns >= 2; columns--)
				{
					cancellationToken.ThrowIfCancellationRequested();
					var candidate = PreparePmx(skirt.Apply(sourceInputs, columns,
						authoredPmxPhysics && pmxTrial == IasPmxPhysicsTrial.Automatic));
					var solution = CustomProportionRetarget.Solve(candidate, rig, stockAvatarTransform.NameHashes, authoredPmxPhysics, pmxTrial);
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
				if (skirtDiagnostic is not null)
					break;
			}
			collapsedExtras = iasRetarget.ExtraBones.Count - fitted.ExtraBones.Count;
			iasRetarget = fitted;

			RetargetResult Fit(RetargetInputs candidate, CustomProportionSolution solution, IReadOnlyDictionary<BodyRegion, MeshGroup> groups)
			{
				var avatar = BuildAvatar(solution);
				var full = channels is null ? null : UnitTransformInfoAppender.Append(avatar, solution.Retarget.ExtraBones);
				var parts = RegionSlots.Where(slot => groups.ContainsKey(slot.Region)).Select(slot =>
				{
					var group = groups[slot.Region];
					int? fixedBones = null;
					if (full is not null && channels is not null)
					{
						// Count public animation channels plus directly weighted native helpers.
						// Extra chains and their terminal nodes are accounted for by Fit.
						var mesh = RetargetedMeshBuilder.Build(group, candidate.Geometry, solution.Retarget, full);
						var weighted = CollectWeightedBoneHashes(mesh);
						fixedBones = channels.Union(avatar.NameHashes.Where(weighted.Contains)).Count();
					}
					return new IasBoneBudgetPart(group.VertexIndices, slot.Region == BodyRegion.Head,
						donorCounts[slot.Region], fixedBones);
				}).ToArray();
				int sharedNativeCount = withIasPhysics && solution.Retarget.ExtraBones.Count > 0
					? CountSharedNativeBones(opts.GetValueOrDefault("--avatar-source"), avatar, solution, candidate.Geometry, groups)
					: extraBaseCount;
				return IasSourceBoneBudget.Fit(solution.Retarget, candidate.Geometry, parts, extraBaseCount, withIasPhysics,
					cancellationToken, sharedNativeCount, preservePhysicsBranches: authoredPmxPhysics && skirts.Count == 0);
			}
		}

		RetargetInputs PreparePmx(RetargetInputs candidate) => authoredPmxPhysics
			? candidate with { Model = PmxPhysicsAuthoring.Prepare(candidate.Model, pmxTrial == IasPmxPhysicsTrial.Strips) }
			: candidate;

		Dictionary<BodyRegion, MeshGroup> Segment(RetargetInputs candidate, RetargetResult retarget)
		{
			var regions = new BodyRegionResolver(rig);
			var vertices = SourceSegmentation.ResolveVertexRegions(candidate.Geometry, regions, retarget.Resolved);
			if (embedded is PmxAssetArchive)
			{
				PmxShoulderSegmentation.Refine(candidate.Geometry, regions, retarget.Resolved, vertices);
				PmxAccessoryRegions.Refine(candidate.Geometry, candidate.Model.VisibilityOptions, vertices);
			}
			var split = SourceSegmentation.Split(candidate.Model, candidate.Geometry, vertices).Groups;
			var bound = bodygroups.Bind(candidate.Model.BodyParts, split);
			if (opts.ContainsKey("--ias-eye-slot"))
			{
				eyeMessage = "独立眼饰：没有独立可用的胸甲 Unit，保留原分区。";
				if (HasSpareArmor(stockBodyManifest.UnitIds, bodyTarget.OwnedUnits, partSlots))
				{
					var avatar = UnitTransformInfoAppender.Append(customAvatarTransform, retarget.ExtraBones)!;
					var head = Hd2NameHash.Of("head");
					bound = bodygroups.SplitEyewear(bound, group =>
						CollectWeightedBoneHashes(RetargetedMeshBuilder.Build(group, candidate.Geometry, retarget, avatar))
							.SetEquals([head]), out eyeMessage);
				}
			}
			if (opts.ContainsKey("--ias-wing-slot"))
			{
				wingMessage = "独立光翼：没有独立可用的右臂 Unit，保留原分区。";
				if (HasExclusiveSlot("RightArm", stockBodyManifest.UnitIds, bodyTarget.OwnedUnits, partSlots))
				{
					var switched = candidate.Model.VisibilityOptions.Concat(
						IasMaterialVisibility.FromSwitches(candidate.Model.MaterialPaths, switches))
						.SelectMany(option => option.Materials).ToHashSet();
					var avatar = UnitTransformInfoAppender.Append(customAvatarTransform, retarget.ExtraBones)!;
					// A wing may share its source model with a halo on a secondary chain.
					// Keep all weights, but require every chain to originate on the head.
					var compatible = new HashSet<uint> { Hd2NameHash.Of("head") };
					foreach (var extra in retarget.ExtraBones)
						if (compatible.Contains(avatar.NameHashes[extra.ParentIndex]))
							compatible.Add(extra.NameHash);
					bound = bodygroups.SplitWings(bound, group =>
					{
						var hashes = CollectWeightedBoneHashes(RetargetedMeshBuilder.Build(group, candidate.Geometry, retarget, avatar));
						return hashes.Count != 0 && hashes.IsSubsetOf(compatible);
					}, group => group.TriangleIndices.Any(i => switched.Contains(candidate.Geometry.Triangles[i].MaterialIndex)),
						out wingMessage);
				}
			}
			return BuildMergedRegionGroups(bound);
		}

		UnitTransformInfo BuildAvatar(CustomProportionSolution solution)
		{
			// Apply BatchTool's grip coordinate solve before checking bind matrices.
			var world = new Dictionary<int, Mat4>(solution.CustomWorldByIndex);
			SolveGripBones(rig, world);
			var transform = BuildCustomTransformInfo(stockAvatarTransform, world);
			UnitTransformInfoAppender.AssertLocalAndWorldAgree(transform, fromIndex: 0, tolerance: 1e-3f);
			return transform;
		}

		if (panels is { Count: > 0 })
			iasRetarget = IasHemClearance.Apply(inputs.Geometry, iasRetarget, rig, panels, inferred, cancellationToken);

		// Preserve the original bind pose, vertex partitions and rig budget.
		// Only the final skin channels may change for a second fixed end.
		var pinnedVertices = 0;
		var seamVertices = 0;
		if (authoredPmxPhysics && pmxTrial == IasPmxPhysicsTrial.Automatic)
		{
			inputs = PmxPinnedEnds.Apply(inputs, cancellationToken, out pinnedVertices, iasRetarget);
			inputs = PmxAttachmentSeams.Apply(inputs, cancellationToken, out seamVertices, iasRetarget);
		}
		var allExtrasWithTips = new List<RetargetExtraBone>(iasRetarget.ExtraBones);
		var tipBySourceIndex = new Dictionary<int, RetargetExtraBone>();
		var tipNames = new IasBoneNames(customAvatarTransform.NameHashes.Concat(iasRetarget.ExtraBones.Select(extra => extra.NameHash)));
		var tipOwners = authoredPmxPhysics || fitBoneBudget
			? ChainTipOwners(regionGroups, inputs.Geometry, iasRetarget, extraBaseCount, inputs.Model.Bones) : null;
		for (var eIdx = 0; withIasPhysics && eIdx < iasRetarget.ExtraBones.Count; eIdx++)
		{
			var eb = iasRetarget.ExtraBones[eIdx];
			if (tipOwners is not null && !tipOwners.Contains(eb.SourceIndex))
				continue;
			var (tipName, tipHash) = tipNames.Tip(eb);
			var tipWorld = customSolution.JiggleTipWorldBySourceIndex[eb.SourceIndex];
			// Source 控制杆可能远长于实际骨段。非头部还要求有连续且尺度相近的两段证据。
			if (sourceJiggle && eb.ParentIndex >= extraBaseCount &&
				(uint)eb.AnchorIndex < extraBaseCount)
			{
				var previous = iasRetarget.ExtraBones[eb.ParentIndex - extraBaseCount];
				var spacing = (eb.WorldOrigin - previous.WorldOrigin).Length;
				var rod = tipWorld - eb.WorldOrigin;
				var headChain = customAvatarTransform.NameHashes[eb.AnchorIndex] == Hd2NameHash.Of("head");
				var prior = previous.ParentIndex >= extraBaseCount
					? (previous.WorldOrigin - iasRetarget.ExtraBones[previous.ParentIndex - extraBaseCount].WorldOrigin).Length : 0;
				var flexible = inputs.Model.Bones[eb.SourceIndex].Jiggle is { IsFlexible: true, IsRigid: false, HasBaseSpring: false };
				if (spacing > .01 && (headChain ? rod.Length > 1.5 * spacing :
					flexible && prior >= spacing * .5 && prior <= spacing * 2 && rod.Length > 3 * Math.Max(spacing, prior)))
					tipWorld = eb.WorldOrigin + rod.Normalized() * spacing;
			}
			var tipBone = new RetargetExtraBone(
				Name: tipName,
				NameHash: tipHash,
				ParentIndex: extraBaseCount + eIdx,
				WorldOrigin: tipWorld,
				AnchorIndex: eb.AnchorIndex);
			allExtrasWithTips.Add(tipBone);
			tipBySourceIndex[eb.SourceIndex] = tipBone;
		}

		// 登记摆动骨和末端骨的名称，供导出快照时查找。
		foreach (var extra in allExtrasWithTips)
		{
			nameByHash[extra.NameHash] = extra.Name;
		}

		var warnings = new List<string>();
		if (garments.Authored > 0)
			timing.Record($"作者动态骨：{garments.Authored} 条链", TimeSpan.Zero);
		if (garments.Missed.Count > 0)
			warnings.Add($"有 {garments.Missed.Count}{IasPhysicsRegion.MissedNote}");
		if (garments.Chains > 0)
			warnings.Add($"原模型有 {garments.Chains} 条头发或布料没有物理，已自动补上。");
		if (garments.Columns > 0)
			warnings.Add($"原模型的裙摆或下摆焊在身体上，已自动补了 {garments.Columns} 列骨骼让它摆动。");
		if (garments.Unsure)
			warnings.Add("有一块垂下来的布料认不准，没有补物理，它可能不会摆动。");
		if (pinnedVertices > 0)
			warnings.Add($"PMX 双端固定附件有 {pinnedVertices} 个顶点平滑了末端和固定骨的混合权重。IAS 弹簧链近似保留第二个固定端。");
		if (seamVertices > 0)
			warnings.Add($"PMX 独立骨链共用的接缝有 {seamVertices} 个顶点增强了原有固定端权重。");
		if (eyeMessage is not null) warnings.Add(eyeMessage);
		if (wingMessage is not null) warnings.Add(wingMessage);
		if (withIasPhysics)
		{
			var jiggleFacts = SourceModelInspector.JiggleFacts(inputs.Model);
			if (embedded is null)
			{
				warnings.AddRange(inputs.Model.Diagnostics.Where(d => d.Code.StartsWith("Jiggle", StringComparison.Ordinal))
					.Select(d => d.Message));
				var lostBones = jiggleFacts.Select(f => f.BoneIndex).Except(iasRetarget.ExtraBones.Select(b => b.SourceIndex)).ToArray();
				if (lostBones.Length > 0)
					warnings.Add($"Source 物理：以下源骨因挂点或骨数限制未独立导出：{string.Join("、", lostBones)}。");
			}
			// 导出 IAS .hd2phys 编译所需的摆动骨事实。
			var neighbours = pmxTrial == IasPmxPhysicsTrial.Automatic && skirtGeometry.Layers.Count > 0
				? skirtGeometry.Neighbours(inputs.Model.PmxPhysics,
					iasRetarget.ExtraBones.GroupBy(e => e.SourceIndex).Where(g => g.Count() == 1)
						.ToDictionary(g => g.Key, g => g.Single().Name)) : [];
			var exportedJiggleRows = BuildJiggleExportRows(jiggleFacts, iasRetarget, fullTransformBaseCount: extraBaseCount,
				tipBySourceIndex, authoredPmxPhysics ? inputs.Model.Bones : [], skirtGeometry.BoneIndices, neighbours,
				sourceJiggle ? inputs.Model.Bones : [], warnings, customAvatarTransform.NameHashes, refined, slender);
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
		if (skirtDiagnostic is not null)
			warnings.Add(skirtDiagnostic);
		if (fitBoneBudget && collapsedExtras > 0)
			warnings.Add($"模型超出 IAS 的 256 骨上限，已减少 {collapsedExtras} 根附属骨，保留主骨架和网格，合并权重后重试。");
		else if (fitBoneBudget && skirtDiagnostic is null)
			warnings.Add("模型超出 IAS 的 256 骨上限，使用必要的物理链末端节点重新打包。");
		warnings.AddRange(inputs.Model.Diagnostics.Where(diagnostic => diagnostic.Code is "KKBP_BLINK_MISSING" or "PMX_TEXTURE_MISSING" or "GLB_FINGERS_UNRESOLVED")
			.Select(diagnostic => diagnostic.Code == "GLB_FINGERS_UNRESOLVED"
				? $"[{diagnostic.Code}] {diagnostic.Message}" : diagnostic.Message));
		var switchPaths = switches.Select(item => item.VpkPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var materialLayers = materialVpks.Where(path => !switchPaths.Contains(Path.GetFullPath(path))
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

		// 所有候选款式共用材质表，EyeUv 只改变顶点 UV。
		var requiredMaterialIndices = RegionSlots.Where(slot => regionGroups.ContainsKey(slot.Region))
			.SelectMany(slot => regionGroups[slot.Region].TriangleIndices)
			.Select(index => inputs.Geometry.Triangles[index].MaterialIndex)
			.Concat(Enumerable.Range(inputs.Model.MaterialPaths.Count, accessoryMaterials.Count))
			.Distinct().Order().ToArray();

		var matOutDir = Path.Combine(outDir, "materials_patch");
		Directory.CreateDirectory(matOutDir);
		var assembler = new VpkPatchAssembler(resolver);
		progress?.Report("正在转换材质与贴图。");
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
		timing.Record($"BC7 编码（{bc7Count} 次，复用 {encoder.CacheHits} 次，并发累计）", TimeSpan.FromTicks(bc7Ticks));
		if (!matPkgResult.IsValid)
			throw new InvalidOperationException($"材质包生成失败：{string.Join("；", matPkgResult.Diagnostics)}");

		var materialIdsBySourceMaterial = matPkgResult.Materials
			.Where(material => material.SourceMaterialIndex >= 0 && material.Emitted && material.MaterialId != 0)
			.ToDictionary(material => material.SourceMaterialIndex, material => material.MaterialId);
		var missing = requiredMaterialIndices.Where(index => !materialIdsBySourceMaterial.ContainsKey(index)).ToArray();
		if (missing.Length != 0)
			throw new InvalidDataException($"IAS 网格缺少随包材质：{string.Join("、", missing.Select(index =>
				(uint)index < materialPaths.Length ? materialPaths[index] : $"#{index}"))}。");

		if (iasRetarget.BlinkDeltas.Count > 0)
		{
			var programs = matPkgResult.MaterialPackPath is { } patch
				? IasMaterialResolver.MaterialsWithPrograms(patch) : new HashSet<ulong>();
			var deltas = iasRetarget.BlinkDeltas;
			// Decide before UnitAuthor selects the morph stream. An incomplete
			// blink would move the eyelids independently of the other eye layers.
			if (inputs.Geometry.Triangles.Any(t =>
				materialIdsBySourceMaterial.TryGetValue(t.MaterialIndex, out var id) && !programs.Contains(id)
				&& (deltas.ContainsKey(t.A) || deltas.ContainsKey(t.B) || deltas.ContainsKey(t.C))))
			{
				iasRetarget = iasRetarget with { BlinkDeltas = new Dictionary<int, Vec3>() };
				warnings.Add("眨眼涉及的材质没有独立顶点程序，已保留原材质和默认表情，未启用 IAS 原生眨眼。");
			}
		}

		// 沿用 VpkPatchAssembler 的眼睛 UV 重投影口径。
		var (geometry, _) = timing.Measure("眼睛 UV 投影",
			() => EyeUv.Reproject(inputs.Geometry, inputs.Model.MaterialPaths, matConverter.ResolveEyeColorSource, null));

		var fullCustomTransform = UnitTransformInfoAppender.Append(customAvatarTransform, allExtrasWithTips)!;
		UnitTransformInfoAppender.AssertLocalAndWorldAgree(fullCustomTransform, extraBaseCount);

		// V 方向：自包含来源（GLB/PMX/FBX/VRM 等）的 UV 与引擎贴图行序相反，写几何时翻 UV（不翻图片）。
		// 与普通 Mod 路径一致：flipVForUnit = IsEmbeddedCharacterPath。
		var flipV = FlipsV(vpkPath);

		// 部位菜单只用于自带开关的角色模型；放在贴图转换之后，预览可以直接用转好的贴图。
		IReadOnlyList<IasPartPreset>? presets = null;
		IReadOnlySet<int> wholeLooks = new HashSet<int>();
		if (partMenu is not null && embedded is not null)
		{
			var request = await PartMenuRequest(new IasMaterialVisibility(inputs.Model.VisibilityOptions.ToArray())).ConfigureAwait(false);
			if (request.Outfits.Count > 0 || request.Parts.Any(part => part.Items.Count > 0))
				presets = await partMenu(request with { LoadPreview = LoadPartPreview }, cancellationToken).ConfigureAwait(false);
		}

		async Task<IasPartMenuRequest> PartMenuRequest(IasMaterialVisibility visibility)
		{
			var parts = new List<IasPart>();
			int extra = 0;
			var hidden = visibility.DefaultHidden;
			var outfits = visibility.Choices(exclusiveOnly: true).ToArray();
			// 改动两个以上部位的互斥选项算整套外观。
			var looks = outfits.Where(outfit => outfit.Exclusive && regionGroups.Values.Count(group => group.TriangleIndices
				.Select(index => inputs.Geometry.Triangles[index].MaterialIndex)
				.Any(material => hidden.Contains(material) != outfit.Hidden.Contains(material))) > 1).ToArray();
			wholeLooks = looks.Select(look => look.Id).ToHashSet();
			foreach (var (region, slots) in RegionSlots)
			{
				if (!regionGroups.TryGetValue(region, out var group))
					continue;
				bool isHead = region == BodyRegion.Head;
				var materials = group.TriangleIndices.Select(index => inputs.Geometry.Triangles[index].MaterialIndex).ToHashSet();
				// 成品沿用原版部件的全部细节层级，每层的每个材质段各占一条预览记录。
				int copies = 0;
				if (!isHead)
					foreach (var unit in ResolvePartUnits(region, slots, bodyArchive, stockBodyManifest.UnitIds,
						bodyTarget.OwnedUnits, partSlots).Units)
					{
						var donor = await unitMeshReader.ReadAsync(bodyArchive, new AssetKey(PatchUnitMeshReader.UnitTypeId, unit),
							dependencyArchiveNames: null, allowGlobalDependencySearch: true,
							cancellationToken: cancellationToken).ConfigureAwait(false);
						copies += donor.Model.Meshes.Count(mesh => mesh.LodIndex >= 0);
					}
				var items = visibility.PartItems(materials);
				var exclusiveHidden = hidden.Where(material => materials.Contains(material)
					&& !items.Any(item => item.Materials.Contains(material))).ToArray();
				// 不足 8 个三角面的材质段不进预览记录。
				var counted = group.TriangleIndices.GroupBy(index => inputs.Geometry.Triangles[index].MaterialIndex)
					.Where(material => material.Count() >= 8).Select(material => material.Key).Order().ToArray();
				parts.Add(new(region.ToString(), IasMaterialVisibility.Label(region), copies, counted, exclusiveHidden, items)
				{
					OutfitHidden = looks.ToDictionary(look => look.Id, look => look.Hidden.Where(material => materials.Contains(material)
						&& !items.Any(item => item.Materials.Contains(material))).ToArray())
				});
				extra += outfits.Where(outfit => !wholeLooks.Contains(outfit.Id)).Where(outfit => materials.Any(m => hidden.Contains(m) != outfit.Hidden.Contains(m)))
					.Sum(outfit => copies * counted.Count(m => !outfit.Hidden.Contains(m)));
			}
			return new(parts, extra + parts.Sum(part => part.Records(part.DefaultWorn)), 1024)
			{
				Outfits = looks.Length == 0 ? [] : looks.Select(look => new IasOutfit(look.Id, look.Name))
					.Prepend(new IasOutfit(null, visibility.BaseLookName(looks[0].Id))).ToArray()
			};
		}

		async Task<IasPartPreview?> LoadPartPreview(CancellationToken token)
		{
			try
			{
				var parts = RegionSlots.Where(slot => regionGroups.ContainsKey(slot.Region))
					.Select(slot => (slot.Region.ToString(), UvTileNormalizer.Apply(RetargetedMeshBuilder.Build(
						regionGroups[slot.Region], geometry, iasRetarget, fullCustomTransform, flipVForUnit: flipV)).Mesh))
					.ToArray();
				return await IasPartPreview.Build(parts, materialIdsBySourceMaterial)
					.WithTexturesAsync(matOutDir, resolver, token).ConfigureAwait(false);
			}
			catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
			{
				warnings.Add($"部位菜单预览读取失败：{error.Message}");
				return null;
			}
		}


		var authoredUnitsDir = Path.Combine(outDir, "units_authored");
		var pointUnitsDir = Path.Combine(outDir, "units_point");
		Directory.CreateDirectory(authoredUnitsDir);
		Directory.CreateDirectory(pointUnitsDir);
		var completeExtraFamilies = fitBoneBudget && withIasPhysics
			? IasSourceBoneBudget.CompleteFamilies(iasRetarget.ExtraBones, extraBaseCount) : null;
		bool completePmxChains = authoredPmxPhysics && !fitBoneBudget;

		var toggles = inputs.Model.VisibilityOptions.Concat(
			IasMaterialVisibility.FromSwitches(inputs.Model.MaterialPaths, switches)).ToArray();
		var materialVisibility = new IasMaterialVisibility(toggles) { WholeLooks = wholeLooks };
		progress?.Report("正在写入身体和头盔模型。");
		var unitsStart = System.Diagnostics.Stopwatch.GetTimestamp();
		var bodyUnitsMeta = await BuildDomainUnitsAsync(
			domain: "BODY",
			bodygroups: bodygroups,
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
			tipBySourceIndex: tipBySourceIndex,
			completeExtraFamilies: completeExtraFamilies,
			completePmxChains: completePmxChains,
			clothSeams: inputs.Model.PmxPhysics?.ClothSeams ?? [],
			sourceJiggle: sourceJiggle,
			fitBoneBudget: fitBoneBudget,
			materialVisibility: materialVisibility,
			includedVisibilityChoices: includedVisibilityChoices,
			availableChoices: availableChoices,
			partPresets: presets,
			autoFitEquipment: autoFitEquipment,
			accessories: accessories,
			materialIdsBySourceMaterial: materialIdsBySourceMaterial,
			unitMeshReader: unitMeshReader,
			nameByHash: nameByHash,
			authoredDir: authoredUnitsDir,
			pointDir: pointUnitsDir,
			withPreviewGeometry: withIasPhysics && tipBySourceIndex.Count > 0,
			flipV: flipV,
			cancellationToken: cancellationToken).ConfigureAwait(false);

		var helmetUnitsMeta = await BuildDomainUnitsAsync(
			domain: "HELMET",
			bodygroups: bodygroups,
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
			tipBySourceIndex: tipBySourceIndex,
			completeExtraFamilies: completeExtraFamilies,
			completePmxChains: completePmxChains,
			clothSeams: inputs.Model.PmxPhysics?.ClothSeams ?? [],
			sourceJiggle: sourceJiggle,
			fitBoneBudget: fitBoneBudget,
			materialVisibility: materialVisibility,
			includedVisibilityChoices: includedVisibilityChoices,
			availableChoices: availableChoices,
			partPresets: presets,
			autoFitEquipment: false,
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
		if (includedVisibilityChoices is not null && availableChoices is not null &&
			!includedVisibilityChoices.Except(wholeLooks).All(availableChoices.ContainsKey))
			throw new InvalidDataException("部分已选 F4 差分不再存在，请重新选择来源和差分。");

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
		IEnumerable<RetargetExtraBone> selectedExtras,
		IReadOnlyDictionary<int, RetargetExtraBone> tipBySourceIndex) =>
		selectedExtras.Select(extra => extra.SourceIndex).Distinct()
			.Where(tipBySourceIndex.ContainsKey)
			.Select(index => tipBySourceIndex[index].Name)
			.ToArray();

	/// <summary>写 Unit 几何时是否翻 V：与普通 Mod 路径同一规则（自包含来源翻，.vpk/.gma 不翻）。</summary>
	internal static bool FlipsV(string sourcePath) => SourceAssetArchive.IsEmbeddedCharacterPath(sourcePath);

	internal static void SolveGripBones(Hd2Rig stockRig, Dictionary<int, Mat4> customWorld)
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

	internal static UnitTransformInfo BuildCustomTransformInfo(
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

	private static HashSet<uint>? ReadRuntimeChannels(string? path)
	{
		if (path is null || !File.Exists(path)) return null;
		using var document = JsonDocument.Parse(File.ReadAllBytes(path));
		var names = document.RootElement.GetProperty("source_bones").EnumerateArray()
			.Select(row => Hd2NameHash.Of(row.GetProperty("name").GetString()!)).ToArray();
		var channels = names.ToHashSet();
		return channels.Count is > 0 and <= IasRigLimits.RuntimeBones && channels.Count == names.Length ? channels : null;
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

	private static HashSet<int> ChainTipOwners(IReadOnlyDictionary<BodyRegion, MeshGroup> groups,
		SourceGeometry geometry, RetargetResult retarget, int extraBaseCount, IReadOnlyList<SourceBone> bones)
	{
		// An interior bone already has an endpoint. Adding a second invisible endpoint
		// to every physical bone consumes the IAS rig budget on long skirts.
		var result = new HashSet<int>();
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
			// A cloth strip starts its own chain, so the ornament it hangs from still needs an endpoint.
			bool Cloth(int i) => i >= extraBaseCount
				&& bones[retarget.ExtraBones[i - extraBaseCount].SourceIndex].PmxMotion?.ClothTip is not null;
			var interior = active.Where(i => Cloth(i) == Cloth(retarget.ExtraBones[i - extraBaseCount].ParentIndex))
				.Select(i => retarget.ExtraBones[i - extraBaseCount].ParentIndex).ToHashSet();
			result.UnionWith(active.Where(i => !interior.Contains(i))
				.Select(i => retarget.ExtraBones[i - extraBaseCount].SourceIndex));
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
		IReadOnlyDictionary<int, RetargetExtraBone> tipBySourceIndex,
		IReadOnlyDictionary<uint, uint[]>? completeExtraFamilies,
		bool completePmxChains,
		IReadOnlyList<(int A, int B)> clothSeams,
		bool sourceJiggle,
		bool fitBoneBudget,
		IasMaterialVisibility materialVisibility,
		IasBodygroups bodygroups,
		IReadOnlySet<int>? includedVisibilityChoices,
		Dictionary<int, string>? availableChoices,
		IReadOnlyList<IasPartPreset>? partPresets,
		bool autoFitEquipment,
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
		int previewStockNodes = 0;
		bool isHelmet = domain == "HELMET";
		var defaultHidden = materialVisibility.DefaultHidden;
		var domainChoices = new HashSet<int>();
		// Read the same output weights that are recorded for AQSDK, after retargeting.
		var preparedMeshes = completePmxChains
			? RegionSlots.Where(slot => (slot.Region == BodyRegion.Head) == isHelmet && regionGroups.ContainsKey(slot.Region))
				.ToDictionary(slot => slot.Region, slot => BuildPartMesh(regionGroups[slot.Region]))
			: null;
		var weightsByRegion = preparedMeshes?.ToDictionary(part => part.Key, part => CollectWeightedBoneHashes(part.Value));
		var domainExtras = weightsByRegion is null ? [] : ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount,
			weightsByRegion.Values.SelectMany(weights => weights).ToHashSet()).Extras;
		var domainTrees = IasSourceBoneBudget.CompleteFamilies(domainExtras, extraBaseCount);
		var domainHashes = domainExtras.ToDictionary(extra => extra.SourceIndex, extra => extra.NameHash);
		var joinedCloth = clothSeams.Where(seam => domainHashes.ContainsKey(seam.A) && domainHashes.ContainsKey(seam.B))
			.SelectMany(seam => new[] { (From: domainHashes[seam.A], To: domainHashes[seam.B]), (From: domainHashes[seam.B], To: domainHashes[seam.A]) })
			.ToLookup(seam => seam.From, seam => seam.To);
		// IAS moves panels that are joined at the side together, so a unit needs all of them or none.
		HashSet<uint> ActiveTrees(IEnumerable<RetargetExtraBone> extras)
		{
			var trees = new HashSet<uint>();
			var pending = new Queue<uint>(extras.Select(extra => extra.NameHash));
			while (pending.TryDequeue(out uint hash))
				foreach (uint bone in domainTrees.GetValueOrDefault(hash) ?? [hash])
					if (trees.Add(bone))
						foreach (uint other in joinedCloth[bone]) pending.Enqueue(other);
			return trees;
		}
		var activeChains = weightsByRegion is null ? null : IasSourceBoneBudget.ActiveChains(
			iasRetarget.ExtraBones, extraBaseCount, weightsByRegion.Values.SelectMany(weights => weights).ToHashSet());

		foreach (var (region, slots) in RegionSlots)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if ((region == BodyRegion.Head) != isHelmet)
				continue;
			if (!regionGroups.TryGetValue(region, out var meshGroup))
				continue;
			var (slotName, matchingNatives) = ResolvePartUnits(region, slots, archiveName, stockUnitIds, ownedEquipmentUnits, partSlots);

			var builtMesh = preparedMeshes is null ? BuildPartMesh(meshGroup) : preparedMeshes[region];
			string? accessory = accessories.Name(region);
			var looks = bodygroups.Plan(region).ToArray();
			var defaultGroup = looks.Length == 0 ? meshGroup : bodygroups.SelectMesh(meshGroup, looks[0], geometry);
			var baseline = looks.Length == 0 ? builtMesh : BuildPartMesh(defaultGroup);
			var regionMaterials = baseline.Sections.Select(section => section.SourceMaterialIndex).ToHashSet();
			var regionHidden = materialVisibility.DefaultHiddenFor(region, regionMaterials, partPresets);
			var defaultMesh = IasMaterialVisibility.Apply(baseline, regionHidden);
			var withAccessory = accessories.WithAccessory(region, defaultMesh, customAvatarTransform, iasRetarget.Metrics.Scale);

			(UnitTransformInfo Transform, string[] ExtraBones) unitRig = (customAvatarTransform, []);
			(UnitTransformInfo Transform, string[] ExtraBones)? completedRig = null;
			if (iasRetarget.ExtraBones.Count > 0)
			{
				var selection = ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount, builtMesh);
				bool wholeRig = !fitBoneBudget && fullCustomTransform.Matrices.Count <= IasSourceBoneBudget.SlotLimit;
				if (completeExtraFamilies is null && (sourceJiggle || completePmxChains && wholeRig))
				{
					// 跨部件的摆动链要整条带上，否则缺链节的部件会让整条链被丢弃。
					var bones = iasRetarget.ExtraBones;
					int Root(int at)
					{
						while (bones[at].ParentIndex >= extraBaseCount) at = bones[at].ParentIndex - extraBaseCount;
						return at;
					}
					var roots = selection.Extras.Select(extra => Root(Enumerable.Range(0, bones.Count)
						.First(i => bones[i].NameHash == extra.NameHash))).ToHashSet();
					selection = ExtraBoneSubset.Select(bones, extraBaseCount,
						Enumerable.Range(0, bones.Count).Where(i => roots.Contains(Root(i))).Select(i => bones[i].NameHash).ToArray());
				}
				if (completeExtraFamilies is not null)
				{
					var required = selection.Extras.SelectMany(extra => completeExtraFamilies[extra.NameHash]).Distinct().ToArray();
					selection = ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount, required);
				}
				if (wholeRig)
				{
					// 在 IAS 256 节点限制内时，每个 Unit 都保留完整的共享链。
					// 末端骨只跟这个 Unit 真正带的合成骨走：官方 2.0 转换器要求一条链在一个 Unit 里
					// 要么整条都在、要么一根都不在，给没带链的 Unit 单留末端骨会让整包转换失败。
					var selectedNames = selection.Extras.Select(e => e.Name).ToArray();
					unitRig = (fullCustomTransform, [.. selectedNames, .. TipNamesForSelectedExtras(selection.Extras, tipBySourceIndex)]);
				}
				else
				{
					unitRig = BuildSubset(selection);
					if (activeChains is not null && weightsByRegion is not null)
					{
						var used = ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount, weightsByRegion[region]);
						var required = selection.Extras.Select(extra => extra.NameHash).ToHashSet();
						foreach (var extra in used.Extras)
							if (activeChains.TryGetValue(extra.NameHash, out var chain))
								required.UnionWith(chain);
						// The packer chooses where a forked chain continues, so prefer the whole
						// active tree and fall back to the predicted chain when it does not fit.
						foreach (var wanted in new[] { ActiveTrees(selection.Extras), required })
						{
							if (wanted.Count <= selection.Extras.Count) continue;
							var complete = ExtraBoneSubset.Select(iasRetarget.ExtraBones, extraBaseCount, wanted);
							int slotsUsed = extraBaseCount + complete.Extras.Count +
								complete.Extras.Count(extra => tipBySourceIndex.ContainsKey(extra.SourceIndex));
							if (slotsUsed > IasSourceBoneBudget.SlotLimit) continue;
							completedRig = BuildSubset(complete);
							break;
						}
					}
				}
			}
			if (unitRig.Transform.Matrices.Count > IasRigLimits.PaletteSlots)
				throw new IasUnitRigBudgetException($"IAS {slotName} 部件需要 {unitRig.Transform.Matrices.Count} 个骨骼槽位，超过骨骼表上限。");

			var variants = new List<(RetargetedMesh Mesh, IasMaterialChoice? VisibilityChoice, bool AccessoryEnabled)>
			{
				(defaultMesh, null, false),
			};
			if (withAccessory is not null)
				variants.Add((withAccessory, null, true));
			var slotMaterials = baseline.Sections.Select(section => section.SourceMaterialIndex).ToHashSet();
			var slotChoices = (partPresets is null ? materialVisibility.SlotChoices(region, slotMaterials)
				: materialVisibility.PresetChoices(region, slotMaterials, partPresets)).ToArray();
			for (int i = 1; i < looks.Length; i++)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var look = looks[i];
				var candidate = bodygroups.SelectMesh(meshGroup, look, geometry);
				if (IasBodygroups.DuplicatesVisibility(candidate, defaultGroup, geometry, regionHidden, slotChoices))
					continue;
				var id = materialVisibility.BodygroupId(region, i);
				availableChoices?.TryAdd(id, look.Name);
				if (includedVisibilityChoices is not null && !includedVisibilityChoices.Contains(id)) continue;
				var mesh = BuildPartMesh(candidate);
				variants.Add((IasMaterialVisibility.Apply(mesh, regionHidden),
					new(id, look.Name, regionHidden, false, Priority: look.Priority), false));
			}
			var seenHiddenMasks = new HashSet<string>(StringComparer.Ordinal);
			foreach (var choice in slotChoices)
			{
				if (baseline.Sections.Any(section =>
					regionHidden.Contains(section.SourceMaterialIndex) != choice.Hidden.Contains(section.SourceMaterialIndex)))
				{
					var mask = string.Join(",", slotMaterials.Where(choice.Hidden.Contains).Order());
					if (!seenHiddenMasks.Add(mask)) continue;
					// 部位菜单的预设由用户刚选定，不参与按编号的取舍。
					if (!choice.Preset)
					{
						availableChoices?.TryAdd(choice.Id, choice.Name);
						if (includedVisibilityChoices is not null && !includedVisibilityChoices.Contains(choice.Id))
							continue;
					}
					domainChoices.Add(choice.Id);
					variants.Add((IasMaterialVisibility.Apply(baseline, choice.Hidden), choice, false));
				}
			}

			foreach (var nativeId in matchingNatives)
			{
				var donorRead = await unitMeshReader.ReadAsync(
					archiveName,
					new AssetKey(PatchUnitMeshReader.UnitTypeId, nativeId),
					dependencyArchiveNames: null,
					allowGlobalDependencySearch: true,
					cancellationToken: cancellationToken).ConfigureAwait(false);

				previewStockNodes = Math.Max(previewStockNodes, donorRead.Model.TransformInfo.Matrices.Count);
				var customization = donorRead.Model.CustomizationInfo;
				var author = new UnitAuthor();
				// 同一接缝可能跨多个 Unit。统一用半精度四槽，避免某个外壳
				// 沿用 10:10:10:2 权重并在编码时丢掉第四根骨的影响。
				var donor = IasNativeMesh.UseFourWeightStreams(donorRead.Model, onlyPacked: true);
				// UnitAuthor keeps the donor nodes as well as the avatar skeleton.
				var rigForDonor = completedRig is { } completeRig &&
					donor.TransformInfo.NameHashes.Union(completeRig.Transform.NameHashes).Count() <= IasSourceBoneBudget.SlotLimit
					? completeRig : unitRig;
				foreach (var (variantMesh, visibilityChoice, accessoryEnabled) in variants)
				{
					var weightedNames = CollectWeightedBoneHashes(variantMesh)
						.Select(h => nameByHash.TryGetValue(h, out var n) ? n : h.ToString(CultureInfo.InvariantCulture))
						.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
					bool hiddenSlot = variantMesh.TriangleCount == 0;
					byte[] fixedToc;
					byte[] gpuData;
					if (hiddenSlot)
					{
						(fixedToc, gpuData) = BuildIasPointUnit(donorRead.Model, donorRead.Payload.TocData);
					}
					else
					{
						var authored = author.Author(new UnitAuthorRequest(
							donor, donorRead.Payload.TocData, rigForDonor.Transform, variantMesh, customization,
							nativeId, materialIdsBySourceMaterial), null, preserveAbsentCustomization: true);
						if (!authored.IsValid || authored.TocData is null || authored.GpuData is null || authored.Model is null)
						{
							var message = $"Failed to author {domain} slot {slotName} (0x{nativeId:x16}): {string.Join("; ", authored.Diagnostics)}";
							if (authored.BoneIndexCapacityExceeded)
								throw new IasUnitRigBudgetException(message);
							throw new InvalidOperationException(message);
						}
						fixedToc = FixSelfParentedTransformEntries(authored.TocData);
						gpuData = authored.GpuData;
					}
					var reReadModel = new UnitMeshReader().Read(fixedToc, gpuData, options: UnitMeshReadOptions.StructureOnly);
					if (reReadModel.TransformInfo.Matrices.Count > IasRigLimits.PaletteSlots)
						throw new IasUnitRigBudgetException($"IAS {slotName} 部件写入后超过骨骼表容量。");
					if (!hiddenSlot)
						VerifyVisualMaterials(reReadModel, variantMesh, materialIdsBySourceMaterial, nativeId);
					var decId = nativeId.ToString(CultureInfo.InvariantCulture);
					var fileStem = visibilityChoice is not null ? $"{decId}.material-{visibilityChoice.Id}"
						: accessoryEnabled ? $"{decId}.accessory" : decId;
					var tocFile = Path.Combine(authoredDir, $"{fileStem}.toc");
					var gpuFile = Path.Combine(authoredDir, $"{fileStem}.gpu");
					await File.WriteAllBytesAsync(tocFile, fixedToc, cancellationToken).ConfigureAwait(false);
					await File.WriteAllBytesAsync(gpuFile, gpuData, cancellationToken).ConfigureAwait(false);

					var snapshotNodes = BuildSnapshotNodes(reReadModel.TransformInfo, nameByHash);
					string? previewModelPath = null;
					// A blank bodygroup can hide the entire slot. The shared preview
					// still opens the published point Unit before checking eligibility.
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
					bodygroupLabel = bodygroups.SlotName(region),
					nativeUnitIdDecimal = decId,
					nativeUnitIdHex = nativeId.ToString("x16", CultureInfo.InvariantCulture),
					tocPath = tocFile,
					gpuPath = gpuFile,
					blink = variantMesh.Vertices.Select((v, i) => (v, i))
						.Where(x => x.v.BlinkDelta.Length > 1e-8)
						.Select(x => new double[] { x.i, x.v.Position.X, x.v.Position.Y, x.v.Position.Z,
							x.v.BlinkDelta.X, x.v.BlinkDelta.Y, x.v.BlinkDelta.Z }).ToArray(),
					vertexCount = variantMesh.VertexCount,
					triangleCount = variantMesh.TriangleCount,
					accessory = visibilityChoice is null ? accessory : null,
					accessoryEnabled,
					defaultName = visibilityChoice is null ? materialVisibility.DefaultLabel(region, partPresets) : null,
					visibilityChoice = visibilityChoice is null ? null : new
						{ id = visibilityChoice.Id, name = visibilityChoice.Name, exclusive = visibilityChoice.Exclusive,
						  state = visibilityChoice.State, preset = visibilityChoice.Preset, bodygroupPriority = visibilityChoice.Priority, baseStyle = visibilityChoice.BaseStyle },
					previewNodes = hiddenSlot ? 0 : 2 + variantMesh.Vertices.SelectMany(vertex => vertex.Influences)
						.Where(influence => influence.Weight > 0).Select(influence => influence.BoneHash).Distinct().Count(),
					extraBones = hiddenSlot ? [] : rigForDonor.ExtraBones,
					weightedBones = weightedNames,
					socketSurface = autoFitEquipment && !isHelmet && !hiddenSlot && region is (BodyRegion.Chest or BodyRegion.Hips or BodyRegion.TorsoArmor)
						? SampleTorso(variantMesh) : null,
					sourceBody = sourceJiggle && !hiddenSlot ? SourceJiggleContacts.Fit(variantMesh, reReadModel.TransformInfo) : null,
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

			previewStockNodes = Math.Max(previewStockNodes, donorRead.Model.TransformInfo.Matrices.Count);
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
			visibilityBaseName = materialVisibility.DefaultNameFor(domainChoices.Order()),
			explicitVisibilitySelection = includedVisibilityChoices is not null || partPresets is not null,
			previewStockNodes,
			authoredUnits = authoredRecords,
			pointUnits = pointRecords,
		};

		RetargetedMesh BuildPartMesh(MeshGroup group)
		{
			if (group.TriangleCount == 0) return new([], []);
			var mesh = RetargetedMeshBuilder.Build(group, geometry, iasRetarget, fullCustomTransform, flipVForUnit: flipV);
			return UvTileNormalizer.Apply(mesh).Mesh;
		}

		(UnitTransformInfo Transform, string[] ExtraBones) BuildSubset(ExtraBoneSelection selection)
		{
			var combined = new List<RetargetExtraBone>(selection.Extras);
			for (int i = 0; i < selection.Extras.Count; i++)
				if (tipBySourceIndex.TryGetValue(selection.Extras[i].SourceIndex, out var tip))
					combined.Add(tip with { ParentIndex = extraBaseCount + i });
			var transform = UnitTransformInfoAppender.Append(customAvatarTransform, combined)!;
			UnitTransformInfoAppender.AssertLocalAndWorldAgree(transform, extraBaseCount);
			return (transform, combined.Select(extra => extra.Name).ToArray());
		}
	}

	internal static bool HasSpareArmor(IReadOnlySet<ulong> stock, IReadOnlySet<ulong> owned,
		IReadOnlyDictionary<string, HashSet<ulong>> slots)
	{
		return slots.TryGetValue("Torso", out var torso) && torso.Any(id => stock.Contains(id) && owned.Contains(id))
			&& HasExclusiveSlot("Torso_Armor", stock, owned, slots);
	}

	internal static bool HasExclusiveSlot(string slot, IReadOnlySet<ulong> stock, IReadOnlySet<ulong> owned,
		IReadOnlyDictionary<string, HashSet<ulong>> slots)
	{
		if (!slots.TryGetValue(slot, out var units)) return false;
		var targets = units.Intersect(stock).Intersect(owned).ToHashSet();
		return targets.Count > 0 && !slots.Any(s => s.Key != slot && targets.Overlaps(s.Value));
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
		throw new MissingSlotException(archiveName, $"IAS 底子归档 {archiveName} 缺少可接收 {region} 几何的格子（{string.Join("、", slots)}）。");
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
	// One sample per centimetre cell. Ignore hidden triangles, hair, arms and loose physics chains.
	internal static List<float[]> SampleTorso(RetargetedMesh mesh)
	{
		var torso = new[] { "boss", "hips", "spine", "spine1", "spine2", "chest" }.Select(Hd2NameHash.Of).ToHashSet();
		var used = new HashSet<int>();
		foreach (var section in mesh.Sections.Where(section => !section.DefaultDisabled))
		foreach (var (a, b, c) in section.Triangles)
		{
			used.Add(a);
			used.Add(b);
			used.Add(c);
		}
		var cells = new HashSet<(int, int, int)>();
		var samples = new List<float[]>();
		foreach (var index in used)
		{
			var vertex = mesh.Vertices[index];
			float weight = 0;
			foreach (var influence in vertex.Influences)
				if (torso.Contains(influence.BoneHash)) weight += influence.Weight;
			if (!(weight >= .8f && weight <= 1.001f)) continue;
			var p = vertex.Position;
			float x = (float)p.X, y = (float)p.Y, z = (float)p.Z;
			if (!float.IsFinite(x + y + z)) continue;
			if (cells.Add(((int)MathF.Floor(x * 100), (int)MathF.Floor(y * 100), (int)MathF.Floor(z * 100))))
				samples.Add([x, y, z]);
		}
		return samples;
	}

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
	private static List<object> BuildJiggleExportRows(
		IReadOnlyList<SourceJiggleBoneFact> jiggleFacts,
		RetargetResult retarget,
		int fullTransformBaseCount,
		IReadOnlyDictionary<int, RetargetExtraBone> tipBySourceIndex,
		IReadOnlyList<SourceBone> pmxBones,
		IReadOnlySet<int> skirtBones, IReadOnlyDictionary<int, string[]> neighbours, IReadOnlyList<SourceBone> sourceBones,
		List<string> warnings, IReadOnlyList<uint> baseHashes,
		IReadOnlySet<int> refined, IReadOnlySet<int> slender)
	{
		var head = Hd2NameHash.Of("head");
		var chest = Hd2NameHash.Of("chest");
		var factsByIndex = jiggleFacts.ToDictionary(fact => fact.BoneIndex);
		var rows = new List<object>(retarget.ExtraBones.Count);
		foreach (var extra in retarget.ExtraBones)
		{
			var parentName = extra.ParentIndex >= fullTransformBaseCount
				? retarget.ExtraBones[extra.ParentIndex - fullTransformBaseCount].Name : null;
			var fact = factsByIndex.GetValueOrDefault(extra.SourceIndex);
			var p = fact?.Parameters;
			var rawStiff = p is null
				? 100f
				: Math.Max(Math.Max(p.YawStiffness, p.PitchStiffness), p.BaseStiffness > 0 ? p.BaseStiffness : 80f);
			var rawDamp = p is null
				? 4f
				: Math.Max(Math.Max(p.YawDamping, p.PitchDamping), p.BaseDamping > 0 ? p.BaseDamping : 3f);
			var angleLimRad = p is not null && p.HasAngleConstraint && p.AngleLimit > 0.01f
				? Math.Clamp((double)p.AngleLimit, 0.05, 1.40)
				: Math.PI / 6.0;

			var pmxBone = (uint)extra.SourceIndex < pmxBones.Count ? pmxBones[extra.SourceIndex] : null;
			var source = (uint)extra.SourceIndex < sourceBones.Count ? sourceBones[extra.SourceIndex] : null;
			var frame = source is null ? null : SourceJiggleFrame.TryCreate(source.WorldBind, extra.SourceAxes);
			if (source is not null && frame is null)
				warnings.Add($"Source 物理：骨 {source.Index} 绑定轴退化，按父骨方向近似。");
			static double[] Axis(Vec3 value) => [value.X, value.Y, value.Z];
			rows.Add(new
			{
				bone = extra.Name,
				sourceJiggle = source?.Jiggle is { } spring ? JsonSerializer.SerializeToElement(spring, JiggleJson) : (JsonElement?)null,
				sourceUnitMeters = RetargetConstants.InchesToMetres * retarget.Metrics.Scale,
				sourceLeft = frame is { } f ? Axis(f.Left) : null,
				sourceUp = frame is { } u ? Axis(u.Up) : null,
				sourceForward = frame is { } z ? Axis(z.Forward) : null,
				parentInExtra = parentName,
				refinedStrand = refined.Contains(extra.SourceIndex),
				slenderRoot = slender.Contains(extra.SourceIndex),
				headRoot = (uint)extra.ParentIndex < baseHashes.Count && baseHashes[extra.ParentIndex] == head,
				chestRoot = (uint)extra.ParentIndex < baseHashes.Count && baseHashes[extra.ParentIndex] == chest,
				tipBone = tipBySourceIndex.GetValueOrDefault(extra.SourceIndex)?.Name,
				sourceStiffness = rawStiff,
				sourceDamping = rawDamp,
				sourceAngularDamping = p is { IsFlexible: true } ? Math.Max(p.YawDamping, p.PitchDamping) : (float?)null,
				angleLimitRad = Math.Round(angleLimRad, 5),
				pmxJoint = pmxBone?.PmxMotion is { } motion ? ExportPmxJoint(motion, extra.SourceAxes) : null,
				cloth = pmxBone?.PmxMotion?.ClothTip is not null,
				clothDrop = (pmxBone?.PmxMotion?.ClothDrop ?? 0) * RetargetConstants.InchesToMetres * retarget.Metrics.Scale,
				clothRoom = pmxBone?.PmxMotion?.ClothRoom * RetargetConstants.InchesToMetres * retarget.Metrics.Scale,
				firmness = pmxBone?.PmxMotion?.Firmness ?? 1,
				gravity = pmxBone?.PmxMotion?.Gravity ?? 1,
				isSkirt = pmxBone is not null && skirtBones.Contains(pmxBone.Index),
				panelNeighbours = neighbours.GetValueOrDefault(extra.SourceIndex),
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
