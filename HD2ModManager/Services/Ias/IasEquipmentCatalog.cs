using System.IO;
using HD2GameItemAssets;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2ModCore.Infrastructure.Sectional;
using HD2ModCore.Ias;
using HD2SourceMigration.IasPackaging;
using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

public sealed record IasTargetChoice(string Name, string Group, IReadOnlyList<RuntimeArmorCatalogEntry> Members)
{
    public string? IconPath { get; init; }
    public RuntimeArmorCatalogEntry? Primary => Members.FirstOrDefault();
    public string SearchText => string.Join(" ", Members.Select(member =>
        $"{member.DisplayName} {member.ArchiveId} {member.ItemId} {member.ItemId:x8}"));
}

public sealed record IasVpkTargetCatalog(IReadOnlyList<IasTargetChoice> Armor, IReadOnlyList<IasTargetChoice> Helmet);
public sealed record IasStandardTargetDomain(string? OriginalName, uint? OriginalId, IReadOnlyList<IasTargetChoice> Choices)
{
    public string? OriginalConflict { get; init; }
}
public sealed record IasStandardTargetCatalog(IasStandardTargetDomain? Armor, IasStandardTargetDomain? Helmet);

public sealed record IasVpkTargets(string? Body, string? Helmet)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Error { get; init; }

    public static IasVpkTargets Resolve(IasVpkTargets? selection, IasPackagingTargets targets)
    {
        if (selection?.Error is { } error) throw new InvalidDataException(error);
        return new(ResolveArchive(selection?.Body, targets.BodyArchives, L.T("护甲")),
            ResolveArchive(selection?.Helmet, targets.HelmetArchives, L.T("头盔")));
    }

    private static string ResolveArchive(string? selected, IReadOnlyList<string> available, string label)
    {
        if (selected is null && available.Count > 0) return available[0];
        if (selected is not null && available.Contains(selected, StringComparer.OrdinalIgnoreCase)) return selected;
        throw new InvalidDataException(selected is null ? L.F($"IAS 绑定目录与当前游戏没有可选的底子{label}。")
            : L.F($"底子{label} {selected} 在当前 IAS 绑定目录或游戏中已失效，请在 IAS 页重选后再拖入。"));
    }
}

internal sealed class IasEquipmentCatalog(
    IReadOnlyList<RuntimeArmorCatalogEntry> entries, ArmorTwinIndex twins, IReadOnlyList<GameDataAuthorityKit> kits)
{
    public static async Task<IasEquipmentCatalog> ReadAsync(StoragePaths storage, CancellationToken ct)
    {
        var entries = await CoreServices.CreateRuntimeArmorRegistryService(storage).ReadArmorCatalogAsync(ct).ConfigureAwait(false);
        if (entries.Count == 0)
            throw new InvalidDataException(L.T("护甲目录尚未建立，请先在管理器更新游戏数据索引。"));
        var authority = await ArmorAuthorityIndexReader.TryReadAsync(storage, ct).ConfigureAwait(false);
        return new(entries, authority is null ? ArmorTwinIndex.Empty : ArmorTwinBundling.BuildTwinIndex(authority.Kits),
            authority?.Kits ?? []);
    }

    public string? NameOf(uint id) => entries.FirstOrDefault(entry => entry.ItemId == id)?.DisplayName;

    public IReadOnlyList<IasTargetChoice> ByArchive(bool helmet, IReadOnlyList<string> archives)
    {
        var allowed = archives.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Build(helmet, entry => allowed.Contains(entry.ArchiveId));
    }

    public IReadOnlyList<IasTargetChoice> ByItemId(bool helmet, IReadOnlyList<uint> ids)
    {
        var allowed = ids.ToHashSet();
        return Build(helmet, entry => allowed.Contains(entry.ItemId));
    }

    private IReadOnlyList<IasTargetChoice> Build(bool helmet, Func<RuntimeArmorCatalogEntry, bool> allowed)
    {
        var kind = helmet ? GameDataEquipmentKitKind.Helmet : GameDataEquipmentKitKind.Armor;
        var filtered = entries.Where(entry => entry.KitKind == kind && allowed(entry))
            .DistinctBy(entry => entry.ItemId).ToDictionary(entry => entry.ItemId);
        var seenArchives = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var baseCatalog = ArmorMappingPickerPlanner.BuildBaseCatalog(filtered.Values.ToArray(), twins);
        return (helmet ? baseCatalog.Helmets : baseCatalog.Armors)
            .Select(row => (row.Name, Members: row.MemberItemIds.Where(filtered.ContainsKey).Select(id => filtered[id])
                .Where(entry => seenArchives.Add(entry.ArchiveId)).ToArray()))
            .Where(row => row.Members.Length != 0)
            .Select(row => new IasTargetChoice(row.Name, GroupOf(row.Members[0]), row.Members))
            .OrderBy(row => row.Group == L.T("轻甲") ? 0 : row.Group == L.T("中甲") ? 1 : row.Group == L.T("重甲") ? 2 : 3)
            .ThenBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private string GroupOf(RuntimeArmorCatalogEntry entry)
    {
        var kit = kits.FirstOrDefault(kit => kit.ItemId == entry.ItemId);
        var slot = entry.KitKind == GameDataEquipmentKitKind.Helmet ? CustomizationKitSlot.Helmet : CustomizationKitSlot.Torso;
        var weight = kit?.Pieces.Where(piece => piece.Slot == slot).GroupBy(piece => piece.Weight)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key).FirstOrDefault()?.Key;
        return weight switch { 0 => L.T("轻甲"), 1 => L.T("中甲"), 2 => L.T("重甲"), _ => L.T("未分类") };
    }
}

