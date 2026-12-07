using System.Buffers.Binary;
using System.Globalization;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

public sealed class ModPhysicsAnalyzer
{
	private const int CompositeReferenceOffset = 0x10;
	private const int NativeAuxiliaryReferenceOffset = 0x18;
	private const int StateMachineReferenceOffset = 0x20;
	private static readonly ulong ClothType = Hd2NameHash.Hash64("cloth");
	private readonly PatchTocScanner scanner = new();
	private readonly PatchEntryPayloadReader payloadReader = new();
	private readonly UnitMeshReader reader = new();
	private readonly IReadOnlyDictionary<uint, string> names;

	public ModPhysicsAnalyzer(string? boneNamesPath = null)
	{
		if (boneNamesPath is null)
		{
			boneNamesPath = Path.Combine(AppContext.BaseDirectory, "data", "resources", "bonehash.txt");
			if (!File.Exists(boneNamesPath))
				boneNamesPath = Path.Combine(AppContext.BaseDirectory, "data", "resources", "ias", "bonehash.txt");
		}
		var table = File.Exists(boneNamesPath) ? SourceRetargetPipeline.ReadBoneHash(boneNamesPath) : UnitBoneNames.Empty;
		names = table.Hashes.Zip(table.Names).GroupBy(row => row.First).ToDictionary(group => group.Key, group => group.First().Second);
	}

	public async Task<ModPhysicsAnalysis> AnalyzeAsync(string path, CancellationToken cancellationToken = default)
	{
		path = Path.GetFullPath(path);
		if (File.Exists(path))
			return IsVpk(path) ? AnalyzeVpk(path, cancellationToken) :
				await AnalyzePatchesAsync(Path.GetFileName(path), path, [path], cancellationToken: cancellationToken).ConfigureAwait(false);
		if (!Directory.Exists(path)) throw new FileNotFoundException("分析输入不存在。", path);
		var main = Path.Combine(path, "main");
		var companion = Path.Combine(path, "companion", "HD2IndependentRig");
		var isIas = Directory.Exists(main) && Directory.Exists(companion);
		var patches = isIas ? Directory.EnumerateFiles(main, "*", SearchOption.AllDirectories).Where(IsPatch) :
			PhysBoneCarrier.EnumeratePatchFiles(path).Where(IsPatch).GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
				.Select(group => group.Last());
		var selected = patches.Order(StringComparer.Ordinal).ToArray();
		if (selected.Length > 0)
			return await AnalyzePatchesAsync(Path.GetFileName(path), path, selected, isIas ? companion : null, cancellationToken).ConfigureAwait(false);
		var sources = Directory.EnumerateFiles(path).Where(IsVpk).Order(StringComparer.Ordinal).ToArray();
		if (sources.Length == 1) return AnalyzeVpk(sources[0], cancellationToken) with { Name = Path.GetFileName(path), Path = path };
		return Summarize(Path.GetFileName(path), path, [], [], sources.Select(source => AnalyzeVpk(source, cancellationToken)).ToArray());
	}

