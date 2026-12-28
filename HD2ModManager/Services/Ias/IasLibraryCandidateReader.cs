using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using HD2ModCore.Domain;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2SourceModel;
using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

internal sealed record IasLibraryInput(IasLibrarySource Route, bool IsBody, bool MissingOriginal,
    string? Format, IReadOnlyList<string> Files)
{
    public static string Changed => L.T("转换来源已变化，请重新从库里选择。");

    public void Verify(IasLibraryModFacts current)
    {
        var actual = current.Input;
        if (IasLibraryCandidateReader.UnavailableReason(current) is not null || Route != actual.Route ||
            IsBody != actual.IsBody || MissingOriginal != actual.MissingOriginal || Format != actual.Format ||
            !Files.SequenceEqual(actual.Files, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(Changed);
    }
}

internal sealed record IasLibraryModFacts(IasLibrarySource Source, IReadOnlyList<string> SourceVpks,
    bool HasConversionReport, int MaterialPackCount, uint? WardrobeTargetItemId, bool HasRootPatches = false,
    string? SourceFormat = null, IReadOnlyList<string>? SourcePackages = null)
{
    public bool IsBody { get; init; }
    public string? Error { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
    public bool UsesOriginal => Source is IasLibrarySource.SourceModel or IasLibrarySource.L4d2Vpk;
    public IasLibraryInput Input => new(Source, IsBody, HasConversionReport && !UsesOriginal, SourceFormat, Files);
}

/// <summary>
/// 「从库里选 Mod 转 IAS」的识别规则：全部按现有存储判定与结构文件读，不看 Mod 名字。
/// </summary>
internal static partial class IasLibraryCandidateReader
{
    public static string AlreadyRoleReason => L.T("已经是 IAS 角色");
    public static string ManagedModReason => L.T("IAS 管理 Mod");
    public static string CustomModelReason => L.T("素体没有可用的原版护甲补丁");
    public static string MissingVpkReason => L.T("未找到原件或可用护甲补丁");

    public static async Task<IasLibraryModFacts> InspectAsync(string modDirectory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var body = false;
        try
        {
            var root = Path.GetFullPath(modDirectory);
            RejectLink(root);
            var files = Directory.GetFiles(root).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var payload = ModNodePayloadLayout.TryGetExistingVpkPatchDirectory(root);
            if (payload != null) RejectLink(payload);
            var target = ReadWardrobeTargetItemId(root);
            body = target is null && VpkCustomModelFile.TryReadModel(root) is not null;
            var manifest = payload is null ? null :
                await SectionalPatchManifestFile.TryReadAsync(payload, ct).ConfigureAwait(false);
            if (payload != null && File.Exists(SectionalPatchManifestFile.GetPath(payload)) && manifest is null)
                throw new InvalidDataException(L.T("无法读取转换清单"));
            var reportPath = VpkConversionReport.GetPath(root);
            var report = files.Contains(reportPath, StringComparer.OrdinalIgnoreCase)
                ? VpkConversionReport.TryRead(root) ?? throw new InvalidDataException(L.T("无法读取转换记录")) : null;
            var packs = manifest?.Patches.Count(p => p.Role == SectionalPatchRole.Material &&
                p.OptionName != SectionalPatchManifest.BuiltInMaterialOptionName) ?? 0;

            // 导入按主体分目录，来源文件平铺在节点根。只用记录中的文件名核对归属，绝不跟随外部路径。
            var recorded = (report?.Patches.Where(p => p.Kind == "model").Select(p => p.Name) ?? [])
                .Concat(manifest?.Patches.Where(p => p.Role == SectionalPatchRole.Unit).Select(p => p.SourceName) ?? [])
                .OfType<string>().Select(name => Path.GetFileName(name))
                .Where(name => SourceAssetArchive.HasSourceExtension(name) || PmxSourcePackage.IsLooseModel(name) ||
                    name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (recorded.Count > 1) throw new InvalidDataException(L.T("转换记录中的角色原件不一致"));
            var converted = report != null || recorded.Count != 0;
            var packages = new List<string>();
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    RejectLink(path);
                    using var zip = ZipFile.OpenRead(path);
                    if (zip.Entries.Any(e => PmxSourcePackage.IsLooseModel(e.FullName)))
                    {
                        if (SourceAssetArchive.ListPmxModels(path).Count == 0)
                            throw new InvalidDataException(L.T("PMX 压缩包混有其他输入或无法识别"));
                        packages.Add(path);
                    }
                    else if (path.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException(L.T("PMX 压缩包内没有模型"));
                    else if (SourceAssetArchive.IsSupportedPath(path)) packages.Add(path);
                    else if (recorded.Contains(Path.GetFileName(path))) throw new InvalidDataException(L.T("无法识别原件格式"));
                }
                else if (PmxSourcePackage.IsLooseModel(path) || SourceAssetArchive.HasSourceExtension(path))
                {
                    RejectLink(path);
                    packages.Add(path);
                }
            }
            var vpks = packages.Where(path => SourcePackageFiles.IsVpk(path) && !SourcePackageFiles.IsVolume(path)).ToArray();
            var others = packages.Where(path => !SourcePackageFiles.IsVpk(path)).ToArray();
            var source = others.Length > 0 ? IasLibrarySource.SourceModel : vpks.Length > 0 ? IasLibrarySource.L4d2Vpk :
                body ? IasLibrarySource.CustomModel : IasLibrarySource.Standard;
            var format = others.Length == 0 ? null : PmxSourcePackage.IsLooseModel(others[0]) ? "PMX" :
                IasPackageDetector.DescribeSourceFormat(others[0]);
            var parser = CoreServices.CreatePatchFileNameParser();
            bool IsBase(string path) => parser.TryParse(Path.GetFileName(path), out var info) && info?.SidecarKind == PatchSidecarKind.Base;
            var facts = new IasLibraryModFacts(source, vpks, converted, packs, target,
                files.Any(IsBase), format, [.. vpks, .. others]) { IsBody = body };
            if (others.Length > 1 || others.Length > 0 && vpks.Length > 0)
                return facts with { Error = L.T("找到多个角色原件，无法确定来源") };
            if (vpks.Length != 0)
            {
                var warnings = new List<string>();
                var plan = IasModuleService.PlanDroppedVpks(vpks, warnings, out var onlyMaterials);
                if (onlyMaterials && converted && !vpks.Any(path => recorded.Contains(Path.GetFileName(path))))
                {
                    // 主体已删，只剩同组材质。按缺原件处理，仍须核对护甲补丁。
                    facts = facts with { Source = body ? IasLibrarySource.CustomModel : IasLibrarySource.Standard,
                        SourcePackages = [], SourceVpks = [] };
                }
                else if (plan.Groups.Count == 0)
                    return facts with { Error = string.Join(" ", warnings.Prepend(plan.NoModelsMessage)) };
                else if (plan.Groups.Count != 1) return facts with { Error = L.T("VPK 中有多个角色主体") };
                else
                {
                    var group = plan.Groups.Single();
                    vpks = [group.ModelVpkPath, .. group.MaterialVpkPaths];
                }
            }
            if (facts.UsesOriginal)
            {
                var model = vpks.Length != 0 ? vpks[0] : others[0];
                if (recorded.Count != 0 && !recorded.Contains(Path.GetFileName(model)))
                    return facts with { Error = L.T("角色原件与转换记录不符") };
                var inputs = vpks.Length == 0 ? others : vpks;
                var payloadFiles = inputs.SelectMany(path => SourcePackageFiles.EnumeratePayload(path)
                    .OrderBy(file => file != path).ThenBy(file => file, StringComparer.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                foreach (var file in payloadFiles)
                {
                    RejectLink(file);
                    using var stream = File.OpenRead(file);
                    if (stream.Length == 0) return facts with { Error = L.T("原件为空：") + Path.GetFileName(file) };
                }
                return facts with { SourceVpks = vpks, SourcePackages = inputs, Files = payloadFiles };
            }
            var patches = (body ? files : ModNodePayloadLayout.EnumerateEffectiveFilesByName(root).Values.AsEnumerable())
                .Where(path => parser.TryParse(Path.GetFileName(path), out _)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var path in patches) RejectLink(path);
            return facts with { Files = patches, Error = patches.Any(IsBase) ? null :
                converted ? MissingVpkReason : body ? CustomModelReason : null };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or InvalidOperationException or ArgumentException)
        {
            return new(body ? IasLibrarySource.CustomModel : IasLibrarySource.Standard, [], false, 0, null)
                { IsBody = body, Error = L.T("读取转换来源失败：") + ex.Message };
        }
    }

    private static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException(L.T("无法使用链接文件：") + Path.GetFileName(path));
    }

    public static string? UnavailableReason(IasLibraryModFacts facts) => facts.Error;

    /// <summary>衣柜里记录的目标护甲条目；没有（或目标是素体）时为 null。</summary>
    private static uint? ReadWardrobeTargetItemId(string modDirectory)
    {
        try
        {
            var path = Path.Combine(modDirectory, "wardrobe.json");
            if (!File.Exists(path) || new FileInfo(path).Length > 4 * 1024 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("targetItemId", out var id) &&
                id.ValueKind == JsonValueKind.Number && id.TryGetUInt32(out var value) ? value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 库目录名里记录的编号：纯数字目录（创意工坊 ID），或以 _AR 加数字结尾（站点编号）。
    /// 只认这两种固定形态的目录名，不拆显示名。
    /// </summary>
    public static string? NumberOf(string relativePath)
    {
        var leaf = Path.GetFileName(Path.TrimEndingDirectorySeparator(relativePath ?? string.Empty));
        if (string.IsNullOrEmpty(leaf)) return null;
        if (leaf.All(char.IsAsciiDigit)) return leaf;
        var match = SiteNumber().Match(leaf);
        return match.Success ? match.Groups[1].Value : null;
    }

    [GeneratedRegex(@"_(AR\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SiteNumber();
}
