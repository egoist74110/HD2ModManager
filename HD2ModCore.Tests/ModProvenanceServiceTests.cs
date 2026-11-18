using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2SourceModel;
using Xunit;
using AdaptationAssetKey = HD2ModAdaptation.PatchReconstruction.AssetKey;

namespace HD2ModCore.Tests;

public sealed class ModProvenanceServiceTests : IDisposable
{
	private readonly string _root = Path.Combine(Path.GetTempPath(), "hd2-provenance-tests-" + Guid.NewGuid().ToString("N"));
	private readonly string? _savedNickname;

	public ModProvenanceServiceTests()
	{
		Directory.CreateDirectory(_root);
		_savedNickname = ModProvenanceService.ContributorNickname;
		ModProvenanceService.ContributorNickname = null;
	}

	public void Dispose()
	{
		ModProvenanceService.ContributorNickname = _savedNickname;
		if (Directory.Exists(_root))
		{
			foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
				File.SetAttributes(file, FileAttributes.Normal);
			Directory.Delete(_root, recursive: true);
		}
	}

	[Fact]
	public async Task MultiSourceMerge_PreservesKnownFieldsAndPrefersHigherEvidence()
	{
		var vpkA = WriteTestVpk(
			"model.vpk",
			"""
			"AddonInfo"
			{
				addonTitle "Character Model Pack"
				addonAuthor "AuthorAlpha"
			}
			""");

		var first = await ModProvenanceService.ExtractFromVpkFilesAsync(
			[new VpkProvenanceInput(vpkA, ModProvenanceRole.Model, @"addons/workshop/2800001111.vpk")]);
		var single = Assert.Single(first);
		Assert.Equal("AuthorAlpha", single.OriginalAuthor);
		Assert.Equal("2800001111", single.WorkshopId);
		Assert.Equal(ModProvenanceEvidence.WorkshopPath, single.WorkshopEvidence);

		// 第二次扫描：丢失了路径上下文，仅按裸文件名读取（未知字段绝不能覆盖已有的 WorkshopId）。
		var degraded = new ProvenanceSourceRecord(
			SourceId: single.SourceId,
			Sha256: single.Sha256,
			SourceGame: ModProvenanceGame.L4d2,
			SourceKind: ModProvenanceSourceKind.L4d2Vpk,
			OriginalFileName: "2800001111.vpk",
			OriginalTitle: null,
			OriginalAuthor: null,
			CandidateWorkshopId: "2800001111",
			WorkshopEvidence: ModProvenanceEvidence.UnverifiedFilenameCandidate);

		var merged = ModProvenanceService.MergeSources(first, [degraded]);
		var result = Assert.Single(merged);
		Assert.Equal("AuthorAlpha", result.OriginalAuthor);
		Assert.Equal("Character Model Pack", result.OriginalTitle);
		Assert.Equal("2800001111", result.WorkshopId);
		Assert.Equal(ModProvenanceEvidence.WorkshopPath, result.WorkshopEvidence);
		Assert.Null(result.CandidateWorkshopId);
	}