	public async Task<ModPhysicsAnalysis> AnalyzePatchesAsync(string name, string path, IReadOnlyList<string> patches,
		string? iasCompanion = null, CancellationToken cancellationToken = default,
		IReadOnlyList<string>? optionBoneEvidence = null, bool retainPatchInputs = false)
	{
		var units = new List<AnalyzedUnit>();
		var issues = new List<AnalysisIssue>();
		var entries = new Dictionary<(string Archive, AssetKey Key), PatchTocEntry>();
		var rigs = new Dictionary<string, PhysicsBindings.Rig>(StringComparer.Ordinal);
		var rigIssues = new List<string>();
		var ias = IasCoverage.Read(null);
		try { ias = IasCoverage.Read(iasCompanion); }
		catch (Exception ex) when (InputError(ex))
		{
			issues.Add(new(path, "iasRead", ex.Message));
			rigIssues.Add("IAS 配套物理的归属或数据无法读取。");
		}
		foreach (var patch in patches.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(Archive, StringComparer.OrdinalIgnoreCase).ThenBy(PatchNumber).ThenBy(value => value, StringComparer.Ordinal))
		{
			cancellationToken.ThrowIfCancellationRequested();
			try
			{
				foreach (var entry in await scanner.ScanEntriesAsync(patch, cancellationToken).ConfigureAwait(false))
				{
					var key = (Archive(patch), entry.AssetKey);
					if (entries.TryGetValue(key, out var prior) && PatchNumber(prior.SourceFilePath) == PatchNumber(patch))
						issues.Add(new(patch, "ambiguousPatch", $"相同归档、序号重复定义资产 {entry.AssetKey.FileId:x16}。"));
					entries[key] = entry;
				}
			}
			catch (Exception ex) when (InputError(ex)) { issues.Add(new(patch, "patchRead", ex.Message)); }

			try
			{
				var rig = await PhysicsBindings.ReadEmbeddedAsync(patch + ".gpu_resources", cancellationToken).ConfigureAwait(false);
				if (rig is not null) rigs.TryAdd(rig.Digest, rig);
			}
			catch (Exception ex) when (InputError(ex))
			{
				issues.Add(new(patch, "rigRead", ex.Message));
				rigIssues.Add("GPU 尾部已有物理的覆盖无法确认。");
			}
		}

		var sideRigPaths = patches.Select(patch => Path.GetDirectoryName(Path.GetFullPath(patch))!)
			.Append(path).Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase);
		foreach (var directory in sideRigPaths)
		{
			var rigPath = Path.Combine(directory, "physbone-rig.bin");
			if (!File.Exists(rigPath)) continue;
			try
			{
				var rig = PhysicsBindings.ReadRig(await File.ReadAllBytesAsync(rigPath, cancellationToken).ConfigureAwait(false));
				rigs.TryAdd(rig.Digest, rig);
			}
			catch (Exception ex) when (InputError(ex))
			{
				issues.Add(new(rigPath, "rigRead", ex.Message));
				rigIssues.Add("独立管理器 rig 无法读取。");
			}
		}

