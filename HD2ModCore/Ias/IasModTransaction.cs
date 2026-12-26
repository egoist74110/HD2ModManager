using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Ias;

internal sealed class IasModTransaction : IDisposable
{
	private readonly StoragePaths _paths;
	private readonly OptionActivationStore? _optionActivations;
	private readonly string _previous;
	private readonly IasSnapshot _snapshot;
	private IasSnapshot.Manifest _manifest;
	private readonly Dictionary<string, string?> _writes = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<string, IReadOnlyDictionary<string, OptionHostState>> _optionChanges = new(StringComparer.OrdinalIgnoreCase);
	private bool _runtimeCaptured;
	private bool _finished;
	internal string Work { get; }
	internal string Backup { get; }
	internal string Export { get; }

	internal IasModTransaction(StoragePaths paths, string root, string game, bool captureRuntime, bool captureComponents,
		OptionActivationStore? optionActivations)
	{
		_paths = paths;
		_optionActivations = optionActivations;
		_previous = IasFileTree.Under(root, "snapshots/previous");
		if (IasSnapshot.Exists(_previous)) throw new InvalidOperationException($"IAS 快照尚未清理：{_previous}");
		_snapshot = new(_previous, root, paths, game);
		_manifest = _snapshot.CreateManifest();
		Work = IasFileTree.Under(root, "temp/" + Guid.NewGuid().ToString("N"));
		var operation = Path.GetFileName(Work);
		Backup = IasFileTree.Under(root, "backup/" + operation);
		Export = IasFileTree.Under(root, "export/" + operation);
		var published = false;
		try
		{
			// 先写好空清单，再让恢复入口可见。中断时不会留下一个无法识别的空快照。
			var preparing = Path.Combine(Work, "snapshot");
			Directory.CreateDirectory(preparing);
			new IasSnapshot(preparing, root, paths, game).Save(_manifest);
			Directory.CreateDirectory(Path.GetDirectoryName(_previous)!);
			PublishSnapshot(preparing, _previous);
			published = true;
			if (captureRuntime) EnsureRuntimeCaptured();
			if (captureComponents) Capture("components");
			Directory.CreateDirectory(Backup);
			Directory.CreateDirectory(Export);
		}
		catch
		{
			IasFileTree.Delete(Work);
			IasFileTree.Delete(Backup);
			IasFileTree.Delete(Export);
			if (published) IasFileTree.Delete(_previous);
			throw;
		}
	}

	// Windows 上索引器等短暂持有目录句柄时，重命名可能返回拒绝访问或共享冲突。
	internal static void PublishSnapshot(string source, string destination, Action<string, string>? move = null)
	{
		move ??= Directory.Move;
		for (var attempt = 0; ; attempt++)
		{
			try { move(source, destination); return; }
			catch (Exception error) when (attempt < 5 && error is IOException or UnauthorizedAccessException &&
				(error.HResult & 0xffff) is 5 or 32 or 33 && Directory.Exists(source) && !Path.Exists(destination))
			{
				Thread.Sleep(25 << attempt);
			}
		}
	}