internal sealed record IasVpkAllocation(IasVpkTargets Targets, IReadOnlyList<string> Warnings)
{
    internal sealed class OccupiedException(string message) : InvalidOperationException(message);
    internal sealed class MissingSlotException(string archive, string message) : InvalidOperationException(message)
    {
        public string Archive { get; } = archive;
    }

    internal static void VerifyAvailable(IasVpkTargets targets, IReadOnlyList<IasArchiveOwner> owners)
    {
        foreach (var owner in owners.Where(o => o.Enabled))
            foreach (var archive in owner.Archives)
                if (archive.Equals(targets.Body, StringComparison.OrdinalIgnoreCase) ||
                    archive.Equals(targets.Helmet, StringComparison.OrdinalIgnoreCase))
                    throw new OccupiedException(L.F($"底子 {archive} 已被「{owner.Name}」占用。"));
    }

    internal static async Task<IReadOnlyList<string>> ConvertAvailableAsync(IasVpkTargets preferred, IasVpkTargets? specified,
        IasVpkTargetCatalog catalog, Func<Task<IReadOnlyList<IasArchiveOwner>>> readOwners,
        Dictionary<string, string> reserved, string role,
        Func<IasVpkTargets, IReadOnlyList<IasArchiveOwner>, Task<IReadOnlyList<string>>> convert, CancellationToken token)
    {
        var history = new List<string>();
        var tried = new HashSet<IasVpkTargets>();
        var unavailable = new Dictionary<string, string>(reserved, StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var owners = await readOwners().ConfigureAwait(false);
                var allocation = Select(preferred, catalog, owners, unavailable, role);
                var targets = allocation.Targets;
                if ((specified?.Body is { } body && !body.Equals(targets.Body, StringComparison.OrdinalIgnoreCase)) ||
                    (specified?.Helmet is { } helmet && !helmet.Equals(targets.Helmet, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException(L.T("指定的底子已被占用，请重选底子或停用占用角色。"));
                if (!tried.Add(targets)) throw new InvalidDataException(L.T("底子占用反复变化，请刷新后重试。"));
                try
                {
                    var warnings = await IasTiming.MeasureAsync($"底子尝试 {tried.Count} {targets.Body}/{targets.Helmet}",
                        () => convert(targets, owners)).ConfigureAwait(false);
                    reserved[targets.Body!] = role;
                    reserved[targets.Helmet!] = role;
                    return [.. history, .. allocation.Warnings, .. warnings];
                }
                catch (OccupiedException conflict) when (tried.Count < 3)
                {
                    history.Add(L.F($"登记前复核 {targets.Body}/{targets.Helmet} 失败，{conflict.Message}"));
                    IasTiming.Diagnostic(history[^1]);
                }
                catch (MissingSlotException missing) when (tried.Count < 3 &&
                    ((specified?.Body is null && missing.Archive == targets.Body) ||
                     (specified?.Helmet is null && missing.Archive == targets.Helmet)))
                {
                    unavailable.Add(missing.Archive, L.T("缺少部件槽位"));
                    history.Add(L.F($"打包 {targets.Body}/{targets.Helmet} 失败，{missing.Message}"));
                    IasTiming.Diagnostic(history[^1]);
                }
            }
            catch (Exception error) when (history.Count > 0 && error is InvalidDataException or OccupiedException or MissingSlotException)
            {
                throw new InvalidDataException(string.Join(" ", history) + " " + error.Message, error);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                IasTiming.MarkFailure(error, "分配底子");
                throw;
            }
        }
    }

    internal static async Task<IReadOnlyList<string>> ConvertAsync(IasVpkTargets preferred, IasVpkTargetCatalog catalog,
        IReadOnlyList<IasArchiveOwner> occupancy, Dictionary<string, string> reserved, string role,
        Func<IasVpkTargets, Task<IReadOnlyList<string>>> convert)
    {
        var allocation = Select(preferred, catalog, occupancy, reserved, role);
        var warnings = await convert(allocation.Targets).ConfigureAwait(false);
        reserved[allocation.Targets.Body!] = role;
        reserved[allocation.Targets.Helmet!] = role;
        return [.. allocation.Warnings, .. warnings];
    }

    internal static IasVpkAllocation Select(IasVpkTargets preferred, IasVpkTargetCatalog catalog,
        IReadOnlyList<IasArchiveOwner> occupancy, IReadOnlyDictionary<string, string> reserved, string role)
    {
        var body = catalog.Armor.SelectMany(choice => choice.Members).ToArray();
        var helmet = catalog.Helmet.SelectMany(choice => choice.Members).ToArray();
        var owners = occupancy.Where(owner => owner.Enabled)
            .SelectMany(owner => owner.Archives.Select(archive => (Archive: archive, owner.Name)))
            .Concat(reserved.Select(pair => (Archive: pair.Key, Name: pair.Value)))
            .ToLookup(pair => pair.Archive, pair => pair.Name, StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var bodyId = SelectSlot(body, preferred.Body!);
        var helmetId = SelectSlot(helmet, preferred.Helmet!);
        return new(new(bodyId, helmetId), warnings);

        string SelectSlot(RuntimeArmorCatalogEntry[] choices, string preferredId)
        {
            var first = choices.FirstOrDefault(entry => entry.ArchiveId.Equals(preferredId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException(L.F($"底子装备 {preferredId} 在当前游戏护甲目录中已失效，请在 IAS 页重选后再拖入。"));
            if (!owners.Contains(first.ArchiveId)) return first.ArchiveId;
            var available = choices.FirstOrDefault(entry => !owners.Contains(entry.ArchiveId));
            if (available is null)
            {
                var blockers = string.Join(L.T("、"), body.Concat(helmet).SelectMany(entry => owners[entry.ArchiveId])
                    .Distinct().Select(name => L.F($"『{name}』")));
                throw new InvalidDataException(L.F($"可用底子都被已启用角色占用，请先停用其中一个。占用者：{blockers}。"));
            }
            var occupiedBy = string.Join(L.T("、"), owners[first.ArchiveId].Distinct().Select(name => L.F($"『{name}』")));
            warnings.Add(L.F($"{first.DisplayName}已被{occupiedBy}占用，『{role}』改装到 {available.DisplayName} 上。"));
            return available.ArchiveId;
        }
    }
}
