using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record IasSocketFrame(string Parent, double[]? Pose, string? Driver, double[]? Motion,
    Dictionary<string,double[]> Offsets);

internal sealed record SocketDescriptor(Dictionary<string,IasSocketFrame> Frames, string[] Protected, string[] Mounts, string[] Units);

public sealed record IasGearItem(string Label, string Archive, string Unit, double[] Offset, string[]? Extras,
    [property: JsonPropertyName("extra_offsets")] Dictionary<string,double[]>? ExtraOffsets)
{
    public string Id => ulong.Parse(Unit, CultureInfo.InvariantCulture).ToString("x16");
    public string Slot { get; internal init; } = "";
    public string Category { get; internal init; } = "";
    public override string ToString() => Label;
}

internal sealed record GearCatalog(Dictionary<string,double[]> Stowed, Dictionary<string,double[]> Drivers,
    Dictionary<string,IasGearItem[]> Items)
{
    internal static readonly GearCatalog Data = Load();
    private static GearCatalog Load()
    {
        using var stream = typeof(GearCatalog).Assembly.GetManifestResourceStream("HD2.EquipmentCatalog")!;
        return JsonSerializer.Deserialize<GearCatalog>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }
}

public sealed partial class IasStandardConverter
{
    public static async Task<IasEquipmentSession> OpenEquipmentAsync(IasPreviewPart outfit, IasFitModel body,
        string gameData, CancellationToken ct)
    {
        var owner = outfit.Owner ?? throw new InvalidDataException("无法定位角色的外观表。");
        var doc = await RunPhysicsWorkerAsync<SocketDescriptor>(new { equipmentOwner = owner.Text }, ct).ConfigureAwait(false);
        return new(doc, body, outfit.Appearances, gameData);
    }

    internal static async Task<IasFitModel> LoadEquipmentAsync(IasGearItem item, GameAssetLookup lookup,
        GameDataUnitMeshReader reader, CancellationToken ct)
    {
        var meshes = new List<IasFitMesh>();
        foreach (var id in new[] { item.Unit }.Concat(item.Extras ?? []))
        {
            var key = new AssetKey(PatchUnitMeshReader.UnitTypeId, ulong.Parse(id,CultureInfo.InvariantCulture));
            GameDataUnitMesh? unit = null;
            await lookup.LocateAsync(key, [item.Archive], async entry =>
            {
                unit = await reader.ReadAsync(entry.SourceFileName, key, allowGlobalDependencySearch:true,
                    cancellationToken:ct, options:UnitMeshReadOptions.Preview).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
            if (unit == null) throw new InvalidDataException($"未找到 {item.Label} 的原版部件 {key.FileId:x16}。");
            var parts = new List<IasFitMesh>();
            AddSurface(unit.Model, parts, ct, includeSkin:false, equipment:true);
            var offset = item.ExtraOffsets?.GetValueOrDefault(id);
            foreach (var mesh in parts)
                meshes.Add(offset == null ? mesh : mesh with { Points = mesh.Points.Select(IasEquipmentSession.Matrix(offset).TransformPoint).ToArray() });
        }
        return IasFitModel.Create(item.Label, meshes);
    }

    private static async Task WriteSocketsAsync(IasPreviewPart outfit, IReadOnlyDictionary<string,IasSocketFrame?> changes,
        Dictionary<string,string> outputs, string stage, CancellationToken ct)
    {
        var owner = outfit.Owner ?? throw new InvalidDataException("无法定位角色的外观表。");
        var original = owner.Entry.SourceFilePath;
        var source = outputs.GetValueOrDefault(original) ?? original;
        var replacement = await RunPhysicsWorkerAsync<string>(new { equipmentOwner = owner.Text, changes }, ct).ConfigureAwait(false);
        var entry = (await scanner.ScanEntriesAsync(source,ct).ConfigureAwait(false)).Single(e => e.AssetKey == owner.Entry.AssetKey);
        var reader = new PatchEntryPayloadReader();
        var payload = await reader.ReadPayloadAsync(entry,ct).ConfigureAwait(false);
        if (entry.AssetKey.TypeId != LuaAssetKeys.LuaTypeId || payload.TocData.Length < 8 ||
            BinaryPrimitives.ReadUInt32LittleEndian(payload.TocData.AsSpan(4)) != LuaResourceFormat.LegacySourceVersion ||
            Encoding.UTF8.GetString(payload.TocData,8,payload.TocData.Length-8).TrimEnd('\0') != owner.Text)
            throw new InvalidDataException("成品外观表已改变或格式不支持，请重新打开。");
        var bytes = new byte[8 + Encoding.UTF8.GetByteCount(replacement)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes,bytes.Length-8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4),LuaResourceFormat.LegacySourceVersion);
        Encoding.UTF8.GetBytes(replacement,bytes.AsSpan(8));
        var written = await new PatchArchiveWriter().WriteAsync(source,Path.Combine(stage,Guid.NewGuid().ToString("N")),
            [new(entry,payload,bytes,payload.GpuResourceData)],cancellationToken:ct).ConfigureAwait(false);
        var read = (await scanner.ScanEntriesAsync(written.TocFilePath,ct).ConfigureAwait(false)).Single(e => e.AssetKey == entry.AssetKey);
        if (!(await reader.ReadPayloadAsync(read,ct).ConfigureAwait(false)).TocData.SequenceEqual(bytes))
            throw new InvalidDataException("成品装备挂点回读不一致。");
        foreach (var suffix in new[]{"",".gpu_resources",".stream"})
            if (File.Exists(original+suffix) && File.Exists(written.TocFilePath+suffix))
                outputs[original+suffix] = written.TocFilePath+suffix;
    }
}