	internal async Task<(LibrarySnapshot Snapshot, ModNodeId[] Roots, ModNodeId[] All)> ImportAsync(
		LibrarySnapshot snapshot, string input, string? name, string? label, Guid? replacement,
		CancellationToken token, IasRole? roleReplacement = null, string? companion = null,
		IReadOnlySet<Guid>? registeredIds = null, bool labelWithId = false)
	{
		if (File.Exists(input))
		{
			var directory = Path.Combine(Work, Guid.NewGuid().ToString("N"), Path.GetFileNameWithoutExtension(input));
			IasFileTree.Extract(input, directory, token);
			input = directory;
		}
		var planService = CoreServices.CreateModImportPlanner();
		var plan = await planService.PlanFolderAsync(input, token).ConfigureAwait(false);
		var errors = plan.Diagnostics.Where(d => d.IsBlocking).Select(d => d.Message).ToArray();
		if (errors.Length != 0 || !plan.Items.Any(item => item.Role is ImportPlanItemRole.Host or ImportPlanItemRole.PlaceholderHost))
			throw new InvalidDataException($"IAS 包导入预检失败：{string.Join("；", errors.DefaultIfEmpty("没有可导入的主体"))}");

		var stage = Path.Combine(Work, Guid.NewGuid().ToString("N"));
		var stagePaths = new StoragePaths(stage);
		var importer = CoreServices.CreateModImportExecutionService(stagePaths);
		var imported = await importer.ImportFolderAsync(input, token).ConfigureAwait(false);
		var nodes = snapshot.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
		var staged = imported.Snapshot.Nodes;
		var roots = imported.ImportedNodeIds.Where(id => staged.TryGetValue(id, out var node) && node.Metadata.Kind == ModNodeKind.Standard).Distinct().ToArray();
		if (roots.Length == 0) throw new InvalidDataException("IAS 包没有可部署的主体。");
		if (label == "IAS 系统" && (roots.Length != 1 || staged.Count != 1))
			throw new InvalidDataException("IAS data 包必须只含一个主体。");
		if (replacement is { } existing && nodes.TryGetValue(new(existing), out var previous))
		{
			var fresh = staged[roots.Single()];
			var next = fresh with
			{
				Id = previous.Id,
				RelativePath = previous.RelativePath,
				Metadata = fresh.Metadata with { Name = name!, Notes = Label(fresh.Metadata.Notes, label), CreatedUtc = previous.Metadata.CreatedUtc }
			};
			nodes[previous.Id] = next;
			var source = IasFileTree.Under(stagePaths.ModsDirectory, fresh.RelativePath);
			WriteMetadata(source, next);
			_writes[ModPath(previous.RelativePath)] = source;
			return (snapshot with { Nodes = nodes }, [previous.Id], [previous.Id]);
		}

		var previousRoots = roleReplacement?.ModIds.Select(id => new ModNodeId(id)).ToArray();
		var owned = (roleReplacement?.OwnedModIds ?? roleReplacement?.ModIds ?? []).Select(id => new ModNodeId(id)).ToHashSet();
		var reclaimable = new HashSet<ModNodeId>();
		if (roleReplacement is null && companion is not null)
			foreach (var id in roots)
			{
				if (registeredIds?.Contains(id.Value) == true || !nodes.TryGetValue(id, out var node) ||
					(!IasLibraryScan.IsMarked(node) && IasLibraryScan.ReadCandidate(_paths, node, token) is null)) continue;
				reclaimable.Add(id);
				reclaimable.UnionWith(IasLibraryScan.PackagedOptions(snapshot, node).Where(option =>
					registeredIds?.Contains(option.Value) != true));
			}
		var mapping = staged.Keys.ToDictionary(id => id);
		if (previousRoots is { Length: 1 } && roots.Length == 1)
			mapping[roots[0]] = previousRoots[0];
		else if (previousRoots is not null && !previousRoots.ToHashSet().SetEquals(roots))
			throw new InvalidDataException("新版 IAS 主包的主体结构发生变化，无法保留原角色的设置。");
		if (roleReplacement is not null)
		{
			var previousOptions = owned.Where(snapshot.Nodes.ContainsKey).Select(id => snapshot.Nodes[id])
				.Where(node => node.Metadata.Kind == ModNodeKind.Option && node.Metadata.SourcePackagePath is not null)
				.ToLookup(node => node.Metadata.SourcePackagePath!, StringComparer.OrdinalIgnoreCase);
			foreach (var node in staged.Values.Where(node => node.Metadata.Kind == ModNodeKind.Option && !owned.Contains(node.Id)))
			{
				if (node.Metadata.SourcePackagePath is not { } path) continue;
				var candidates = previousOptions[path].ToArray();
				if (candidates.Length == 1 && !staged.ContainsKey(candidates[0].Id)) mapping[node.Id] = candidates[0].Id;
			}
		}
		if (mapping.Values.Distinct().Count() != mapping.Count)
			throw new InvalidDataException("新版 IAS 主包的主体身份和已有选项重叠。");

		foreach (var (id, node) in staged)
		{
			var isRoot = roots.Contains(id);
			var targetId = mapping[id];
			nodes.TryGetValue(targetId, out var existingNode);
			if (isRoot && existingNode is not null && label is null && replacement is null && roleReplacement is null &&
				existingNode.Metadata.IsLogicalContainer && !IasLibraryScan.IsMarked(existingNode))
				throw new InvalidOperationException($"库中已有同编号的「{existingNode.Metadata.Name}」。如要转换库里的版本，请在 IAS 页点「从库里选 Mod 转 IAS」。原包未覆盖。");
			if (existingNode is not null && !owned.Contains(targetId) && !reclaimable.Contains(targetId))
				throw new InvalidOperationException($"IAS 主包和库里的「{existingNode.Metadata.Name}」使用了同一个 Mod 编号，无法安全覆盖。");
			var existingPath = existingNode is null ? null : ModPath(existingNode.RelativePath);
			var installed = node with
			{
				Id = targetId,
				RelativePath = existingNode?.RelativePath ?? node.RelativePath,
				Children = node.Children.Select(child => mapping.GetValueOrDefault(child, child))
					.Concat(existingNode?.Children.Where(child => !owned.Contains(child)) ?? []).Distinct().ToArray(),
				Metadata = node.Metadata with
				{
					Name = existingNode?.Metadata.Name ?? (isRoot && roots.Length == 1 && name is not null ? name : node.Metadata.Name),
					Notes = isRoot ? EnsureLabel(existingNode?.Metadata.Notes ?? node.Metadata.Notes,
						labelWithId && label is not null ? $"{label} {targetId.Value:N}" : label) :
						existingNode?.Metadata.Notes ?? node.Metadata.Notes,
					CreatedUtc = existingNode?.Metadata.CreatedUtc ?? node.Metadata.CreatedUtc,
					HostModGuids = node.Metadata.HostModGuids?.Select(MapId).ToArray(),
					SuppressDefaultDirectOptionActivation = existingNode?.Metadata.SuppressDefaultDirectOptionActivation ??
						node.Metadata.SuppressDefaultDirectOptionActivation,
					IsOptionGroup = existingNode?.Metadata.IsOptionGroup ?? node.Metadata.IsOptionGroup
				}
			};
			while (existingPath is null && (Path.Exists(ModPath(installed.RelativePath)) || _writes.ContainsKey(ModPath(installed.RelativePath))))
				installed = installed with { RelativePath = $"ias-{Guid.NewGuid():N}" };
			var source = IasFileTree.Under(stagePaths.ModsDirectory, node.RelativePath);
			WriteMetadata(source, installed, existingPath);
			if (isRoot && companion is not null)
				File.Copy(companion, Path.Combine(source, IasLibraryScan.CompanionFile), overwrite: true);
			_writes[ModPath(installed.RelativePath)] = source;
			nodes[targetId] = installed;
		}
		var options = CoreServices.CreateOptionActivationStore(stagePaths).CreateSnapshot();
		foreach (var (key, value) in options.Options)
		{
			if (Guid.TryParse(key, out var guid) && mapping.TryGetValue(new(guid), out var target) && nodes.ContainsKey(target) &&
				!snapshot.Nodes.ContainsKey(target))
				// 同一事务里先卸载再导入同编号选项（重新转换）时，新导入的选项状态覆盖卸载留下的空记录。
				_optionChanges[target.Value.ToString("N")] = value.ToDictionary(pair => MapId(pair.Key), pair => pair.Value,
					StringComparer.OrdinalIgnoreCase);
		}
		var nextSnapshot = RemoveMods(snapshot with { Nodes = nodes },
			owned.Except(mapping.Values).Select(id => id.Value));
		return (nextSnapshot, roots.Select(id => mapping[id]).ToArray(), mapping.Values.ToArray());

		string MapId(string id) => Guid.TryParse(id, out var guid) && mapping.TryGetValue(new(guid), out var mapped)
			? mapped.Value.ToString("N") : id;
	}

