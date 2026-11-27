using System.Security.Cryptography;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.AutoPhysics;

public sealed record AutoPhysicsApplyResult(string Source, string? Output, string PresetVersion, int RewrittenPatches,
	int OldRigBones, int MergedRigBones, IReadOnlyList<AutoPhysicsPartResult> Parts, IReadOnlyList<AutoPhysicsSkip> Skipped,
	string? RetainedBackup = null);

public static partial class PatchAutoPhysics
{
	internal static async Task<AutoPhysicsApplyResult> ApplyAsync(ModPhysicsAnalysis analysis, IReadOnlyList<string> patches,
		string output, IReadOnlySet<string>? selection, bool overwrite, CancellationToken ct = default,
		Func<AnalyzedUnit, CancellationToken, Task<BodyCollision.Capsule[]>>? bodyFallback = null)
	{
		var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(analysis.Path));
		output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
		if (!Directory.Exists(source)) throw new InvalidDataException("physics apply 需要普通 Mod 目录。");
		if (ContainsPath(source, output) || ContainsPath(output, source))
			throw new InvalidDataException("输入与输出目录不能相同或互相包含。");
		EnsurePlainPath(source);
		EnsurePlainPath(output);
		if (patches.Any(path => !ContainsPath(source, Path.GetFullPath(path))))
			throw new InvalidDataException("生效 Patch 位于输入 Mod 目录之外。");
		if (File.Exists(output) || Directory.Exists(output) && !overwrite)
			throw new IOException("输出位置已存在，指定 --overwrite 可替换已有目录。");
		var skipped = analysis.Issues.Select(issue => new AutoPhysicsSkip(issue.Input, issue.Reason)).ToList();
		var edits = new List<UnitEdit>();
		var reservedNodes = analysis.Units.SelectMany(unit => unit.PatchInput?.Model.TransformInfo.NameHashes ?? []).ToHashSet();
		var known = analysis.Units.SelectMany(unit => unit.Parts).Select(part => part.Id).ToHashSet(StringComparer.Ordinal);
		foreach (var missing in (selection ?? new HashSet<string>()).Where(id => !known.Contains(id)).Order(StringComparer.Ordinal))
			skipped.Add(new(missing, "部位 ID 不在当前 Mod 的生效 Patch 分析结果中。"));
		var global = analysis.ConflictSkip || analysis.AlternativeOptions || patches.Count == 0 ||
			analysis.Issues.Any(issue => issue.Code is "patchRead" or "unitRead");
		foreach (var unit in analysis.Units)
		{
			if (unit.Unsupported is not null || unit.Conflict is not null)
				skipped.Add(new(unit.Asset, unit.Unsupported ?? unit.Conflict!));
			var selected = new List<PartCandidate>();
			foreach (var part in unit.Parts)
			{
				var reason = global ? analysis.Reason : SkipReason(part, selection);
				if (reason is null) selected.Add(part);
				else skipped.Add(new(part.Id, reason));
			}
			if (selected.Count == 0 || unit.PatchInput is null) continue;
			ct.ThrowIfCancellationRequested();
			var digest = Convert.ToHexString(SHA256.HashData(unit.PatchInput.Payload.GpuResourceData));
			var tocDigest = Convert.ToHexString(SHA256.HashData(unit.PatchInput.Payload.TocData));
			BodyCollision.Capsule[] capsules = [];
			if (selected.Any(part => AutoPhysicsPresets.UsesSuspendedCenterline(part.Category)))
			{
				capsules = BodyCollision.Build(unit, analysis.Units, []);
				if (capsules.Length == 0 && bodyFallback is not null)
					capsules = await bodyFallback(unit, ct).ConfigureAwait(false);
			}
			var edit = EditUnit($"{analysis.Name}\n{tocDigest}\n{digest}", unit, selected, skipped, reservedNodes, capsules);
			if (edit is not null) edits.Add(edit);
		}
		if (edits.Count == 0)
		{
			if (skipped.Count == 0) skipped.Add(new(analysis.Name, analysis.Reason));
			return new(source, null, AutoPhysicsPresets.Version, 0, 0, 0, [], skipped);
		}

