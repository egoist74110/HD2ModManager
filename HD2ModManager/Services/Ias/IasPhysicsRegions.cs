using System.IO;
using System.Text.Json;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2ModCore.Localization;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2ModManager.Services.Ias;

/// <summary>角色能不能按选区生成物理，以及已经生成过哪些。</summary>
/// <param name="Reason">不能生成时说明原因。</param>
/// <param name="NeedsSource">找不到原始模型，要让用户选一次。</param>
public sealed record IasRegionState(IReadOnlyList<IasPhysicsRegion> Regions, bool NeedsSource, string? Reason);

/// <summary>临时目录里的候选成品。应用或另存之前不碰库。</summary>
public sealed class IasPhysicsCandidate : IDisposable
{
    internal IasPhysicsCandidate(string stage) => Stage = stage;
    internal string Stage { get; }
    internal IasRebuiltPackage Package { get; init; } = null!;
    internal IasSourceRecipe Recipe { get; init; } = null!;
    internal IasPhysicsRevision Base { get; init; } = null!;
    public IasPreviewPart Outfit { get; internal init; } = null!;
    public IReadOnlyList<string> Warnings { get; internal init; } = [];
    public void Dispose()
    {
        try { IasFileTree.Delete(Stage); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            IasTiming.Record($"清理物理候选失败：{error.Message}", TimeSpan.Zero);
        }
    }
}

public sealed partial class IasModuleService
{
    public Task<IasRegionState> ReadRegionsAsync(string id, CancellationToken ct) => Task.Run(() =>
    {
        if (!TryOfficialId(id, out var source)) return new IasRegionState([], false, L.T("只支持 IAS 2.0 角色。"));
        var service = Open(getPaths(), requireGame: false);
        if (!IasDeploymentService.TunesPhysics(service.ReadRoleOrigin(source)))
            return new([], false, L.T("这个角色的来源格式不支持选区生成。可以用“自动识别并补齐”。"));
        var recipe = service.ReadSourceRecipe(source);
        return new(Regions(recipe), recipe is null || !recipe.Inputs.All(Path.Exists), null);
    }, ct);

    private static IReadOnlyList<IasPhysicsRegion> Regions(IasSourceRecipe? recipe)
    {
        if (recipe?.Regions is not { } text) return [];
        try { return JsonSerializer.Deserialize<IasPhysicsRegion[]>(text) ?? []; }
        catch (JsonException) { return []; }
    }

    private static IasSourceRecipe Recipe(DropConversion plan, IReadOnlySet<int>? included, IReadOnlyList<IasPhysicsRegion> regions) =>
        new(plan.Origins.Select(o => Path.GetFullPath(o.SourcePath)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), plan.ModelStem)
        {
            Accessories = plan.PmxAccessories.ToDictionary(a => a.EntryPath, a => a.Mount.ToString()),
            Included = included?.ToArray(),
            Regions = regions.Count == 0 ? null : JsonSerializer.Serialize(regions)
        };

    public async Task<(IasOperationResult Result, IasPhysicsCandidate? Candidate)> GeneratePhysicsAsync(IasPreviewPart part,
        IReadOnlyList<IasPhysicsRegion> regions, IReadOnlyList<string>? inputs, IProgress<IasPageProgress> progress, CancellationToken ct)
    {
        IasPhysicsCandidate? candidate = null;
        var result = await ExecuteAsync(L.T("生成物理"), progress, ct, async (service, storage) =>
        {
            if (!physicsSources.TryGetValue(part, out var current))
                throw new InvalidOperationException(L.T("预览来源发生变化，请重新打开角色。"));
            var origin = service.ReadRoleOrigin(current.Source);
            if (!IasDeploymentService.TunesPhysics(origin)) throw new InvalidOperationException(L.T("这个角色的来源格式不支持选区生成。"));
            var (built, warnings) = await BuildCandidateAsync(service, storage, current, regions, inputs, askParts: false, progress, ct)
                .ConfigureAwait(false);
            candidate = built;
            return new(true, L.T("物理已生成。"), warnings) { SkipLibraryReload = true };
        }, readOnly: true).ConfigureAwait(false);
        if (!result.Success) { candidate?.Dispose(); candidate = null; }
        return (result, candidate);
    }