	internal LibrarySnapshot RemoveMods(LibrarySnapshot snapshot, IEnumerable<Guid> ids, bool includePackagedOptions = false)
	{
		var removed = ids.Select(id => new ModNodeId(id)).ToHashSet();
		if (removed.Count == 0) return snapshot;
		// IAS 转换出的 Mod 带着自己的「启用」选项（只挂在它名下）。删主 Mod 时这些选项一并删，
		// 否则会被当成"其他 Mod 引用了要卸载的内容"而卸载 / 重新转换失败。
		var removedHosts = removed.Select(id => id.Value.ToString("N")).ToHashSet(StringComparer.OrdinalIgnoreCase);
		// 普通源包可能有「分组 → 配色 → 资源」多层选项。只扩展原始主体的同包独占节点，
		// 不把这些后代当成新的卸载主体，以免连带删除外部 Mod 的选项。
		if (includePackagedOptions)
			foreach (var id in removed.ToArray())
				if (snapshot.Nodes.TryGetValue(id, out var root))
					removed.UnionWith(IasLibraryScan.PackagedOptions(snapshot, root));
		foreach (var node in snapshot.Nodes.Values)
		{
			var hosts = node.Metadata.HostModGuids;
			if (node.Metadata.Kind == ModNodeKind.Option && hosts is { Count: > 0 } &&
				hosts.All(host => removedHosts.Contains(host.Replace("-", string.Empty))))
				removed.Add(node.Id);
		}
		var nodes = snapshot.Nodes.Where(pair => !removed.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
		var options = OptionRelationshipGraph.Create(snapshot);
		foreach (var reference in nodes.Values)
			if (reference.Children.Any(removed.Contains) || options.GetParents(reference.Id).Any(removed.Contains) ||
				options.GetDirectOptions(reference.Id).Any(option => removed.Contains(option.Id)))
				throw new InvalidOperationException($"其他 Mod 引用了要卸载的 IAS 内容：{reference.Metadata.Name}");
		foreach (var id in removed)
		{
			if (!snapshot.Nodes.TryGetValue(id, out var node)) continue;
			_writes[ModPath(node.RelativePath)] = null;
			_optionChanges[id.Value.ToString("N")] = new Dictionary<string, OptionHostState>();
		}
		var profiles = new ProfileMutationService();
		var current = snapshot;
		foreach (var profile in snapshot.Profiles)
		{
			var entries = profile.Entries.Where(entry => removed.Contains(entry.NodeId)).Select(entry => entry.NodeId).ToArray();
			if (entries.Length == 0) continue;
			var result = profiles.RemoveEntries(current, profile.Id, entries);
			if (!result.Succeeded) throw new InvalidOperationException($"无法从配置移除 IAS：{result.Message}");
			current = result.Snapshot;
		}
		return current with { Nodes = nodes };
	}

	internal void VerifyPreservedPatches(ModNode node, CancellationToken token)
	{
		var existing = ModPath(node.RelativePath);
		var staged = _writes[existing] ?? throw new InvalidDataException("补入材质时缺少暂存目录。");
		foreach (var file in IasLibraryScan.ReadFiles(existing, token).Where(IasPackageDetector.IsPatch))
		{
			token.ThrowIfCancellationRequested();
			var replacement = IasFileTree.Under(staged, Path.GetRelativePath(existing, file));
			if (!File.Exists(replacement) || !IasFileTree.SameContents(file, replacement))
				throw new InvalidDataException($"已有补丁与拖入包不同，未覆盖「{node.Metadata.Name}」。");
		}
	}

	internal string Revision(LibrarySnapshot snapshot, IEnumerable<ModNodeId> ids, CancellationToken token) =>
		string.Join("/", ids.Select(id =>
		{
			var target = ModPath(snapshot.Nodes[id].RelativePath);
			var directory = _writes[target]!;
			return IasLibraryScan.Revision(directory, IasLibraryScan.ReadFiles(directory, token), token);
		}));

	internal async Task PublishAsync(LibrarySnapshot next, JsonModLibraryStore store, CancellationToken token)
	{
		var step = $"备份模组库文件 {_paths.LibraryPath}";
		try
		{
			Capture("manager/library.json");
			step = $"备份配置文件 {_paths.ProfilesPath}";
			Capture("manager/profiles.json");
			var optionsPath = Path.Combine(_paths.ModsDirectory, "option-activations.json");
			if (_optionChanges.Count != 0)
			{
				step = $"备份选项文件 {optionsPath}";
				Capture("manager/option-activations.json");
			}

			foreach (var (target, source) in _writes)
			{
				token.ThrowIfCancellationRequested();
				step = $"备份模组目录 {target}";
				Capture("manager/nodes/" + _manifest.Entries.Count, Path.GetRelativePath(_paths.ModsDirectory, target));
				step = source is null ? $"移除模组目录 {target}" : $"写入模组目录 {target}（来源 {source}）";
				IasFileTree.Delete(target);
				if (source is not null) IasFileTree.Copy(source, target);
			}
			if (_optionChanges.Count != 0)
			{
				step = $"更新选项文件 {optionsPath}";
				var previous = await OptionActivationStore.TryLoadReadOnlySnapshotAsync(optionsPath, token).ConfigureAwait(false);
				var options = previous.Options.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
				foreach (var (key, value) in _optionChanges)
				{
					if (value.Count == 0) options.Remove(key);
					else options[key] = value;
				}
				var optionStore = _optionActivations ?? CoreServices.CreateOptionActivationStore(_paths);
				await optionStore.RestoreSnapshotAsync(new(options), token).ConfigureAwait(false);
			}
			step = $"提交模组库清单 {_paths.LibraryPath} 和 {_paths.ProfilesPath}";
			await store.SaveAsync(next, token).ConfigureAwait(false);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			throw new IasLibraryPublishException(step, error);
		}
	}

	private void Capture(string relative, string? node = null)
	{
		var entry = new IasSnapshot.Entry(relative, false, node);
		var target = _snapshot.Target(entry);
		var copy = IasFileTree.Under(_previous, relative);
		var exists = IasSnapshot.Exists(target);
		IasFileTree.Copy(target, copy, preserveAttributes: true);
		if (exists && !IasSnapshot.Exists(copy)) throw new IOException($"无法保存 IAS 快照：{target}");
		_manifest.Entries.Add(entry with { Exists = exists });
		_snapshot.Save(_manifest);
	}

	internal void EnsureRuntimeCaptured()
	{
		if (_runtimeCaptured) return;
		Capture("Runtime");
		Capture("library");
		_runtimeCaptured = true;
	}

	internal void CaptureManagedModRegistration()
	{
		Capture("library/managed-mod.json");
		Capture(IasDeploymentService.PanelBootstrapReceipt);
	}

	internal string StagedDirectory(ModNode node) =>
		_writes.GetValueOrDefault(ModPath(node.RelativePath)) ?? throw new InvalidOperationException("缺少暂存的 IAS 角色。");

	internal void StagePhysicsFile(string target, string replacement) =>
		_writes.Add(ModPath(Path.GetRelativePath(_paths.ModsDirectory, target)), replacement);

	internal void SetPhysicsHistory(Guid source, string? folder)
	{
		var relative = "physics-history/" + source.ToString("N");
		var target = _snapshot.Target(new(relative, false));
		if (folder == null && !IasSnapshot.Exists(target)) return;
		Capture(relative);
		IasFileTree.Delete(target);
		if (folder != null) IasFileTree.Copy(folder, target);
	}

	internal void CaptureShaderToggler()
	{
		const string relative = "game/ShaderToggler.ini";
		var path = _snapshot.Target(new(relative, false));
		if (Directory.Exists(path)) throw new IOException("ShaderToggler.ini 的位置被目录占用。");
		Capture(relative);
	}

	internal void RecordDeployment(IasSnapshot.Deployment deployment)
	{
		var manifest = _manifest with { PriorDeployment = deployment };
		_snapshot.Save(manifest);
		_manifest = manifest;
	}

	internal IasSnapshot.Deployment? PriorDeployment => _manifest.PriorDeployment;
	internal Task RollbackAsync() => _snapshot.RestoreFilesAsync(_manifest, _optionActivations);

	internal void Finish(string result)
	{
		_snapshot.Finish(result);
		_finished = true;
	}

	public void Dispose()
	{
		var clock = System.Diagnostics.Stopwatch.StartNew();
		try { DisposeCore(); }
		finally { IasTiming.Record("清理暂存与快照", clock.Elapsed); }
	}

	private void DisposeCore()
	{
		IasSnapshot.Clean(Work);
		if (_finished)
		{
			try { IasSnapshot.RemoveFinished(_previous); }
			catch (Exception error) when (error is IOException or UnauthorizedAccessException)
			{
				System.Diagnostics.Trace.TraceWarning($"无法移走已完成的 IAS 快照：{_previous}，{error.Message}");
			}
		}
		if (!Directory.EnumerateFileSystemEntries(Export).Any()) IasSnapshot.Clean(Export);
		if (!Directory.EnumerateFileSystemEntries(Backup).Any()) IasSnapshot.Clean(Backup);
	}

	private string ModPath(string relative) => IasFileTree.Under(_paths.ModsDirectory, relative);
	private static void WriteMetadata(string directory, ModNode node, string? previousDirectory = null)
	{
		var previous = ModSettingsFile.TryRead(previousDirectory ?? directory);
		var error = ModSettingsFile.TryWrite(directory, new(ModSettingsFile.CurrentSchema, previous?.EnabledMaterialPatches,
			node.Id.Value.ToString("N"), node.Metadata.Name, node.Metadata.Notes));
		if (error is not null) throw new IOException($"无法写入 IAS Mod 标识：{error}");
	}
	private static string? Label(string? notes, string? label) =>
		label is null ? notes : string.IsNullOrEmpty(notes) ? $"[{label}]" : $"[{label}] {notes}";
	private static string? EnsureLabel(string? notes, string? label) =>
		label is not null && notes?.StartsWith($"[{label}]", StringComparison.Ordinal) == true ? notes : Label(notes, label);
}

internal sealed class IasLibraryPublishException(string step, Exception cause)
	: IOException($"{step}失败（0x{cause.HResult:x8}）。{cause.Message}", cause)
{
	internal bool MayBeTransient { get; } = OperatingSystem.IsWindows() && cause.HResult is (
		unchecked((int)0x80070005) or // ERROR_ACCESS_DENIED
		unchecked((int)0x80070020) or // ERROR_SHARING_VIOLATION
		unchecked((int)0x80070021));  // ERROR_LOCK_VIOLATION
}