		var patchesToEdit = edits.GroupBy(edit => edit.Input.Entry.SourceFilePath, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
		var containers = new Dictionary<string, IReadOnlyList<PhysBoneContainer.Entry>>(StringComparer.OrdinalIgnoreCase);
		var old = new Dictionary<string, byte[]>(StringComparer.Ordinal);
		var sidecars = patches.Select(path => Path.Combine(Path.GetDirectoryName(path)!, PhysBoneRigSidecar.FileName))
			.Append(Path.Combine(source, PhysBoneRigSidecar.FileName))
			.Concat(new[] { PhysBoneRigSidecar.Locate(source) }.OfType<string>())
			.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists).ToArray();
		byte[] merged;
		int oldCount;
		int mergedCount;
		try
		{
			foreach (var patch in patches.Order(StringComparer.Ordinal))
			{
				var container = await PhysBoneCarrier.TryReadContainerFromFileAsync(patch + ".gpu_resources", ct).ConfigureAwait(false);
				if (container is null) continue;
				var records = PhysBoneContainer.ReadRecords(container);
				containers.Add(patch, records);
				var rig = records.SingleOrDefault(record => record.Name == PhysBoneContainerEmbedder.RigRecordName).Data;
				if (rig is not null) AddRig(rig);
			}
			foreach (var path in sidecars)
				AddRig(PhysBoneRigSidecar.TryRead(path) ?? throw new InvalidDataException("已有管理器 rig 的文件头无效。"));
			oldCount = old.Values.Sum(rig => PhysBoneSpringRig.ReadBindings(rig).Count);
			merged = PhysBoneRigMerge.Merge(old.Values, edits.SelectMany(edit => edit.Rigs));
			merged = BodyCollision.Append(merged, old.Values.Select(BodyCollision.Extension),
				edits.SelectMany(edit => edit.Collision));
			mergedCount = PhysBoneSpringRig.ReadBindings(merged).Count;
		}
		catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
		{
			foreach (var part in edits.SelectMany(edit => edit.Parts)) skipped.Add(new(part.Id, $"已有物理无法安全合并：{ex.Message}"));
			return new(source, null, AutoPhysicsPresets.Version, 0, 0, 0, [], skipped);
		}

		var parent = Path.GetDirectoryName(output)!;
		Directory.CreateDirectory(parent);
		var stage = Path.Combine(parent, $".auto-physics-{Guid.NewGuid():N}");
		var backup = Path.Combine(parent, $".auto-physics-before-{Guid.NewGuid():N}");
		string? retainedBackup = null;
		Directory.CreateDirectory(stage);
		try
		{
			CopyDirectory(source, stage, ct);
			string Target(string path) => Path.Combine(stage, Path.GetRelativePath(source, path));
			var scanner = new PatchTocScanner();
			var reader = new PatchEntryPayloadReader();
			var writer = new PatchArchiveWriter(scanner, reader);
			foreach (var (original, changes) in patchesToEdit)
			{
				var target = Target(original);
				var unitEdits = changes.Select(change => new PatchUnitMeshEditResult(change.Input.Entry, change.Input.Payload,
					change.Write.TocData, change.Write.GpuData)).ToArray();
				await writer.WriteAsync(original, Path.GetDirectoryName(target)!, unitEdits, overwriteExisting: true, cancellationToken: ct).ConfigureAwait(false);
				await VerifyPatchAsync(original, target, changes, scanner, reader, ct).ConfigureAwait(false);
			}
			foreach (var patch in patches.Where(path => patchesToEdit.ContainsKey(path) || containers.TryGetValue(path, out var records) &&
				records.Any(record => record.Name == PhysBoneCarrier.RigRecordName)))
			{
				var gpu = Target(patch) + ".gpu_resources";
				var original = containers.GetValueOrDefault(patch) ?? [];
				var records = original.Select(record => record.Name == PhysBoneCarrier.RigRecordName
					? new PhysBoneContainer.Entry(record.Name, merged) : record).ToList();
				if (!records.Any(record => record.Name == PhysBoneCarrier.RigRecordName))
					records.Add(new(PhysBoneCarrier.RigRecordName, merged));
				var carried = await PhysBoneCarrier.TryReadContainerFromFileAsync(gpu, ct).ConfigureAwait(false);
				var length = new FileInfo(gpu).Length - (carried?.Length ?? 0);
				if (carried is not null)
				{
					await using var stream = new FileStream(gpu, FileMode.Open, FileAccess.Write, FileShare.None);
					stream.SetLength(length);
				}
				await PhysBoneCarrier.AppendContainerToFileAsync(gpu, PhysBoneContainer.Build(records, (ulong)length), ct).ConfigureAwait(false);
				var container = await PhysBoneCarrier.TryReadContainerFromFileAsync(gpu, ct).ConfigureAwait(false)
					?? throw new InvalidDataException("派生 Patch 的 GPU 尾部容器读不回。");
				var actual = PhysBoneContainer.ReadRecords(container);
				if (actual.Count != records.Count || actual.Zip(records).Any(pair =>
					pair.First.Name != pair.Second.Name || !pair.First.Data.AsSpan().SequenceEqual(pair.Second.Data)))
					throw new InvalidDataException("派生 Patch 的 GPU 尾部记录回读不一致。");
			}
			foreach (var sidecar in sidecars) await File.WriteAllBytesAsync(Target(sidecar), merged, ct).ConfigureAwait(false);
			ct.ThrowIfCancellationRequested();
			EnsurePlainPath(output);
			if (overwrite && Directory.Exists(output))
			{
				AssertPlainTree(output);
				Directory.Move(output, backup);
			}
			try { Directory.Move(stage, output); }
			catch
			{
				if (Directory.Exists(backup)) Directory.Move(backup, output);
				throw;
			}
			if (Directory.Exists(backup))
			{
				try { DeleteOwnedDirectory(backup); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { retainedBackup = backup; }
			}
		}
		finally
		{
			if (Directory.Exists(stage)) DeleteOwnedDirectory(stage);
		}
		return new(source, output, AutoPhysicsPresets.Version, patchesToEdit.Count, oldCount, mergedCount,
			edits.SelectMany(edit => edit.Parts).ToArray(), skipped, retainedBackup);

		void AddRig(byte[] bytes) => old.TryAdd(Convert.ToHexString(SHA256.HashData(bytes)), bytes);
	}