    private async Task<(IasPhysicsCandidate, List<string>)> BuildCandidateAsync(IasDeploymentService service, StoragePaths storage,
        IasPhysicsRevision current, IReadOnlyList<IasPhysicsRegion> regions, IReadOnlyList<string>? inputs, bool askParts,
        IProgress<IasPageProgress> progress, CancellationToken ct)
    {
        var origin = service.ReadRoleOrigin(current.Source);
        if (!IasDeploymentService.TunesPhysics(origin)) throw new InvalidOperationException(L.T("这个角色的来源格式不支持选区生成。"));
        var directory = await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false);
        var saved = service.ReadSourceRecipe(current.Source);
        var files = inputs ?? saved?.Inputs ?? throw new InvalidOperationException(L.T("请选择这个角色的原始模型。"));
        var stage = ConversionStage(storage);
        IasPhysicsCandidate? candidate = null;
        try
        {
            var warnings = new List<string>();
            using var workspace = new IasDropWorkspace();
            var (items, origins) = await ReadDropInputsAsync(workspace, files, progress, ct).ConfigureAwait(false);
            var (plans, hint) = PlanDropConversions(items, origins, null, warnings, progress, ct);
            var plan = plans.FirstOrDefault(p => UsesVpkTargets(p.Kind) && DescribeOrigin(p.Path, p.Kind) == origin)
                ?? throw new InvalidDataException(hint ?? L.T("请选择这个角色的原始模型。"));
            var models = SourceAssetArchive.ListPmxModels(plan.Path);
            if (models.Count == 0) models = SourceAssetArchive.ListAvatarModels(plan.Path);
            if (saved is not null && (saved.ModelStem is null ? models.Count <= 1 : models.Contains(saved.ModelStem)))
                plan = plan with
                {
                    ModelStem = saved.ModelStem,
                    PmxAccessories = saved.Accessories.Where(a => models.Contains(a.Key))
                        .Select(a => new IasPmxAccessory(a.Key, Enum.Parse<IasAccessoryMount>(a.Value))).ToArray()
                };
            else
                plan = await SelectSourceModelAsync(plan, OptionChooser, ct, true).ConfigureAwait(false)
                    ?? throw new OperationCanceledException(ct);
            var snapshot = await service.LoadModsAsync(ct).ConfigureAwait(false);
            var sdk = await IasAqSdk.GetAsync(storage, stage, ct, http).ConfigureAwait(false);
            var targets = await CurrentTargetsAsync(service, snapshot, current.Source, sdk, ct).ConfigureAwait(false);
            var selection = new PreviewSelection
            {
                Included = saved?.Included?.ToHashSet(),
                // 重新选差分时用上次的预设预填窗口。
                Parts = askParts ? null : PartPresets(saved?.Parts),
                KeepParts = !askParts,
                Previous = PartPresets(saved?.Parts)
            };
            var package = await PackageAsync(service, storage, stage, directory, plan.Path, plan.Kind, progress, ct,
                snapshot.Nodes[new(current.Source)].Metadata.Name, sdk, targets, plan.MaterialVpks, false, false, plan.ModelStem,
                plan.PmxAccessories, selection, regions).ConfigureAwait(false);
            if (!package.IsSuccess) throw new InvalidDataException(string.Join(L.T("；"), package.Errors));
            foreach (var stamp in plan.Origins) await stamp.VerifyAsync(ct).ConfigureAwait(false);
            progress.Report(new(L.T("正在用官方转换器生成候选…"), null, null, true));
            var (rebuilt, warning) = await service.ConvertRebuiltAsync(current.Source,
                new(package.MainModZip!, package.CompanionZip!, origin!), directory, stage, ct).ConfigureAwait(false);
            warnings.AddRange(package.Warnings);
            if (warning is not null) warnings.Add(warning);

            progress.Report(new(L.T("回读成品"), null, null, true));
            var folder = rebuilt.Product!;
            if (!Directory.Exists(folder))
            {
                folder = Path.Combine(stage, "read");
                IasFileTree.Extract(rebuilt.Product!, folder, ct);
            }
            var patches = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(IasPackageDetector.IsPatchPayload).ToArray();
            var parts = await IasStandardConverter.ReadOutfitAsync(patches, ct).ConfigureAwait(false);
            var outfit = parts.FirstOrDefault(p => p.IsOutfit)
                ?? throw new InvalidDataException(L.T("候选没有可以预览的完整角色。"));
            outfit.ToneGameData = PreviewGameData;
            candidate = new(stage)
            {
                Package = rebuilt, Base = current, Outfit = outfit, Warnings = warnings,
                Recipe = Recipe(plan, selection.Included, regions) with { Parts = SavedParts(selection.Parts) }
            };
            return (candidate, warnings);
        }
        finally { if (candidate is null) IasFileTree.Delete(stage); }
    }

    public Task<IasOperationResult> ReselectPartsAsync(string characterId, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("重新选差分"), progress, ct, async (service, storage) =>
        {
            if (!TryOfficialId(characterId, out var source)) throw new InvalidOperationException(L.T("请先选择有来源的 IAS 2.0 角色。"));
            var saved = service.ReadSourceRecipe(source);
            if (saved is null || !saved.Inputs.All(Path.Exists))
                throw new InvalidOperationException(L.T("找不到这个角色的原始模型，请重新导入原包。"));
            var current = await service.ReadPhysicsSourceAsync(source, ct).ConfigureAwait(false);
            var (candidate, warnings) = await BuildCandidateAsync(service, storage, current, Regions(saved), null, askParts: true, progress, ct)
                .ConfigureAwait(false);
            using (candidate)
            {
                var directory = await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false);
                await service.ApplyRebuiltAsync(candidate.Base, candidate.Package, candidate.Recipe, directory, ct).ConfigureAwait(false);
            }
            return new(true, L.T("差分已更新。"), warnings) { FlashRoleId = characterId };
        });

    private static async Task<IasVpkTargets> CurrentTargetsAsync(IasDeploymentService service, HD2ModCore.Domain.LibrarySnapshot snapshot,
        Guid source, string sdk, CancellationToken ct)
    {
        var targets = await IasPackagingService.GetVpkTargetsAsync(sdk, service.GameData, ct).ConfigureAwait(false);
        var archives = service.RebuildArchives(snapshot, source, ct);
        string Match(IEnumerable<string> available) =>
            available.Intersect(archives, StringComparer.OrdinalIgnoreCase).ToArray() is [var match] ? match :
                throw new InvalidDataException(L.T("无法唯一确认当前护甲或头盔，已保留原件。"));
        return new(Match(targets.BodyArchives), Match(targets.HelmetArchives));
    }

    public Task<IasOperationResult> ApplyCandidateAsync(IasPhysicsCandidate candidate, IProgress<IasPageProgress> progress, CancellationToken ct) =>
        ExecuteAsync(L.T("应用到角色"), progress, ct, async (service, _) =>
        {
            var directory = await RequireOfficialReadyAsync(service, ct).ConfigureAwait(false);
            await service.ApplyRebuiltAsync(candidate.Base, candidate.Package, candidate.Recipe, directory, ct).ConfigureAwait(false);
            return new(true, L.T("已应用到角色，原来的物理已备份，可以随时恢复。"), []);
        });

    public Task ExportCandidateAsync(IasPhysicsCandidate candidate, string path, CancellationToken ct) => Task.Run(() =>
    {
        var target = Path.GetFullPath(path);
        if (File.Exists(target)) throw new IOException(L.T("请另选文件名，预览不会覆盖原包。"));
        var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var product = candidate.Package.Product!;
            if (File.Exists(product)) File.Copy(product, temporary);
            else System.IO.Compression.ZipFile.CreateFromDirectory(product, temporary);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
    }, ct);
}
