using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text;
using HD2GameItemAssets;
using HD2ModAdaptation.Analysis;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModCore.Application;
using HD2ModCore.Domain;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2ModCore.Infrastructure.KitInstance;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;
using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

public sealed partial class IasModuleService(
    Func<StoragePaths> getPaths, Func<string?> getGameRoot, HttpClient http,
    Func<Task>? refreshLibrary = null, Func<PhysicsMode>? getPhysicsMode = null,
    Func<ArmorMappingMode>? getMappingMode = null, Func<bool>? getBuiltInLuaEnabled = null,
    Func<bool, bool, Task>? turnOffManagerFeatures = null,
    OptionActivationStore? optionActivations = null,
    Func<IReadOnlyList<RuntimeArmorCatalogEntry>, CancellationToken, Task<IReadOnlyDictionary<string, string?>>>? readArmorIcons = null,
    Func<double>? getHeadScale = null, Func<string?>? getOfficialDirectory = null,
    Func<string?>? getTextureEncodingDevice = null, bool animeRendering = false, Action<bool>? saveAnimeRendering = null,
    bool highQualityPhysics = false, Action<bool>? saveHighQualityPhysics = null, Func<bool>? isGameRunning = null,
    IReadOnlyDictionary<string, bool>? renderSources = null, Action<IReadOnlyDictionary<string, bool>>? saveRenderSources = null)
    : IIasModuleService, IIasModelFitService, IIasPhysicsPreviewService, IIasRebuildService
{
    public const string OfficialReleaseUrl = "https://github.com/Estecsky/HD2-Integrated-Armor-System/releases";
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<IasPreviewPart, IasPhysicsRevision> physicsSources = new();

    public Task<IReadOnlyList<IasPreviewPart>> ReadPartsAsync(string id, CancellationToken ct) => ReadPartsAsync(id, ct, false);
    public Task<IReadOnlyList<IasPreviewPart>> ReadEditorPartsAsync(string id, CancellationToken ct) => ReadPartsAsync(id, ct, true);
    private Task<IReadOnlyList<IasPreviewPart>> ReadPartsAsync(string id, CancellationToken ct, bool variants) => Task.Run(async () =>
    {
        if (!TryOfficialId(id, out var source))
            throw new InvalidOperationException(L.T("物理调整目前支持 IAS 2.0 成品。"));
        var input = await Open(getPaths(), requireGame: false).ReadPhysicsSourceAsync(source, ct).ConfigureAwait(false);
        IReadOnlyList<IasPreviewPart> parts;
        try
        {
            parts = await IasStandardConverter.ReadOutfitAsync(input.Files, ct, variants).ConfigureAwait(false);
        }
        catch (InvalidDataException) when (variants)
        {
            var material = await AnimeTone.BindAsync(input.Files,ct).ConfigureAwait(false);
            if (material == null) throw;
            return Register([material]);
        }
        if (variants && !parts.Any(p=>p.IsOutfit))
        {
            var bound = await AnimeTone.BindAsync(input.Files,ct).ConfigureAwait(false);
            if (bound is { MaterialOnly: true }) parts = [bound];
        }
        return Register(parts);

        IReadOnlyList<IasPreviewPart> Register(IReadOnlyList<IasPreviewPart> items)
        {
            foreach (var part in items)
            {
                part.OriginalGpu = input.OriginalGpu;
                if (input.Hair is { } hair)
                    part.Hair = new(hair.Front,hair.Back,hair.FrontTextures.ToHashSet(),hair.BackTextures.ToHashSet())
                        { Colors=hair.Colors ?? [] };
                part.ToneGameData = PreviewGameData;
                physicsSources.Add(part, input);
            }
            return items;
        }
    }, ct);

    public bool CanRestoreModel(IasPreviewPart part) =>
        physicsSources.TryGetValue(part, out var input) && input.CanRestoreModel;

    public Task<IasOperationResult> ChangeModelAsync(IasPreviewPart part, IasModelEdit? edit, string? copyName,
        IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(edit is null ? L.T("恢复模型") : copyName is null ? L.T("保存并应用模型") : L.T("另存为新角色"), progress, ct, async (service, _) =>
        {
            if (!physicsSources.TryGetValue(part, out var input))
                throw new InvalidOperationException(L.T("编辑来源已失效，请重新打开角色。"));
            await service.ChangeModelAsync(input, edit is null ? null :
                (_, stage, token) => IasStandardConverter.WriteEditorAsync(part, edit, stage, token), copyName, ct,
                edit?.Hair is { } hair ? new IasHairSettings(hair.Front,hair.Back,hair.FrontTextures.ToArray(),
                    hair.BackTextures.ToArray(),new(hair.Colors)) : null).ConfigureAwait(false);
            return new(true, edit is null ? L.T("已恢复首次编辑前的模型。") : copyName is null
                ? L.T("模型已保存，角色启用状态保持不变。") : L.F($"已另存为「{copyName}」。副本默认停用，请勿与原角色同时启用。"), []);
        });

    public string? PreviewGameData => getGameRoot() is { Length: > 0 } root ? Path.Combine(root, "data") : null;

    public (bool CanUndo, bool CanRestore) PhysicsHistory(IasPreviewPart part) =>
        physicsSources.TryGetValue(part, out var input) && Open(getPaths(), requireGame: false).RebuiltHistory(input.Source) is var rebuilt
            ? (input.CanUndo || rebuilt.CanUndo, input.CanRestore || rebuilt.CanRestore) : default;

    public Task<IasOperationResult> ChangePhysicsAsync(string id, IasPhysicsScene scene, IasPhysicsEdit edit,
        IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(edit == IasPhysicsEdit.Apply ? L.T("应用物理候选") : L.T("恢复物理配置"), progress, ct, async (service, _) =>
        {
            if (!TryOfficialId(id, out var source) || scene.Subject == null ||
                !physicsSources.TryGetValue(scene.Subject, out var input) || input.Source != source)
                throw new InvalidOperationException(L.T("预览来源发生变化，请重新打开角色。"));
            if (edit == IasPhysicsEdit.Apply && !scene.CanApply)
                throw new InvalidOperationException(L.T("应用前需要通过完整角色的四个动作复检。"));
            // Fine tuning sits on top of a generated product, so it is undone first. Restoring goes all the way back.
            var rebuilt = service.RebuiltHistory(source);
            if (edit == IasPhysicsEdit.Undo && !input.CanUndo && rebuilt.CanUndo || edit == IasPhysicsEdit.Restore && rebuilt.CanRestore)
                await service.RestoreRebuiltAsync(input, edit == IasPhysicsEdit.Restore,
                    await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            else
            await service.ChangePhysicsAsync(input, edit, edit == IasPhysicsEdit.Apply
                ? (_, stage, token) => scene.WritePatchesAsync(stage, token) : null, ct).ConfigureAwait(false);
            return new(true, edit switch
            {
                IasPhysicsEdit.Apply => L.T("已应用候选并保存原物理配置。"),
                IasPhysicsEdit.Undo => L.T("已撤销上一次应用。"),
                _ => L.T("已恢复本次重构或首次优化前的物理配置。")
            }, []);
        });

    public Task ExportPhysicsAsync(string id, IasPhysicsScene scene, string path, CancellationToken ct) => Task.Run(async () =>
    {
        if (!TryOfficialId(id, out var source) || !scene.Improved) throw new InvalidOperationException(L.T("没有可导出的物理候选。"));
        var target = Path.GetFullPath(path);
        if (File.Exists(target)) throw new IOException(L.T("请另选文件名，预览不会覆盖原包。"));
        var stage = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(target)!, $".ias-{Guid.NewGuid():N}"));
        try
        {
            var service = Open(getPaths(), requireGame: false);
            if (scene.Subject == null || !physicsSources.TryGetValue(scene.Subject, out var input) || source != input.Source ||
                (await service.ReadPhysicsSourceAsync(source, ct).ConfigureAwait(false)).Revision != input.Revision)
                throw new InvalidOperationException(L.T("预览后角色发生变化，请重新打开角色。"));
            var replacements = await scene.WritePatchesAsync(stage.FullName, ct).ConfigureAwait(false);
            var zip = await service.ExportPhysicsCopyAsync(source, stage.FullName, replacements, ct).ConfigureAwait(false);
            await scene.VerifyArchiveAsync(zip, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(zip, target);
        }
        finally { stage.Delete(recursive: true); }
    }, ct);

    public bool IsGameRunning() => isGameRunning?.Invoke() ?? GameProcessProbe.IsGameRunning();

    public Task<IasFitSettings> ReadFitAsync(string characterId, string? armor, string? helmet, CancellationToken ct) => Task.Run(async () =>
    {
        var paths = getPaths();
        var service = Open(paths);
        return await WithConversionSourceAsync(service, paths, characterId, L.T("找不到要比较的 IAS 角色。"), async role =>
        {
            var authority = await IasSlotAuthority.ReadAsync(service.GameData, ct).ConfigureAwait(false);
            var targetSlots = new HashSet<ulong>();
            var fit = await IasStandardConverter.ReadFitAsync(role.Directory, service.GameData,
                (equipment, units) => SelectFit(authority, equipment, units, armor, helmet, targetSlots), ct).ConfigureAwait(false);
            return new IasFitSettings(fit, role.Scale, role.HeadScale, GlobalHeadScale, paths.ModsDirectory, targetSlots);
        }, ct).ConfigureAwait(false);
    }, ct);

    public Task<IasFitModel> ReadFitReferenceAsync(string patch, CancellationToken ct) => Task.Run(async () =>
    {
        var gameData = Open(getPaths()).GameData;
        var authority = await IasSlotAuthority.ReadAsync(gameData, ct).ConfigureAwait(false);
        return await IasStandardConverter.ReadFitReferenceAsync(patch, units =>
        {
            var body = authority.FindPreviewKit(false, units);
            var head = authority.FindPreviewKit(true, units, body?.SetId);
            return new[] { body, head }.OfType<GameItemAssetRecord>().Select(kit => PreviewKit(kit, units)).ToArray();
        }, ct, gameData).ConfigureAwait(false);
    }, ct);

    private static IasFitSelection SelectFit(IasSlotAuthority authority, IasEquipment equipment, IReadOnlyCollection<ulong> units,
        string? armor, string? helmet, HashSet<ulong>? targetSlots = null)
    {
        var (source, target) = authority.Resolve(equipment.Helmet, equipment.Archive, equipment.Equipment,
            units, equipment.Helmet ? helmet : armor);
        var kit = PreviewKit(target);
        targetSlots?.UnionWith(kit.Units);
        return new(PreviewKit(source, units.ToHashSet()).Units.ToHashSet(), kit);
    }

    private static IasFitKit PreviewKit(GameItemAssetRecord kit, IReadOnlySet<ulong>? available = null)
    {
        var pieces = kit.Pieces.Where(p => p.UnitAsset.NameHash != 0 && p.Slot != CustomizationKitSlot.Cape &&
            (available is null || available.Contains(p.UnitAsset.NameHash))).ToArray();
        var variant = pieces.Select(p => ArmorStructure.ToBodyVariant(p.BodyType)).FirstOrDefault(body =>
            body is UnitMeshBodyVariant.Stocky or UnitMeshBodyVariant.Slim);
        var ids = pieces.Where(p => ArmorStructure.ToBodyVariant(p.BodyType) is UnitMeshBodyVariant.Any ||
            ArmorStructure.ToBodyVariant(p.BodyType) == variant).Select(p => p.UnitAsset.NameHash).Distinct().ToArray();
        return new(kit.Name, kit.ArchiveHash, ids);
    }

    private double GlobalHeadScale => getHeadScale?.Invoke() ?? new HD2SourceMigration.Retarget.RetargetOptions().HeadScale;

    public Task SaveFitScaleAsync(string characterId, double? scale, double? headScale, CancellationToken ct)
    {
        if (scale is { } value) IasModelFit.ValidateScale(value);
        // 2.0 角色没有 1.x 登记，倍率不落盘，每次转换按推荐值测量。
        if (TryOfficialId(characterId, out _)) return Task.CompletedTask;
        return Task.Run(() => Open(getPaths()).SaveStandardModelScaleAsync(characterId, scale, headScale, ct), ct);
    }

    public Task<IasFitModel> GenerateFitAsync(string characterId, string? armor, string? helmet, bool mergeHelmet, bool fullBodyOnHelmet,
        double scale, double headScale, IReadOnlySet<ulong> slots, CancellationToken ct) => Task.Run(async () =>
    {
        var paths = getPaths();
        var service = Open(paths);
        var stage = ConversionStage(paths);
        try
        {
            return await WithConversionSourceAsync(service, paths, characterId, L.T("找不到要转换的 IAS 角色。"), async role =>
            {
                var folder = await ConvertStandardPackageAsync(role.Directory, service.GameData, stage, service.GetInstalled(), ct,
                    armor, helmet, mergeHelmet, storage: paths, modelScale: scale, headScale: headScale,
                    fullBodyOnHelmet: fullBodyOnHelmet,
                    assetsDirectory: await ConversionAssetsAsync(service, null, ct).ConfigureAwait(false)).ConfigureAwait(false);
                return await IasStandardConverter.ReadGeneratedFitAsync(folder, slots, ct, service.GameData).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally { IasFileTree.Delete(stage); }
    }, ct);

    public async Task<bool> RecoverPendingAsync(CancellationToken ct)
    {
        EnsureGameStopped();
        return await Task.Run(() => RecoverAndRefreshAsync(Open(getPaths(), requireGame: false), ct), ct).ConfigureAwait(false);
    }

    private async Task<bool> RecoverAndRefreshAsync(IasDeploymentService service, CancellationToken ct)
    {
        var recovered = await service.RecoverAsync(ct).ConfigureAwait(false);
        if (recovered && refreshLibrary is not null) await refreshLibrary().ConfigureAwait(false);
        return recovered;
    }

    private void EnsureGameStopped()
    {
        if (IsGameRunning()) throw new IasGameRunningException();
    }

    public IasOptionChooser? OptionChooser { get; set; }
    public bool AutoFitEquipment { get; set; }
    public bool AnimeRendering
    {
        get => animeRendering;
        set
        {
            if (value == animeRendering) return;
            saveAnimeRendering?.Invoke(value);
            animeRendering = value;
        }
    }
    public IReadOnlyDictionary<string, bool> RenderSources
    {
        get => renderSources ?? new Dictionary<string, bool>();
        set
        {
            saveRenderSources?.Invoke(value);
            renderSources = value;
        }
    }
    public bool HighQualityPhysics
    {
        get => highQualityPhysics;
        set
        {
            if (value == highQualityPhysics) return;
            saveHighQualityPhysics?.Invoke(value);
            highQualityPhysics = value;
        }
    }

    private IasDeploymentService Open(StoragePaths paths, bool requireGame = true)
    {
        var service = OpenCore(paths, requireGame);
        service.OptionChooser = OptionChooser;
        return service;
    }

    private IasDeploymentService OpenCore(StoragePaths paths, bool requireGame)
    {
        var game = getGameRoot();
        if (string.IsNullOrWhiteSpace(game))
        {
            if (requireGame) throw new InvalidOperationException(L.T("请先在设置中选择游戏目录。"));
            game = Path.Combine(paths.IasDirectory, "missing-game");
        }
        var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
            Path.Combine(paths.IasDirectory, "worker"), http);
#if WINDOWS
        return new(paths, game, http, worker, IsGameRunning, optionActivations: optionActivations,
            retargeter: new IasBodyRetargeter(paths, game, http));
#else
        return new(paths, game, http, worker, IsGameRunning, optionActivations: optionActivations);
#endif
    }

    public async Task<IasPageStatus> GetStatusAsync(CancellationToken ct)
    {
        using (IasTiming.Begin("刷新 IAS 页"))
            return await GetStatusCoreAsync(ct).ConfigureAwait(false);
    }

    private async Task<IasPageStatus> GetStatusCoreAsync(CancellationToken ct)
    {
        string? version = null;
        var conflicts = (Enabled: false, PhysicsOn: false, BuiltInLuaOn: false, MappingInUse: false);
        try
        {
            var paths = getPaths();
            var service = Open(paths, requireGame: false);
            var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
            if (service.FindOfficialBootstrap(snapshot) is { } bootstrap)
            {
                var deployed = IasDeploymentService.Active(snapshot)?.Entries.Any(entry => entry.NodeId == bootstrap) == true;
                var official = new IasPageStatus(deployed ? IasStatusKind.Installed : IasStatusKind.NotInProfile, null, null, null, null,
                    OfficialReleaseUrl, null, null)
                {
                    UsesOfficialBootstrap = true,
                    EnabledInActiveProfile = deployed,
                    Mdl3Enabled = await HasMdl3Async(paths, snapshot, IasDeploymentService.Active(snapshot), ct).ConfigureAwait(false)
                };
                var client = getOfficialDirectory?.Invoke();
                var gamePackage = Directory.Exists(client) ? IasOfficialClient.GamePackage(client) : null;
                official = official with
                {
                    OfficialComponents = await service.ReadOfficialComponentsAsync(snapshot, gamePackage, ct)
                        .ConfigureAwait(false)
                };
                if (client is null || gamePackage is null) return official;
                try { return official with { OfficialGraphics = await service.ReadOfficialGraphicsAsync(client, ct).ConfigureAwait(false) }; }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    return official with { GraphicsError = L.F($"无法读取画面增强状态：{error.Message}") };
                }
            }
            version = service.GetInstalled()?.Version;
            var (state, feed) = await IasTiming.MeasureAsync("检查本机 IAS 组件",
                () => service.GetComponentStatusAsync(ct, checkFeed: false)).ConfigureAwait(false);
            var canCheckMdl3 = state is IasModuleState.Installed or IasModuleState.UpdateAvailable;
            if (!canCheckMdl3 && version is null)
                return ProjectStatus(state, feed, version, false, false);
            var profile = IasDeploymentService.Active(snapshot);
            var inProfile = service.HasManagedMod(profile);
            conflicts.Enabled = !string.IsNullOrWhiteSpace(version) && inProfile;
            if (conflicts.Enabled)
            {
                conflicts.PhysicsOn = getPhysicsMode?.Invoke() is { } mode && mode != PhysicsMode.Off;
                conflicts.BuiltInLuaOn = getBuiltInLuaEnabled?.Invoke() == true;
                if (getMappingMode is not null)
                    conflicts.MappingInUse = await HasMappingInUseAsync(paths, getMappingMode(), ct).ConfigureAwait(false);
            }
            var hasMdl3 = canCheckMdl3 && await HasMdl3Async(paths, snapshot, profile, ct).ConfigureAwait(false);
            var pageStatus = ProjectStatus(state, feed, version, hasMdl3, inProfile) with
            {
                EnabledInActiveProfile = conflicts.Enabled,
                PhysicsOn = conflicts.PhysicsOn,
                BuiltInLuaOn = conflicts.BuiltInLuaOn,
                MappingInUse = conflicts.MappingInUse,
            };
            if (!canCheckMdl3) return pageStatus;
            try
            {
                return pageStatus with
                {
                    Graphics = await service.GetGraphicsStateAsync(ct).ConfigureAwait(false),
                    HasGraphicsPackages = service.HasGraphicsPackages,
                    GraphicsRiskAcknowledged = service.GraphicsRiskAcknowledged,
                };
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return pageStatus with { GraphicsError = L.F($"无法检查画面增强状态：{error.Message}") };
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return new(IasStatusKind.Error, version, null, null, null, OfficialReleaseUrl, L.F($"无法检查 IAS 状态：{error.Message}"), null)
            {
                EnabledInActiveProfile = conflicts.Enabled,
                PhysicsOn = conflicts.PhysicsOn,
                BuiltInLuaOn = conflicts.BuiltInLuaOn,
                MappingInUse = conflicts.MappingInUse,
            };
        }
    }

    private static async Task<bool> HasMappingInUseAsync(StoragePaths paths, ArmorMappingMode mode, CancellationToken ct)
    {
        var registry = CoreServices.CreateRuntimeArmorRegistryService(paths);
        if (KitInstanceRulesFile.CountMappingRules(registry.RegistryRoot) > 0) return true;

        try
        {
            var hideRulesPath = KitInstanceRulesFile.GetPath(registry.RegistryRoot);
            if (File.Exists(hideRulesPath) && new FileInfo(hideRulesPath).Length <= KitInstanceRulesProtocol.MaximumBytes)
            {
                var text = await File.ReadAllTextAsync(hideRulesPath, ct).ConfigureAwait(false);
                if (KitInstanceRulesProtocol.TryParse(text, out var hidden, out _) && hidden!.Rules.Count > 0)
                    return true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        if (!mode.UsesRuntimeLua()) return false;
        try
        {
            if (!await registry.IsManagedDeploymentEnabledAsync(ct).ConfigureAwait(false)) return false;
            var document = (await registry.ReadSnapshotAsync(ct).ConfigureAwait(false)).Document;
            return document.Enabled && (document.Mappings.Count > 0 || document.PieceOverrideDefinitions.Count > 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public static IasPageStatus ProjectStatus(IasModuleState state, IasFeedResult? feed, string? version, bool hasMdl3, bool inProfile)
    {
        var latest = feed?.Latest;
        var unavailable = feed is { Latest: null };
        var kind = state switch
        {
            IasModuleState.Error => IasStatusKind.Error,
            IasModuleState.Busy => IasStatusKind.Checking,
            IasModuleState.GameMismatch => IasStatusKind.GameMismatch,
            IasModuleState.NotInstalled => unavailable ? IasStatusKind.FeedUnavailable : IasStatusKind.NotInstalled,
            _ when !hasMdl3 => IasStatusKind.MissingMdl3,
            IasModuleState.UpdateAvailable => IasStatusKind.UpdateAvailable,
            _ when unavailable => IasStatusKind.FeedUnavailable,
            _ => IasStatusKind.Installed
        };
        return new(kind, version, latest?.Version, latest?.ZipBytes, latest?.Notes, latest?.ReleaseUrl.AbsoluteUri ?? OfficialReleaseUrl,
            state is IasModuleState.Error error ? error.Message : unavailable ? feed!.Message : null,
            state is IasModuleState.GameMismatch mismatch ? mismatch.Details.Message : null)
        {
            EnabledInActiveProfile = version is not null && inProfile
        };
    }

    internal static async Task<bool> HasMdl3Async(StoragePaths paths, LibrarySnapshot snapshot, Profile? profile, CancellationToken ct)
    {
        if (profile is null) return false;
        var scanner = new HD2ModAdaptation.PatchReconstruction.PatchTocScanner();
        var payloads = new HD2ModAdaptation.PatchReconstruction.PatchEntryPayloadReader();
        var boot = $"{LuaAssetKeys.BootArchiveId:x16}";
        var activations = await OptionActivationStore.TryLoadReadOnlySnapshotAsync(
            Path.Combine(paths.ModsDirectory, "option-activations.json"), ct).ConfigureAwait(false);
        var effective = ProfileEffectiveProfileResolver.Resolve(profile, snapshot, activations);
        foreach (var entry in effective.Entries)
        {
            if (!snapshot.Nodes.TryGetValue(entry.NodeId, out var node)) continue;
            var dir = Path.GetFullPath(Path.Combine(paths.ModsDirectory, node.RelativePath));
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, boot + ".patch_*", new EnumerationOptions
            {
                RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint
            }))
            {
                if (!IasPackageDetector.IsPatch(file) || Path.GetExtension(file) is ".stream" or ".gpu_resources") continue;
                var entries = await scanner.ScanEntriesAsync(file, ct).ConfigureAwait(false);
                var lua = entries.FirstOrDefault(e => LuaAssetKeys.IsBoot(e.AssetKey));
                if (lua is null) continue;
                if (node.Metadata.Name.Contains("MDL3", StringComparison.OrdinalIgnoreCase)) return true;
                if (lua.TocDataSize > 4 * 1024 * 1024 || lua.StreamSize != 0 || lua.GpuResourceSize != 0) continue;
                var payload = await payloads.ReadPayloadAsync(lua, ct).ConfigureAwait(false);
                var content = Encoding.UTF8.GetString(payload.TocData);
                if (content.Contains("MDL3", StringComparison.OrdinalIgnoreCase) ||
                    content.Contains("-- HD2-Addon: mods/codex/hd2_data_hub", StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    internal static IasCharacterInfo[] OfficialCharacters(IasDeploymentService service, LibrarySnapshot snapshot, CancellationToken ct)
    {
        var roles = service.ReadOfficialRoles(snapshot, ct);
        var duplicates = roles.GroupBy(r => r.Mod.Metadata.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return roles.Select(role =>
        {
            var info = service.DescribeOfficialRole(snapshot, role, duplicates.Contains(role.Mod.Metadata.Name), ct);
            var ordinary = info.Origin == IasDeploymentService.OrdinaryOrigin;
            return new IasCharacterInfo("official:" + role.SourceId.ToString("N"), info.Name, null,
                ordinary ? IasCharacterSource.PatchMod : IasCharacterSource.IasPackage, role.Mod.Metadata.CreatedUtc, role.Enabled)
            {
                RegisteredModId = role.Mod.Id.Value.ToString("N"),
                RebuildSource = role.Converted && role.SourceId != role.Mod.Id.Value && snapshot.Nodes.ContainsKey(new(role.SourceId))
                    ? ordinary ? L.T("库中保存的普通 Mod") : info.Origin is null or "IAS 原包" ? L.T("库中保存的 IAS 源模型") :
                        L.F($"库中保存的 {IasDeploymentService.OriginText(info.Origin)} 转入模型与配套包") : null,
                SourceBadge = info.Origin switch
                {
                    IasDeploymentService.OrdinaryOrigin => "普通 Mod",
                    IasDeploymentService.ReadyOrigin or IasDeploymentService.LibraryExportOrigin => "IAS 成品",
                    "IAS 原包" => "IAS 原包",
                    { } value when !value.StartsWith("IAS", StringComparison.Ordinal) => value,
                    _ => null
                },
                Armor = service.ReadRoleArmor(role.SourceId),
                CanRetarget = service.CanRetargetOfficial(snapshot, role.SourceId, ct),
                LibraryOrigin = RoleDescription(info, role.Converted, role.SourceId == role.Mod.Id.Value)
            };
        }).ToArray();
    }

    internal static string RoleDescription(IasRolePresentation info, bool converted, bool self)
    {
        if (converted && self && info.Origin == IasDeploymentService.ReadyOrigin) return L.T("直接导入的 IAS 成品");
        if (converted && self && info.Origin == IasDeploymentService.LibraryExportOrigin) return L.T("IAS 角色库导出的成品");
        var origin = info.Origin switch
        {
            null => L.T("来源未记录"),
            IasDeploymentService.OrdinaryOrigin => L.T("由普通 Mod 转入"),
            // 记录值里的 2.0 指成品格式，列表里会被当成 IAS 版本号。
            IasDeploymentService.ReadyOrigin => L.T("IAS 成品"),
            var value when value.StartsWith("IAS", StringComparison.Ordinal) => IasDeploymentService.OriginText(value),
            var value => L.F($"由 {IasDeploymentService.OriginText(value)} 转入")
        };
        var state = !converted ? L.T("首次启用时转换为 IAS 2.0")
            : info.ConverterVersion is { } version ? L.F($"IAS {version} 模型")
            : !self ? L.T("IAS 2.0 模型 · 旧版转换（重新启用时更新）") : L.T("IAS 2.0 模型");
        return $"{origin} · {state}";
    }

    public Task<IReadOnlyList<IasCharacterInfo>> GetCharactersAsync(CancellationToken ct) =>
        Task.Run<IReadOnlyList<IasCharacterInfo>>(async () =>
        {
            var service = Open(getPaths(), requireGame: false);
            var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
            if (service.FindOfficialBootstrap(snapshot) is not null)
                return OfficialCharacters(service, snapshot, ct);
            var scan = await service.ScanRolesAsync(ct).ConfigureAwait(false);
            var equipment = scan.Registered.Count + scan.Library.Count == 0
                ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                : await service.ReadEquipmentNamesAsync(ct).ConfigureAwait(false);
            var registered = scan.Registered.Select(item =>
            {
                var role = item.Role;
                var icon = Path.Combine(service.Sources(role.Id), "companion", "icon.png");
                return new IasCharacterInfo(role.Id, role.Name, File.Exists(icon) ? icon : null, (IasCharacterSource)role.Source, role.AddedAt, item.Enabled)
                {
                    MissingFromLibrary = item.MissingFromLibrary,
                    RegisteredModId = role.ModIds.Length == 1 ? role.ModIds[0].ToString("N") : null,
                    Equipment = Equipment(item.Archives),
                    Conflict = item.Enabled == false ? Conflict(role.Id, item.Archives) : null,
                    Revision = item.Revision,
                    RegisteredRevision = role.LibraryRevision,
                    Armor = role.Armor
                };
            });
            var candidates = scan.Library.Select(item =>
            {
                var id = item.ModId.ToString("N");
                return new IasCharacterInfo("library:" + id, item.Name, null,
                    item.Legacy ? IasCharacterSource.PatchMod : IasCharacterSource.IasPackage, item.AddedAt, false)
                {
                    LibraryModId = id,
                    LibraryOrigin = item.Legacy
                        ? item.CompanionPath is null ? L.T("上一份管理器转出来的角色 · 缺少配套包") : L.T("上一份管理器转出来的角色")
                        : L.T("以前当普通 Mod 导入进库的 IAS 包"),
                    Equipment = Equipment(item.Archives),
                    Conflict = Conflict("", item.Archives),
                    Revision = item.Revision
                };
            });
            return [.. registered, .. candidates];

            string? Equipment(string[] archives) => archives.Length == 0 ? null :
                string.Join(L.T("、"), archives.Select(archive => equipment.GetValueOrDefault(archive, archive)).Distinct());
            string? Conflict(string id, string[] archives) =>
                IasDeploymentService.DescribeConflicts(IasDeploymentService.ConflictsFor(id, archives, scan.Occupants), equipment)?.Hint;
        }, ct);

    private static async Task<string?> ReadArmorAsync(ModNode node, StoragePaths paths, IModInformationCenter center,
        ModAssetSummaryProjector projector, CancellationToken ct)
    {
        var assets = await center.RequestAssetInventoryAsync(node, paths.ModsDirectory,
            new(ModInformationKind.AssetInventory, "IAS"), ct).ConfigureAwait(false);
        if (assets.Data is null) return null;
        var summary = await projector.ProjectAsync(node, assets.Data, ct).ConfigureAwait(false);
        var names = summary.TargetGroups.Where(group => group.Category.Equals("Armor", StringComparison.OrdinalIgnoreCase) ||
            group.Category.Equals(L.T("护甲"), StringComparison.Ordinal)).SelectMany(group => group.Items)
            .Select(item => item.DisplayName).Distinct(StringComparer.Ordinal).ToArray();
        return names.Length switch { 0 => null, 1 => names[0] ?? L.T("护甲"), _ => L.F($"{names[0]} 等 {names.Length} 件") };
    }

    public async Task<IReadOnlyList<IasLibraryCandidate>> GetConvertibleLibraryModsAsync(CancellationToken ct)
    {
        var paths = getPaths();
        var service = Open(paths);
        var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
        var roleMods = service.GetRoles().SelectMany(role => role.ModIds).ToHashSet();
        var official = service.FindOfficialBootstrap(snapshot) is not null;
        if (official)
        {
            foreach (var role in service.ReadOfficialRoles(snapshot, ct))
            {
                roleMods.Add(role.SourceId);
                roleMods.Add(role.Mod.Id.Value);
            }
        }
        var managed = service.ManagedModId;
        var active = IasDeploymentService.Active(snapshot)?.Entries.Select(entry => entry.NodeId.Value).ToHashSet() ?? [];
        var stock = official && IasDeploymentService.StockEnabled(snapshot);
        // 护甲名从护甲映射页同一份目录里取；目录还没建好就不显示名字，不影响候选。
        IasEquipmentCatalog? catalog = null;
        try { catalog = await IasEquipmentCatalog.ReadAsync(paths, ct).ConfigureAwait(false); }
        catch (Exception error) when (error is not OperationCanceledException) { }
        await using var reader = CoreServices.CreateModInformationReader();
        await using var center = CoreServices.CreateModInformationCenter(paths, reader);
        var projector = CoreServices.CreateModAssetSummaryProjector(paths, center);
        var found = new List<IasLibraryCandidate>();
        foreach (var node in snapshot.Nodes.Values.Where(node => node.Metadata.Kind == ModNodeKind.Standard))
        {
            ct.ThrowIfCancellationRequested();
            var dir = IasFileTree.Under(paths.ModsDirectory, node.RelativePath);
            var facts = await IasLibraryCandidateReader.InspectAsync(dir, ct).ConfigureAwait(false);
            if (stock && facts.Source == IasLibrarySource.Standard) continue;
            var reason = node.Id.Value == managed ? IasLibraryCandidateReader.ManagedModReason
                : roleMods.Contains(node.Id.Value) ? IasLibraryCandidateReader.AlreadyRoleReason
                : IasLibraryCandidateReader.UnavailableReason(facts);
            string? armor = facts.WardrobeTargetItemId is { } item ? catalog?.NameOf(item) : null;
            if (!facts.UsesOriginal && reason is null)
            {
                try
                {
                    armor = await ReadArmorAsync(node, paths, center, projector, ct).ConfigureAwait(false);
                    if (armor is null)
                    {
                        if (!facts.HasConversionReport && !facts.IsBody) continue;
                        reason = facts.HasConversionReport ? IasLibraryCandidateReader.MissingVpkReason :
                            IasLibraryCandidateReader.CustomModelReason;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    reason = L.T("读取护甲补丁失败：") + ex.Message;
                }
            }
            var options = node.Children.Count(child => snapshot.Nodes.TryGetValue(child, out var childNode) &&
                childNode.Metadata.Kind == ModNodeKind.Option);
            var candidate = new IasLibraryCandidate(node.Id.Value.ToString("D"), node.Metadata.Name,
                ModIconLocator.TryResolve(dir), "") with
            {
                Input = facts.Input,
                Source = facts.Source,
                SourceFormat = facts.SourceFormat,
                InActiveProfile = active.Contains(node.Id.Value),
                ArmorName = armor,
                MaterialPackCount = facts.MaterialPackCount,
                OptionCount = options,
                Number = IasLibraryCandidateReader.NumberOf(node.RelativePath),
                UnavailableReason = reason,
            };
            found.Add(candidate with { KindText = candidate.SourceText });
        }
        return found.OrderBy(item => item.Name, StringComparer.CurrentCulture).ToArray();
    }

    public Task<IasVpkTargetCatalog> GetVpkTargetCatalogAsync(CancellationToken ct) => Task.Run(async () =>
    {
        var storage = getPaths();
        var service = Open(storage);
        if (service.GetInstalled() is null &&
            service.FindOfficialBootstrap(await service.LoadModsAsync(ct).ConfigureAwait(false)) is null)
            throw new InvalidOperationException(L.T("请先安装 IAS。"));
        var stage = ConversionStage(storage);
        try
        {
            var sdk = await IasAqSdk.GetAsync(storage, stage, ct, http).ConfigureAwait(false);
            var targets = await IasPackagingService.GetVpkTargetsAsync(sdk, service.GameData, ct).ConfigureAwait(false);
            var catalog = await IasEquipmentCatalog.ReadAsync(storage, ct).ConfigureAwait(false);
            var armor = catalog.ByArchive(false, targets.BodyArchives);
            var helmet = catalog.ByArchive(true, targets.HelmetArchives);
            var icons = await ReadIconsAsync(armor.Concat(helmet), ct).ConfigureAwait(false);
            return new IasVpkTargetCatalog(WithIcons(armor, icons), WithIcons(helmet, icons));
        }
        finally { IasFileTree.Delete(stage); }
    }, ct);

    public Task<IasStandardTargetCatalog> GetStandardTargetCatalogAsync(string characterId, CancellationToken ct) => Task.Run(async () =>
    {
        var storage = getPaths();
        var service = Open(storage);
        return await WithConversionSourceAsync(service, storage, characterId, L.T("找不到要转换的 IAS 角色。"), async role =>
        {
            var equipment = await IasStandardConverter.ReadOriginalEquipmentAsync(role.Directory, ct).ConfigureAwait(false);
            var authority = await IasSlotAuthority.ReadAsync(service.GameData, ct).ConfigureAwait(false);
            var catalog = await IasEquipmentCatalog.ReadAsync(storage, ct).ConfigureAwait(false);
            IasStandardTargetDomain? armor = null;
            IasStandardTargetDomain? helmet = null;
            foreach (var item in equipment)
            {
                var (isHelmet, archive, id) = item.Equipment;
                var units = item.HiddenByUnit.Keys.ToArray();
                var source = authority.FindOriginal(isHelmet, archive, id, units);
                var allowed = authority.GetCompatibleTargets(isHelmet, archive, id, item.HiddenByUnit, out var wholeBodyTargets);
                string? originalConflict = null;
                if (wholeBodyTargets.Count > 0)
                {
                    var archives = await authority.ReadBodyUnitArchivesAsync(service.GameData, storage, wholeBodyTargets, ct).ConfigureAwait(false);
                    var conflicts = authority.GetBodyIsolationConflicts(archives, wholeBodyTargets);
                    originalConflict = source is null ? null : conflicts.GetValueOrDefault(source.Id);
                    allowed = allowed.Where(candidate => !conflicts.ContainsKey(candidate)).ToArray();
                }
                var domain = new IasStandardTargetDomain(source is null ? null : catalog.NameOf(source.Id) ?? source.Name,
                    originalConflict is null ? source?.Id : null, catalog.ByItemId(isHelmet, allowed))
                {
                    OriginalConflict = originalConflict,
                };
                if (isHelmet) helmet = domain;
                else armor = domain;
            }
            var icons = await ReadIconsAsync((armor?.Choices ?? []).Concat(helmet?.Choices ?? []), ct).ConfigureAwait(false);
            return new IasStandardTargetCatalog(
                armor is null ? null : armor with { Choices = WithIcons(armor.Choices, icons) },
                helmet is null ? null : helmet with { Choices = WithIcons(helmet.Choices, icons) });
        }, ct).ConfigureAwait(false);
    }, ct);

    private async Task<IReadOnlyDictionary<string, string?>> ReadIconsAsync(IEnumerable<IasTargetChoice> choices, CancellationToken ct) =>
        readArmorIcons is null ? new Dictionary<string, string?>() :
        await readArmorIcons(choices.SelectMany(choice => choice.Members).ToArray(), ct).ConfigureAwait(false);

    private static IReadOnlyList<IasTargetChoice> WithIcons(IReadOnlyList<IasTargetChoice> choices, IReadOnlyDictionary<string, string?> icons) =>
        choices.Select(choice => choice with
        {
            IconPath = choice.Members.Select(member => icons.GetValueOrDefault(member.ArchiveId)).FirstOrDefault(path => path is not null)
        }).ToArray();

    public IasDropClassification Classify(IReadOnlyList<string> paths)
    {
        var items = paths.Select(path => (Path: path, Kind: (IasDropItemKind)IasPackageDetector.Classify(path))).ToArray();
        if (items.Any(item => item.Kind == IasDropItemKind.IasPackage))
        {
            for (var i = 0; i < items.Length; i++)
            {
                if (items[i].Kind == IasDropItemKind.PatchMod && IasPackageDetector.IsNamedMain(items[i].Path))
                    items[i].Kind = IasDropItemKind.IasPackage;
            }
            return new(items) { PairedItems = items.Count(item => item.Kind == IasDropItemKind.IasPackage) };
        }
        return new(items);
    }

    public Task<IasOperationResult> InstallOrUpdateAsync(IProgress<IasPageProgress> progress, CancellationToken ct) =>
        InstallAsync(null, progress, ct);

    internal Task<IasOperationResult> DeployOfficialBootstrapAsync(string package, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("部署 IAS"), progress, ct, async (service, paths) =>
        {
            var warnings = new List<string>();
            await service.DeployOfficialBootstrapAsync(package,
                (snapshot, profile, token) => HasMdl3Async(paths, snapshot, profile, token), ct, warnings).ConfigureAwait(false);
            return new(true, L.T("IAS 已安装并部署到当前配置。"), warnings);
        });

    public Task<IasOperationResult> InstallAsync(string? offline, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("安装 IAS"), progress, ct, async (service, _) =>
        {
            await service.InstallAsync(offline, new ProgressAdapter(progress), ct).ConfigureAwait(false);
            return new(true, L.T("IAS 部件已就绪。"), []);
        });

    public Task<IasOperationResult> UninstallAsync(bool removeCharacters, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("卸载 IAS"), progress, ct, async (service, _) =>
        {
            if (service.FindOfficialBootstrap(await service.LoadModsAsync(ct).ConfigureAwait(false)) is not null)
                await service.RemoveOfficialBootstrapAsync(ct).ConfigureAwait(false);
            else
                await service.UninstallAsync(removeCharacters, ct).ConfigureAwait(false);
            return new(true, L.T("IAS 已卸载。"), []);
        });

    public Task<IasOperationResult> SetEnabledInActiveProfileAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(enabled ? L.T("启用 IAS") : L.T("停用 IAS"), progress, ct, async (service, _) =>
        {
            if (service.FindOfficialBootstrap(await service.LoadModsAsync(ct).ConfigureAwait(false)) is not null)
                await service.SetOfficialBootstrapEnabledAsync(enabled, ct).ConfigureAwait(false);
            else
                await service.SetEnabledInActiveProfileAsync(enabled, ct).ConfigureAwait(false);
            return new(true, enabled ? L.T("已在当前配置启用 IAS。") : L.T("已在当前配置停用 IAS。"), []);
        });

    public Task<IasOperationResult> RebuildAsync(string characterId, Guid product, IProgress<IasPageProgress> progress, CancellationToken ct,
        IReadOnlyList<string>? inputs = null) =>
        ExecuteAsync(L.T("按来源重构角色"), progress, ct, async (service, storage) =>
        {
            if (!TryOfficialId(characterId, out var source)) throw new InvalidOperationException(L.T("请先选择有来源的 IAS 2.0 角色。"));
            var directory = await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false);
            var warnings = new List<string>();
            var stage = ConversionStage(storage);
            try
            {
                IasRebuiltPackage? replacement = null;
                IasSourceRecipe? recipe = null;
                if (inputs is not null)
                {
                    using var workspace = new IasDropWorkspace();
                    var (items, origins) = await ReadDropInputsAsync(workspace, inputs, progress, ct).ConfigureAwait(false);
                    var (plans, hint) = PlanDropConversions(items, origins, null, warnings, progress, ct);
                    var format = service.ReadRoleOrigin(source);
                    var candidates = plans.Where(p => UsesVpkTargets(p.Kind) && DescribeOrigin(p.Path, p.Kind) == format).ToArray();
                    if (candidates.Length == 0 || format is not ("PMX" or "求生 VPK"))
                        throw new InvalidDataException(hint ?? L.F($"请选择原始 {format} 模型和配套材质。"));
                    var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
                    var name = snapshot.Nodes[new(source)].Metadata.Name;
                    var index = 0;
                    if (candidates.Length > 1)
                    {
                        var choose = OptionChooser ?? throw new InvalidDataException(L.T("请只选择一个模型及配套材质。"));
                        var choices = candidates.Select((p, i) => new IasConversionOption(i.ToString(CultureInfo.InvariantCulture),
                            p.Name ?? DropName(p.Path))).ToArray();
                        var picked = await choose(new IasOptionPrompt(name, L.T("选择用于重构的原始模型"), choices, false, [])
                            { SingleChoice = true }, ct).ConfigureAwait(false);
                        if (picked is not { Length: 1 } || (index = Array.FindIndex(choices, c => c.Key == picked[0])) < 0)
                            return new(false, L.T("已取消重构，保留原件。"), []);
                    }
                    var plan = await SelectSourceModelAsync(candidates[index], OptionChooser, ct, true).ConfigureAwait(false);
                    if (plan is null) return new(false, L.T("已取消重构，保留原件。"), []);
                    var sdk = await IasAqSdk.GetAsync(storage, stage, ct, http).ConfigureAwait(false);
                    var current = await CurrentTargetsAsync(service, snapshot, source, sdk, ct).ConfigureAwait(false);
                    var selection = new PreviewSelection();
                    // What the user picked by hand has to survive a rebuild of the same model.
                    var saved = service.ReadSourceRecipe(source);
                    var regions = format == "PMX" && saved?.ModelStem == plan.ModelStem ? Regions(saved) : [];
                    if (saved?.ModelStem == plan.ModelStem) selection.Parts = PartPresets(saved?.Parts);
                    var package = await PackageAsync(service, storage, stage, directory, plan.Path, plan.Kind, progress, ct,
                        name, sdk, current, plan.MaterialVpks, false, false, plan.ModelStem, plan.PmxAccessories, selection, regions).ConfigureAwait(false);
                    if (format == "PMX") recipe = Recipe(plan, selection.Included, regions) with { Parts = SavedParts(selection.Parts) };
                    if (!package.IsSuccess) throw new InvalidDataException(string.Join(L.T("；"), package.Errors));
                    foreach (var stamp in plan.Origins) await stamp.VerifyAsync(ct).ConfigureAwait(false);
                    warnings.AddRange(package.Warnings);
                    replacement = new(package.MainModZip!, package.CompanionZip!, format);
                }
                string? physicsNote = null;
                async Task<IReadOnlyDictionary<string,string>> OptimizeRebuilt(IReadOnlyList<string> files, string output, CancellationToken token)
                {
                    void Report(string text) => progress.Report(new(L.T("复检重构后的角色 · ") + text, null, null, true));
                    Report(L.T("回读成品"));
                    var parts = await IasStandardConverter.ReadOutfitAsync(files, token).ConfigureAwait(false);
                    var outfit = parts.FirstOrDefault(p => p.IsOutfit);
                    if (outfit == null || !parts.Any(p => !p.IsOutfit))
                    {
                        physicsNote = L.T("没有可验证的完整物理定义，保留转换器原参数。");
                        return new Dictionary<string,string>();
                    }
                    var game = IasOfficialClient.GamePackage(directory);
                    var scene = await IasStandardConverter.TestPhysicsAsync(outfit, 1, game, token, optimize: true,
                        gameData: service.GameData, progress: new Progress<string>(Report)).ConfigureAwait(false);
                    physicsNote = L.F($"物理试算 {scene.Trials} 组，") + (scene.CanApply
                        ? L.T("已应用通过全身复检的方案，可在“物理调整”里恢复。") : L.T("没有通过复检的改善，保留转换结果。"));
                    if (!scene.CanApply) return new Dictionary<string,string>();
                    return await scene.WritePatchesAsync(output, token).ConfigureAwait(false);
                }
                var (message, warning) = await service.SetOfficialRoleEnabledWithDiagnosticAsync(source, true,
                    directory, ct, rebuildProduct: product, replacement: replacement, rebuildPhysics: OptimizeRebuilt).ConfigureAwait(false);
                if (warning is not null) warnings.Add(warning);
                service.ForgetRebuilt(source);
                if (recipe is not null) service.WriteSourceRecipe(source, recipe);
                return new(true, message + physicsNote, warnings) { FlashRoleId = characterId };
            }
            finally { IasFileTree.Delete(stage); }
        });

    public Task<IasOperationResult> SetCharacterEnabledAsync(string characterId, bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(enabled ? L.T("启用 IAS 角色") : L.T("停用 IAS 角色"), progress, ct, async (service, _) =>
        {
            var message = characterId.StartsWith("official:", StringComparison.Ordinal) &&
                Guid.TryParseExact(characterId.AsSpan("official:".Length), "N", out var id)
                ? await service.SetOfficialRoleEnabledAsync(id, enabled, getOfficialDirectory?.Invoke(), ct).ConfigureAwait(false)
                : await service.SetCharacterEnabledAsync(characterId, enabled, ct).ConfigureAwait(false);
            return new(true, message, []) { FlashRoleId = enabled ? characterId : null };
        });

    public Task<IasOperationResult> AdoptLibraryRoleAsync(string modId, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("登记 IAS 角色"), progress, ct, async (service, _) =>
        {
            var added = await service.AdoptLibraryRoleAsync(Guid.Parse(modId), ct).ConfigureAwait(false);
            return new(true, added.Conflict?.SwapMessage(added.Role.Name) ??
                L.F($"已把『{added.Role.Name}』登记进 IAS 并启用。"), []) { FlashRoleId = added.Role.Id };
        });

    public Task<IasOperationResult> SetReShadeAsync(bool enabled, bool acknowledgeRisk, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(enabled ? L.T("打开 ReShade 滤镜") : L.T("关闭 ReShade 滤镜"), progress, ct, async (service, _) =>
        {
            ct.ThrowIfCancellationRequested();
            if (enabled && acknowledgeRisk) await service.AcknowledgeGraphicsRiskAsync(ct).ConfigureAwait(false);
            var removedDlss = await service.SetReShadeAsync(enabled, ct).ConfigureAwait(false);
            return new(true, enabled ? L.T("已打开 ReShade 滤镜。") : removedDlss
                ? L.T("已关闭 ReShade 滤镜，并同时关闭 DLSS。") : L.T("已关闭 ReShade 滤镜。"), []);
        }, keepErrorMessage: true);

    public Task<IasOperationResult> SetDlssAsync(IasDlssMode mode, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("切换 DLSS"), progress, ct, async (service, _) =>
        {
            await service.SetDlssAsync(mode, ct).ConfigureAwait(false);
            return new(true, mode switch
            {
                IasDlssMode.FrameGeneration => L.T("已启用 DLSS 插帧。"),
                IasDlssMode.NeuralRendering => L.T("已启用 DLSS 神经渲染。"),
                _ => L.T("已关闭 DLSS。")
            }, []);
        }, keepErrorMessage: true);

    public string? OfficialRoot => getOfficialDirectory?.Invoke();
    public string? GameRoot => getGameRoot();

    public async Task<IasOfflineUpdate> InspectUpdateAsync(string file, CancellationToken token)
    {
        var value = await RunOfficialUpdateAsync(file, null, token).ConfigureAwait(false);
        return System.Text.Json.JsonSerializer.Deserialize<IasOfflineUpdate>(value ?? "") ??
            throw new InvalidDataException(L.T("官方更新器未返回版本信息。"));
    }

    public Task StartUpdateAsync(string file, IasOfflineUpdate confirmed) =>
        RunOfficialUpdateAsync(file, confirmed, CancellationToken.None);

    private async Task<string?> RunOfficialUpdateAsync(string file, IasOfflineUpdate? confirmed, CancellationToken token)
    {
        EnsureGameStopped();
        var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
            Path.Combine(getPaths().IasDirectory, "worker"), http);
        var command = confirmed == null ? "inspect-official-update" : "stage-official-update";
        var response = await worker.RunAsync(new(command, "", RequireOfficialDirectory(), "", "", "", "", "", file)
            { ConfirmedUpdate = confirmed }, token).ConfigureAwait(false);
        if (!response.Success) throw new InvalidOperationException(response.Error ?? L.T("官方离线更新失败。"));
        return response.Value;
    }

    private string RequireOfficialDirectory()
    {
        var directory = getOfficialDirectory?.Invoke();
        return string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)
            ? throw new InvalidOperationException(L.T("找不到 IAS 2.0 客户端，请先在 IAS 页安装或更新官方客户端。")) : directory;
    }

    public Task<IasOperationResult> RedeployBootstrapAsync(bool useMdl, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("重新部署 IAS"), progress, ct, async (service, _) =>
        {
            var directory = RequireOfficialDirectory();
            var package = IasOfficialClient.GamePackage(directory);
            if (!File.Exists(package)) throw new FileNotFoundException(L.T("IAS 客户端目录里没有官方引导包 Assets/Patch/Game.zip。"));
            var warnings = new List<string>();
            await service.DeployOfficialBootstrapAsync(package, (_, _, _) => Task.FromResult(useMdl), ct, warnings).ConfigureAwait(false);
            return new(true, useMdl ? L.T("已用 MDL3 前置重新部署 IAS。") : L.T("已用 IAS 自带前置重新部署 IAS。"), warnings);
        }, keepErrorMessage: true);

    public Task<IasOperationResult> SetStockAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("老 Mod 免转换幻化"), progress, ct, async (service, _) =>
        {
            var package = enabled ? IasOfficialClient.GamePackage(RequireOfficialDirectory()) : null;
            await service.SetStockAsync(package, enabled, ct).ConfigureAwait(false);
            return new(true, enabled ? L.T("已启用。请在模组库启用普通护甲原包，部署后重启游戏，按 F4 选择「Mod ·」外观。")
                : L.T("当前配置已停用免转换幻化，原包保持不变。"), []);
        }, keepErrorMessage: true);

    private static string StockHint => L.T("已启用免转换幻化。请在模组库导入并启用普通护甲原包，部署后重启游戏，按 F4 选择「Mod ·」外观。");

    public Task<IasOperationResult> SetFirstPersonAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("手动第一人称"), progress, ct, async (service, _) =>
        {
            var package = enabled ? IasOfficialClient.GamePackage(RequireOfficialDirectory()) : null;
            await service.SetFirstPersonAsync(package, enabled, ct).ConfigureAwait(false);
            return new(true, enabled ? L.T("已启用手动第一人称，进游戏按 F9 切换。") : L.T("已在当前配置停用手动第一人称。"), []);
        }, keepErrorMessage: true);
    public Task<IasOperationResult> SetSquadAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("队友幻化"), progress, ct, async (service, _) =>
        {
            var package = enabled ? IasOfficialClient.GamePackage(RequireOfficialDirectory()) : null;
            await service.SetSquadAsync(package, enabled, ct).ConfigureAwait(false);
            return new(true, enabled ? L.T("已启用队友幻化，重启游戏后按 F10 选择队友。") : L.T("已在当前配置停用队友幻化。"), []);
        }, keepErrorMessage: true);

    public Task<IasOperationResult> InstallOfficialGraphicsAsync(bool shader, bool fog, bool cape, IProgress<IasPageProgress> progress,
        CancellationToken ct) =>
        ExecuteAsync(L.T("安装画面组件"), progress, ct, async (service, _) =>
        {
            await service.InstallOfficialGraphicsAsync(RequireOfficialDirectory(), shader, fog, cape, ct).ConfigureAwait(false);
            return new(true, L.T("已安装画面组件并部署 DLSS 启动包，进游戏后按 Home 打开 ReShade 面板。"), []);
        }, keepErrorMessage: true);

    public Task<IasOperationResult> SetOfficialGraphicsEnabledAsync(bool enabled, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(enabled ? L.T("打开画面增强") : L.T("关闭画面增强"), progress, ct, async (service, _) =>
        {
            await service.SetOfficialGraphicsEnabledAsync(RequireOfficialDirectory(), enabled, ct).ConfigureAwait(false);
            return new(true, enabled ? L.T("已打开画面增强，进游戏后按 Home 打开 ReShade 面板。") : L.T("已关闭画面增强（组件仍保留，随时可再打开）。"), []);
        }, keepErrorMessage: true);

    public Task<IasOperationResult> UninstallOfficialGraphicsAsync(IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("卸载画面组件"), progress, ct, async (service, _) =>
        {
            await service.UninstallOfficialGraphicsAsync(RequireOfficialDirectory(), ct).ConfigureAwait(false);
            return new(true, L.T("已卸载画面组件和 DLSS 启动包。"), []);
        }, keepErrorMessage: true);

    public Task<IasOperationResult> CheckOfficialGraphicsAsync(IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("检查画面组件"), progress, ct, async (service, _) =>
            new(true, string.Join('\n', await service.CheckOfficialGraphicsAsync(RequireOfficialDirectory(), ct).ConfigureAwait(false)), []),
            keepErrorMessage: true);

    public async Task<IasOperationResult> TurnOffManagerFeaturesAsync(bool physics, bool builtInLua, CancellationToken ct)
    {
        await RecoverPendingAsync(ct);
        if (turnOffManagerFeatures is null)
            return new(false, L.T("无法通过当前入口修改管理器设置。"), []);
        var service = Open(getPaths(), requireGame: false);
        var snapshot = await service.LoadModsAsync(ct);
        if (service.GetInstalled() is null || !service.HasManagedMod(IasDeploymentService.Active(snapshot)))
            return new(false, L.T("IAS 已不在当前配置启用。"), []);

        ct.ThrowIfCancellationRequested();
        EnsureGameStopped();
        await turnOffManagerFeatures(physics, builtInLua);
        var features = physics && builtInLua ? L.T("管理器物理和内置 Lua") : physics ? L.T("管理器物理") : L.T("管理器内置 Lua");
        return new(true, L.F($"已关掉{features}，并请求重新部署当前配置。"), []);
    }

    public Task<IasOperationResult> AddAsync(IReadOnlyList<string> paths, IProgress<IasPageProgress> progress, CancellationToken ct,
        IasVpkTargets? vpkTargets = null) =>
        ExecuteAsync(L.T("添加 IAS 角色"), progress, ct, async (service, storage) =>
            service.FindOfficialBootstrap(await service.LoadModsAsync(ct).ConfigureAwait(false)) is not null
                ? await AddInOfficialModeAsync(service, storage, paths, progress, ct, vpkTargets).ConfigureAwait(false)
                : await AddDroppedAsync(service, storage, paths, progress, ct, vpkTargets).ConfigureAwait(false));

    /// <summary>
    /// 测试接缝：给定时代替真正的 1.x 打包链路（Generator + AQ SDK 在测试机上不存在）。
    /// 生产代码不设置它。
    /// </summary>
    internal Func<OfficialPackagingRequest, CancellationToken, Task<IasPackagingResult>>? OfficialPackaging { get; set; }

    // 原包回归使用真实打包器和分配器。只读资源与部署目标分离，观察分配时的占用和同批预留。
    internal sealed record ArchiveProbe(string GameData, string Sdk,
        Action<IReadOnlyList<IasInputContents>> Inspected,
        Action<DropConversion, IasVpkTargets, IReadOnlyList<IasArchiveOwner>, IReadOnlyDictionary<string, string>> Allocated,
        Action<IasPackagingResult> Packaged);
    internal ArchiveProbe? Probe { get; init; }

    internal sealed record OfficialPackagingRequest(string Input, IasDropItemKind Kind, string Name, IasVpkTargets? Targets,
        IReadOnlyList<string> MaterialVpks, bool RootPatchesOnly)
    {
        public string? ModelStem { get; init; }
        public IReadOnlyList<IasPmxAccessory> PmxAccessories { get; init; } = [];
    }

    /// <summary>
    /// IAS 2.0 模式下拖入的唯一入口（2.0 的托管 Mod 是官方引导包，所以这里绝不能落到 1.x 的
    /// <see cref="AddDroppedAsync"/> 安装路径）。拖入项在 <see cref="IasDropWorkspace"/> 解包后按种类分流：
    /// <list type="bullet">
    /// <item>2.0 成品包（官方检查器判 ready）：导入库并启用。</item>
    /// <item>1.x IAS 主包 + 配套包：登记进库，再交官方转换器（带配套包）并启用。</item>
    /// <item>普通护甲 Mod：导入库，官方「普通替换」转换并启用；骨骼对不上就改用我们的打包产出配套包再转。</item>
    /// <item>求生 VPK / GMod / PMX / GLB / FBX / VRM / VRChat：用我们的打包生成主包 + 配套包，登记进库，官方转换并启用。</item>
    /// </list>
    /// 登记 + 转换 + 启用这一步由 <see cref="RegisterAndEnableOfficialAsync"/> 统一完成。
    /// </summary>
    internal async Task<IasOperationResult> AddInOfficialModeAsync(IasDeploymentService service, StoragePaths storage,
        IReadOnlyList<string> paths, IProgress<IasPageProgress> progress, CancellationToken ct, IasVpkTargets? vpkTargets,
        string? libraryName = null, Func<LibrarySnapshot, CancellationToken, Task>? verifyLibrary = null)
    {
        var officialDirectory = await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false);
        using var workspace = new IasDropWorkspace();
        IasTiming.Diagnostic($"客户端={officialDirectory} " +
            $"索引={storage.DbPath} 输入={string.Join("、", paths.Select(Path.GetFileName))}");
        var (inputs, origins) = await ReadDropInputsAsync(workspace, paths, progress, ct).ConfigureAwait(false);
        var warnings = new List<string>();
        var pairFailed = false;
        if (workspace.CombineRigMembers(inputs, ct))
        {
            if (inputs.Any(i => i.Vpks.Count > 0))
                warnings.Add(L.T("同一来源还包含 VPK，已优先导入带完整骨架的原生 IAS 版本。"));
            progress.Report(new(L.T("正在核对分包材质与当前游戏贴图…"), null, null, true));
            IReadOnlyDictionary<ulong, byte[]>? templates = null;
            try
            {
                if (service.GetInstalled() is { } installed)
                    templates = await IasMaterialTemplates.ReadAsync(installed, ct).ConfigureAwait(false);
                else if (IasMaterialTemplates.FindCached(storage) is { } cached)
                    templates = await IasMaterialTemplates.ReadAsync(cached, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                IasTiming.Diagnostic($"可选材质模板读取失败，仅使用已验证的游戏资源：{error.Message}");
            }
            var diagnostics = new List<string>();
            var migrated = await IasSplitMaterialMigration.RepairStagedAsync(inputs[0].Main.Single(),
                new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(Probe?.GameData ?? service.GameData),
                ct, templates, diagnostics).ConfigureAwait(false);
            foreach (var detail in diagnostics) IasTiming.Diagnostic(detail);
            if (migrated > 0) warnings.Add(L.F($"已核对分包和当前游戏资源，恢复 {migrated} 份材质缺失的默认贴图引用。"));
        }
        Probe?.Inspected(inputs);
        var (direct, halfDropHint) = PartitionDirectInputs(inputs);
        if (halfDropHint is not null && direct.Count == inputs.Count)
            return new(false, halfDropHint, []);

        var (conversions, noModels) = PlanDropConversions(inputs.Except(direct), origins, libraryName, warnings, progress, ct);
        if (verifyLibrary is not null) VerifyLibraryConversion(paths, direct, conversions);
        var prepareTargets = new Lazy<Task<(string? Sdk, Exception? Error, IasVpkTargetCatalog? Catalog, IasVpkTargets? Targets)>>(
            () => PrepareVpkTargetsAsync(service, storage, vpkTargets, progress, ct));

        ct.ThrowIfCancellationRequested();
        var count = 0;
        if (direct.Count != 0 && halfDropHint is null)
        {
            progress.Report(new(L.T("正在登记 IAS 主包与配套包…"), null, null, true));
            try
            {
                var warning = await RegisterAndEnableOfficialAsync(service, officialDirectory, () => service.RegisterOfficialLibraryRoleAsync(
                    direct, null, ct, async (_, token) =>
                    {
                        foreach (var item in direct)
                            await origins[item.OriginalPath].VerifyAsync(token).ConfigureAwait(false);
                    }), ct, "IAS 原包").ConfigureAwait(false);
                if (warning is not null) warnings.Add(warning);
                count++;
            }
            catch (Exception error) when (conversions.Count != 0 && error is not OperationCanceledException)
            {
                IasTiming.ReportFailure(error);
                warnings.Add(L.F($"添加 IAS 主包与配套包失败：{error.Message}"));
                pairFailed = true;
            }
        }

        var inspected = await InspectOfficialPatchesAsync(service, officialDirectory, conversions, ct).ConfigureAwait(false);
        foreach (var group in conversions.Where(item => item.Kind == IasDropItemKind.PatchMod && item.Origins.Count == 1)
                     .GroupBy(item => item.Origins[0]).ToArray())
        {
            var ready = group.Where(item => inspected.GetValueOrDefault(item.Path)?.Kind == "ready").ToArray();
            if (ready.Length == 0) continue;
            var batch = ready.Select(item => new IasReadyInput(item.Path, item.Name)).ToArray();
            if (ready.Length == 1)
            {
                var matches = new List<DropConversion>();
                foreach (var candidate in group.Where(item => inspected.GetValueOrDefault(item.Path)?.Kind == "unsupported"))
                    if (await IasReadyMaterials.MatchesAsync(ready[0].Path, candidate.Path, ct).ConfigureAwait(false))
                        matches.Add(candidate);
                if (matches.Count != 1) continue;
                batch[0] = batch[0] with { Materials = matches[0].Path };
                conversions.Remove(matches[0]);
            }
            conversions[conversions.IndexOf(ready[0])] = ready[0] with { ReadyBatch = batch };
            foreach (var other in ready.Skip(1)) conversions.Remove(other);
        }
        if (verifyLibrary is null && conversions.Any(c => c.Kind == IasDropItemKind.PatchMod) &&
            IasDeploymentService.StockEnabled(await service.LoadModsAsync(ct).ConfigureAwait(false)))
        {
            for (var i = 0; i < conversions.Count; i++)
            {
                var input = conversions[i];
                if (input.Kind == IasDropItemKind.PatchMod && input.ReadyBatch is null &&
                    inspected.GetValueOrDefault(input.Path)?.Kind is "ordinary" or "options")
                    conversions[i] = input with { StockOriginal = true };
            }
        }
        var reserved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = await AddDropConversionsAsync(conversions, count, warnings, noModels, async (conversion, token) =>
        {
            var name = conversion.Name ?? DropName(conversion.Path);
            IasVpkTargets? allocated = null;
            var selection = new PreviewSelection();
            async Task Verify(LibrarySnapshot current, CancellationToken commitToken)
            {
                if (verifyLibrary is not null) await verifyLibrary(current, commitToken).ConfigureAwait(false);
                foreach (var origin in conversion.Origins)
                    await origin.VerifyAsync(commitToken).ConfigureAwait(false);
                if (allocated is not null)
                    IasVpkAllocation.VerifyAvailable(allocated, service.ReadOfficialArchiveOwners(current, commitToken));
            }

            if (conversion.StockOriginal)
            {
                progress.Report(new(L.F($"正在把「{name}」原包导入模组库，不转换角色…"), null, null, true));
                await service.ImportLibraryModAsync(conversion.Path, name, token, async (current, commitToken) =>
                {
                    if (!IasDeploymentService.StockEnabled(current))
                        throw new InvalidOperationException(L.T("免转换幻化已停用，请重新拖入。"));
                    await Verify(current, commitToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
                return [];
            }
            if (conversion.ReadyBatch is { } batch)
            {
                await service.ImportOfficialReadyBatchAsync(batch, token, Verify).ConfigureAwait(false);
                return [];
            }
            if (conversion.Kind == IasDropItemKind.PatchMod)
                return await ConvertOfficialPatchAsync(service, storage, officialDirectory, conversion.Path, name,
                    inspected.GetValueOrDefault(conversion.Path), false, progress, Verify, token).ConfigureAwait(false);
            string? sdk = null;
            if (OfficialPackaging is not null)
                return await Convert(null).ConfigureAwait(false);
            var (resolvedSdk, vpkSetupError, vpkCatalog, resolvedTargets) = await prepareTargets.Value.ConfigureAwait(false);
            sdk = resolvedSdk;
            if (vpkSetupError is not null) throw new InvalidDataException(vpkSetupError.Message, vpkSetupError);
            // 已启用的 2.0 角色占着的底子也要避让；同一批里已分出去的底子由 reserved 记着。
            return await IasVpkAllocation.ConvertAvailableAsync(resolvedTargets!, vpkTargets, vpkCatalog!,
                async () => service.ReadOfficialArchiveOwners(await service.LoadModsAsync(token).ConfigureAwait(false), token),
                reserved, name, (targets, occupancy) =>
            {
                allocated = targets;
                IasTiming.Diagnostic($"分配 {name} 身体={targets.Body} 头盔={targets.Helmet} 占用={System.Text.Json.JsonSerializer.Serialize(occupancy)}");
                Probe?.Allocated(conversion, targets, occupancy, reserved);
                return Convert(targets);
            }, token)
                .ConfigureAwait(false);

            Task<IReadOnlyList<string>> Convert(IasVpkTargets? targets) =>
                PackageRegisterAndEnableAsync(service, storage, officialDirectory, conversion.Path, conversion.Kind, name, targets,
                    sdk, conversion.MaterialVpks, false, progress, Verify, token, conversion.ModelStem, conversion.PmxAccessories, selection,
                    IasDeploymentService.TunesPhysics(DescribeOrigin(conversion.Path, conversion.Kind)) ? included => Recipe(conversion, included, []) : null);
        }, ct, OptionChooser, selectPmxAccessories: true).ConfigureAwait(false);
        if (pairFailed) result = result with { HasAddFailure = true };
        return ApplyHalfDropHint(result, halfDropHint);
    }

    private static IasOperationResult ApplyHalfDropHint(IasOperationResult result, string? halfDropHint)
    {
        if (halfDropHint is null) return result;
        if (result.Success) return result with { Warnings = [halfDropHint, .. result.Warnings] };
        return result with
        {
            Message = halfDropHint,
            Warnings = result.Warnings.Contains(result.Message) ? result.Warnings : [result.Message, .. result.Warnings]
        };
    }

    /// <summary>2.0 添加的前置检查：找得到官方客户端，且 IAS 引导包已在当前配置启用。</summary>
    private async Task<string> RequireOfficialReadyAsync(IasDeploymentService service, CancellationToken ct)
    {
        var directory = getOfficialDirectory?.Invoke();
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new InvalidOperationException(L.T("找不到 IAS 2.0 客户端，请先在 IAS 页安装或更新官方客户端。"));
        var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
        var bootstrap = service.FindOfficialBootstrap(snapshot) ?? throw new InvalidOperationException(L.T("请先部署 IAS 2.0 引导包。"));
        if (IasDeploymentService.Active(snapshot)?.Entries.Any(entry => entry.NodeId == bootstrap) != true)
            throw new InvalidOperationException(L.T("请先在当前配置启用 IAS。"));
        return directory;
    }

    /// <summary>
    /// 2.0 各分支共用的最后一步：把角色登记成库里的 IAS 角色（主包 + 配套包），交官方转换器转成 2.0 包并启用。
    /// 转换或启用失败时，把这次新登记的库条目清掉，不留半成品。
    /// </summary>
    internal static async Task<string?> RegisterAndEnableOfficialAsync(IasDeploymentService service, string officialDirectory,
        Func<Task<IasRegisteredRole>> register, CancellationToken ct, string? origin = null)
    {
        var registered = await IasTiming.MeasureAsync("登记角色", register).ConfigureAwait(false);
        try
        {
            var (_, warning) = await IasTiming.MeasureAsync("官方转换与启用", () =>
                service.SetOfficialRoleEnabledWithDiagnosticAsync(registered.ModId, true, officialDirectory, ct, origin)).ConfigureAwait(false);
            return warning;
        }
        catch
        {
            if (registered.Created) await TryRemoveFromLibraryAsync(service, registered.ModId).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task TryRemoveFromLibraryAsync(IasDeploymentService service, Guid id)
    {
        try
        {
            await service.RemoveLibraryModsAsync([id], CancellationToken.None).ConfigureAwait(false);
            IasTiming.Record($"已回滚新登记的角色 {id}", TimeSpan.Zero);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            IasTiming.Record($"清理未完成的 IAS 角色失败：{error.Message}", TimeSpan.Zero);
        }
    }

    private static async Task<Dictionary<string, IasOfficialInput>> InspectOfficialPatchesAsync(IasDeploymentService service,
        string officialDirectory, IReadOnlyList<DropConversion> conversions, CancellationToken ct)
    {
        var map = new Dictionary<string, IasOfficialInput>(StringComparer.OrdinalIgnoreCase);
        var patches = conversions.Where(item => item.Kind == IasDropItemKind.PatchMod).Select(item => item.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (patches.Length == 0) return map;
        try
        {
            foreach (var item in await service.InspectOfficialInputsAsync(officialDirectory, patches, ct).ConfigureAwait(false))
                map[item.Path] = item;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // 检查器不可用时按「普通替换」试，官方转换器会给出具体原因。
            IasTiming.Record($"IAS 2.0 输入检查失败：{error.Message}", TimeSpan.Zero);
        }
        return map;
    }

    /// <summary>官方转换器因为骨骼对不上而要配套骨骼包时的提示（三种原文都含「IAS 骨骼包」）。</summary>
    internal static bool NeedsCompanion(string message) =>
        message.Contains("IAS 骨骼包", StringComparison.Ordinal) ||
        message.Contains("companion", StringComparison.OrdinalIgnoreCase) || message.Contains("rig pack", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 一个普通补丁目录在 2.0 下的处理。<paramref name="inspection"/> 是官方检查器的分类：
    /// ready 直接导入启用；unsupported 报检查器原因；model（需要配套骨骼包）直接走我们的打包；
    /// ordinary 或检查不可用时先导入库再走官方「普通替换」，被拒（需要配套骨骼包）时退回我们的打包。
    /// </summary>
    private async Task<IReadOnlyList<string>> ConvertOfficialPatchAsync(IasDeploymentService service, StoragePaths storage,
        string officialDirectory, string input, string name, IasOfficialInput? inspection, bool rootPatchesOnly,
        IProgress<IasPageProgress> progress, Func<LibrarySnapshot, CancellationToken, Task> verify, CancellationToken ct,
        ModNodeId? librarySource = null)
    {
        if (librarySource is null && inspection?.Kind is not ("ready" or "rig" or "model") &&
            IasDeploymentService.StockEnabled(await service.LoadModsAsync(ct).ConfigureAwait(false)))
            throw new InvalidOperationException(StockHint);
        if (!rootPatchesOnly && inspection?.Kind is not ("ready" or "rig") && IasPatchManifest.Read(input, ct) is { } manifest)
        {
            var stage = ConversionStage(storage);
            try
            {
                progress.Report(new(L.T("正在区分原生护甲部件和共用材质…"), null, null, true));
                var sdk = Probe?.Sdk ?? await IasAqSdk.GetAsync(storage, stage, ct, http).ConfigureAwait(false);
                var prepared = await manifest.PrepareOrdinaryAsync(sdk, Probe?.GameData ?? service.GameData, stage, name,
                    groups => SelectStaticChoicesAsync(name, groups, OptionChooser ?? service.OptionChooser, ct), ct).ConfigureAwait(false);
                var output = Path.Combine(stage, "converted-role.zip");
                progress.Report(new(L.T("正在使用官方普通护甲转换器生成 F4 部件…"), null, null, true));
                string? warning;
                try
                {
                    warning = await service.ConvertOrdinaryVariantsAsync(officialDirectory, prepared.Model, prepared.Variants,
                        stage, output, ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException e) when (NeedsCompanion(e.Message))
                {
                    // Use the already selected material layers. Reopening the original manifest
                    // here would silently restore every first choice and expand the whole rig.
                    var selected = Path.Combine(stage, "selected");
                    System.IO.Compression.ZipFile.ExtractToDirectory(prepared.Model, selected);
                    var fallback = await Fallback(L.T("官方转换器要求配套骨骼包，保留所选材质和默认部件"), selected)
                        .ConfigureAwait(false);
                    return [.. prepared.Warnings, .. fallback];
                }
                await service.ImportOrdinaryResultAsync(output, name, officialDirectory, ct, verify).ConfigureAwait(false);
                return warning is null ? prepared.Warnings : [.. prepared.Warnings, warning];
            }
            finally { IasFileTree.Delete(stage); }
        }
        switch (inspection?.Kind)
        {
            case "ready":
                await service.ImportOfficialReadyAsync(input, name, ct, verify).ConfigureAwait(false);
                return [];
            case "unsupported":
                throw new InvalidDataException(inspection.Detail ?? L.T("官方转换器无法识别这个 Mod。"));
            case "rig":
                throw new InvalidDataException(IasPackageDetector.MissingMainHint);
            case "model":
                return await Fallback(L.T("它的骨骼与原装备对不上")).ConfigureAwait(false);
        }

        Guid sourceId;
        var imported = false;
        if (librarySource is { } existing) sourceId = existing.Value;
        else
        {
            progress.Report(new(L.F($"正在把「{name}」导入模组库…"), null, null, true));
            sourceId = (await service.ImportLibraryModAsync(input, name, ct, verify).ConfigureAwait(false)).ModId;
            imported = true;
        }
        try
        {
            progress.Report(new(L.F($"正在检查外观并试转「{name}」…"), null, null, true));
            var (_, warning) = await service.SetOfficialRoleEnabledWithDiagnosticAsync(sourceId, true, officialDirectory, ct,
                IasDeploymentService.OrdinaryOrigin, selectedPatchDirectory: librarySource != null && rootPatchesOnly ? input : null,
                verifySelection: librarySource != null ? verify : null).ConfigureAwait(false);
            return warning is null ? [] : [warning];
        }
        catch (Exception error) when (error is not OperationCanceledException && NeedsCompanion(error.Message))
        {
            var original = error.Message;
            try
            {
                var warnings = await Fallback(L.T("官方转换器要求配套骨骼包")).ConfigureAwait(false);
                // 导入的原 Mod 只是为了试官方「普通替换」；角色已经由配套包路径登记，不留重复的库条目。
                if (imported) await TryRemoveFromLibraryAsync(service, sourceId).ConfigureAwait(false);
                return warnings;
            }
            catch (Exception fallback) when (fallback is not OperationCanceledException)
            {
                if (imported) await TryRemoveFromLibraryAsync(service, sourceId).ConfigureAwait(false);
                throw new InvalidOperationException(L.F($"{fallback.Message}\n官方转换器原文：{original}"), fallback);
            }
        }
        catch when (imported)
        {
            await TryRemoveFromLibraryAsync(service, sourceId).ConfigureAwait(false);
            throw;
        }

        async Task<IReadOnlyList<string>> Fallback(string reason, string? selected = null)
        {
            progress.Report(new(L.F($"{reason}，改用 IAS 打包生成配套包…"), null, null, true));
            var warnings = await PackageRegisterAndEnableAsync(service, storage, officialDirectory, selected ?? input, IasDropItemKind.PatchMod,
                name, null, null, [], selected is not null || rootPatchesOnly, progress, verify, ct).ConfigureAwait(false);
            return [L.F($"『{name}』{reason}，已改用 IAS 打包生成配套包。"), .. warnings];
        }
    }

    internal static async Task<int[]> SelectStaticChoicesAsync(string name, IReadOnlyList<IasStaticChoice> groups,
        IasOptionChooser? choose, CancellationToken ct)
    {
        if (choose is null || groups.Count == 0) return new int[groups.Count];
        var options = groups.SelectMany(group => group.Labels.Select((label, i) =>
            new IasConversionOption($"{group.Index}.{i}", label,
                [.. Enumerable.Range(0, group.Labels.Length).Where(j => j != i).Select(j => $"{group.Index}.{j}")])
            { GroupTitle = group.Title, ParentKey = $"group-{group.Index}", Exclusive = true })).ToArray();
        var selection = await choose(new(name, L.T("确认固定外观"), options, false, groups.Select(g => $"{g.Index}.0").ToArray())
        {
            Description = L.T("已预选各组首项，可直接确认。独立模型部件在游戏内按 F4 切换，共用材质和不可独立切换的选项在这里选定。")
        }, ct).ConfigureAwait(false) ?? throw new OperationCanceledException(L.T("已跳过这个 Mod。"));
        var selected = selection.ToHashSet(StringComparer.Ordinal);
        if (selection.Length != groups.Count || groups.Any(g => options.Count(o =>
                o.ParentKey == $"group-{g.Index}" && selected.Contains(o.Key)) != 1))
            throw new InvalidDataException(L.T("固定外观每组需要选一项。"));
        return groups.Select(g => Enumerable.Range(0, g.Labels.Length).Single(i => selected.Contains($"{g.Index}.{i}"))).ToArray();
    }

    /// <summary>
    /// 用我们的打包把输入（源模型 / 求生 VPK / 普通补丁目录）打成主包 + 配套包，再走共用的登记 + 转换 + 启用。
    /// IAS 2.0 使用当前安装客户端的 Worker 打包并转换。
    /// </summary>

    private async Task<IReadOnlyList<string>> PackageRegisterAndEnableAsync(IasDeploymentService service, StoragePaths storage,
        string officialDirectory, string input, IasDropItemKind kind, string name, IasVpkTargets? targets, string? sdk,
        IReadOnlyList<string> materialVpks, bool rootPatchesOnly, IProgress<IasPageProgress> progress,
        Func<LibrarySnapshot, CancellationToken, Task> verify, CancellationToken ct, string? modelStem = null,
        IReadOnlyList<IasPmxAccessory>? pmxAccessories = null, PreviewSelection? selection = null,
        Func<IReadOnlySet<int>?, IasSourceRecipe>? recipe = null)
    {
        var stage = ConversionStage(storage);
        try
        {
            IasPackagingResult converted;
            if (OfficialPackaging is { } package)
                converted = await package(new(input, kind, name, targets, materialVpks, rootPatchesOnly)
                    { ModelStem = modelStem, PmxAccessories = pmxAccessories ?? [] }, ct)
                    .ConfigureAwait(false);
            else
            {
                converted = await PackageAsync(service, storage, stage, officialDirectory, input, kind, progress, ct, name, sdk, targets,
                    materialVpks, rootPatchesOnly, preflight: false, modelStem, pmxAccessories, selection).ConfigureAwait(false);
            }
            if (!converted.IsSuccess && converted.MissingSlotArchive is { } missing)
                throw new IasVpkAllocation.MissingSlotException(missing, string.Join(L.T("；"), converted.Errors));
            if (!converted.IsSuccess) throw new InvalidDataException(string.Join(L.T("；"), converted.Errors));
            Probe?.Packaged(converted);
            IasTiming.Diagnostic($"打包完成 {name} SDK={sdk} 材质={string.Join("、", materialVpks.Select(Path.GetFileName))} " +
                $"选项={modelStem} 配件={System.Text.Json.JsonSerializer.Serialize(pmxAccessories)}");
            progress.Report(new(L.F($"正在用官方转换器转换「{name}」…"), null, null, true));
            var registered = Guid.Empty;
            var warning = await RegisterAndEnableOfficialAsync(service, officialDirectory, async () =>
            {
                var role = await service.RegisterOfficialLibraryRoleAsync(
                    [converted.MainModZip!, converted.CompanionZip!], name, ct, verify).ConfigureAwait(false);
                registered = role.ModId;
                return role;
            }, ct, DescribeOrigin(input, kind)).ConfigureAwait(false);
            if (recipe is not null)
                service.WriteSourceRecipe(registered, recipe(selection?.Included) with { Parts = SavedParts(selection?.Parts) });
            return warning is null ? converted.Warnings : [.. converted.Warnings, warning];
        }
        catch (Exception error)
        {
            IasTiming.MarkFailure(error, "打包角色");
            throw;
        }
        finally { IasFileTree.Delete(stage); }
    }

    /// <summary>「从库里选」在两种模式下的共同入口：库里的源模型 Mod 走源模型流程，普通护甲 Mod 直接以库条目为源转换。</summary>
    internal async Task<IasOperationResult> AddLibraryModAsync(IasDeploymentService service, StoragePaths storage, bool official,
        ModNode node, IasLibraryModFacts facts, string input, IProgress<IasPageProgress> progress, CancellationToken ct,
        IasVpkTargets? vpkTargets, Func<LibrarySnapshot, CancellationToken, Task> verifyNode)
    {
        if (facts.Error is not null) throw new InvalidOperationException(facts.Error);
        if (facts.UsesOriginal)
        {
            var sources = facts.SourcePackages ?? facts.SourceVpks;
            var result = official
                ? await AddInOfficialModeAsync(service, storage, sources, progress, ct, vpkTargets,
                    node.Metadata.Name, verifyNode).ConfigureAwait(false)
                : await AddDroppedAsync(service, storage, sources, progress, ct, vpkTargets,
                    node.Metadata.Name, verifyNode).ConfigureAwait(false);
            return result.Success ? result with { Message = official ? L.T("角色已转换并启用。") : L.T("角色已转换并安装到 IAS。") } : result;
        }
        var officialDirectory = official ? await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false) : null;
        return await ConvertLibraryPatchesAsync(service, storage, node, facts, input, progress, ct, verifyNode,
            officialDirectory).ConfigureAwait(false);
    }

    private async Task<IasOperationResult> ConvertLibraryPatchesAsync(IasDeploymentService service, StoragePaths storage,
        ModNode node, IasLibraryModFacts facts, string input, IProgress<IasPageProgress> progress, CancellationToken ct,
        Func<LibrarySnapshot, CancellationToken, Task> verifyNode, string? officialDirectory)
    {
        // 只有原生普通包声明的选项走原清单流程。其余只暂存已核对的载荷，避免递归纳入备份或重复的生成层。
        var scoped = facts.IsBody || facts.HasConversionReport ||
            !File.Exists(Path.Combine(input, "manifest.json")) && (officialDirectory is null || node.Children.Count == 0);
        var stage = ConversionStage(storage);
        try
        {
            var patchInput = scoped ? PreparePatchInput(facts.Files.ToDictionary(file => Path.GetFileName(file),
                StringComparer.OrdinalIgnoreCase), stage, ct) : input;
            if (officialDirectory is not null)
            {
                var warnings = await ConvertOfficialPatchAsync(service, storage, officialDirectory, patchInput,
                    node.Metadata.Name, null, scoped, progress, verifyNode, ct, node.Id).ConfigureAwait(false);
                return new(true, L.T("角色已转换并启用。"), warnings);
            }
            var origin = await IasSourceStamp.CaptureAsync(input, L.T("模组库中的普通 Mod"), ct).ConfigureAwait(false);
            var legacyWarnings = await ConvertAndAddAsync(service, storage, patchInput, IasDropItemKind.PatchMod,
                progress, ct, node.Metadata.Name, verifyOrigin: async (current, token) =>
                {
                    await verifyNode(current, token).ConfigureAwait(false);
                    await origin.VerifyAsync(token).ConfigureAwait(false);
                }, rootPatchesOnly: scoped).ConfigureAwait(false);
            return new(true, L.T("角色已转换并安装到 IAS。"), legacyWarnings);
        }
        finally { IasFileTree.Delete(stage); }
    }

    /// <summary>
    /// 拖入与「从库里选」共用的添加流程。<paramref name="libraryName"/> 非空表示输入来自库里的求生 VPK Mod：
    /// 角色用 Mod 自己的名字；<paramref name="verifyLibrary"/> 在发布前再核一次库里那个 Mod 没被改动。
    /// </summary>
    internal async Task<IasOperationResult> AddDroppedAsync(IasDeploymentService service, StoragePaths storage,
        IReadOnlyList<string> paths, IProgress<IasPageProgress> progress, CancellationToken ct, IasVpkTargets? vpkTargets,
        string? libraryName = null, Func<LibrarySnapshot, CancellationToken, Task>? verifyLibrary = null)
    {
        EnsureEnabledForAdd(service, await service.LoadModsAsync(ct).ConfigureAwait(false));
        using var workspace = new IasDropWorkspace();
        var (inputs, origins) = await ReadDropInputsAsync(workspace, paths, progress, ct).ConfigureAwait(false);
        Probe?.Inspected(inputs);
        var (direct, halfDropHint) = PartitionDirectInputs(inputs);
        if (halfDropHint is not null && direct.Count == inputs.Count)
            return new(false, halfDropHint, []);

        var warnings = new List<string>();
        var pairFailed = false;
        var (conversions, noModels) = PlanDropConversions(inputs.Except(direct), origins, libraryName, warnings, progress, ct);
        if (verifyLibrary is not null) VerifyLibraryConversion(paths, direct, conversions);
        var prepareTargets = new Lazy<Task<(string? Sdk, Exception? Error, IasVpkTargetCatalog? Catalog, IasVpkTargets? Targets)>>(
            () => PrepareVpkTargetsAsync(service, storage, vpkTargets, progress, ct));

        ct.ThrowIfCancellationRequested();
        var count = 0;
        IasOperationResult? directResult = null;
        if (direct.Count != 0 && halfDropHint is null)
        {
            progress.Report(new(L.T("正在添加 IAS 主包与配套包…"), null, null, true));
            try
            {
                var added = await service.AddPreparedAsync(direct, ct, async (_, token) =>
                {
                    foreach (var item in direct)
                        await origins[item.OriginalPath].VerifyAsync(token).ConfigureAwait(false);
                }).ConfigureAwait(false);
                directResult = FormatDirectAdd(added);
                if (added.Disposition != IasAddDisposition.Identical) count++;
            }
            catch (Exception error) when (conversions.Count != 0 && error is not OperationCanceledException)
            {
                warnings.Add(L.F($"添加 IAS 主包与配套包失败：{error.Message}"));
                pairFailed = true;
            }
        }
        var reserved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var result = await AddDropConversionsAsync(conversions, count, warnings, noModels, async (conversion, token) =>
        {
            var name = conversion.Name ?? DropName(conversion.Path);
            string? sdk = null;
            if (!UsesVpkTargets(conversion.Kind)) return await Convert(null).ConfigureAwait(false);
            var (resolvedSdk, vpkSetupError, vpkCatalog, resolvedTargets) = await prepareTargets.Value.ConfigureAwait(false);
            sdk = resolvedSdk;
            if (vpkSetupError is not null) throw new InvalidDataException(vpkSetupError.Message, vpkSetupError);
            var occupancy = await service.GetArchiveOccupancyAsync(token).ConfigureAwait(false);
            return await IasVpkAllocation.ConvertAsync((resolvedTargets ?? vpkTargets)!, vpkCatalog!, occupancy, reserved, name, Convert)
                .ConfigureAwait(false);

            Task<IReadOnlyList<string>> Convert(IasVpkTargets? targets) =>
                ConvertAndAddAsync(service, storage, conversion.Path, conversion.Kind, progress, token, name,
                    sdk, targets, async (current, commitToken) =>
                {
                    if (verifyLibrary is not null) await verifyLibrary(current, commitToken).ConfigureAwait(false);
                    foreach (var origin in conversion.Origins)
                        await origin.VerifyAsync(commitToken).ConfigureAwait(false);
                }, conversion.MaterialVpks, modelStem: conversion.ModelStem);
        }, ct, OptionChooser).ConfigureAwait(false);
        if (pairFailed) result = result with { HasAddFailure = true };
        if (directResult is not null)
            result = directResult with
            {
                Warnings = result.Warnings,
                HasAddFailure = result.HasAddFailure,
                SkipLibraryReload = directResult.SkipLibraryReload && count == 0 && !result.Success,
                Message = result.Success && conversions.Count > 0
                    ? $"{directResult.Message} {result.Message}" : directResult.Message
            };
        if (halfDropHint is null) return result;
        if (result.Success) return result with { Warnings = [halfDropHint, .. result.Warnings] };
        return result with
        {
            Message = halfDropHint,
            Warnings = result.Warnings.Contains(result.Message) ? result.Warnings : [result.Message, .. result.Warnings]
        };
    }

    // 防止读取期间换包导致共享拖入流程重新分类，或在分组时丢失已确认的材质。
    private static void VerifyLibraryConversion(IReadOnlyList<string> paths, IReadOnlyList<IasInputContents> direct,
        IReadOnlyList<DropConversion> conversions)
    {
        if (direct.Count != 0 || conversions.Count != 1 || paths.Count == 0)
            throw new InvalidOperationException(IasLibraryInput.Changed);
        var conversion = conversions[0];
        var expected = SourcePackageFiles.IsVpk(paths[0]) ? IasDropItemKind.L4d2Vpk : IasDropItemKind.SourceModel;
        // 散装 PMX 在工作目录打成 ZIP 后才交给转换器。
        if (conversion.Kind != expected || !PmxSourcePackage.IsLooseModel(paths[0]) &&
            !paths.SequenceEqual(conversion.MaterialVpks.Prepend(conversion.Path), StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(IasLibraryInput.Changed);
    }

    /// <summary>逐个记录拖入源并识别 / 解包，1.x 与 2.0 共用。</summary>
    private static async Task<(List<IasInputContents> Inputs, Dictionary<string, IasSourceStamp> Origins)> ReadDropInputsAsync(
        IasDropWorkspace workspace, IReadOnlyList<string> paths, IProgress<IasPageProgress> progress, CancellationToken ct)
    {
        var inputs = new List<IasInputContents>();
        var origins = new Dictionary<string, IasSourceStamp>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            progress.Report(new(L.T("正在识别 IAS 拖入文件…"), null, Path.GetFileName(path), true));
            origins[path] = await IasTiming.MeasureAsync("记录拖入源",
                () => IasSourceStamp.CaptureAsync(path, L.F($"拖入源「{Path.GetFileName(path)}」"), ct)).ConfigureAwait(false);
            inputs.Add(await IasTiming.MeasureAsync("识别与解包拖入文件",
                () => workspace.InspectAsync(path, ct)).ConfigureAwait(false));
        }
        return (inputs, origins);
    }

    /// <summary>
    /// 把拖入项分成「IAS 主包 + 配套包」（直接添加）和其余需要转换的输入。
    /// 只有主包或只有配套包时返回对应的半包提示。
    /// </summary>
    internal static (List<IasInputContents> Direct, string? HalfDropHint) PartitionDirectInputs(
        IReadOnlyList<IasInputContents> inputs)
    {
        var hasCompanion = inputs.Any(item => item.Companions.Count != 0);
        var direct = inputs.Where(item => item.Companions.Count != 0 ||
            (hasCompanion ? item.HasNamedMain : item.HasExplicitMain)).ToList();
        if (hasCompanion && direct.All(item => item.Main.Count == 0))
            direct.AddRange(inputs.Where(item => item.Main.Count != 0));
        var halfDropHint = hasCompanion && direct.All(item => item.Main.Count == 0)
            ? IasPackageDetector.MissingMainHint
            : !hasCompanion && direct.Count != 0 ? IasPackageDetector.MissingCompanionHint : null;
        return (direct, halfDropHint);
    }

    /// <summary>把需要转换的输入变成转换清单：普通补丁目录、源模型文件、按主体分组的求生 VPK。</summary>
    internal static (List<DropConversion> Conversions, string? NoModels) PlanDropConversions(
        IEnumerable<IasInputContents> rest, IReadOnlyDictionary<string, IasSourceStamp> origins, string? libraryName,
        List<string> warnings, IProgress<IasPageProgress> progress, CancellationToken ct)
    {
        var conversions = new List<DropConversion>();
        var vpkOrigins = new Dictionary<string, IasInputContents>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in rest)
        {
            if (item.Main.Count != 0)
                conversions.AddRange(item.Main.Select(path => new DropConversion(
                    path, IasDropItemKind.PatchMod, DropName(item.OriginalPath), [origins[item.OriginalPath]], [])));
            else if (item.Vpks.Count != 0)
            {
                foreach (var path in item.Vpks)
                    vpkOrigins.TryAdd(Path.GetFullPath(path), item);
            }
            else if (item.Sources.Count == 0)
                warnings.Add(L.F($"已跳过不支持的文件：{Path.GetFileName(item.OriginalPath)}"));
            // 源模型由源文件或 GMod 插件根目录提供，不做 VPK 分组。
            foreach (var path in item.Sources)
            {
                var sourceName = Directory.Exists(path)
                    ? item.Sources.Count == 1 ? DropName(item.OriginalPath) : Path.GetFileName(path)
                    : IasPackageDetector.SourceDisplayName(path);
                var name = libraryName is null ? sourceName
                    : item.Sources.Count == 1 && item.Vpks.Count == 0 ? libraryName : L.F($"{libraryName}（{sourceName}）");
                conversions.Add(new(path, IasDropItemKind.SourceModel, name, [origins[item.OriginalPath]], []));
            }
        }

        string? noModels = null;
        if (vpkOrigins.Count != 0)
        {
            ct.ThrowIfCancellationRequested();
            progress.Report(new(L.T("正在分组并去重 IAS 模型…"), null, null, true));
            var plan = IasTiming.Measure("规划 IAS VPK 主体组", () => PlanDroppedVpks([.. vpkOrigins.Keys], warnings));
            noModels = plan.NoModelsMessage;
            var sharedNames = plan.Groups.GroupBy(group => group.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var group in plan.Groups)
            {
                var item = vpkOrigins[group.ModelVpkPath];
                var name = sharedNames.Contains(group.DisplayName)
                    ? L.F($"{group.DisplayName}（{Path.GetFileName(Path.GetDirectoryName(group.ModelVpkPath))}）")
                    : libraryName is not null ? (plan.Groups.Count == 1 ? libraryName : L.F($"{libraryName}（{group.DisplayName}）"))
                    : item.Vpks.Count == 1 ? DropName(item.OriginalPath) : group.DisplayName;
                // 跨拖入项借用材质时，发布前也要复核材质的原始文件或压缩包。
                var stamps = group.MaterialVpkPaths.Prepend(group.ModelVpkPath)
                    .Select(path => origins[vpkOrigins[path].OriginalPath]).Distinct().ToArray();
                conversions.Add(new(group.ModelVpkPath, IasDropItemKind.L4d2Vpk, name, stamps, group.MaterialVpkPaths)
                {
                    VariantGroup = sharedNames.Contains(group.DisplayName) ? (item.OriginalPath, group.DisplayName.ToUpperInvariant()) : null
                });
            }
        }
        return (conversions, noModels);
    }

    /// <summary>取 AQ SDK、读出可用底子（身体 / 头盔归档）并解析用户选择。失败只记下，由每个转换项报告。</summary>
    private async Task<(string? Sdk, Exception? Error, IasVpkTargetCatalog? Catalog, IasVpkTargets? Targets)> PrepareVpkTargetsAsync(
        IasDeploymentService service, StoragePaths storage, IasVpkTargets? vpkTargets, IProgress<IasPageProgress> progress,
        CancellationToken ct)
    {
        string? sdk = null;
        IasVpkTargetCatalog? vpkCatalog = null;
        var stage = ConversionStage(storage);
        try
        {
            if (vpkTargets?.Error is { } targetError) throw new InvalidDataException(targetError);
            progress.Report(new(L.T("正在检查 IAS 底子装备…"), null, null, true));
            sdk = Probe?.Sdk ?? await IasTiming.MeasureAsync("获取 AQ SDK",
                () => IasAqSdk.GetAsync(storage, stage, ct, http)).ConfigureAwait(false);
            IasTiming.Diagnostic($"SDK={sdk} 游戏数据={Probe?.GameData ?? service.GameData} 手动护甲={vpkTargets?.Body} 手动头盔={vpkTargets?.Helmet}");
            var targets = await IasTiming.MeasureAsync("查找可用 IAS 底子",
                () => IasPackagingService.GetVpkTargetsAsync(sdk, Probe?.GameData ?? service.GameData, ct)).ConfigureAwait(false);
            var catalog = await IasEquipmentCatalog.ReadAsync(storage, ct).ConfigureAwait(false);
            vpkCatalog = new(catalog.ByArchive(false, targets.BodyArchives), catalog.ByArchive(true, targets.HelmetArchives));
            var preferred = new IasVpkTargets(
                vpkTargets?.Body ?? vpkCatalog.Armor.FirstOrDefault()?.Primary?.ArchiveId,
                vpkTargets?.Helmet ?? vpkCatalog.Helmet.FirstOrDefault()?.Primary?.ArchiveId);
            return (sdk, null, vpkCatalog, IasVpkTargets.Resolve(preferred, targets));
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return (sdk, error, vpkCatalog, null);
        }
        finally { IasFileTree.Delete(stage); }
    }

    private static IasOperationResult FormatDirectAdd(IasAddResult added)
    {
        var (role, disposition, conflict) = added;
        if (added.Retarget is { } change)
        {
            var message = disposition == IasAddDisposition.Installed
                ? L.F($"『{role.Name}』的原护甲 {change.Armor.OriginalName} 被{Names(change.Occupants)}占用，已换到 {change.Armor.CurrentName} 并启用。")
                : L.F($"已把『{role.Name}』从 {change.From} 换到 {change.Armor.CurrentName}") +
                    (change.ReturnedToOriginal ? L.T("（换回了原护甲）") : "") +
                    (change.Occupants.Length == 0 ? L.T("。") : L.F($"，并停用了{Names(change.Occupants)}。"));
            return new(true, message, []) { RetargetRoleId = role.Id, FlashRoleId = role.Id };
        }
        return disposition switch
        {
            IasAddDisposition.Identical => new(true, L.F($"『{role.Name}』已经装过了，内容一样，没有再装。"), [])
            {
                Warning = true, FlashRoleId = role.Id, SkipLibraryReload = true
            },
            IasAddDisposition.Updated when added.RetargetHint is { } hint =>
                new(true, L.F($"已更新『{role.Name}』。{hint}。{(conflict is null ? "" : L.F($"已装好，但没启用：{conflict.Hint}。"))}"), [])
                {
                    Warning = true, UpdatedRoleId = role.Id, FlashRoleId = role.Id,
                    SwapRoleId = conflict is null ? null : role.Id
                },
            IasAddDisposition.Updated => new(true, L.F($"已更新『{role.Name}』，启用状态和设置保持不变。"), [])
            {
                UpdatedRoleId = role.Id, FlashRoleId = role.Id
            },
            IasAddDisposition.InstalledDisabled => new(true, L.F($"已装好，但没启用：{conflict!.Hint}") +
                (added.RetargetHint is { } reason ? L.F($"，{reason}。") : L.T("。")), [])
            {
                Warning = true, SwapRoleId = role.Id
            },
            _ => new(true, L.F($"已添加『{role.Name}』。"), [])
        };

        static string Names(IEnumerable<string> names) => string.Join(L.T("、"), names.Select(name => L.F($"『{name}』")));
    }

    public Task<IasRetargetAnalysis> GetRetargetChoicesAsync(string characterId, CancellationToken ct) =>
        Task.Run(async () =>
        {
            var service = Open(getPaths());
            if (!TryOfficialId(characterId, out var source)) return await service.GetRetargetChoicesAsync(characterId, ct).ConfigureAwait(false);
            var tools = await service.EnsurePackagingToolsAsync(null, ct).ConfigureAwait(false);
            return await service.GetOfficialRetargetChoicesAsync(source, tools, ct).ConfigureAwait(false);
        }, ct);

    public Task<IasOperationResult> RetargetAsync(string characterId, IasRetargetChoice choice, IProgress<IasPageProgress> progress,
        CancellationToken ct) =>
        ExecuteAsync(L.T("正在换护甲…"), progress, ct, async (service, _) =>
        {
            if (!TryOfficialId(characterId, out var source))
                return FormatDirectAdd(await service.RetargetAsync(characterId, choice.Archive, ct, choice.OccupantIds).ConfigureAwait(false));
            var tools = await service.EnsurePackagingToolsAsync(new ProgressAdapter(progress), ct).ConfigureAwait(false);
            var message = await service.RetargetOfficialRoleAsync(source, choice.Archive, getOfficialDirectory?.Invoke(), tools,
                choice.OccupantIds, ct).ConfigureAwait(false);
            return new IasOperationResult(true, message, []) { FlashRoleId = characterId };
        }, keepErrorMessage: true);

    /// <summary>求生 VPK 与其它源模型共用同一套底子（身体 / 头盔归档）分配。</summary>
    internal static bool UsesVpkTargets(IasDropItemKind kind) => kind is IasDropItemKind.L4d2Vpk or IasDropItemKind.SourceModel;

    internal sealed record DropConversion(string Path, IasDropItemKind Kind, string? Name,
        IReadOnlyList<IasSourceStamp> Origins, IReadOnlyList<string> MaterialVpks)
    {
        public (string Source, string Model)? VariantGroup { get; init; }
        public string? ModelStem { get; init; }
        public IasReadyInput[]? ReadyBatch { get; init; }
        public bool StockOriginal { get; init; }
        public IReadOnlyList<IasPmxAccessory> PmxAccessories { get; init; } = [];
    }

    internal static (IReadOnlyList<VpkModelGroup> Groups, string? NoModelsMessage) PlanDroppedVpks(
        IReadOnlyList<string> paths, List<string> warnings) => PlanDroppedVpks(paths, warnings, out _);

    internal static (IReadOnlyList<VpkModelGroup> Groups, string? NoModelsMessage) PlanDroppedVpks(
        IReadOnlyList<string> paths, List<string> warnings, out bool onlyMaterials)
    {
        onlyMaterials = false;
        var plan = VpkImportPlanner.Plan(paths);
        var byPath = plan.Candidates.ToDictionary(c => c.VpkPath, StringComparer.OrdinalIgnoreCase);
        var groups = new List<VpkModelGroup>();
        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in plan.Groups)
        {
            var model = byPath[group.ModelVpkPath];
            if (model.IsInfected && plan.Groups.Any(other =>
                byPath[other.ModelVpkPath].IsSurvivor &&
                other.MaterialVpkPaths.Intersect(group.MaterialVpkPaths, StringComparer.OrdinalIgnoreCase).Any() &&
                model.OwnedMaterialNames.All(name => byPath[other.ModelVpkPath].OwnedMaterialNames.Contains(name, StringComparer.OrdinalIgnoreCase))))
            {
                warnings.Add(L.F($"已跳过「{group.DisplayName}」的感染者版本，优先使用同套材质的生还者主体。"));
                continue;
            }
            var layers = SelectVpkLayers(group, byPath, warnings);
            selected.UnionWith(layers);
            groups.Add(group with { MaterialVpkPaths = layers });
        }
        var unassigned = plan.UnassignedMaterials.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in plan.Candidates)
        {
            if (selected.Contains(candidate.VpkPath)) continue;
            var reason = candidate.Kind switch
            {
                VpkImportKind.ComponentSwitch => L.T("没有匹配主体的组件材质（$no_draw）。"),
                VpkImportKind.MaterialVariant => L.T("贴图或渲染参数覆盖，无法直接作为显隐开关。"),
                _ => candidate.SkipReason
            };
            if (unassigned.Contains(candidate.VpkPath))
                reason = L.T("找不到使用这份材质的角色主体。");
            if (reason is not null)
                warnings.Add(L.F($"已跳过「{DescribeDropVpk(candidate.VpkPath)}」：{reason}"));
        }
        if (groups.Count != 0)
            return (groups, null);
        onlyMaterials = plan.Candidates.All(candidate => !candidate.HasModelContent
            && candidate.Kind is VpkImportKind.Material or VpkImportKind.ComponentSwitch or VpkImportKind.MaterialVariant);
        return ([], onlyMaterials
            ? L.T("拖入的 VPK 只有材质包，没有角色模型。请将模型 VPK 一并拖入。")
            : L.T("拖入的 VPK 中没有可转换的 IAS 角色模型，请查看详情。"));
    }

    private static string[] SelectVpkLayers(VpkModelGroup group,
        Dictionary<string, VpkImportCandidate> candidates, List<string> warnings)
    {
        var model = candidates[group.ModelVpkPath];
        var layers = group.MaterialVpkPaths.ToList();
        // 有基础包和同目录编号组件时才采用组合包约定，单独拖入的覆盖仍走原逻辑。
        foreach (var folder in group.MatchedProviders.GroupBy(Path.GetDirectoryName, StringComparer.OrdinalIgnoreCase))
        {
            var bases = folder.Where(path => layers.Contains(path) &&
                Path.GetFileNameWithoutExtension(path).Contains("基础材质", StringComparison.Ordinal)).ToArray();
            if (bases.Length != 1) continue;
            var components = folder.Where(path => candidates[path].Kind is VpkImportKind.Material or VpkImportKind.MaterialVariant)
                .Select(path => (Path: path, Match: System.Text.RegularExpressions.Regex.Match(
                    Path.GetFileNameWithoutExtension(path), @"组件材质\s*([a-zA-Z])([0-9]+)")))
                .Where(item => item.Match.Success).ToArray();
            if (components.Length == 0) continue;
            layers.RemoveAll(path => components.Any(item => item.Path == path) ||
                (path != bases[0] && Path.GetRelativePath(folder.Key!, path).Split(Path.DirectorySeparatorChar)
                    .Any(part => part.StartsWith("可选项", StringComparison.Ordinal))));
            var defaults = new List<string>();
            foreach (var family in components.GroupBy(item => item.Match.Groups[1].Value, StringComparer.OrdinalIgnoreCase))
            {
                var first = family.OrderBy(item => item.Match.Groups[2].Length)
                    .ThenBy(item => item.Match.Groups[2].Value, StringComparer.Ordinal).First();
                layers.Add(first.Path);
                defaults.Add(first.Match.Groups[1].Value + first.Match.Groups[2].Value);
            }
            warnings.Add(L.F($"「{group.DisplayName}」默认使用基础材质和 {string.Join(L.T("、"), defaults)}，未叠加可选配色。"));
        }
        layers.AddRange(group.MatchedProviders.Where(path => candidates[path].Kind == VpkImportKind.ComponentSwitch &&
            candidates[path].OwnedMaterialNames.Any(name => model.OwnedMaterialNames.Contains(name, StringComparer.OrdinalIgnoreCase))));
        return layers.ToArray();
    }

    private static string DescribeDropVpk(string path) =>
        Path.Combine(Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty, Path.GetFileName(path));

    private static string DropName(string path) => Directory.Exists(path)
        ? Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) : Path.GetFileNameWithoutExtension(path);

    internal static async Task<IasOperationResult> AddDropConversionsAsync(IReadOnlyList<DropConversion> conversions,
        int count, List<string> warnings, string? noModels,
        Func<DropConversion, CancellationToken, Task<IReadOnlyList<string>>> convert, CancellationToken ct,
        IasOptionChooser? optionChooser = null, bool selectPmxAccessories = false)
    {
        string? firstFailure = null;
        var originals = 0;
        var downloadFailed = false;
        var skipped = 0;
        // Same-named VPKs in sibling folders can be different versions of one model.
        // Ask once before reserving equipment. Keep independent drops and distinct roles separate.
        var variants = conversions.Where(item => item.VariantGroup is not null).ToLookup(item => item.VariantGroup);
        var excluded = new HashSet<DropConversion>();
        foreach (var conversion in conversions)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (optionChooser is not null && conversion.VariantGroup is { } group)
                {
                    var versions = variants[group];
                    if (ReferenceEquals(versions.First(), conversion) && versions.Count() > 1)
                    {
                        var options = versions.Select((item, i) => new IasConversionOption(
                            i.ToString(CultureInfo.InvariantCulture), item.Name ?? DescribeDropVpk(item.Path))
                            { ParentKey = "versions", GroupTitle = L.T("模型版本") }).ToArray();
                        var prompt = new IasOptionPrompt(DropName(group.Source), L.T("选择要安装的模型版本"), options, false, [])
                        {
                            Description = L.T("通常只需选一个。多选会分别安装角色、占用不同底子，并分别检查 F4 差分容量。")
                        };
                        excluded.UnionWith(versions);
                        var picked = await optionChooser(prompt, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        foreach (var (item, option) in versions.Zip(options))
                            if (picked is not null && picked.Contains(option.Key)) excluded.Remove(item);
                    }
                    if (excluded.Contains(conversion))
                    {
                        skipped++;
                        continue;
                    }
                }
                var selected = await SelectSourceModelAsync(conversion, optionChooser, ct, selectPmxAccessories).ConfigureAwait(false);
                if (selected is null)
                {
                    warnings.Add(L.F($"已跳过「{conversion.Name ?? DropName(conversion.Path)}」。"));
                    skipped++;
                    continue;
                }
                warnings.AddRange(await convert(selected, ct).ConfigureAwait(false));
                if (selected.StockOriginal) originals++;
                else count += selected.ReadyBatch?.Length ?? 1;
            }
            catch (PreviewSkippedException)
            {
                warnings.Add(L.F($"已跳过「{conversion.Name ?? DropName(conversion.Path)}」的预览容量调整。"));
                skipped++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (IasDownloadFailure.Is(error)) downloadFailed = true;
                var source = conversion.Kind == IasDropItemKind.L4d2Vpk ? DescribeDropVpk(conversion.Path)
                    : Directory.Exists(conversion.Path) ? conversion.Name ?? DropName(conversion.Path) : Path.GetFileName(conversion.Path);
                var failure = L.F($"添加「{source}」失败：{error.Message}");
                IasTiming.ReportFailure(error);
                firstFailure ??= failure;
                warnings.Add(failure);
            }
        }
        if (originals > 0)
        {
            var roles = count > 0 ? L.F($"另添加 {count} 个 IAS 角色。") : "";
            return new(true, L.F($"已将 {originals} 个普通护甲原包导入模组库，未转换。{roles}请在模组库启用原包并部署，重启游戏后按 F4 选择「Mod ·」外观。切换到不支持免转换幻化的版本或关闭组件后，原包仍保留，F4 幻化不可用。"), warnings) { HasAddFailure = firstFailure is not null };
        }
        if (count == 0 && skipped != 0 && firstFailure is null && noModels is null)
            throw new OperationCanceledException(L.T("已跳过来源模型转换。"), ct);
        return count == 0
            ? new(false, firstFailure ?? noModels ?? L.T("没有可安装的 IAS 角色。"), warnings) { DownloadFailed = downloadFailed, HasAddFailure = firstFailure is not null }
            : new(true, L.F($"已添加 {count} 个 IAS 角色。"), warnings) { HasAddFailure = firstFailure is not null };
    }

    private static async Task<DropConversion?> SelectSourceModelAsync(DropConversion conversion, IasOptionChooser? choose,
        CancellationToken ct, bool selectPmxAccessories)
    {
        if (conversion.Kind != IasDropItemKind.SourceModel) return conversion;
        var path = conversion.Path;
        if (SourceAssetArchive.IsBlendPath(path))
        {
            await Task.Run(BlenderLocator.Resolve, ct).ConfigureAwait(false);
            return conversion;
        }
        var pmx = SourceAssetArchive.ListPmxModels(path);
        if (pmx.Count == 1) return conversion;
        if (pmx.Count > 1)
        {
            var characters = await Task.Run(() => PmxAssetArchive.ListCharacterModels(path, ct), ct).ConfigureAwait(false);
            var choices = await Task.Run(() => PmxAssetArchive.IasCharacterChoices(path, characters, ct), ct).ConfigureAwait(false);
            if (choices.Count > 1 && choose is null) throw PmxAssetArchive.ModelSelectionRequired(choices);
            var picked = choices.Count == 1 ? choices[0] : await PickAsync(L.T("选择要转换的 PMX 角色模型。"),
                choices.Select(model => new IasConversionOption(model, model)).ToArray()).ConfigureAwait(false);
            if (picked is null) return null;
            var accessories = new List<IasPmxAccessory>();
            if (selectPmxAccessories && choose is not null)
            {
                var available = new List<IasConversionOption>
                {
                    new(nameof(IasAccessoryMount.Back), L.T("背部")),
                    new(nameof(IasAccessoryMount.Waist), L.T("后腰")),
                    new(nameof(IasAccessoryMount.Head), L.T("头顶")),
                    new(nameof(IasAccessoryMount.LeftHand), L.T("左手")),
                    new(nameof(IasAccessoryMount.RightHand), L.T("右手")),
                    new("skip", L.T("跳过配件"))
                };
                foreach (string accessory in pmx.Except(characters, StringComparer.Ordinal))
                {
                    if (available.Count <= 1) break;
                    var mount = await PickAsync(L.F($"选择配件「{Path.GetFileNameWithoutExtension(accessory)}」的挂点。"), available,
                        L.T("配件默认关闭，可在游戏 F4 的「差分选择」中打开。"))
                        .ConfigureAwait(false);
                    if (mount is null) return null;
                    if (mount == "skip") continue;
                    accessories.Add(new(accessory, Enum.Parse<IasAccessoryMount>(mount)));
                    available.RemoveAll(option => option.Key == mount);
                }
            }
            return conversion with { ModelStem = picked, PmxAccessories = accessories };
        }
        var avatars = await Task.Run(() => SourceAssetArchive.ListAvatarModels(path), ct).ConfigureAwait(false);
        if (avatars.Count > 1)
        {
            if (choose is null) throw new InvalidDataException(L.T("此角色包包含多个角色模型，请在 IAS 页选择一个模型后转换。"));
            var repeated = avatars.GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var model = await PickAsync(L.T("选择要转换的角色模型。"), avatars.Select(item => new IasConversionOption(item,
                repeated.Contains(Path.GetFileNameWithoutExtension(item)) ? item : Path.GetFileNameWithoutExtension(item))).ToArray())
                .ConfigureAwait(false);
            return model is null ? null : conversion with { ModelStem = model };
        }
        if (!path.EndsWith(".gma", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(path)) return conversion;
        var models = SourceAssetArchive.GetGmodPlayerModels(path);
        if (models.Count == 0) return conversion;
        if (models.Count == 1) return conversion with { ModelStem = models[0].Path };
        if (choose is null) throw new InvalidDataException(L.T("此 GMod 包包含多个玩家模型，请在 IAS 页选择一个模型后转换。"));

        var duplicateNames = models.GroupBy(model => model.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var options = models.Select(model => new IasConversionOption(model.Path,
            duplicateNames.Contains(model.Name) ? L.F($"{model.Name}（{model.Path}）") : model.Name)).ToArray();
        var selected = await PickAsync(L.T("选择要转换的 GMod 玩家模型。"), options).ConfigureAwait(false);
        return selected is null ? null : conversion with { ModelStem = selected };

        async Task<string?> PickAsync(string reason, IReadOnlyList<IasConversionOption> candidates, string? description = null)
        {
            var prompt = new IasOptionPrompt(conversion.Name ?? DropName(path), reason, candidates, false, [])
            {
                SingleChoice = true,
                Description = description
            };
            var selection = await choose!(prompt, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (selection is null) return null;
            if (selection.Length != 1 || !candidates.Any(candidate => candidate.Key == selection[0]))
                throw new InvalidDataException(L.T("请选择一个有效的来源模型。"));
            return selection[0];
        }
    }

    public Task<IasOperationResult> AddFromLibraryAsync(IasLibraryCandidate selected, IProgress<IasPageProgress> progress, CancellationToken ct,
        IasVpkTargets? vpkTargets = null) =>
        ExecuteAsync(L.T("从 Mod 库添加 IAS 角色"), progress, ct, async (service, paths) =>
        {
            var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
            var official = service.FindOfficialBootstrap(snapshot) is not null;
            if (!official) EnsureEnabledForAdd(service, snapshot);
            if (!selected.IsConvertible || selected.Input is not { } expected ||
                !Guid.TryParse(selected.ModId, out var id) || !snapshot.Nodes.TryGetValue(new(id), out var node) ||
                node.Metadata.Kind != ModNodeKind.Standard || service.ManagedModId == id ||
                service.GetRoles().Any(role => role.ModIds.Contains(id)) ||
                official && service.ReadOfficialRoles(snapshot, ct).Any(role => role.SourceId == id || role.Mod.Id.Value == id))
                throw new InvalidOperationException(IasLibraryInput.Changed);
            var input = IasFileTree.Under(paths.ModsDirectory, node.RelativePath);
            var facts = await IasLibraryCandidateReader.InspectAsync(input, ct).ConfigureAwait(false);
            expected.Verify(facts);
            if (facts.Source == IasLibrarySource.Standard && IasDeploymentService.StockEnabled(snapshot))
                throw new InvalidOperationException(StockHint);
            if (!facts.UsesOriginal)
            {
                await using var reader = CoreServices.CreateModInformationReader();
                await using var center = CoreServices.CreateModInformationCenter(paths, reader);
                if (await ReadArmorAsync(node, paths, center, CoreServices.CreateModAssetSummaryProjector(paths, center), ct)
                    .ConfigureAwait(false) is null) throw new InvalidOperationException(IasLibraryInput.Changed);
            }

            async Task VerifyNode(LibrarySnapshot current, CancellationToken token)
            {
                if (!current.Nodes.TryGetValue(new(id), out var currentNode) ||
                    currentNode.RelativePath != node.RelativePath || currentNode.Metadata.Name != node.Metadata.Name ||
                    currentNode.Metadata.CreatedUtc != node.Metadata.CreatedUtc ||
                    currentNode.Metadata.ModifiedUtc != node.Metadata.ModifiedUtc)
                    throw new InvalidOperationException(IasLibraryInput.Changed);
                expected.Verify(await IasLibraryCandidateReader.InspectAsync(input, token).ConfigureAwait(false));
            }

            return await AddLibraryModAsync(service, paths, official, node, facts, input, progress, ct,
                vpkTargets, VerifyNode).ConfigureAwait(false);
        });

    private static void EnsureEnabledForAdd(IasDeploymentService service, LibrarySnapshot snapshot)
    {
        if (service.GetInstalled() is null || !service.HasManagedMod(IasDeploymentService.Active(snapshot)))
            throw new InvalidOperationException(L.T("请先在当前配置打开 IAS。"));
    }

    /// <summary>拖入的非 IAS 输入的来源名：求生 VPK / GMod / GMod 散装 / PMX / VRChat / 普通 Mod 补丁…</summary>
    private static string DescribeOrigin(string input, IasDropItemKind kind) => kind switch
    {
        IasDropItemKind.L4d2Vpk => "求生 VPK",
        IasDropItemKind.PatchMod => "普通 Mod 补丁",
        _ when Directory.Exists(input) => SourceAssetArchive.GetGmodPlayerModels(input).Count != 0 ? "GMod 散装" : "源模型目录",
        _ => IasPackageDetector.DescribeSourceFormat(input)
    };

    /// <summary>没装 IAS 1.x 时，材质默认模板从 packaging-tools 里单独取到的 ArmorAssets 读；已装则返回 null，沿用已装组件。</summary>
    private static async Task<string?> ConversionAssetsAsync(IasDeploymentService service, IProgress<IasProgress>? progress,
        CancellationToken ct) =>
        service.GetInstalled() is null ? await service.EnsurePackagingAssetsAsync(progress, ct).ConfigureAwait(false) : null;

    private static bool TryOfficialId(string characterId, out Guid source) =>
        Guid.TryParseExact(characterId.StartsWith("official:", StringComparison.Ordinal) ? characterId.AsSpan("official:".Length) : default,
            "N", out source);

    private readonly record struct ConversionSource(string Directory, string Name, double? Scale, double? HeadScale);

    /// <summary>1.x 角色读登记的源目录；2.0 角色把库里的源模型临时还原成同样的目录，用完删除。</summary>
    private static async Task<T> WithConversionSourceAsync<T>(IasDeploymentService service, StoragePaths storage, string characterId,
        string missing, Func<ConversionSource, Task<T>> use, CancellationToken ct)
    {
        if (!TryOfficialId(characterId, out var source))
        {
            var role = service.GetRoles().SingleOrDefault(item => item.Id == characterId)
                ?? throw new InvalidOperationException(missing);
            return await use(new(service.Sources(characterId), role.Name, role.ModelScaleOverride, role.StandardHeadScale)).ConfigureAwait(false);
        }
        var stage = ConversionStage(storage);
        try
        {
            var name = await service.StageOfficialSourceAsync(source, stage, ct).ConfigureAwait(false);
            return await use(new(stage, name, null, null)).ConfigureAwait(false);
        }
        finally { IasFileTree.Delete(stage); }
    }

    private static string ConversionStage(StoragePaths paths) =>
        IasFileTree.Under(paths.IasDirectory, "temp/convert-" + Guid.NewGuid().ToString("N"));

    private async Task<IReadOnlyList<string>> ConvertAndAddAsync(IasDeploymentService service, StoragePaths paths,
        string input, IasDropItemKind kind, IProgress<IasPageProgress> progress, CancellationToken ct, string? name = null,
        string? sdk = null, IasVpkTargets? vpkTargets = null,
        Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin = null, IReadOnlyList<string>? materialVpks = null,
        bool rootPatchesOnly = false, string? modelStem = null)
    {
        var stage = ConversionStage(paths);
        try
        {
            var vpk = UsesVpkTargets(kind);
            var installed = service.GetInstalled();
            var generator = service.GeneratorDirectory ?? throw new InvalidOperationException(L.T("请先安装 IAS。"));
            var converted = await PackageAsync(service, paths, stage, generator, input, kind, progress, ct, name, sdk, vpkTargets,
                materialVpks, rootPatchesOnly, preflight: true, modelStem).ConfigureAwait(false);
            if (!converted.IsSuccess) throw new InvalidDataException(string.Join(L.T("；"), converted.Errors));
            await service.AddAsync([converted.MainModZip!, converted.CompanionZip!],
                vpk ? IasRoleSource.L4d2Vpk : IasRoleSource.PatchMod, ct, async (snapshot, token) =>
                {
                    if (service.GetInstalled() != installed)
                        throw new InvalidOperationException(L.T("转换期间已安装的 IAS 组件发生变化，请重新转换。"));
                    if (verifyOrigin is not null) await verifyOrigin(snapshot, token).ConfigureAwait(false);
                }).ConfigureAwait(false);
            return converted.Warnings;
        }
        finally { IasFileTree.Delete(stage); }
    }

    /// <summary>
    /// 把一个输入（源模型 / 求生 VPK / 普通补丁目录）用 1.x 打包链路打成 IAS 主包 + 配套包。
    /// 1.x 添加（<see cref="ConvertAndAddAsync"/>）与 2.0 添加（<see cref="PackageRegisterAndEnableAsync"/>）共用，
    /// 底子归档（<paramref name="vpkTargets"/>）、材质 VPK、同名补丁规则都在这里，不在两边各写一份。
    /// </summary>
    private async Task<IasPackagingResult> PackageAsync(IasDeploymentService service, StoragePaths paths, string stage,
        string generator, string input, IasDropItemKind kind, IProgress<IasPageProgress> progress, CancellationToken ct,
        string? name, string? sdk, IasVpkTargets? vpkTargets, IReadOnlyList<string>? materialVpks, bool rootPatchesOnly,
        bool preflight, string? modelStem, IReadOnlyList<IasPmxAccessory>? pmxAccessories = null, PreviewSelection? selection = null,
        IReadOnlyList<IasPhysicsRegion>? physicsRegions = null)
    {
        var packaging = new IasPackagingService();
        var vpk = UsesVpkTargets(kind);
        var output = Path.Combine(stage, "output");
        var options = new IasPackagingOptions(output, Probe?.GameData ?? service.GameData)
        {
            AutoFitEquipment = service.FitConvertedEquipment is not null,
            FullPhysics = HighQualityPhysics,
            GeneratorDirectory = generator,
            AqSdkDirectory = sdk ?? await IasAqSdk.GetAsync(paths, stage, ct, http).ConfigureAwait(false),
            BodyArchive = vpk ? vpkTargets?.Body : null,
            HelmetArchive = vpk ? vpkTargets?.Helmet : null,
            RecordTiming = IasTiming.Record,
            TextureEncodingDevice = getTextureEncodingDevice?.Invoke(),
            BoneHashPath = File.Exists(paths.BoneHashesPath) ? paths.BoneHashesPath : null,
            L4d2Directory = Environment.GetEnvironmentVariable("HD2_L4D2_DIR"),
            MaterialVpkPaths = materialVpks ?? [],
            ModelStem = modelStem,
            PmxAccessories = pmxAccessories ?? [],
            PhysicsRegions = physicsRegions ?? [],
            Name = name ?? (Directory.Exists(input)
                ? Path.GetFileName(Path.TrimEndingDirectorySeparator(input)) : Path.GetFileNameWithoutExtension(input))
        };
        var conversionProgress = new ConversionProgress(progress);
        if (vpk)
        {
            var picks = selection ?? new PreviewSelection();
            return await PackageWithPartMenuAsync(options.Name, PartChooser, picks, (menu, handled) =>
                PackageWithPreviewRetryAsync(options.Name, OptionChooser, included =>
                    packaging.ConvertSourceAsync(input, SourceOptions(options, kind, input, included) with { PartMenu = menu },
                        conversionProgress, ct), ct, picks, handled), ct).ConfigureAwait(false);
        }
        if (!rootPatchesOnly && IasPatchManifest.Read(input, ct) is { } manifest)
        {
            Task<IasPackagingResult> PackageOptions() => packaging.ConvertPatchModAsync(input, options, conversionProgress, ct);
            return preflight
                ? await ConvertPatchWithPreflightAsync(service, manifest.DefaultFiles, options.AqSdkDirectory!, PackageOptions, ct)
                    .ConfigureAwait(false)
                : await PackageOptions().ConfigureAwait(false);
        }
        var patches = FindPatchInputs(input, ct, rootPatchesOnly);
        if (!preflight)
            return await packaging.ConvertPatchModAsync(PreparePatchInput(patches, stage, ct), options, conversionProgress, ct)
                .ConfigureAwait(false);
        return await ConvertPatchWithPreflightAsync(service, patches.Values, options.AqSdkDirectory!,
            () => packaging.ConvertPatchModAsync(PreparePatchInput(patches, stage, ct), options, conversionProgress, ct),
            ct).ConfigureAwait(false);
    }

    internal static IasPackagingOptions SourceOptions(IasPackagingOptions options, IasDropItemKind kind,
        string input, IReadOnlySet<int>? included)
    {
        // 每次预览容量重试都沿用同一套分区，具体槽位是否可复用由导出器逐项检查。
        var wardrobe = kind == IasDropItemKind.L4d2Vpk &&
            Path.GetExtension(input).Equals(".vpk", StringComparison.OrdinalIgnoreCase);
        return options with
        {
            IncludedVisibilityChoices = included,
            UseSpareEyeSlot = wardrobe,
            UseSpareWingSlot = wardrobe
        };
    }

    internal sealed class PreviewSelection
    {
        public IReadOnlySet<int>? Included { get; set; }
        public IReadOnlyList<IasPartPreset>? Parts { get; set; }
        /// <summary>只沿用已记下的部位菜单，不弹窗（物理调整窗口盖住了页面）。</summary>
        public bool KeepParts { get; init; }
        /// <summary>弹窗里预填的上次预设。</summary>
        public IReadOnlyList<IasPartPreset>? Previous { get; init; }
    }

    internal static async Task<IasPackagingResult> PackageWithPreviewRetryAsync(string name, IasOptionChooser? choose,
        Func<IReadOnlySet<int>?, Task<IasPackagingResult>> package, CancellationToken ct, PreviewSelection? selection = null,
        Func<bool>? handledElsewhere = null)
    {
        const string baseline = "base";
        var included = selection?.Included;
        var costs = new Dictionary<string, string>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var result = await package(included).ConfigureAwait(false);
            if (result.IsSuccess || choose is null || result.AdjustableVisibilityChoices is not { Count: > 0 } choices ||
                included is { Count: 0 } || handledElsewhere?.Invoke() == true) return result;

            var keys = choices.Keys.ToDictionary(id => id.ToString(CultureInfo.InvariantCulture));
            var previous = keys.Where(pair => included is null || included.Contains(pair.Value)).Select(pair => pair.Key).ToArray();
            var reason = result.Errors.First();
            if (result.PreviewCapacity is { } capacity)
            {
                foreach (var domain in capacity.GetProperty("domains").EnumerateArray())
                {
                    if (domain.GetProperty("status").GetString() != "exceeded") continue;
                    if (domain.TryGetProperty("nodeLimit", out _))
                    {
                        costs.Clear();
                        break;
                    }
                    reason = L.F($"预览容量超限，几何记录 {domain.GetProperty("records")}/{domain.GetProperty("recordLimit")} 条，大小 {domain.GetProperty("bytes")}/{domain.GetProperty("byteLimit")} 字节");
                    foreach (var choice in domain.GetProperty("choices").EnumerateArray())
                        if (choice.GetProperty("id").GetString() is { } id && id.StartsWith("material-", StringComparison.Ordinal))
                            costs[id[9..]] = L.F($"{choice.GetProperty("records")} 条 · {choice.GetProperty("bytes")} 字节");
                }
            }
            IasTiming.Record(reason, TimeSpan.Zero);
            var options = keys.Select(pair => new IasConversionOption(pair.Key, choices[pair.Value])
                { ParentKey = "variants", GroupTitle = L.T("保留的 F4 差分"), Notes = costs.GetValueOrDefault(pair.Key) });
            var prompt = new IasOptionPrompt(name, reason,
                [new(baseline, L.T("默认外观")) { Required = true, ParentKey = baseline, GroupTitle = L.T("主体") }, .. options],
                true, [baseline, .. previous])
            {
                Description = (costs.Count > 0 ? L.T("请优先取消标有用量的 F4 差分。") : L.T("请取消部分 F4 差分。")) +
                    L.T("取消全部差分只会打包默认外观，原包不变。")
            };
            var picked = await choose(prompt, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (picked is null) throw new PreviewSkippedException();
            if (!picked.Contains(baseline) || picked.Any(key => key != baseline && !keys.ContainsKey(key)) ||
                picked.ToHashSet().SetEquals(prompt.Preselected)) return result;
            included = picked.Where(key => key != baseline).Select(key => keys[key]).ToHashSet();
            if (selection is not null) selection.Included = included;
            IasTiming.Record("重试保留差分=" + string.Join("、", included.Select(id => choices[id])), TimeSpan.Zero);
        }
    }

    private sealed class PreviewSkippedException : Exception;

    internal static async Task<IasPackagingResult> ConvertPatchWithPreflightAsync(IasDeploymentService service,
        IEnumerable<string> patchFiles, string sdk, Func<Task<IasPackagingResult>> convert, CancellationToken ct)
    {
        var archives = await IasPackagingService.ReadPatchTargetArchivesAsync(patchFiles, sdk, ct).ConfigureAwait(false);
        await service.PreflightArchivesAsync(archives, ct).ConfigureAwait(false);
        return await convert().ConfigureAwait(false);
    }

    private static IReadOnlyDictionary<string, string> FindPatchInputs(string input, CancellationToken ct, bool rootOnly)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parser = CoreServices.CreatePatchFileNameParser();
        foreach (var file in Directory.EnumerateFiles(input, "*", new EnumerationOptions
        {
            RecurseSubdirectories = !rootOnly, AttributesToSkip = FileAttributes.ReparsePoint
        }))
        {
            ct.ThrowIfCancellationRequested();
            var fileName = Path.GetFileName(file);
            if (!parser.TryParse(fileName, out _)) continue;
            if (!files.TryAdd(fileName, file))
                throw new InvalidDataException(L.F($"转换输入中有重名补丁：{fileName}。请先选择一个选项目录。"));
        }
        return files;
    }

    private static string PreparePatchInput(IReadOnlyDictionary<string, string> patches, string work, CancellationToken ct)
    {
        var target = Path.Combine(work, "patch-input");
        Directory.CreateDirectory(target);
        foreach (var (name, path) in patches)
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(path, Path.Combine(target, name));
        }
        return target;
    }

    public Task<IasOperationResult> RemoveCharacterAsync(string characterId, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("卸载 IAS 角色"), progress, ct, async (service, _) =>
        {
            if (characterId.StartsWith("official:", StringComparison.Ordinal) &&
                Guid.TryParseExact(characterId.AsSpan("official:".Length), "N", out var official))
                await service.RemoveOfficialRoleAsync(official, ct).ConfigureAwait(false);
            else
                await service.RemoveAsync(characterId, ct).ConfigureAwait(false);
            return new(true, L.T("IAS 角色已卸载。"), []);
        });

    public Task<IasOperationResult> ConvertToStandardModAsync(string characterId, IProgress<IasPageProgress> progress, CancellationToken ct,
        string? targetArmor = null, string? targetHelmet = null, bool mergeHelmet = false, bool fullBodyOnHelmet = false) =>
        ExecuteAsync(L.T("转为普通 Mod"), progress, ct, async (service, storage) =>
        {
            Guid id;
            var assets = await ConversionAssetsAsync(service, new ProgressAdapter(progress), ct).ConfigureAwait(false);
            if (TryOfficialId(characterId, out var official))
            {
                var name = (await service.LoadModsAsync(ct).ConfigureAwait(false)).Nodes.TryGetValue(new(official), out var sourceNode)
                    ? sourceNode.Metadata.Name : throw new InvalidOperationException(L.T("找不到要转换的 IAS 角色，角色可能已卸载。"));
                id = await service.ToStandardOfficialAsync(official,
                    (source, output, token) => ConvertStandardPackageAsync(source, service.GameData, output,
                        service.GetInstalled(), token, targetArmor, targetHelmet, mergeHelmet, name, storage, null,
                        GlobalHeadScale, fullBodyOnHelmet, assets),
                    ct).ConfigureAwait(false);
            }
            else
            {
                var role = service.GetRoles().SingleOrDefault(item => item.Id == characterId)
                    ?? throw new InvalidOperationException(L.T("找不到要转换的 IAS 角色。"));
                id = await service.ToStandardAsync(characterId,
                    (source, output, token) => ConvertStandardPackageAsync(source, service.GameData, output,
                        service.GetInstalled(), token, targetArmor, targetHelmet, mergeHelmet, role.Name, storage, role.ModelScaleOverride,
                        role.StandardHeadScale ?? GlobalHeadScale, fullBodyOnHelmet, assets),
                    ct).ConfigureAwait(false);
            }
            var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
            var createdName = snapshot.Nodes.TryGetValue(new(id), out var node) ? node.Metadata.Name : null;
            var message = string.IsNullOrWhiteSpace(createdName)
                ? L.T("已转换为普通 Mod 并导入库。")
                : L.F($"已转换为普通 Mod 并导入库：{createdName}");
            return new(true, message, [], id.ToString("D"));
        });

    internal static async Task<string> ConvertStandardPackageAsync(string source, string gameData, string output,
        IasInstalled? installed, CancellationToken ct,
        string? targetArmor = null, string? targetHelmet = null, bool mergeHelmet = false, string? displayName = null,
        StoragePaths? storage = null, double? modelScale = 1, double headScale = 1, bool fullBodyOnHelmet = false,
        string? assetsDirectory = null) =>
        (await ConvertStandardAsync(source, gameData, output, installed, ct, targetArmor, targetHelmet, mergeHelmet, displayName,
            storage, modelScale, headScale, fullBodyOnHelmet, assetsDirectory).ConfigureAwait(false)).ModDirectory;

    public static async Task<IasStandardResult> ConvertStandardAsync(string source, string gameData, string output,
        IasInstalled? installed, CancellationToken ct,
        string? targetArmor = null, string? targetHelmet = null, bool mergeHelmet = false, string? displayName = null,
        StoragePaths? storage = null, double? modelScale = 1, double headScale = 1, bool fullBodyOnHelmet = false,
        string? assetsDirectory = null)
    {
        var templates = installed is not null
            ? await IasMaterialTemplates.ReadAsync(installed, ct).ConfigureAwait(false)
            : await IasMaterialTemplates.ReadAsync(
                assetsDirectory ?? throw new InvalidOperationException(L.T("找不到 IAS 的材质默认模板，请先在管理器安装 IAS。")), ct).ConfigureAwait(false);
        var authority = await IasSlotAuthority.ReadAsync(gameData, ct).ConfigureAwait(false);
        var converter = new IasStandardConverter(HashBone, async (equipment, units, token) =>
        {
            token.ThrowIfCancellationRequested();
            var (original, target) = authority.Resolve(equipment.Helmet, equipment.Archive, equipment.Equipment,
                units, equipment.Helmet ? targetHelmet : targetArmor);
            var wholeBody = IasSlotAuthority.ReplacesWholeBody(original, units);
            var hideTargetBody = fullBodyOnHelmet && !equipment.Helmet;
            if (wholeBody || hideTargetBody)
            {
                var candidates = new HashSet<uint> { target.Id };
                var archives = await authority.ReadBodyUnitArchivesAsync(gameData, storage, candidates, token)
                    .ConfigureAwait(false);
                if (authority.GetBodyIsolationConflicts(archives, candidates).TryGetValue(target.Id, out var conflict))
                    throw new InvalidDataException(L.F($"{conflict} 请在 IAS 页选择兼容的独占护甲，或用 --target-armor 指定。"));
            }
            return new IasTargetKit(target.ArchiveHash, target.Name, equipment.Helmet, MatchSlots(original, target))
            {
                OriginalBodyArchive = wholeBody || hideTargetBody ? original.ArchiveHash : null,
                AdditionalHiddenSlots = hideTargetBody ? [] : IasSlotAuthority.GetAdditionalHiddenSlots(original, target, units)
                    .Select(slot => new IasTargetSlot(slot.Unit, slot.Cell, slot.Body, slot.WriteOrder)).ToArray(),
                BodySlots = hideTargetBody ? IasSlotAuthority.GetBodySlots(target).DistinctBy(slot => slot.Unit)
                    .Select(slot => new IasTargetSlot(slot.Unit, slot.Cell, slot.Body, slot.WriteOrder)).ToArray() : [],
                SourceBodySlots = hideTargetBody ? IasSlotAuthority.GetBodySlots(original)
                    .Select(slot => new IasTargetSlot(slot.Unit, slot.Cell, slot.Body, slot.WriteOrder)).ToArray() : [],
            };
        }, templates);
        if (modelScale is null)
        {
            try
            {
                var fit = await IasStandardConverter.ReadFitAsync(source, gameData,
                    (equipment, units) => SelectFit(authority, equipment, units, targetArmor, targetHelmet), ct, includePoses: false).ConfigureAwait(false);
                modelScale = fit.RecommendedScale;
            }
            catch (Exception error) when (error is InvalidDataException or FileNotFoundException or KeyNotFoundException)
            {
                IasTiming.Record($"无法测量推荐倍率，使用 100%。{error.Message}", TimeSpan.Zero);
            }
        }
        return await converter.ConvertAsync(source, gameData, output, ct, mergeHelmet, displayName, modelScale ?? 1, headScale,
            fullBodyOnHelmet: fullBodyOnHelmet).ConfigureAwait(false);

        static Func<ulong, bool, IReadOnlyList<IasTargetSlot>> MatchSlots(GameItemAssetRecord original, GameItemAssetRecord target)
        {
            var match = IasSlotAuthority.MatchSlots(original, target);
            return (unit, hidden) => match(unit, hidden).Select(slot =>
                new IasTargetSlot(slot.Unit, slot.Cell, slot.Body, slot.WriteOrder) { IsTorso = slot.IsTorso }).ToArray();
        }
    }

    public static uint HashBone(string name) =>
        uint.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var hash)
            ? hash : (uint)(StingrayHash.Murmur64A(name) >> 32);

    internal static IasPhysicsWriter EquipmentWriter(string gameData,Action<string> report,Action<GearBatchResult> completed) =>
        async (files,stage,token) =>
        {
            report(L.T("读取官方成品与身体骨架…"));
            var outfit = (await IasStandardConverter.ReadOutfitAsync(files,token,true).ConfigureAwait(false))
                .FirstOrDefault(p=>p.IsOutfit) ?? throw new InvalidDataException(L.T("无法确认可编辑的角色外观。"));
            var body = await IasStandardConverter.ReadEditorModelAsync(outfit,token).ConfigureAwait(false);
            var editor = await IasStandardConverter.OpenEquipmentAsync(outfit,body,gameData,token).ConfigureAwait(false);
            var batch = await editor.FitCatalogAsync(new GearProgress(report),token).ConfigureAwait(false);
            IasTiming.Diagnostic("装备挂点 · "+batch+" · "+string.Join("；",batch.Notes));
            var outputs = editor.Changes.Count==0 ? new Dictionary<string,string>() :
                await IasStandardConverter.WriteEditorAsync(outfit,new(0,0,0,[]){Sockets=editor.Changes},stage,token)
                    .ConfigureAwait(false);
            completed(batch);
            return outputs;
        };

    private sealed class GearProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private Task<IasOperationResult> ExecuteAsync(string title, IProgress<IasPageProgress> progress, CancellationToken ct,
        Func<IasDeploymentService, StoragePaths, Task<IasOperationResult>> operation, bool keepErrorMessage = false, bool readOnly = false) => Task.Run(async () =>
    {
        progress.Report(new(title, null, null, true));
        using var timing = IasTiming.Begin(title);
        IasOperationResult result;
        var diagnostics = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var capture = IasTiming.Observe(diagnostics.Enqueue);
        var calibrationNotes = new List<string>();
        StoragePaths? paths = null;
        try
        {
            // Trying something out in a temporary folder is fine while the game runs.
            if (!readOnly) EnsureGameStopped();
            paths = getPaths();
            var service = Open(paths);
            if (!readOnly) await IasTiming.MeasureAsync("恢复检查", () => RecoverAndRefreshAsync(service, ct)).ConfigureAwait(false);
            // 排队的任务用开始执行时的设置，中途改动不影响同一次转换。
            var sources = RenderSources;
            service.RendersOrigin = origin => IasRenderSources.Applies(sources, origin);
            if (AnimeRendering)
                service.ApplyAnimeRendering = (files,stage,token) =>
                {
                    progress.Report(new(L.T("应用 lilToon 渲染"),null,L.T("正在检查材质和底图"),true));
                    return IasStandardConverter.ApplyAnimeRenderingAsync(files,service.GameData,stage,token);
                };
            if (getOfficialDirectory?.Invoke() is { } solver)
            {
                IasPhysicsWriter Calibration(bool loosen) => async (files,stage,token) =>
                {
                    void Report(string? text) => progress.Report(new(L.T("自动校准头发和布料"),null,text,true));
                    Report(L.T("正在试跑急转、急停和走路"));
                    var (changed,report) = await IasStandardConverter.CalibratePhysicsAsync(files,IasOfficialClient.GamePackage(solver),
                        service.GameData,stage,token,new GearProgress(Report),loosen).ConfigureAwait(false);
                    IasTiming.Diagnostic($"物理校准 · {report.Chains} 条链，试跑 {report.Trials} 次，调整 {report.Adjusted} 条 · "+string.Join("；",
                        report.Changes.Select(c=>$"{c.Bone} {c.Kind} 第 {c.Step} 档 摆幅 {c.Before.Swing:0.00}→{c.After.Swing:0.00} 速度 {c.Before.Speed:0.0}→{c.After.Speed:0.0}")));
                    if (report.Unsolved is { Count: > 0 } left)
                        calibrationNotes.Add(L.F($"物理校准后仍有 {left.Count} 条头发或布料没达标，进游戏可能偏硬或甩动过大：{string.Join("、",left.Take(5).Select(c=>c.Bone))}。"));
                    return changed;
                };
                service.CalibratePhysics = Calibration(false);
                service.CalibrateImportedPhysics = Calibration(true);
            }
            if (AutoFitEquipment && getOfficialDirectory?.Invoke() is { } client &&
                service.SupportsEquipmentSockets(await service.LoadModsAsync(ct).ConfigureAwait(false), IasOfficialClient.GamePackage(client)))
                service.FitConvertedEquipment = EquipmentWriter(service.GameData,
                    s=>progress.Report(new(L.T("自动适配装备挂点"),null,s,true)),
                    batch=>progress.Report(new(L.T("装备适配完成"),null,batch.ToString(),true)));
            result = await operation(service, paths).ConfigureAwait(false);
            if (calibrationNotes.Count > 0) result = result with { Warnings = [.. result.Warnings, .. calibrationNotes] };
        }
        catch (IasGameRunningException error) { return new(false, error.Message, []); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            IasTiming.ReportFailure(error);
            result = new(false, keepErrorMessage ? error.Message : L.F($"{title}失败：{error.Message}"), [])
            {
                DownloadFailed = IasDownloadFailure.Is(error)
            };
        }
        if (paths is not null && (!result.Success || result.HasAddFailure))
            result = SaveFailureReport(paths, title, result, diagnostics);
        if (result.Success && !result.SkipLibraryReload && refreshLibrary is not null)
        {
            try { await IasTiming.MeasureAsync("刷新管理器模组库", refreshLibrary).ConfigureAwait(false); }
            catch (Exception error) { return result with { Warnings = [.. result.Warnings, L.F($"刷新 Mod 库失败：{error.Message}")] }; }
        }
        return result;
    }, ct);

    internal static IasOperationResult SaveFailureReport(StoragePaths paths, string title, IasOperationResult result,
        IEnumerable<string> diagnostics)
    {
        var lines = diagnostics.ToArray();
        const string prefix = "失败阶段：";
        var stage = lines.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..] ?? title;
        var run = $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        try
        {
            var directory = Directory.CreateDirectory(Path.Combine(paths.AppRootDirectory, "logs", "ias")).FullName;
            var file = Path.Combine(directory, run + ".txt");
            var assembly = typeof(IasModuleService).Assembly;
            var build = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "未知版本";
            File.WriteAllLines(file, new[] { $"{title} · {run}", $"管理器 {build}", $"阶段 {stage}", result.Message }
                .Concat(result.Warnings.Distinct()).Concat(lines));
            return result with { ReportPath = file, FailureStage = stage };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return result with { Warnings = [.. result.Warnings, L.F($"写入本地报告失败：{error.Message}")] };
        }
    }

    private sealed class ProgressAdapter(IProgress<IasPageProgress> progress) : IProgress<IasProgress>
    {
        public void Report(IasProgress value) =>
            progress.Report(new(value.Message, value.TotalBytes > 0 ? (double)value.CompletedBytes / value.TotalBytes * 100 : null, null, true));
    }

    private sealed class ConversionProgress(IProgress<IasPageProgress> progress) : IProgress<string>
    {
        public void Report(string value) => progress.Report(new(value, null, null, true) { StageChange = true });
    }
}