	private static string? SkipReason(PartCandidate part, IReadOnlySet<string>? selection)
	{
		if (part.Coverage != CoverageStatus.Uncovered) return part.CoverageReason ?? "部位已有物理或覆盖未知。";
		if (part.Confidence == PartConfidence.Uncertain) return part.Rejection ?? "部位几何认不准。";
		if (selection is not null) return selection.Contains(part.Id) ? null : "本次未指定此部位。";
		return part is { Category: not PartCategory.Chest, Confidence: PartConfidence.High } ? null : part.Rejection ?? "此部位需显式指定。";
	}

	private static bool ContainsPath(string directory, string path)
	{
		var relative = Path.GetRelativePath(directory, path);
		return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
	}

	private static void EnsurePlainPath(string path)
	{
		for (var item = path; item is not null; item = Path.GetDirectoryName(item))
		{
			if (File.Exists(item) || Directory.Exists(item)) EnsurePlainEntry(item);
		}
	}

	private static void EnsurePlainEntry(string path)
	{
		if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
			throw new IOException($"Mod 或输出路径包含链接：{path}。");
	}

	private static void AssertPlainTree(string path)
	{
		foreach (var child in Directory.EnumerateFileSystemEntries(path))
		{
			EnsurePlainEntry(child);
			if (Directory.Exists(child)) AssertPlainTree(child);
		}
	}

	private static void CopyDirectory(string source, string output, CancellationToken ct)
	{
		foreach (var entry in Directory.EnumerateFileSystemEntries(source))
		{
			ct.ThrowIfCancellationRequested();
			EnsurePlainEntry(entry);
			var target = Path.Combine(output, Path.GetFileName(entry));
			if (Directory.Exists(entry))
			{
				Directory.CreateDirectory(target);
				CopyDirectory(entry, target, ct);
			}
			else
			{
				File.Copy(entry, target);
				File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
			}
		}
	}

	private static void DeleteOwnedDirectory(string path)
	{
		foreach (var entry in Directory.EnumerateFileSystemEntries(path))
		{
			EnsurePlainEntry(entry);
			if (Directory.Exists(entry)) DeleteOwnedDirectory(entry);
			else
			{
				File.SetAttributes(entry, File.GetAttributes(entry) & ~FileAttributes.ReadOnly);
				File.Delete(entry);
			}
		}
		Directory.Delete(path);
	}
}