	[Fact]
	public async Task ReconcileActiveSources_MarksRemovedSourceHistorical_ExcludesFromCredits_AndRestoresWhenReturned()
	{
		var vpk1 = WriteTestVpk("body.vpk", "\"AddonInfo\" { addonTitle \"Body Mesh\" addonAuthor \"AuthorA\" }");
		var vpk2 = WriteTestVpk("cloth.vpk", "\"AddonInfo\" { addonTitle \"Cloth Textures\" addonAuthor \"AuthorB\" }");
		var vpk3 = WriteTestVpk("hair.vpk", "\"AddonInfo\" { addonTitle \"Extra Hair\" addonAuthor \"AuthorC\" }");

		var initial = await ModProvenanceService.ExtractFromVpkFilesAsync(
		[
			new VpkProvenanceInput(vpk1, ModProvenanceRole.Model),
			new VpkProvenanceInput(vpk2, ModProvenanceRole.Material),
			new VpkProvenanceInput(vpk3, ModProvenanceRole.Material),
		]);
		Assert.Equal(3, initial.Count);

		// 模拟移除了第 3 个来源文件后重构建：仅 vpk1 与 vpk2 在当前输入集中。
		var afterRemoveInputs = await ModProvenanceService.ExtractFromVpkFilesAsync(
		[
			new VpkProvenanceInput(vpk1, ModProvenanceRole.Model),
			new VpkProvenanceInput(vpk2, ModProvenanceRole.Material),
		]);
		var reconciled = ModProvenanceService.ReconcileActiveSources(
			initial,
			afterRemoveInputs,
			record => record.SourceKind == ModProvenanceSourceKind.L4d2Vpk,
			"重构建时该来源文件已不在输入集中");

		Assert.Equal(3, reconciled.Count);
		var docAfterRemove = new ModProvenanceDocument(
			ModProvenanceSchema.Current,
			DateTimeOffset.UtcNow,
			reconciled,
			ModProvenanceService.AppendOrFoldStep(
				[],
				ModProvenanceOperation.VpkRebuild,
				"重构建",
				reconciled.Where(s => s.IsActive).Select(s => s.SourceId).ToArray()));

		Assert.Equal(2, docAfterRemove.ActiveSources.Count);
		var historical = Assert.Single(docAfterRemove.HistoricalSources);
		Assert.Equal("AuthorC", historical.OriginalAuthor);

		var credits = ModProvenanceService.FormatCreditsText("组合角色包", docAfterRemove);
		Assert.NotNull(credits);
		Assert.Contains("AuthorA", credits);
		Assert.Contains("AuthorB", credits);
		Assert.DoesNotContain("AuthorC", credits);

		// 重新放回 vpk3 并再次对账：自动恢复为 active。
		var restored = ModProvenanceService.ReconcileActiveSources(
			reconciled,
			initial,
			record => record.SourceKind == ModProvenanceSourceKind.L4d2Vpk,
			"重构建时该来源文件已不在输入集中");
		Assert.Equal(3, restored.Count(s => s.IsActive));
		Assert.All(restored, s => Assert.Null(s.DeactivatedReason));
	}

	[Fact]
	public void AppendOrFoldStep_FoldsConsecutiveSameSourceRebuilds_ButPreservesMeaningfulOperations()
	{
		var sourcesA = new[] { "sha256:aaa", "sha256:bbb" };
		var sourcesB = new[] { "sha256:aaa" };

		IReadOnlyList<ProvenanceStepRecord> steps = [];
		steps = ModProvenanceService.AppendOrFoldStep(steps, ModProvenanceOperation.L4d2VpkImport, "初次导入", sourcesA);
		// 紧随导入后的首轮自动构建：不产生冗余步骤
		steps = ModProvenanceService.AppendOrFoldStep(steps, ModProvenanceOperation.VpkRebuild, "自动构建", sourcesA, isInitialAutoBuildAfterImport: true);
		Assert.Single(steps);
		Assert.Equal(ModProvenanceOperation.L4d2VpkImport, steps[0].Operation);

		// 用户连续点击 5 次同源重构建：折叠为 1 条 vpk_rebuild（RunCount == 5）
		for (var i = 0; i < 5; i++)
			steps = ModProvenanceService.AppendOrFoldStep(steps, ModProvenanceOperation.VpkRebuild, "手动重构建", sourcesA);

		Assert.Equal(2, steps.Count);
		Assert.Equal(ModProvenanceOperation.VpkRebuild, steps[1].Operation);
		Assert.Equal(5, steps[1].RunCount);

		// 有效来源集合变化后的重构建：必须追加新记录，不能混进旧计数
		steps = ModProvenanceService.AppendOrFoldStep(steps, ModProvenanceOperation.VpkRebuild, "移除材质后重构建", sourcesB);
		Assert.Equal(3, steps.Count);
		Assert.Equal(1, steps[2].RunCount);

		// 克隆变体与跨护甲迁移：各自独立保留
		steps = ModProvenanceService.AppendOrFoldStep(steps, ModProvenanceOperation.CloneVariant, "复制为变体1", sourcesB);
		steps = ModProvenanceService.AppendOrFoldStep(steps, ModProvenanceOperation.CrossArmorTransfer, "迁移至 B-01", sourcesB);
		Assert.Equal(5, steps.Count);
		Assert.Equal(ModProvenanceOperation.CloneVariant, steps[3].Operation);
		Assert.Equal(ModProvenanceOperation.CrossArmorTransfer, steps[4].Operation);
	}

