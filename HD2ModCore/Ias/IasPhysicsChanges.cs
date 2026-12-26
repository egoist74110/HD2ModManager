using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Ias;

public sealed record IasHairSettings(float Front, float Back, ulong[] FrontTextures, ulong[] BackTextures,
    Dictionary<ulong,HD2SourceModel.MaterialColor>? Colors = null);

public sealed record IasPhysicsRevision(Guid Source, Guid Product, string Revision, string[] Files, bool CanUndo, bool CanRestore, bool CanRestoreModel = false)
{
    public IasHairSettings? Hair { get; init; }
    public IReadOnlyDictionary<string,string> OriginalGpu { get; init; } = new Dictionary<string,string>();
}
public enum IasPhysicsEdit { Apply, Undo, Restore }
public delegate Task<IReadOnlyDictionary<string,string>> IasPhysicsWriter(
	IReadOnlyList<string> patches, string stage, CancellationToken token);

public sealed partial class IasDeploymentService
{
	private sealed record PhysicsFile(ModNodeId Node, string Path, string Key, string Digest);
	private sealed record PhysicsHistory(string Revision, Dictionary<string,string> Original, Dictionary<string,string> Last, Dictionary<string,string>? Model = null, IasHairSettings? Hair = null);
	private string HistoryPath(Guid source) => IasFileTree.Under(_root, $"physics-history/{source:N}");

	private static string Digest(string file, CancellationToken ct)
	{
		using var stream = File.OpenRead(file);
		using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
		var buffer = new byte[65536];
		int read;
		while ((read = stream.Read(buffer)) > 0)
		{
			ct.ThrowIfCancellationRequested();
			hash.AppendData(buffer, 0, read);
		}
		return Convert.ToHexString(hash.GetHashAndReset());
	}