		var hasCloth = entries.Keys.Any(key => key.Key.TypeId == ClothType);
		var unitEntries = entries.Where(row => row.Key.Key.TypeId == PatchUnitMeshReader.UnitTypeId)
			.OrderBy(row => row.Key.Archive, StringComparer.Ordinal).ThenBy(row => row.Key.Key.FileId).ToArray();
		var modNodes = new List<ILookup<uint, uint>>();
		if (rigs.Count > 0)
		{
			var evidence = unitEntries.Select(row => row.Value).ToList();
			foreach (var optionPatch in (optionBoneEvidence ?? []).Except(patches, StringComparer.OrdinalIgnoreCase))
			{
				try
				{
					evidence.AddRange((await scanner.ScanEntriesAsync(optionPatch, cancellationToken).ConfigureAwait(false))
						.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId));
				}
				catch (Exception ex) when (InputError(ex))
				{
					issues.Add(new(optionPatch, "rigEvidenceRead", ex.Message));
				}
			}
			foreach (var entry in evidence)
			{
				try
				{
					var toc = await ReadTocAsync(entry, cancellationToken).ConfigureAwait(false);
					modNodes.Add(UnitMeshReader.ReadTransformInfoFromUnitToc(toc).NameHashes.ToLookup(hash => hash));
				}
				catch (Exception ex) when (InputError(ex))
				{
					issues.Add(new(entry.SourceFilePath, "rigEvidenceRead", $"{entry.AssetKey.FileId:x16} {ex.Message}"));
				}
			}
		}
		var rigBones = rigs.Values.Select(rig => rig.Bones).ToArray();
		var seen = new HashSet<ulong>();
		foreach (var (key, entry) in unitEntries)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var id = key.Key.FileId;
			seen.Add(id);
			var asset = FormattableString.Invariant($"{key.Archive}/{id:x16}");
			try
			{
				var payload = await payloadReader.ReadPayloadAsync(entry, cancellationToken).ConfigureAwait(false);
				var composite = U64(payload.TocData, CompositeReferenceOffset);
				if (composite != 0 && BinaryPrimitives.ReadUInt32LittleEndian(payload.TocData.AsSpan(0x5c)) == 0)
				{
					units.Add(new(asset, [], [], null, "Composite-backed BoneInfo 超出阶段 1 支持范围。"));
					continue;
				}
				var boneNames = await ReadLocalNames(entries.GetValueOrDefault((key.Archive,
					new(PatchUnitMeshReader.BoneTypeId, U64(payload.TocData, 8)))), cancellationToken).ConfigureAwait(false);
				var model = reader.Read(payload.TocData, payload.GpuResourceData, boneNames: boneNames,
					options: retainPatchInputs ? null : UnitMeshReadOptions.CanonicalSource);
				var nodeNames = names;
				if (boneNames.HasValue)
					nodeNames = boneNames.Hashes.Zip(boneNames.Names).Concat(names.Select(row => (row.Key, row.Value)))
						.GroupBy(row => row.Item1).ToDictionary(group => group.Key, group => group.First().Item2);
				var unit = GeometryInputs.Patch(asset, model, nodeNames);
				var (lua, luaUnknown, rigMatches) = PhysicsBindings.ResolveLua(unit, rigBones, modNodes);
				var (iasChains, iasUnknown) = ias.Resolve(id, unit);
				var unknown = rigIssues.Concat(new[] { luaUnknown, iasUnknown }.OfType<string>()).Distinct().ToList();
				var sm = U64(payload.TocData, StateMachineReferenceOffset);
				var nativeAuxiliary = U64(payload.TocData, NativeAuxiliaryReferenceOffset);
				ExistingChain[] native = [];
				string? nativeStatus = null;
				if (sm != 0)
				{
					try
					{
						var smEntry = entries.GetValueOrDefault((key.Archive, new(TypeId: NativeSimulation.TypeId, FileId: sm)))
							?? throw new InvalidDataException("输入 Patch 集缺少所引用的 SM 资源。");
						native = NativeSimulation.Resolve(await ReadTocAsync(smEntry, cancellationToken).ConfigureAwait(false),
							boneNames, unit);
						nativeStatus = $"原生 SM {sm:x16} 已解析，驱动节点 {native.Length} 个。";
					}
					catch (Exception ex) when (InputError(ex))
					{
						nativeStatus = $"原生 SM {sm:x16} 的模拟范围未解析：{ex.Message}";
						unknown.Add(nativeStatus);
					}
				}
				if (nativeAuxiliary != 0) unknown.Add($"原生 Unit 引用 {nativeAuxiliary:x16} 的动画或 cloth 归属未解析。");
				if (hasCloth) unknown.Add("Patch 集含原生 cloth 资源，受影响的 Unit 和顶点范围未解析。");
				units.Add(PhysicsCoverage.Analyze(unit, [.. lua, .. iasChains, .. native],
					unknown.Count == 0 ? null : string.Join(" ", unknown), detectMixedHair: true)
					with { Slot = model.CustomizationInfo.Slot, RigMatches = rigMatches, NativeSimulation = nativeStatus,
						PatchInput = retainPatchInputs ? new(entry, payload, model, unit) : null });
			}
			catch (CoverageAmbiguityException ex)
			{
				units.Add(new(asset, [], [], ex.Message));
			}
			catch (Exception ex) when (InputError(ex))
			{
				issues.Add(new(entry.SourceFilePath, "unitRead", $"{asset} {ex.Message}"));
			}
		}

		foreach (var missing in ias.Units.Where(id => !seen.Contains(id)).Order())
			issues.Add(new(path, "iasConsumerMissing", $"IAS 可写配置对应的发布 Unit {missing:x16} 不在输入 Patch 集。"));
		if (hasCloth && units.Count == 0)
			issues.Add(new(path, "clothCoverage", "原生 cloth 存在，但没有可核对的 Unit。"));
		if (rigs.Count > 0 && unitEntries.Length == 0)
			issues.Add(new(path, "rigRead", "存在管理器 rig，但没有可核对的 Unit。"));
		return Summarize(name, path, units, issues);
	}

	internal async Task<IReadOnlyList<AnalysisUnit>> ReadRelatedBodiesAsync(IReadOnlyList<string> paths,
		AnalyzedUnit target, CancellationToken ct)
	{
		var bodyType = target.PatchInput!.Model.CustomizationInfo.BodyType;
		var candidates = new List<(string Slot, string Body, AnalysisUnit Unit)>();
		foreach (var patch in paths.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal))
		{
			try
			{
				var entries = await scanner.ScanEntriesAsync(patch, ct).ConfigureAwait(false);
				foreach (var entry in entries.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId))
				{
					try
					{
						var payload = await payloadReader.ReadPayloadAsync(entry, ct).ConfigureAwait(false);
						var model = reader.Read(payload.TocData, payload.GpuResourceData, options: UnitMeshReadOptions.CanonicalSource);
						var info = model.CustomizationInfo;
						if (!BodyCollision.IsBodySlot(info.Slot) ||
							!BodyCollision.BodyTypesCompatible(bodyType, info.BodyType) ||
							model.RawMeshData.Where(mesh => mesh.LodIndex == 0).Sum(mesh => mesh.Vertices.Count) < 12) continue;
						var asset = FormattableString.Invariant($"{Archive(patch)}/{entry.AssetKey.FileId:x16}");
						candidates.Add((info.Slot, info.BodyType, GeometryInputs.Patch(asset, model, names)));
					}
					catch (Exception ex) when (InputError(ex) || ex is CoverageAmbiguityException) { }
				}
			}
			catch (Exception ex) when (InputError(ex)) { }
		}
		return candidates.OrderBy(c => c.Slot, StringComparer.Ordinal).ThenBy(c => c.Body, StringComparer.Ordinal)
			.Select(c => c.Unit).ToArray();
	}

	public static ModPhysicsAnalysis AnalyzeVpk(string path, CancellationToken cancellationToken = default)
	{
		var units = new List<AnalyzedUnit>();
		var issues = new List<AnalysisIssue>();
		try
		{
			using var archive = SourceAssetArchive.Open(path);
			if (archive is EmbeddedCharacterArchive embedded)
			{
				cancellationToken.ThrowIfCancellationRequested();
				var model = embedded.Character.Model;
				var unit = GeometryInputs.Source(path, model, [(0, embedded.Character.Geometry)]);
				units.Add(PhysicsCoverage.Analyze(unit, PhysicsBindings.Source(model)));
				return Summarize(Path.GetFileName(path), path, units, issues);
			}
			foreach (var item in archive.Entries.Where(entry => entry.Path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
				.OrderBy(entry => entry.Path, StringComparer.Ordinal))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					var files = SourceModelLocator.Resolve(archive, item.Path[..^4]);
					var model = SourceModelReader.Read(archive.Read(files.Mdl));
					var vertices = SourceVertexReader.Read(archive.Read(files.Vvd), out _, out _);
					var indices = SourceIndexReader.Read(archive.Read(files.Vtx), out _, out _);
					var lods = indices.SelectMany(part => part.Models).Select(part => part.Lods.Count).DefaultIfEmpty().Max();
					var geometries = Enumerable.Range(0, lods).Select(lod => (lod,
						SourceGeometryBuilder.BuildLod(model, vertices, indices, lod))).ToArray();
					var unit = GeometryInputs.Source(item.Path, model, geometries);
					units.Add(PhysicsCoverage.Analyze(unit, PhysicsBindings.Source(model)));
				}
				catch (Exception ex) when (InputError(ex)) { issues.Add(new(item.Path, "sourceModelRead", ex.Message)); }
			}
		}
		catch (Exception ex) when (InputError(ex))
		{
			issues.Add(new(path, SourceAssetArchive.IsGlbPath(path) ? "glbRead" : path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? "pmxRead" : "vpkRead", ex.Message));
		}
		return Summarize(Path.GetFileName(path), path, units, issues);
	}

	public static ModPhysicsAnalysis Summarize(string name, string path, IReadOnlyList<AnalyzedUnit> units,
		IReadOnlyList<AnalysisIssue> issues, IReadOnlyList<ModPhysicsAnalysis>? options = null, bool alternativeOptions = false)
	{
		options ??= [];
		var parts = units.SelectMany(unit => unit.Parts).ToArray();
		var automatic = parts.Count(part => part.Category != PartCategory.Chest &&
			part.Confidence == PartConfidence.High && part.Coverage == CoverageStatus.Uncovered);
		var confirmation = parts.Count(part => part.Confidence == PartConfidence.NeedsConfirmation && part.Coverage == CoverageStatus.Uncovered);
		var uncertain = parts.Any(part => part.Confidence == PartConfidence.Uncertain || part.Coverage == CoverageStatus.Unknown) ||
			options.Any(option => option.HasUncertainParts);
		var covered = parts.Any(part => part.Coverage == CoverageStatus.Covered) ||
			units.SelectMany(unit => unit.Chains).Any(chain => chain.Status == CoverageStatus.Covered);
		var generatedCoverage = units.SelectMany(unit => unit.Chains).Any(chain => chain.Generated && chain.Status == CoverageStatus.Covered);
		var conflict = issues.Any(issue => issue.Code is "rigRead" or "rigEvidenceRead" or "iasRead" or "iasConsumerMissing" or "clothCoverage" or "ambiguousPatch") ||
			units.Any(unit => unit.Conflict is not null) || options.Any(option => option.ConflictSkip);
		var unsupported = issues.Count > 0 || units.Any(unit => unit.Unsupported is not null) ||
			options.Any(option => option.Conclusion == PhysicsConclusion.Unsupported);
		var (conclusion, reason) = (conflict, unsupported, alternativeOptions && options.Count > 0, automatic, covered, confirmation, uncertain) switch
		{
			(true, _, _, _, _, _, _) => (PhysicsConclusion.Conflict, "已有覆盖或链的独立性无法确认，整个 Mod 跳过。"),
			(_, true, _, _, _, _, _) => (PhysicsConclusion.Unsupported, "至少一份输入无法完整分析，见 Unit 与问题明细。"),
			(_, _, true, _, _, _, _) => (PhysicsConclusion.None, "此节点包含备选项，需选择具体选项后分析，见选项明细。"),
			(_, _, _, > 0, true, _, _) => (PhysicsConclusion.PartiallyAvailable, $"有已有物理，还有 {automatic} 个部位可补。"),
			(_, _, _, > 0, _, _, _) => (PhysicsConclusion.Available, $"有 {automatic} 个把握大的未覆盖部位可补。"),
			(_, _, _, _, _, _, _) when generatedCoverage => (PhysicsConclusion.AlreadyCovered, "已生成的部位有物理覆盖，独立部位仍按各自确认状态处理。"),
			(_, _, _, _, true, 0, false) => (PhysicsConclusion.AlreadyCovered, "识别到的可确认部位已有物理。"),
			(_, _, _, _, _, > 0, _) => (PhysicsConclusion.None, $"没有可自动补的部位，{confirmation} 个部位需确认。"),
			(_, _, _, _, _, _, true) => (PhysicsConclusion.None, "物理：部分部位认不准。"),
			_ => (PhysicsConclusion.None, "没有可补的部位。")
		};
		return new(name, path, conclusion, reason, conflict || unsupported || alternativeOptions ? 0 : automatic,
			conflict || unsupported || alternativeOptions ? 0 : confirmation,
			uncertain, conflict, units, issues, options, alternativeOptions);
	}

	private async Task<UnitBoneNames> ReadLocalNames(PatchTocEntry? entry, CancellationToken ct)
		=> entry is null ? UnitBoneNames.Empty :
			new UnitBoneNamesReader().Read(await ReadTocAsync(entry, ct).ConfigureAwait(false));

	private static async Task<byte[]> ReadTocAsync(PatchTocEntry entry, CancellationToken ct)
	{
		await using var stream = new FileStream(entry.SourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
		if (entry.TocDataOffset > (ulong)stream.Length || entry.TocDataSize > (ulong)stream.Length - entry.TocDataOffset)
			throw new InvalidDataException("Patch TocData 区间越界。");
		var data = new byte[entry.TocDataSize];
		stream.Position = (long)entry.TocDataOffset;
		await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
		return data;
	}

	private static ulong U64(byte[] data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset));
	internal static bool IsVpk(string path) => SourceAssetArchive.IsSupportedPath(path);
	public static bool IsPatch(string path) => PatchNumber(path) >= 0;
	private static string Archive(string path)
	{
		var name = Path.GetFileName(path);
		var at = name.LastIndexOf(".patch_", StringComparison.OrdinalIgnoreCase);
		return (at < 0 ? name : name[..at]).ToLowerInvariant();
	}
	private static int PatchNumber(string path)
	{
		var name = Path.GetFileName(path);
		var at = name.LastIndexOf(".patch_", StringComparison.OrdinalIgnoreCase);
		return at >= 0 && int.TryParse(name.AsSpan(at + 7), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;
	}

	private static bool InputError(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException
		or ArgumentException or OverflowException or IndexOutOfRangeException or InvalidOperationException or NotSupportedException;
}