	[Fact]
	public async Task PrivacyAndReadOnlySafety_NeverLeaksSystemUserName_AndHandlesReadOnlyFiles()
	{
		ModProvenanceService.ContributorNickname = null;
		var modDir = Path.Combine(_root, "readonly-mod");
		Directory.CreateDirectory(modDir);
		var vpk = WriteTestVpk(Path.Combine(modDir, "2899999999.vpk"), "\"AddonInfo\" { addonTitle \"Privacy Check\" }");
		File.SetAttributes(vpk, FileAttributes.ReadOnly);

		var persisted = await ModProvenanceService.EnsurePersistedAsync(modDir);
		Assert.NotNull(persisted);
		var provPath = ModProvenanceFile.GetPath(modDir);
		Assert.True(File.Exists(provPath));
		Assert.NotEqual(0, (int)(File.GetAttributes(provPath) & FileAttributes.ReadOnly));

		// 对已标为只读的 .hd2modmanager-provenance.json 再次覆盖写入不会抛异常
		var updatedSteps = ModProvenanceService.AppendOrFoldStep(
			persisted!.Steps,
			ModProvenanceOperation.CloneVariant,
			"复制变体",
			persisted.ActiveSources.Select(s => s.SourceId).ToArray());
		var writeError = ModProvenanceFile.TryWrite(modDir, persisted with { Steps = updatedSteps });
		Assert.Null(writeError);

		var rawJson = await File.ReadAllTextAsync(provPath);
		var credits = ModProvenanceService.FormatCreditsText("Privacy Check Mod", ModProvenanceFile.TryRead(modDir));
		Assert.NotNull(credits);

		var osUser = Environment.UserName;
		if (!string.IsNullOrWhiteSpace(osUser) && osUser.Length >= 3)
		{
			Assert.DoesNotContain(osUser, rawJson, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain(osUser, credits, StringComparison.OrdinalIgnoreCase);
		}

		// 验证孤立数字文件名仅作为未验证候选提示，绝不拼出确定 URL
		Assert.Contains("2899999999", credits);
		Assert.Contains("未验证", credits);
		Assert.DoesNotContain("steamcommunity.com", credits, StringComparison.OrdinalIgnoreCase);
	}

	[Fact]
	public async Task DualExporters_BackfillHistoricalVpkWithoutMutatingDisk_RoundTripReimport_AndSkipBlankUntouchedMods()
	{
		var appRoot = Path.Combine(_root, "app");
		var paths = new StoragePaths(appRoot);
		Directory.CreateDirectory(paths.ModsDirectory);

		// 1. 构造一个历史存量 VPK Mod（磁盘上无 .hd2modmanager-provenance.json）
		var vpkModDir = Path.Combine(paths.ModsDirectory, "historical-vpk");
		Directory.CreateDirectory(Path.Combine(vpkModDir, "sectional"));
		WriteTestVpk(
			Path.Combine(vpkModDir, "character.vpk"),
			"\"AddonInfo\" { addonTitle \"Rochelle Starlight\" addonAuthor \"StarCreator\" addonURL0 \"https://steamcommunity.com/sharedfiles/filedetails/?id=3001122334\" }");
		await File.WriteAllTextAsync(Path.Combine(vpkModDir, "sectional", "9ba626afa44a3aa3.patch_0"), "patch-bytes");

		// 2. 构造一个完全无来源、无转换记录的普通补丁 Mod
		var plainModDir = Path.Combine(paths.ModsDirectory, "plain-legacy");
		Directory.CreateDirectory(plainModDir);
		await File.WriteAllTextAsync(Path.Combine(plainModDir, "9ba626afa44a3aa3.patch_0"), "plain-patch");

		var vpkNode = new ModNode(
			ModNodeId.New(),
			"historical-vpk",
			new ModNodeMetadata("星光角色（重命名后）", null, DateTimeOffset.UtcNow, null),
			[new PatchGroupKey("9ba626afa44a3aa3", 0)],
			[]);
		var plainNode = new ModNode(
			ModNodeId.New(),
			"plain-legacy",
			new ModNodeMetadata("普通音效补丁", null, DateTimeOffset.UtcNow, null),
			[new PatchGroupKey("9ba626afa44a3aa3", 0)],
			[]);
		var snapshot = new LibrarySnapshot(
			1,
			DateTimeOffset.UtcNow,
			new Dictionary<ModNodeId, ModNode> { [vpkNode.Id] = vpkNode, [plainNode.Id] = plainNode },
			Array.Empty<Profile>());

		var stdOutDir = Path.Combine(_root, "out-std");
		var treeOutZip = Path.Combine(_root, "out-tree", "nexus-release.zip");
		var plainTreeZip = Path.Combine(_root, "out-tree", "plain-release.zip");
		var plainStdOutDir = Path.Combine(_root, "out-std-plain");

		var stdExporter = new ModExporter(paths);
		var treeExporter = new ModFolderTreeExporter(paths);

		var stdZipPath = await stdExporter.ExportToZipAsync(vpkNode.Id, snapshot, stdOutDir);
		await treeExporter.ExportAsync(vpkNode.Id, snapshot, treeOutZip, includeOverwrite: false);

		// 关键防回归：导出过程绝不能往源库目录写新文件
		Assert.False(File.Exists(ModProvenanceFile.GetPath(vpkModDir)));
		Assert.False(File.Exists(Path.Combine(vpkModDir, ModProvenanceFile.CreditsFileName)));

		// 验证标准导出包与 Nexus 文件夹结构包均包含 CREDITS.txt 与 .hd2modmanager-provenance.json，且重命名不覆盖原始作品名和作者
		foreach (var zipPath in new[] { stdZipPath, treeOutZip })
		{
			using var zip = ZipFile.OpenRead(zipPath);
			var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
			Assert.Contains(ModProvenanceFile.CreditsFileName, entryNames);
			Assert.Contains(ModProvenanceFile.FileName, entryNames);

			using var reader = new StreamReader(zip.GetEntry(ModProvenanceFile.CreditsFileName)!.Open());
			var creditsText = await reader.ReadToEndAsync();
			Assert.Contains("星光角色（重命名后）", creditsText);
			Assert.Contains("Rochelle Starlight", creditsText);
			Assert.Contains("StarCreator", creditsText);
			Assert.Contains("3001122334", creditsText);
		}

		// 验证将 Nexus 发布包（无 manifest.json，仅含 patch + CREDITS.txt + .hd2modmanager-provenance.json）重新导入新库后，来源链完整继承
		var freshAppRoot = Path.Combine(_root, "fresh-app");
		var freshPaths = new StoragePaths(freshAppRoot);
		await using var infoReader = CoreServices.CreateModInformationReader();
		await using var infoCenter = CoreServices.CreateModInformationCenter(freshPaths, infoReader);
		var importer = CoreServices.CreateModLibraryImporter(freshPaths, infoCenter, infoReader);
		var imported = await importer.ImportArchiveAsync(treeOutZip);
		var importedNode = imported.Snapshot.Nodes[imported.ImportedRootId];
		var importedDir = Path.Combine(freshPaths.ModsDirectory, importedNode.RelativePath);
		var reimportedProv = ModProvenanceFile.TryRead(importedDir);
		Assert.NotNull(reimportedProv);
		var inheritedSource = Assert.Single(reimportedProv!.ActiveSources);
		Assert.Equal("Rochelle Starlight", inheritedSource.OriginalTitle);
		Assert.Equal("StarCreator", inheritedSource.OriginalAuthor);
		Assert.Equal("3001122334", inheritedSource.WorkshopId);

		// 验证纯普通无来源 Mod：双导出均不生成空白 CREDITS.txt 或多余溯源文件
		var plainStdZip = await stdExporter.ExportToZipAsync(plainNode.Id, snapshot, plainStdOutDir);
		await treeExporter.ExportAsync(plainNode.Id, snapshot, plainTreeZip, includeOverwrite: false);
		foreach (var zipPath in new[] { plainStdZip, plainTreeZip })
		{
			using var zip = ZipFile.OpenRead(zipPath);
			var names = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
			Assert.DoesNotContain(ModProvenanceFile.CreditsFileName, names);
			Assert.DoesNotContain(ModProvenanceFile.FileName, names);
		}
	}

	[Fact]
	public async Task PatchRepackage_And_MaterialPackaging_InheritOnlyActualContributingSources()
	{
		var modsRoot = Path.Combine(_root, "repack-mods");
		Directory.CreateDirectory(modsRoot);

		var unitKey = new AdaptationAssetKey(PatchUnitMeshReader.UnitTypeId, 0x101);
		var matKey = new AdaptationAssetKey(MaterialDependencyResolver.MaterialTypeId, 0x202);
		var texKey = new AdaptationAssetKey(MaterialDependencyResolver.TextureTypeId, 0x303);
		var unusedTexKey = new AdaptationAssetKey(MaterialDependencyResolver.TextureTypeId, 0x999);

		var modA = CreateSyntheticPatchMod(modsRoot, "mod-a", "角色主体 A", new Dictionary<AdaptationAssetKey, byte[]>
		{
			[unitKey] = CreateUnitPayload(matKey.FileId),
		});
		WriteSyntheticProvenance(Path.Combine(modsRoot, "mod-a"), "sha256:111111111111", "Origin Model A", "CreatorAlpha");

		var modB = CreateSyntheticPatchMod(modsRoot, "mod-b", "材质补充 B", new Dictionary<AdaptationAssetKey, byte[]>
		{
			[matKey] = CreateMaterialPayload(texKey.FileId),
			[texKey] = [1, 2, 3, 4],
		});
		WriteSyntheticProvenance(Path.Combine(modsRoot, "mod-b"), "sha256:222222222222", "Origin Material B", "CreatorBeta");

		var modUnused = CreateSyntheticPatchMod(modsRoot, "mod-unused", "未选用候选 C", new Dictionary<AdaptationAssetKey, byte[]>
		{
			[unusedTexKey] = [9, 9, 9],
		});
		WriteSyntheticProvenance(Path.Combine(modsRoot, "mod-unused"), "sha256:333333333333", "Unused Pack C", "CreatorUnused");

		// 1. PatchResourceRepackaging：扫描 3 个候选 Mod，但仅勾选 modA 与 modB 的资产写出
		var repackService = new PatchResourceRepackagingService();
		var groups = repackService.DiscoverPatchGroups([modA, modB, modUnused], modsRoot);
		var inspection = await repackService.InspectAsync(groups);
		var selected = inspection.Variants
			.Where(v => v.AssetKey.FileId != unusedTexKey.FileId)
			.Select(v => new PatchResourceRepackagingSelection(v.Occurrences[0]))
			.ToArray();

		var repackOut = Path.Combine(_root, "repacked-out");
		await repackService.WriteAsync(selected, repackOut);

		var repackProv = ModProvenanceFile.TryRead(repackOut);
		Assert.NotNull(repackProv);
		Assert.Equal(2, repackProv!.ActiveSources.Count);
		Assert.Contains(repackProv.ActiveSources, s => s.OriginalAuthor == "CreatorAlpha");
		Assert.Contains(repackProv.ActiveSources, s => s.OriginalAuthor == "CreatorBeta");
		Assert.DoesNotContain(repackProv.ActiveSources, s => s.OriginalAuthor == "CreatorUnused");
		Assert.Contains(repackProv.Steps, step => step.Operation == ModProvenanceOperation.PatchRepackage);

		// 2. MaterialPackaging MergeAsync + SplitAsync：合并继承双来源，拆分保留全部来源
		var matService = new MaterialPackagingApplicationService(new PatchFileNameParser());
		var mergeOut = Path.Combine(_root, "mat-merged");
		var mergeRes = await matService.MergeAsync(modA, modB, modsRoot, mergeOut, requireAllExternalMaterials: true);
		Assert.True(mergeRes.IsSuccessful);
		var mergedProv = ModProvenanceFile.TryRead(mergeOut);
		Assert.NotNull(mergedProv);
		Assert.Equal(2, mergedProv!.ActiveSources.Count);
		Assert.Contains(mergedProv.Steps, step => step.Operation == ModProvenanceOperation.MaterialMerge);

		// 把合并产物作为源节点再执行 SplitAsync
		var mergedNodeDir = Path.Combine(modsRoot, "merged-node");
		Directory.CreateDirectory(mergedNodeDir);
		foreach (var file in Directory.EnumerateFiles(mergeOut))
			File.Copy(file, Path.Combine(mergedNodeDir, Path.GetFileName(file)), overwrite: true);
		var mergedNode = new ModNode(ModNodeId.New(), "merged-node", new ModNodeMetadata("合并节点", null, DateTimeOffset.UtcNow, null), [], []);

		var splitOut = Path.Combine(_root, "mat-split");
		var splitRes = await matService.SplitAsync(mergedNode, modsRoot, splitOut);
		Assert.True(splitRes.IsSuccessful);
		Assert.All(splitRes.OutputDirectories, dir =>
		{
			var splitProv = ModProvenanceFile.TryRead(dir);
			Assert.NotNull(splitProv);
			Assert.Equal(2, splitProv!.ActiveSources.Count);
			Assert.Contains(splitProv.Steps, step => step.Operation == ModProvenanceOperation.MaterialSplit);
		});
	}

	[Fact]
	public async Task SectionalSourceAssembler_And_ModFamilyMerger_CollectAndPreserveMultiSourceProvenance()
	{
		// 1. SectionalSourceAssembler：合并多个父节点时记录各自的 ProvenanceSourceIds 并写入初始溯源
		var modsRoot = Path.Combine(_root, "assembler-mods");
		Directory.CreateDirectory(modsRoot);
		var unitKey = new AdaptationAssetKey(PatchUnitMeshReader.UnitTypeId, 0x555);
		var matKey = new AdaptationAssetKey(MaterialDependencyResolver.MaterialTypeId, 0x666);
		var parentA = CreateSyntheticPatchMod(modsRoot, "parent-a", "父本体", new Dictionary<AdaptationAssetKey, byte[]>
		{
			[unitKey] = CreateUnitPayload(matKey.FileId),
		});
		var parentB = CreateSyntheticPatchMod(modsRoot, "parent-b", "父配饰", new Dictionary<AdaptationAssetKey, byte[]>
		{
			[matKey] = CreateMaterialPayload(0x777),
		});
		WriteSyntheticProvenance(Path.Combine(modsRoot, "parent-a"), "sha256:aaaa1111", "Base Suit", "SuitAuthor");
		WriteSyntheticProvenance(Path.Combine(modsRoot, "parent-b"), "sha256:bbbb2222", "Wing Addon", "WingAuthor");

		var assembledDir = Path.Combine(modsRoot, "sectional-assembled");
		Directory.CreateDirectory(assembledDir);
		var assembleOutcome = await SectionalSourceAssembler.AssembleAsync(
			assembledDir,
			[
				new SectionalSourceCandidate(parentA.Id.Value.ToString("N"), "父本体", Path.Combine(modsRoot, "parent-a")),
				new SectionalSourceCandidate(parentB.Id.Value.ToString("N"), "父配饰", Path.Combine(modsRoot, "parent-b")),
			],
			armor: new SectionalSourceSelection("9ba626afa44a3aa3", "B-01"),
			helmet: null,
			assetKeys: new SectionalSourceAssetKeys([$"0x{unitKey.TypeId:x16}:0x{unitKey.FileId:x16}"], [], []));
		Assert.True(assembleOutcome.Ok);

		var secSourceDoc = await SectionalSourceFile.TryReadAsync(assembledDir);
		Assert.NotNull(secSourceDoc);
		Assert.Equal(["sha256:aaaa1111"], secSourceDoc!.Sources[0].ProvenanceSourceIds);
		Assert.Equal(["sha256:bbbb2222"], secSourceDoc.Sources[1].ProvenanceSourceIds);

		var assembledProv = ModProvenanceFile.TryRead(assembledDir);
		Assert.NotNull(assembledProv);
		Assert.Equal(2, assembledProv!.ActiveSources.Count);

		// 2. ModFamilyMerger：在搬走材质包 VPK 之前先收集材质目录溯源并追加 family_merge
		var familyRoot = Path.Combine(_root, "family-mods");
		var modelHostDir = Path.Combine(familyRoot, "model-host");
		var matMemberDir = Path.Combine(familyRoot, "mat-member");
		Directory.CreateDirectory(Path.Combine(modelHostDir, "sectional"));
		Directory.CreateDirectory(Path.Combine(matMemberDir, "sectional"));

		WriteTestVpk(Path.Combine(modelHostDir, "host.vpk"), "\"AddonInfo\" { addonTitle \"Host Model\" addonAuthor \"ModelMaker\" }");
		await File.WriteAllTextAsync(Path.Combine(modelHostDir, "sectional", "custom-model.json"), "{}");
		await File.WriteAllTextAsync(Path.Combine(modelHostDir, "vpk2patch.json"), "{\"idNamespace\":\"ns-shared\"}");

		WriteTestVpk(Path.Combine(matMemberDir, "mat1.vpk"), "\"AddonInfo\" { addonTitle \"Mat Variant\" addonAuthor \"TextureMaker\" }");
		await File.WriteAllTextAsync(Path.Combine(matMemberDir, "vpk2patch.json"), "{\"idNamespace\":\"ns-shared\"}");

		var merger = new ModFamilyMerger(new PatchFileNameParser());
		var familyPlan = merger.Plan(familyRoot);
		Assert.Single(familyPlan.Families);

		var mergeOutcome = await merger.ApplyAsync(
			familyRoot,
			familyPlan,
			rebuild: (_, _, _) => ValueTask.FromResult<string?>(null));
		Assert.Equal(1, mergeOutcome.MergedFamilies);

		var mergedHostProv = ModProvenanceFile.TryRead(modelHostDir);
		Assert.NotNull(mergedHostProv);
		Assert.Equal(2, mergedHostProv!.ActiveSources.Count);
		Assert.Contains(mergedHostProv.ActiveSources, s => s.OriginalAuthor == "ModelMaker");
		Assert.Contains(mergedHostProv.ActiveSources, s => s.OriginalAuthor == "TextureMaker");
		Assert.Contains(mergedHostProv.Steps, step => step.Operation == ModProvenanceOperation.FamilyMerge);
	}

	private string WriteTestVpk(string pathOrName, string addonInfoText)
	{
		var fullPath = Path.IsPathRooted(pathOrName) ? pathOrName : Path.Combine(_root, pathOrName);
		Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

		var payload = Encoding.UTF8.GetBytes(addonInfoText);
		var tree = new List<byte>();
		WriteAsciiZ(tree, "txt");
		WriteAsciiZ(tree, " ");
		WriteAsciiZ(tree, "addoninfo");
		var entryHeader = new byte[18];
		BinaryPrimitives.WriteUInt16LittleEndian(entryHeader.AsSpan(6), 0x7FFF);
		BinaryPrimitives.WriteUInt32LittleEndian(entryHeader.AsSpan(12), (uint)payload.Length);
		BinaryPrimitives.WriteUInt16LittleEndian(entryHeader.AsSpan(16), 0xFFFF);
		tree.AddRange(entryHeader);
		tree.Add(0);
		tree.Add(0);
		tree.Add(0);

		var bytes = new byte[12 + tree.Count + payload.Length];
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(0), VpkArchive.Magic);
		BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), (uint)tree.Count);
		tree.CopyTo(bytes, 12);
		payload.CopyTo(bytes, 12 + tree.Count);
		File.WriteAllBytes(fullPath, bytes);
		return fullPath;
	}

	private static void WriteAsciiZ(List<byte> target, string text)
	{
		target.AddRange(Encoding.ASCII.GetBytes(text));
		target.Add(0);
	}

	private static void WriteSyntheticProvenance(string modDir, string sourceId, string title, string author)
	{
		var doc = new ModProvenanceDocument(
			ModProvenanceSchema.Current,
			DateTimeOffset.UtcNow,
			[
				new ProvenanceSourceRecord(
					SourceId: sourceId,
					Participation: ModProvenanceParticipation.Active,
					SourceGame: ModProvenanceGame.L4d2,
					SourceKind: ModProvenanceSourceKind.L4d2Vpk,
					Role: ModProvenanceRole.Model,
					OriginalTitle: title,
					TitleEvidence: ModProvenanceEvidence.FileDeclared,
					OriginalAuthor: author,
					AuthorRole: ModProvenanceAuthorRole.AuthorDeclared,
					AuthorEvidence: ModProvenanceEvidence.FileDeclared,
					FirstSeenUtc: DateTimeOffset.UtcNow),
			],
			[
				new ProvenanceStepRecord(1, ModProvenanceOperation.L4d2VpkImport, ModProvenanceService.DefaultToolName, "1.5.19", null, "初始转换", [sourceId], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 1),
			]);
		ModProvenanceFile.TryWrite(modDir, doc);
	}

	private static ModNode CreateSyntheticPatchMod(string modsRoot, string relativePath, string name, IReadOnlyDictionary<AdaptationAssetKey, byte[]> entries)
	{
		var directory = Path.Combine(modsRoot, relativePath);
		Directory.CreateDirectory(directory);
		var patchPath = Path.Combine(directory, "9ba626afa44a3aa3.patch_0");
		const int typeOffset = 60;
		var types = entries.Keys.Select(key => key.TypeId).Distinct().ToArray();
		var entryOffset = typeOffset + types.Length * 32;
		var payloadOffset = entryOffset + entries.Count * 80;
		var data = new byte[payloadOffset + entries.Sum(entry => entry.Value.Length)];
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), 0xf0000011);
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)types.Length);
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(8, 4), (uint)entries.Count);
		for (var i = 0; i < types.Length; i++)
		{
			BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(typeOffset + i * 32 + 8, 8), types[i]);
			BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(typeOffset + i * 32 + 16, 8), (ulong)entries.Count(e => e.Key.TypeId == types[i]));
		}
		var cursor = payloadOffset;
		foreach (var (pair, index) in entries.Select((p, idx) => (p, idx)))
		{
			var record = entryOffset + index * 80;
			BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(record, 8), pair.Key.FileId);
			BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(record + 8, 8), pair.Key.TypeId);
			BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(record + 16, 8), (ulong)cursor);
			BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(record + 56, 4), (uint)pair.Value.Length);
			BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(record + 76, 4), (uint)(index + 1));
			pair.Value.CopyTo(data, cursor);
			cursor += pair.Value.Length;
		}
		File.WriteAllBytes(patchPath, data);
		File.WriteAllBytes(patchPath + ".stream", []);
		File.WriteAllBytes(patchPath + ".gpu_resources", []);
		return new ModNode(ModNodeId.New(), relativePath, new ModNodeMetadata(name, null, DateTimeOffset.UtcNow, null), [new PatchGroupKey("9ba626afa44a3aa3", 0)], []);
	}

	private static byte[] CreateUnitPayload(ulong materialId)
	{
		var data = new byte[0x84];
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x70, 4), 0x74);
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x74, 4), 1);
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x78, 4), 7);
		BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(0x7c, 8), materialId);
		return data;
	}

	private static byte[] CreateMaterialPayload(ulong textureId)
	{
		var data = new byte[148];
		BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64, 4), 1);
		BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(140, 8), textureId);
		return data;
	}
}