	private static string PhysicsRevision(IEnumerable<PhysicsFile> files) =>
		Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(
			files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => $"{f.Key}\0{f.Digest}\0")))));

	private PhysicsFile[] PhysicsFiles(LibrarySnapshot snapshot, ModNode product, CancellationToken ct, IasModTransaction? staged = null)
	{
		var files = new List<PhysicsFile>();
		foreach (var id in IasLibraryScan.PackagedOptions(snapshot, product).Prepend(product.Id).Distinct())
		{
			var mod = snapshot.Nodes[id];
			var dir = staged?.StagedDirectory(mod) ?? IasFileTree.Under(_paths.ModsDirectory, mod.RelativePath);
			foreach (var path in IasLibraryScan.ReadFiles(dir, ct).Where(IasPackageDetector.IsPatch))
			{
				var relative = Path.GetRelativePath(dir, path);
				var file = IasFileTree.Under(dir, relative);
				files.Add(new(id, file, $"{id.Value:N}/{relative}", Digest(file, ct)));
			}
		}
		if (!files.Any(f => IasPackageDetector.IsPatchPayload(f.Path)))
			throw new InvalidDataException("角色没有可读成品补丁。");
		return files.ToArray();
	}

	private PhysicsHistory? CurrentHistory(Guid source, string revision)
	{
		var path = IasFileTree.Under(HistoryPath(source), "index.json");
		if (!File.Exists(path)) return null;
		if (new FileInfo(path).Length > 4*1024*1024) throw new InvalidDataException("角色物理恢复清单过大。");
		var history = JsonSerializer.Deserialize<PhysicsHistory>(File.ReadAllText(path));
		if (history?.Original == null || history.Last == null) throw new InvalidDataException("角色物理恢复清单损坏。");
		return history.Revision == revision ? history : null;
	}

	private IasOfficialRole PhysicsRole(LibrarySnapshot snapshot, Guid source, CancellationToken ct) =>
		ReadOfficialRoles(snapshot, ct).SingleOrDefault(r => r.Converted && r.SourceId == source)
			?? throw new InvalidOperationException("找不到可供测试的 IAS 成品。");

	private static string[] PhysicsTocs(IEnumerable<PhysicsFile> files) =>
		files.Select(f => f.Path).Where(IasPackageDetector.IsPatchPayload).ToArray();

	public async Task<IasPhysicsRevision> ReadPhysicsSourceAsync(Guid source, CancellationToken ct)
	{
		var snapshot = await LoadModsAsync(ct).ConfigureAwait(false);
		var role = PhysicsRole(snapshot, source, ct);
		var files = PhysicsFiles(snapshot, role.Mod, ct);
		var revision = PhysicsRevision(files);
		var history = CurrentHistory(source, revision);
		var originals = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
		foreach (var file in files.Where(f => f.Path.EndsWith(".gpu_resources",StringComparison.OrdinalIgnoreCase)))
		{
			if (history?.Model?.GetValueOrDefault(file.Key) is not { Length:64 } digest || !digest.All(char.IsAsciiHexDigit)) continue;
			var backup = IasFileTree.Under(HistoryPath(source),digest+".bin");
			if (File.Exists(backup) && Digest(backup,ct)==digest) originals.Add(file.Path,backup);
		}
		return new(source, role.Mod.Id.Value, revision, PhysicsTocs(files), history?.Last.Count > 0, history?.Original.Count > 0, history?.Model?.Count > 0)
		{ OriginalGpu = originals, Hair = history?.Hair };
	}

	public Task ChangePhysicsAsync(IasPhysicsRevision expected, IasPhysicsEdit edit, IasPhysicsWriter? writer, CancellationToken ct) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var role = PhysicsRole(snapshot, expected.Source, ct);
			var files = PhysicsFiles(snapshot, role.Mod, ct);
			if (role.Mod.Id.Value != expected.Product || PhysicsRevision(files) != expected.Revision)
				throw new InvalidOperationException("角色在预览后发生了变化，请重新打开预览。");
			var next = await StagePhysicsAsync(tx, snapshot, expected.Source, files, edit, writer, false, ct).ConfigureAwait(false);
			return (next, role.Enabled);
		}, ct, captureRuntime: false);

	public Task ChangeModelAsync(IasPhysicsRevision expected, IasPhysicsWriter? writer, string? copyName, CancellationToken ct, IasHairSettings? hair = null) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var role = PhysicsRole(snapshot, expected.Source, ct);
			var files = PhysicsFiles(snapshot, role.Mod, ct);
			if (role.Mod.Id.Value != expected.Product || PhysicsRevision(files) != expected.Revision)
				throw new InvalidOperationException("角色已变化，请重新打开模型编辑器。");
			var guarded = writer;
			if (writer != null && ReadOwnerScripts(snapshot, role.Mod, ct).Any(script => HasMorphModel(script)))
				guarded = async (patches, stage, token) =>
				{
					var outputs = await writer(patches, stage, token).ConfigureAwait(false);
					return await IasMorphGuard.VerifySocketsAsync(patches, outputs, stage, token).ConfigureAwait(false);
				};
			if (copyName is not null)
			{
				ArgumentNullException.ThrowIfNull(guarded);
				ArgumentException.ThrowIfNullOrWhiteSpace(copyName);
				var stage = Directory.CreateDirectory(Path.Combine(tx.Work, "editor")).FullName;
				var changes = await guarded(PhysicsTocs(files), stage, ct).ConfigureAwait(false);
				var archive = await new ModExporter(_paths).ExportModelCopyAsync(role.Mod.Id, snapshot, tx.Export, changes, ct)
					.ConfigureAwait(false);
				var copy = await tx.ImportAsync(snapshot, archive, copyName, OfficialRoleTag.TrimEnd(), null, ct,
					labelWithId: true).ConfigureAwait(false);
				if (copy.Roots.Length != 1 || copy.All.Any(snapshot.Nodes.ContainsKey))
					throw new InvalidDataException("副本编号冲突。");
				return (copy.Snapshot, false);
			}
			var next = await StagePhysicsAsync(tx, snapshot, expected.Source, files,
				guarded == null ? IasPhysicsEdit.Restore : IasPhysicsEdit.Apply, guarded, false, ct, modelEdit:true, hair:hair).ConfigureAwait(false);
			return (next, role.Enabled);
		}, ct, captureRuntime:false);

	private async Task<LibrarySnapshot> StagePhysicsAsync(IasModTransaction tx, LibrarySnapshot snapshot,
		Guid source, PhysicsFile[] files, IasPhysicsEdit edit, IasPhysicsWriter? writer, bool rebuilding, CancellationToken ct, bool modelEdit = false, IasHairSettings? hair = null)
	{
		var previous = rebuilding ? null : CurrentHistory(source, PhysicsRevision(files));
		var byKey = files.ToDictionary(f => f.Key, StringComparer.Ordinal);
		var byPath = files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase);
		var physics = previous?.Original ?? [];
		var models = previous?.Model ?? [];
		var originals = modelEdit ? models : physics;
		var last = modelEdit ? previous?.Last ?? [] : new Dictionary<string,string>();
		var stage = Directory.CreateDirectory(Path.Combine(tx.Work, "physics")).FullName;
		var changes = new Dictionary<string,string>();
		string Backup(string digest)
		{
			if (digest is not { Length: 64 } || !digest.All(char.IsAsciiHexDigit))
				throw new InvalidDataException("角色物理恢复摘要无效。");
			var backup = IasFileTree.Under(HistoryPath(source), digest + ".bin");
			if (!File.Exists(backup) || Digest(backup, ct) != digest) throw new InvalidDataException("角色物理备份损坏或缺失。");
			return backup;
		}
		if (edit == IasPhysicsEdit.Apply)
		{
			ArgumentNullException.ThrowIfNull(writer);
			var replacements = await writer(PhysicsTocs(files), stage, ct).ConfigureAwait(false);
			foreach (var (target, replacement) in replacements)
			{
				if (!byPath.TryGetValue(target, out var file)) throw new InvalidDataException("候选补丁不属于当前角色。");
				var path = IasFileTree.Under(stage, Path.GetRelativePath(stage, replacement));
				if (Digest(path, ct) == file.Digest) continue;
				changes.Add(file.Key, path);
				if (modelEdit ? physics.ContainsKey(file.Key) || last.ContainsKey(file.Key) : models.ContainsKey(file.Key))
					throw new InvalidOperationException("模型和物理修改涉及同一个补丁，请先恢复另一项修改或另存角色。");
				if (!modelEdit) last.Add(file.Key, file.Digest);
				originals.TryAdd(file.Key, file.Digest);
			}
		}
		else
		{
			var restore = edit switch
			{
				IasPhysicsEdit.Undo => previous?.Last,
				IasPhysicsEdit.Restore => originals,
				_ => throw new ArgumentOutOfRangeException(nameof(edit))
			};
			if (restore is not { Count: > 0 }) throw new InvalidOperationException(modelEdit ? "没有可恢复的模型备份。" : "当前版本没有可恢复的物理备份。");
			foreach (var (key, digest) in restore)
			{
				if (!byKey.ContainsKey(key)) throw new InvalidDataException("物理备份与当前成品不匹配。");
				var local = Path.Combine(stage, Guid.NewGuid().ToString("N"));
				File.Copy(Backup(digest), local);
				changes.Add(key, local);
			}
		}
		var nextHair = modelEdit && edit == IasPhysicsEdit.Restore ? null : hair ?? previous?.Hair;
		if (nextHair is { FrontTextures.Length:0, BackTextures.Length:0 } && nextHair.Colors?.Count is null or 0) nextHair=null;
		if (changes.Count == 0 && (hair == null || nextHair==null && previous?.Hair==null))
		{
			if (rebuilding) { tx.SetPhysicsHistory(source, null); return snapshot; }
			throw new InvalidOperationException(modelEdit ? "没有可应用的模型改动。" : "没有可应用的物理改动。");
		}
		var updated = files.Select(f => changes.TryGetValue(f.Key, out var replacement)
			? f with { Digest = Digest(replacement, ct) } : f).ToArray();
		foreach (var f in updated)
			if (originals.GetValueOrDefault(f.Key) == f.Digest) originals.Remove(f.Key);
		string? history = null;
		if (models.Count > 0 || physics.Count > 0 || last.Count > 0 || nextHair!=null)
		{
			history = Directory.CreateDirectory(Path.Combine(stage, "history")).FullName;
			foreach (var digest in models.Values.Concat(physics.Values).Concat(last.Values).Distinct())
			{
				var input = files.FirstOrDefault(f => f.Digest == digest)?.Path ?? Backup(digest);
				var backup = Path.Combine(history, digest + ".bin");
				File.Copy(input, backup);
				if (Digest(backup, ct) != digest) throw new IOException("备份角色时成品发生变化。");
			}
			File.WriteAllText(Path.Combine(history, "index.json"),
				JsonSerializer.Serialize(new PhysicsHistory(PhysicsRevision(updated), physics, last, models,nextHair)));
		}
		var nodes = snapshot.Nodes.ToDictionary();
		foreach (var (key, replacement) in changes)
		{
			var f = byKey[key];
			if (Digest(f.Path, ct) != f.Digest) throw new IOException("写入前成品补丁发生变化。");
			if (rebuilding)
			{
				// Import keeps the staged tree read-only. Replace the staged directory entry,
				// never write through a possible hard link to the import input.
				IasFileTree.Delete(f.Path);
				IasFileTree.Copy(replacement, f.Path);
			}
			else tx.StagePhysicsFile(f.Path, replacement);
			nodes[f.Node] = nodes[f.Node] with { ContentFingerprint = null };
		}
		tx.SetPhysicsHistory(source, history);
		return snapshot with { Nodes = nodes };
	}
}
