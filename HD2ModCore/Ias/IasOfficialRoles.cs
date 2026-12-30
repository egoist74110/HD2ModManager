using System.IO.Compression;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2ModCore.Localization;

namespace HD2ModCore.Ias;

public sealed record IasOfficialRole(Guid SourceId, ModNode Mod, bool Converted, bool Enabled);

/// <summary>登记进库的 IAS 角色（主包 + 配套包）。<paramref name="Created"/> 为 false 表示覆盖了库里已有的同一个 Mod。</summary>
public sealed record IasRegisteredRole(Guid ModId, bool Created);

public sealed record IasRebuiltPackage(string MainZip, string CompanionZip, string Origin)
{
	/// <summary>已经转换并处理好的成品。有它就直接导入，不再转换。</summary>
	public string? Product { get; init; }
	public string[]? Branches { get; init; }
}

/// <summary>Generator 与 ArmorAssets 目录及其版本。<paramref name="Assets"/> 为 null 表示没取到材质资源。</summary>
public sealed record IasPackagingTools(string Version, string Generator, string? Assets);

public sealed partial class IasDeploymentService
{
	// Runs only on freshly converted products, before the import transaction sees them.
	public IasPhysicsWriter? FitConvertedEquipment { get; set; }
	public IasPhysicsWriter? ApplyAnimeRendering { get; set; }
	/// <summary>按来源决定是否应用渲染。不设置时全部应用。</summary>
	public Func<string?, bool>? RendersOrigin { get; set; }
	private IasPhysicsWriter? RenderingFor(string? origin) => RendersOrigin?.Invoke(origin) == false ? null : ApplyAnimeRendering;
	/// <summary>试跑并校准头发和布料。只用于管理器从 PMX 转来的角色，别人做好的物理不动。</summary>
	public IasPhysicsWriter? CalibratePhysics { get; set; }
	/// <summary>角色包、FBX、VRM、GLB 用的校准：另外放宽摆不起来的下垂长链。PMX 沿用上一个。</summary>
	public IasPhysicsWriter? CalibrateImportedPhysics { get; set; }
	private IasPhysicsWriter? CalibrationFor(string? origin) =>
		!TunesPhysics(origin) ? null : origin == "PMX" ? CalibratePhysics : CalibrateImportedPhysics ?? CalibratePhysics;

	internal static bool ShouldApplyAnime(bool reconverted, Guid? rebuildProduct) =>
		!reconverted || rebuildProduct.HasValue;

	internal static async Task<(string Input,string? Warning)> PrepareConvertedProductAsync(string archive,string work,
		IasPhysicsWriter? writer,CancellationToken ct, IasPhysicsWriter? anime = null, IasPhysicsWriter? physics = null)
	{
		var warnings = new List<string>();
		var root = Path.Combine(work,Guid.NewGuid().ToString("N"));
		var input = Path.Combine(root,Path.GetFileNameWithoutExtension(archive));
		bool applied = false;
		try
		{
			IasFileTree.Extract(archive,input,ct);
			var files = IasLibraryScan.ReadFiles(input,ct);
			var patches = files.Where(IasPackageDetector.IsPatchPayload).ToArray();
			foreach (var (operation,label) in new[] { (physics,L.T("物理自动校准")), (anime,L.T("lilToon 渲染")), (writer,L.T("装备自动适配")) })
			{
				if (operation == null) continue;
				var stage = Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;
				var copies = new List<(string Path,string Target)>();
				try
				{
					var changes = await operation(patches,stage,ct).ConfigureAwait(false);
					ct.ThrowIfCancellationRequested();
					foreach (var (target,path) in changes)
					{
						// 渲染步骤可以在角色补丁旁边新增自己的前置，不能写到别处。
						bool added = !File.Exists(target) && patches.Any(p=>string.Equals(Path.GetDirectoryName(p),Path.GetDirectoryName(target),
							StringComparison.OrdinalIgnoreCase));
						if (!files.Contains(target,StringComparer.OrdinalIgnoreCase) && !added || !IasPackageDetector.IsPatch(target))
							throw new InvalidDataException("输出不属于本次转换。");
						var staged = IasFileTree.Under(stage,Path.GetRelativePath(stage,path));
						if (!File.Exists(staged)) throw new InvalidDataException("找不到临时输出。");
						copies.Add((staged,target));
					}
				}
				catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
				{
					ct.ThrowIfCancellationRequested();
					warnings.Add(L.F($"{label}未完成。{ex.Message}"));
					continue;
				}
				// A failed copy invalidates the whole staging tree. Never import a partial patch.
				foreach (var copy in copies) File.Copy(copy.Path,copy.Target,true);
				applied |= copies.Count > 0;
			}
			ct.ThrowIfCancellationRequested();
			return (applied ? input : archive,warnings.Count==0 ? null : string.Join("；",warnings));
		}
		catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
		{
			ct.ThrowIfCancellationRequested();
			return (archive,L.F($"附加功能未完成，保留官方转换结果。{ex.Message}"));
		}
	}

	private const string OfficialRoleTag = "IAS 2.0 角色 ";
	internal const string OfficialBootstrapPackageGuid = "283aeb81-d5aa-43e7-b4bc-b870a6fe5e76";

	public ModNodeId? FindOfficialBootstrap(LibrarySnapshot snapshot)
	{
		if (ManagedModId is not { } id || !snapshot.Nodes.TryGetValue(new(id), out var node)) return null;
		return string.Equals(node.Metadata.SourcePackageGuid, OfficialBootstrapPackageGuid, StringComparison.OrdinalIgnoreCase) ||
			(node.Metadata.Name == "IAS 官方引导包" && node.Metadata.Notes?.StartsWith("[IAS 系统]", StringComparison.Ordinal) == true)
			? node.Id : null;
	}

	public IReadOnlyList<IasOfficialRole> ReadOfficialRoles(LibrarySnapshot snapshot, CancellationToken token)
	{
		var profileIds = Active(snapshot)?.Entries.Select(entry => entry.NodeId).ToHashSet() ?? [];
		var roles = ConvertedRoles(snapshot).Select(item => new IasOfficialRole(item.Source, item.Node, true,
			profileIds.Contains(item.Node.Id))).ToList();
		var converted = roles.Select(role => role.SourceId).ToHashSet();
		foreach (var node in snapshot.Nodes.Values)
		{
			token.ThrowIfCancellationRequested();
			if (converted.Contains(node.Id.Value) || ReadOfficialRoleSource(node) is not null || ReadLibraryRole(node, token) is null) continue;
			roles.Add(new(node.Id.Value, node, false, false));
		}
		return roles;
	}

	/// <summary>
	/// 把 2.0 角色的源模型和配套包还原成 1.x 转换器认得的 <c>main/</c> + <c>companion/</c> 目录，供「转为普通 Mod」读取。
	/// 源模型是库里的原包；直接导入的 2.0 成品没有原始模型，抛出说明。返回角色名。
	/// </summary>
	public async Task<string> StageOfficialSourceAsync(Guid source, string destination, CancellationToken token)
	{
		var snapshot = await LoadModsAsync(token).ConfigureAwait(false);
		if (!snapshot.Nodes.TryGetValue(new(source), out var original))
			throw new InvalidOperationException("找不到这个 IAS 角色的原始模型，角色可能已卸载。");
		var companion = ReadLibraryRole(original, token)?.CompanionPath;
		if (companion is null || (!Directory.Exists(companion) && !File.Exists(companion)))
			throw new InvalidOperationException("这个 IAS 2.0 角色是直接导入的成品包，没有原始模型和配套包，无法转为普通 Mod。");
		var work = At("temp/stage-" + Guid.NewGuid().ToString("N"));
		try
		{
			var archive = await new ModExporter(_paths).ExportForIasAsync(original.Id, snapshot, work, token).ConfigureAwait(false);
			ZipFile.ExtractToDirectory(archive, Path.Combine(destination, "main"));
			var target = Path.Combine(destination, "companion");
			if (Directory.Exists(companion)) IasFileTree.Copy(companion, target);
			else ZipFile.ExtractToDirectory(companion, target);
			return original.Metadata.Name;
		}
		finally { IasFileTree.Delete(work); }
	}

	/// <summary>2.0 角色的「转为普通 Mod」：还原源模型后交给 <paramref name="convert"/>，产物导入库。</summary>
	public async Task<Guid> ToStandardOfficialAsync(Guid source, Func<string, string, CancellationToken, Task<string>> convert,
		CancellationToken token)
	{
		EnsureGameStopped();
		var stage = At("temp/prepare-" + Guid.NewGuid().ToString("N"));
		try
		{
			await StageOfficialSourceAsync(source, Path.Combine(stage, "source"), token).ConfigureAwait(false);
			var folder = await IasTiming.MeasureAsync("锁外转换普通 Mod",
				() => convert(Path.Combine(stage, "source"), Path.Combine(stage, "standard"), token)).ConfigureAwait(false);
			return await ChangeAsync<Guid>(async (tx, snapshot) =>
			{
				var imported = await IasTiming.MeasureAsync("导入模组库", () => tx.ImportAsync(snapshot, folder, null, null, null, token)).ConfigureAwait(false);
				return (imported.Snapshot, false, imported.Roots.First().Value);
			}, token, captureRuntime: false, validate: (current, _) =>
				current.Nodes.ContainsKey(new(source)) ? Task.CompletedTask
					: throw new InvalidOperationException("转换期间 IAS 角色已卸载，请重新转换。")).ConfigureAwait(false);
		}
		finally { IasFileTree.Delete(stage); }
	}

	private string OriginPath => At("library/role-origins.json");

	/// <summary>角色是从什么来的（IAS 原包 / 求生 VPK / PMX / GMod…），导入时记下，列表里显示。没有记录时为 null。</summary>
	public string? ReadRoleOrigin(Guid source)
	{
		try
		{
			if (!File.Exists(OriginPath)) return null;
			var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(OriginPath));
			return map is not null && map.TryGetValue(source.ToString("N"), out var origin) ? origin : null;
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
	}

	private void WriteRoleOrigin(Guid source, string origin)
	{
		try
		{
			Dictionary<string, string> map = [];
			if (File.Exists(OriginPath))
				map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(OriginPath)) ?? [];
			map[source.ToString("N")] = origin;
			Directory.CreateDirectory(Path.GetDirectoryName(OriginPath)!);
			var temporary = OriginPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
			try
			{
				File.WriteAllText(temporary, JsonSerializer.Serialize(map));
				File.Move(temporary, OriginPath, overwrite: true);
			}
			finally { File.Delete(temporary); }
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
			IasTiming.Record($"记录 IAS 角色来源失败：{error.Message}", TimeSpan.Zero);
		}
	}

	private string SuspendedRolesPath => At("library/suspended-roles.json");

	private Dictionary<string, Guid[]> ReadSuspendedRoles()
	{
		try
		{
			return File.Exists(SuspendedRolesPath)
				? JsonSerializer.Deserialize<Dictionary<string, Guid[]>>(File.ReadAllText(SuspendedRolesPath)) ?? []
				: [];
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return []; }
	}

	private void WriteSuspendedRoles(Dictionary<string, Guid[]> map)
	{
		try
		{
			if (map.Count == 0) { File.Delete(SuspendedRolesPath); return; }
			Directory.CreateDirectory(Path.GetDirectoryName(SuspendedRolesPath)!);
			var temporary = SuspendedRolesPath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(map));
			File.Move(temporary, SuspendedRolesPath, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			IasTiming.Record($"记录 IAS 停用前的角色失败：{error.Message}", TimeSpan.Zero);
		}
	}

	/// <summary>
	/// 停用 IAS 会把引导包和角色一起撤下；这里记下撤下前启用的角色，重新启用时放回。
	/// 记录按配置分开，只在事务成功后写入。
	/// </summary>
	public async Task SetOfficialBootstrapEnabledAsync(bool enabled, CancellationToken token)
	{
		string? key = null;
		Guid[]? suspended = null;
		await ChangeAsync((_, snapshot) =>
		{
			var bootstrap = FindOfficialBootstrap(snapshot) ?? throw new InvalidOperationException("请先部署 IAS 2.0 引导包。");
			var profile = RequireActive(snapshot);
			key = profile.Id.Value.ToString("N");
			var entries = profile.Entries.Select(entry => entry.NodeId).ToList();
			var roles = ConvertedRoles(snapshot).Select(item => item.Node.Id).ToHashSet();
			IEnumerable<ModNodeId> result;
			if (enabled)
			{
				var back = ReadSuspendedRoles().GetValueOrDefault(key) ?? [];
				result = entries.Append(bootstrap).Concat(back.Select(id => new ModNodeId(id))
					.Where(id => roles.Contains(id) && !entries.Contains(id)));
			}
			else
			{
				suspended = entries.Where(roles.Contains).Select(id => id.Value).ToArray();
				var components = ManagedComponents(snapshot);
				result = entries.Where(id => id != bootstrap && !components.Contains(id) && !roles.Contains(id));
			}
			return Task.FromResult((SetEntries(snapshot, profile, result), true));
		}, token, captureRuntime: false).ConfigureAwait(false);
		if (key is null) return;
		var map = ReadSuspendedRoles();
		if (!enabled && suspended is { Length: > 0 }) map[key] = suspended;
		else map.Remove(key);
		WriteSuspendedRoles(map);
	}

	public Task RemoveOfficialBootstrapAsync(CancellationToken token) =>
		ChangeAsync((tx, snapshot) =>
		{
			if (FindOfficialBootstrap(snapshot) is not { } bootstrap) return Task.FromResult((snapshot, false));
			var roles = ConvertedRoles(snapshot).Select(item => item.Node.Id).ToHashSet();
			var components = ManagedComponents(snapshot);
			var deploy = Active(snapshot)?.Entries.Any(entry => entry.NodeId == bootstrap || components.Contains(entry.NodeId) || roles.Contains(entry.NodeId)) == true;
			var next = tx.RemoveMods(snapshot, [bootstrap.Value]);
			foreach (var id in components) next = DetachComponent(next, id);
			foreach (var profile in next.Profiles.ToArray())
			{
				if (profile.Entries.Any(entry => roles.Contains(entry.NodeId)))
					next = SetEntries(next, profile, profile.Entries.Select(entry => entry.NodeId).Where(id => !roles.Contains(id)));
			}
			tx.CaptureManagedModRegistration();
			File.Delete(At("library/managed-mod.json"));
			File.Delete(At(PanelBootstrapReceipt));
			return Task.FromResult((next, deploy));
		}, token, captureRuntime: false);

	/// <summary>
	/// IAS 2.0 角色卸载：从库里删掉源模型和它的转换成品，并从所有配置撤下；成品在当前配置里启用过才重新部署。
	/// 不碰 1.x 的 roles.json（2.0 角色 id 是 official:&lt;源模型&gt;，1.x 路径查不到）。
	/// </summary>
	public async Task RemoveOfficialRoleAsync(Guid source, CancellationToken token)
	{
		await RemoveOfficialRoleCoreAsync(source, token).ConfigureAwait(false);
		// 换护甲留下的原两件套和护甲记录跟着角色走，否则同一个包重新导入会误用旧的原件。
		IasFileTree.Delete(OriginalPackagePath(source));
		WriteRoleArmor(source, null);
		ForgetRebuilt(source);
		WriteSourceRecipe(source, null);
	}

	private Task RemoveOfficialRoleCoreAsync(Guid source, CancellationToken token) =>
		ChangeAsync((tx, snapshot) =>
		{
			var converted = ConvertedRoles(snapshot).Where(item => item.Source == source).Select(item => item.Node.Id).ToList();
			var sourceId = new ModNodeId(source);
			var exists = snapshot.Nodes.ContainsKey(sourceId);
			if (!exists && converted.Count == 0) throw new InvalidOperationException("找不到要卸载的 IAS 角色，角色可能已卸载。");
			var removed = converted.Concat(exists ? [sourceId] : []).ToHashSet();
			var deploy = Active(snapshot)?.Entries.Any(entry => removed.Contains(entry.NodeId)) == true;
			var next = tx.RemoveMods(snapshot, removed.Select(id => id.Value), includePackagedOptions: true);
			tx.SetPhysicsHistory(source, null);
			foreach (var profile in next.Profiles.ToArray())
			{
				var current = next.Profiles.Single(p => p.Id == profile.Id);
				if (current.Entries.Any(entry => removed.Contains(entry.NodeId)))
					next = SetEntries(next, current, current.Entries.Select(entry => entry.NodeId).Where(id => !removed.Contains(id)));
			}
			return Task.FromResult((next, deploy));
		}, token, captureRuntime: false);

	public async Task<string> SetOfficialRoleEnabledAsync(Guid source, bool enabled, string? officialDirectory, CancellationToken token)
	{
		var (message, warning) = await SetOfficialRoleEnabledWithDiagnosticAsync(source, enabled, officialDirectory, token).ConfigureAwait(false);
		return warning is null ? message : $"{message}\n{warning}";
	}

	public string[] RebuildArchives(LibrarySnapshot snapshot, Guid source, CancellationToken token) =>
		snapshot.Nodes.TryGetValue(new(source), out var node) ? ReadLibraryRole(node, token)?.Archives ?? [] : [];

	/// <summary>启停角色，并回传成功转换时的适配诊断供批量导入界面显示。</summary>
	public async Task<(string Message, string? Warning)> SetOfficialRoleEnabledWithDiagnosticAsync(Guid source, bool enabled,
		string? officialDirectory, CancellationToken token, string? origin = null,
		string? selectedPatchDirectory = null, Func<LibrarySnapshot, CancellationToken, Task>? verifySelection = null,
		Guid? rebuildProduct = null, IasRebuiltPackage? replacement = null, IasPhysicsWriter? rebuildPhysics = null)
	{
		if (replacement is not null && (rebuildProduct is null || replacement.Origin != "求生 VPK" && !TunesPhysics(replacement.Origin)
			|| replacement.Origin != ReadRoleOrigin(source)))
			throw new InvalidOperationException("重构来源格式不匹配。");
		var clientVersion = enabled ? ReadClientVersion(officialDirectory) : null;
		Guid? stamped = null;
		string[]? chosen = null;
		string? conversionWarning = null;
		var message = await ChangeAsync(async (tx, snapshot) =>
		{
			var bootstrap = FindOfficialBootstrap(snapshot) ?? throw new InvalidOperationException("请先部署 IAS 2.0 引导包。");
			var profile = RequireActive(snapshot);
			if (!profile.Entries.Any(entry => entry.NodeId == bootstrap)) throw new InvalidOperationException("请先在当前配置启用 IAS。");
			var next = snapshot;
			var existing = ConvertedRoles(snapshot).FirstOrDefault(item => item.Source == source).Node;
			if (verifySelection is not null)
			{
				await verifySelection(snapshot, token).ConfigureAwait(false);
				if (existing is not null) throw new InvalidOperationException("转换来源已变化，请重新从库里选择。");
			}
			var previous = existing?.Id;
			var previousProfiles = snapshot.Profiles;
			if (rebuildProduct is { } expected)
			{
				if (!enabled || existing is null || existing.Id.Value != expected)
					throw new InvalidOperationException("角色已变化，请刷新后重新选择。");
				if (source == expected || !snapshot.Nodes.ContainsKey(new(source)))
					throw new InvalidOperationException("只有成品，没有可重构的来源。");
				if (string.IsNullOrEmpty(officialDirectory))
					throw new InvalidOperationException("无法找到 IAS 客户端。");
			}
			var reconverted = false;
			// 成品是旧版 IAS 转换器生成的（官方修过材质、骨骼等问题）：从原模型重新转换，旧成品换掉。
			// 原模型就是成品自己（直接导入的 2.0 成品包）时没有可重转的来源，保持原样。
			if (enabled && existing is not null && (clientVersion is not null || rebuildProduct.HasValue) && source != existing.Id.Value &&
				snapshot.Nodes.ContainsKey(new(source)) && !string.IsNullOrEmpty(officialDirectory) &&
				(rebuildProduct.HasValue || ReadConverterStamp(existing.Id.Value) != clientVersion))
			{
				// 成品的「启用」等选项节点和主体同一编号体系，必须一起清掉，否则重新导入会撞编号。
				snapshot = tx.RemoveMods(snapshot, IasLibraryScan.PackagedOptions(snapshot, existing)
					.Select(option => option.Value).Append(existing.Id.Value));
				profile = RequireActive(snapshot);
				existing = null;
				reconverted = true;
				// A reviewed rebuild replaces history in StagePhysicsAsync. Other
				// conversions must drop backups belonging to the outgoing product.
				if (!rebuildProduct.HasValue || rebuildPhysics == null)
					tx.SetPhysicsHistory(source, null);
			}
			if (existing is null)
			{
				if (!enabled) return (snapshot, false, L.T("角色尚未启用。"));
				if (string.IsNullOrEmpty(officialDirectory) || !snapshot.Nodes.TryGetValue(new(source), out var original))
					throw new InvalidOperationException("找不到 IAS 2.0 客户端或源模型。");
				if (replacement is not null)
				{
					var expectedArchives = RebuildArchives(snapshot, source, token).ToHashSet(StringComparer.OrdinalIgnoreCase);
					var folder = Path.Combine(tx.Work, "rebuilt-source");
					IasFileTree.Extract(replacement.MainZip, folder, token);
					var options = IasLibraryScan.PackagedOptions(snapshot, original).Select(item => item.Value).Append(source).ToHashSet();
					if (snapshot.Profiles.Any(p => p.Entries.Any(e => options.Contains(e.NodeId.Value))))
						throw new InvalidOperationException("来源还作为普通 Mod 使用，无法替换。");
					var companionDir = Path.Combine(tx.Work, "rebuilt-companion");
					IasFileTree.Extract(replacement.CompanionZip, companionDir, token);
					var archives = IasLibraryScan.ReadCompanionDirectory(companionDir)?.Archives ?? [];
					if (expectedArchives.Count == 0 || !expectedArchives.SetEquals(archives))
						throw new InvalidDataException("重构后的护甲与原角色不符。");
					var owned = new IasRole(source.ToString("N"), original.Metadata.Name, IasRoleSource.IasPackage,
						original.Metadata.CreatedUtc, [source], options.ToArray());
					var fresh = await tx.ImportAsync(snapshot, folder, original.Metadata.Name, RoleLabel, null,
						token, owned, replacement.CompanionZip).ConfigureAwait(false);
					snapshot = fresh.Snapshot;
				}
				var companion = replacement?.CompanionZip ?? ReadLibraryRole(original, token)?.CompanionPath;
				if (rebuildProduct.HasValue && ReadRoleOrigin(source) is { } originKind && originKind != OrdinaryOrigin &&
					!File.Exists(companion) && !Directory.Exists(companion))
					throw new InvalidOperationException("来源配套包缺失，无法重构，已保留原成品。");
				if (companion is not null && Directory.Exists(companion))
				{
					var archive = Path.Combine(tx.Work, "companion.zip");
					using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
						foreach (var file in IasLibraryScan.ReadFiles(companion, token))
						{
							token.ThrowIfCancellationRequested();
							zip.CreateEntryFromFile(file, Path.GetRelativePath(companion, file).Replace('\\', '/'));
						}
					companion = archive;
				}
				var output = Path.Combine(tx.Export, "official-role.zip");
				var exporter = new ModExporter(_paths);
				if (replacement?.Product is { } ready)
				{
					output = ready;
					chosen = replacement.Branches;
				}
				else if (replacement is not null)
				{
					(chosen, conversionWarning) = await ConvertWithChoiceAsync(source, original.Metadata.Name, officialDirectory,
						tx.Backup, output, replacement.MainZip, replacement.CompanionZip, token).ConfigureAwait(false);
				}
				else if (selectedPatchDirectory is not null)
				{
					var model = Path.Combine(tx.Work, "selected-patches.zip");
					ZipFile.CreateFromDirectory(selectedPatchDirectory, model);
					(chosen, conversionWarning) = await ConvertWithChoiceAsync(source, original.Metadata.Name, officialDirectory,
						tx.Backup, output, model, null, token).ConfigureAwait(false);
				}
				else if (string.IsNullOrEmpty(companion) && exporter.GetAppearances(original, snapshot) is { } appearances)
				{
					(chosen, conversionWarning) = await ConvertAppearanceAsync(exporter, appearances, original, snapshot,
						officialDirectory, tx, output, token).ConfigureAwait(false);
				}
				else
				{
					var model = await exporter.ExportForIasAsync(original.Id, snapshot, tx.Work, token).ConfigureAwait(false);
					(chosen, conversionWarning) = await ConvertWithChoiceAsync(source, original.Metadata.Name, officialDirectory, tx.Backup, output, model,
						companion, token).ConfigureAwait(false);
				}
				var fit = companion != null ? FitConvertedEquipment : null;
				var from = replacement?.Origin ?? origin ?? ReadRoleOrigin(source);
				var anime = ShouldApplyAnime(reconverted,rebuildProduct) ? RenderingFor(from) : null;
				var physics = companion != null ? CalibrationFor(from) : null;
				if (replacement?.Product is null && (fit != null || anime != null || physics != null))
				{
					var prepared = await PrepareConvertedProductAsync(output,tx.Work,fit,token,anime,physics).ConfigureAwait(false);
					output = prepared.Input;
					if (prepared.Warning != null)
						conversionWarning = conversionWarning == null ? prepared.Warning : conversionWarning+"；"+prepared.Warning;
				}
				if (verifySelection is not null) await verifySelection(snapshot, token).ConfigureAwait(false);
				var imported = await tx.ImportAsync(snapshot, output, original.Metadata.Name,
					OfficialRoleTag + source.ToString("N"), null, token).ConfigureAwait(false);
				next = imported.Snapshot;
				existing = next.Nodes[imported.Roots.Single()];
				if (clientVersion is not null && enabled) stamped = existing.Id.Value;
			}
			if (rebuildProduct.HasValue)
			{
				token.ThrowIfCancellationRequested();
				if (rebuildPhysics != null)
				{
					var files = PhysicsFiles(next, existing, token, tx);
					next = await StagePhysicsAsync(tx, next, source, files, IasPhysicsEdit.Apply, rebuildPhysics,
						rebuilding: true, token).ConfigureAwait(false);
				}
				foreach (var saved in previousProfiles.Where(p => p.Entries.Any(e => e.NodeId == previous)))
					next = SetEntries(next, saved, saved.Entries.Select(e => e.NodeId == previous ? existing.Id : e.NodeId));
				var active = previousProfiles.Single(p => p.Id == profile.Id).Entries.Any(e => e.NodeId == previous);
				var used = replacement is null ? L.T("库中来源") : L.F($"原始 {OriginText(replacement.Origin)} 包");
				return (next, active, L.F($"已从{used}重构『{existing.Metadata.Name}』，保留原启停状态。"));
			}
			var entries = profile.Entries.Select(entry => entry.NodeId).Where(id => id != existing.Id && (!enabled || id.Value != source));
			next = SetEntries(next, RequireActive(next), enabled ? entries.Append(existing.Id) : entries);
			return (next, true, enabled ? L.F($"{(reconverted ? L.F($"已用 IAS {clientVersion} 重新转换并启用") : L.T("已启用"))}『{existing.Metadata.Name}』。") :
				L.F($"已停用『{existing.Metadata.Name}』。"));
		}, token, captureRuntime: false).ConfigureAwait(false);
		// 转换器版本只在事务成功后记录，回滚时旧成品仍按旧版本处理。
		if (stamped is { } id && clientVersion is not null) WriteConverterStamp(id, clientVersion);
		if (chosen is not null) WriteSelection(source, chosen);
		// 拖入后立即启用时，等事务提交再记录来源，避免失败时遗留来源或覆盖已登记角色。
		if (enabled && origin is not null) WriteRoleOrigin(source, origin);
		return (message, conversionWarning);
	}

	private async Task<(string[], string?)> ConvertAppearanceAsync(ModExporter exporter, ModExporter.Appearance[] items,
		ModNode original, LibrarySnapshot snapshot, string officialDirectory, IasModTransaction tx, string output, CancellationToken token)
	{
		items = await exporter.InspectAppearancesAsync(items, token).ConfigureAwait(false);
		var options = items.Select(i => i.Option).ToArray();
		if (options.FirstOrDefault(o => o.Required && o.Unavailable != null) is { } blocked)
			throw new InvalidOperationException($"必选项「{blocked.Name}」{blocked.Unavailable}，无法完整转换。");
		if (options.All(o => o.Unavailable != null))
			throw new InvalidOperationException("没有 IAS 支持的护甲选项。");
		var saved = ReadSelection(original.Id.Value);
		var reuse = ModExporter.ValidAppearance(items, saved);
		var keys = reuse ? saved! : ModExporter.Recommend(items, ModExporter.InitialAppearance(items, original, snapshot,
			(_optionActivations ?? CoreServices.CreateOptionActivationStore(_paths)).CreateSnapshot(), token));
		var preview = !reuse && keys.Length > 0 && options.Any(o => o.Exclusive || o.Required || o.Unavailable != null);
		var ask = !reuse && !preview;
		var repaired = false;
		string? rejection = null;
		string? warning = null;
		while (true)
		{
			token.ThrowIfCancellationRequested();
			if (ask)
			{
				var choose = OptionChooser ?? throw new InvalidOperationException("请在 IAS 页面选择要转换的外观。");
				var ready = File.Exists(output);
				var title = rejection ?? (ready ? L.T("当前组合已试转成功") : L.T("选择要转换的外观"));
				var description = repaired
					? L.T("已在转换副本中推断缺失的蒙皮权重，动作效果可能有差异。确认后使用修复版，跳过则不安装。")
					: L.T("必选项已勾选。单选组点击即可换款，其他选项可叠加。灰色项无法用于 IAS。");
				var next = await choose(new(original.Metadata.Name, title, options, rejection != null, keys)
					{ Description = description, Verified = ready }, token).ConfigureAwait(false)
					?? throw new OperationCanceledException("已跳过这个 Mod。");
				if (!ModExporter.ValidAppearance(items, next)) throw new InvalidDataException("外观选项已失效，请重新选择。");
				if (ready && keys.ToHashSet().SetEquals(next)) return (keys, warning);
				if (ready) IasFileTree.Delete(output);
				keys = next;
				rejection = null;
				repaired = false;
			}
			var selected = await exporter.ExportAppearanceAsync(items, keys, tx.Work, token).ConfigureAwait(false);
			Task<string?> Convert(bool repair) => RunWorkerAsync(new IasWorkerRequest("convert-official-role", _game,
				officialDirectory, string.Empty, tx.Backup, output, string.Empty, "2.0")
				{ NativeRole = new(selected, null) { RepairRepeatedSkinIndex = repair } }, token);
			try
			{
				try { warning = await Convert(false).ConfigureAwait(false); }
				catch (InvalidOperationException e) when (OptionChooser != null && e.Message.Contains("含无有效骨骼权重的顶点"))
				{
					if (File.Exists(output)) IasFileTree.Delete(output);
					warning = await Convert(true).ConfigureAwait(false);
					repaired = true;
				}
				if (!preview && !repaired) return (keys, warning);
			}
			catch (InvalidOperationException e) when (OptionChooser != null &&
				(e.Message.Contains("护甲外观以外的资源") || e.Message.Contains("互相覆盖的 Patch") ||
				 e.Message.Contains("蒙皮读取失败") || e.Message.Contains("此包没有护甲模型") ||
				 e.Message.Contains("互相冲突的资源")))
			{
				if (File.Exists(output)) IasFileTree.Delete(output);
				var failed = items.FirstOrDefault(i => keys.Contains(i.Option.Key) &&
					i.Units.Any(id => e.Message.Contains(id.ToString("x16"), StringComparison.OrdinalIgnoreCase)))?.Option;
				if (failed?.Required == true && e.Message.Contains("蒙皮读取失败"))
					throw new InvalidOperationException($"必选项「{failed.Name}」的蒙皮无法安全转换。更换配色无法解决。\n{e.Message}", e);
				rejection = failed is null ? e.Message :
					L.F($"「{failed.GroupTitle} {failed.Name}」未能转换。请换一个选项，其他选择已保留。\n{e.Message}");
			}
			finally { IasFileTree.Delete(selected); }
			preview = false;
			ask = true;
		}
	}

	/// <summary>
	/// 调官方转换器。官方说这个 Mod 要先选外观时，用库里记着的上次选择（还有效就直接用），
	/// 否则请用户选；用户选择后重试，跳过则按取消处理。返回实际用于转换的选择，没有选择时为 null。
	/// </summary>
	private async Task<(string[]? Branches, string? Warning)> ConvertWithChoiceAsync(Guid source, string name, string officialDirectory, string backup,
		string output, string model, string? companion, CancellationToken token)
	{
		var branches = ReadSelection(source);
		var retry = false;
		for (; ; )
		{
			try
			{
				var warning = await RunWorkerAsync(new IasWorkerRequest("convert-official-role", _game, officialDirectory,
					string.Empty, backup, output, string.Empty, "2.0")
				{
					NativeRole = new(model, companion) { Branches = branches }
				}, token).ConfigureAwait(false);
				return (branches, warning);
			}
			catch (IasOptionsRequiredException need)
			{
				if (OptionChooser is not { } choose)
					throw new InvalidOperationException($"{need.Message}\n这个 Mod 需要先选择要转换的外观，当前入口没有选择界面。", need);
				branches = await choose(new(name, need.Request.Reason, need.Request.Options, retry, branches ?? []), token)
					.ConfigureAwait(false) ?? throw new OperationCanceledException("已跳过这个 Mod。");
				retry = true;
			}
		}
	}

	/// <summary>转换前需要用户选择外观时的回调；没有设置就把「需要选择」当作转换失败。</summary>
	public IasOptionChooser? OptionChooser { get; set; }

	private string SelectionPath => At("library/role-selection.json");

	private string[]? ReadSelection(Guid source)
	{
		try
		{
			if (!File.Exists(SelectionPath)) return null;
			var map = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(SelectionPath));
			return map is not null && map.TryGetValue(source.ToString("N"), out var keys) && keys.Length > 0 ? keys : null;
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
	}

	private void WriteSelection(Guid source, string[] keys)
	{
		try
		{
			Dictionary<string, string[]> map = [];
			if (File.Exists(SelectionPath))
				map = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(SelectionPath)) ?? [];
			map[source.ToString("N")] = keys;
			Directory.CreateDirectory(Path.GetDirectoryName(SelectionPath)!);
			var temporary = SelectionPath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(map));
			File.Move(temporary, SelectionPath, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
			IasTiming.Record($"记录 IAS 转换选择失败：{error.Message}", TimeSpan.Zero);
		}
	}

	/// <summary>成品是用哪一版官方转换器生成的；没有记录（旧版生成或直接导入的成品）时为 null。</summary>
	public string? ReadConvertedVersion(Guid convertedNodeId) => ReadConverterStamp(convertedNodeId);

	private string StampPath => At("library/role-converter.json");

	private string? ReadConverterStamp(Guid id)
	{
		try
		{
			if (!File.Exists(StampPath)) return null;
			var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(StampPath));
			return map is not null && map.TryGetValue(id.ToString("N"), out var version) ? version : null;
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
	}

	private void WriteConverterStamp(Guid id, string version)
	{
		try
		{
			Dictionary<string, string> map = [];
			if (File.Exists(StampPath))
				map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(StampPath)) ?? [];
			map[id.ToString("N")] = version;
			Directory.CreateDirectory(Path.GetDirectoryName(StampPath)!);
			var temporary = StampPath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(map));
			File.Move(temporary, StampPath, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
			IasTiming.Record($"记录 IAS 转换器版本失败：{error.Message}", TimeSpan.Zero);
		}
	}

	/// <summary>官方客户端 exe 的产品版本（不含提交哈希）。目录里找不到 exe 时返回 null，不触发重转。</summary>
	internal static string? ReadClientVersion(string? officialDirectory)
	{
		if (string.IsNullOrEmpty(officialDirectory)) return null;
		foreach (var directory in new[] { Path.Combine(officialDirectory, "app"), officialDirectory })
		{
			var exe = Path.Combine(directory, "HD2综合护甲系统.exe");
			if (!File.Exists(exe)) continue;
			var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion;
			return string.IsNullOrWhiteSpace(version) ? null : version.Split('+')[0];
		}
		return null;
	}

	/// <summary>用官方 2.0 客户端自带的输入检查器给路径分类（rig / ready / ordinary / model / unsupported）。</summary>
	public async Task<IReadOnlyList<IasOfficialInput>> InspectOfficialInputsAsync(string officialDirectory,
		IReadOnlyList<string> paths, CancellationToken token)
	{
		if (paths.Count == 0) return [];
		var work = At("temp/inspect-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(work);
		try
		{
			var request = new IasWorkerRequest("inspect-official-inputs", _game, officialDirectory, string.Empty, work,
				string.Empty, string.Empty, "2.0") { InspectPaths = [.. paths] };
			var value = await RunWorkerAsync(request, token, measure: false).ConfigureAwait(false);
			return JsonSerializer.Deserialize<IasOfficialInput[]>(value ?? "[]") ?? [];
		}
		finally { IasFileTree.Delete(work); }
	}

	/// <summary>
	/// 把一组 IAS 主包 + 配套包登记进管理器库，成为 <see cref="ReadOfficialRoles"/> 认得的角色
	/// （主包进库，配套包放在主包目录里，与 1.x 库角色同一形状）。不碰 IAS 1.x、不部署。
	/// 1.x 包、普通护甲回退打包、各源格式打包产出共用这一步。
	/// </summary>
	public Task<IasRegisteredRole> RegisterOfficialLibraryRoleAsync(IReadOnlyList<string> paths, string? name,
		CancellationToken token, Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin = null, string? origin = null) =>
		RegisterOfficialLibraryRoleAsync(work => IasCharacterPackage.Read(paths, work, token), name, token, verifyOrigin, origin);

	public Task<IasRegisteredRole> RegisterOfficialLibraryRoleAsync(IReadOnlyList<IasInputContents> prepared, string? name,
		CancellationToken token, Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin = null, string? origin = null) =>
		RegisterOfficialLibraryRoleAsync(work => Task.FromResult(IasCharacterPackage.ReadPrepared(prepared, work, token)),
			name, token, verifyOrigin, origin);

	private async Task<IasRegisteredRole> RegisterOfficialLibraryRoleAsync(Func<string, Task<IasCharacterPackage>> read,
		string? name, CancellationToken token, Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin, string? origin)
	{
		EnsureGameStopped();
		var work = At("temp/register-" + Guid.NewGuid().ToString("N"));
		try
		{
			var package = await read(work).ConfigureAwait(false);
			var registered = await ChangeAsync<IasRegisteredRole>(async (tx, snapshot) =>
			{
				var registeredIds = GetRoles().SelectMany(role => role.OwnedModIds ?? role.ModIds).ToHashSet();
				var imported = await IasTiming.MeasureAsync("导入模组库", () => tx.ImportAsync(snapshot, package.Main,
					name ?? package.Name, RoleLabel, null, token, null, package.CompanionZip, registeredIds)).ConfigureAwait(false);
				if (imported.Roots.Length != 1) throw new InvalidDataException("IAS 主包含有多个主体，无法登记为一个角色。");
				var id = imported.Roots[0];
				return (imported.Snapshot, false, new IasRegisteredRole(id.Value, !snapshot.Nodes.ContainsKey(id)));
			}, token, captureRuntime: false, validate: verifyOrigin).ConfigureAwait(false);
			if (origin is not null) WriteRoleOrigin(registered.ModId, origin);
			return registered;
		}
		finally { IasFileTree.Delete(work); }
	}

	/// <summary>把普通 Mod（目录）导入库里，不打任何角色标记。</summary>
	public Task<IasRegisteredRole> ImportLibraryModAsync(string input, string? name, CancellationToken token,
		Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin = null) =>
		ChangeAsync<IasRegisteredRole>(async (tx, snapshot) =>
		{
			var imported = await tx.ImportAsync(snapshot, input, name, null, null, token).ConfigureAwait(false);
			if (imported.Roots.Length != 1) throw new InvalidDataException("拖入的 Mod 含有多个主体，请分别拖入。");
			return (imported.Snapshot, false, new IasRegisteredRole(imported.Roots[0].Value, true));
		}, token, captureRuntime: false, validate: verifyOrigin);

	public async Task<string?> ConvertOrdinaryVariantsAsync(string client, string model, string? variants,
		string workspace, string output, CancellationToken token) =>
		await RunWorkerAsync(new IasWorkerRequest("convert-official-role", _game, client, "", workspace, output, "", "2.0")
			{ NativeRole = new(model, null) { OrdinaryVariants = variants } }, token).ConfigureAwait(false);

	public async Task ImportOrdinaryResultAsync(string input, string name, string client, CancellationToken token,
		Func<LibrarySnapshot, CancellationToken, Task> verifyOrigin)
	{
		await ImportOfficialReadyBatchAsync([new(input, name)], token, verifyOrigin, client).ConfigureAwait(false);
	}

	/// <summary>
	/// 导入已经是 IAS 2.0 的成品包并在当前配置启用。库里记 <c>[IAS 2.0 角色 &lt;自己的编号&gt;]</c>，
	/// 这样它直接被当作已转换的角色，不会再被转换。库里已有同编号的 2.0 角色时只启用。
	/// </summary>

	public async Task<(Guid Id, string Name)> ImportOfficialReadyAsync(string input, string? name, CancellationToken token,
		Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin = null)
	{
		return (await ImportOfficialReadyBatchAsync([new(input, name)], token, verifyOrigin).ConfigureAwait(false)).Single();
	}

	public async Task<IReadOnlyList<(Guid Id, string Name)>> ImportOfficialReadyBatchAsync(
		IReadOnlyList<IasReadyInput> inputs, CancellationToken token, Func<LibrarySnapshot, CancellationToken, Task>? verifyOrigin,
		string? ordinaryClient = null)
	{
		var importedIds = new HashSet<Guid>();
		var version = ordinaryClient is null ? null : ReadClientVersion(ordinaryClient);
		var result = await ChangeAsync<List<(Guid Id, string Name)>>(async (tx, snapshot) =>
		{
			var bootstrap = FindOfficialBootstrap(snapshot) ?? throw new InvalidOperationException("请先部署 IAS 2.0 引导包。");
			var profile = RequireActive(snapshot);
			if (!profile.Entries.Any(entry => entry.NodeId == bootstrap)) throw new InvalidOperationException("请先在当前配置启用 IAS。");
			var next = snapshot;
			var added = new List<(Guid Id, string Name)>();
			foreach (var package in inputs)
			{
				var manifestId = ReadManifestId(package.Path);
				var node = manifestId is null ? null : next.Nodes.Values.FirstOrDefault(item =>
					ReadOfficialRoleSource(item) == item.Id.Value &&
					Guid.TryParse(item.Metadata.SourcePackageGuid, out var packageId) && packageId == manifestId);
				if (node is not null && added.Any(item => item.Id == node.Id.Value))
					throw new InvalidDataException("同一批 IAS 成品包含重复的包编号，请分别拖入。");
				if (node is null || package.Materials is not null)
				{
					var input = package.Materials is null ? package.Path :
						IasReadyMaterials.Combine(package.Path, package.Materials, tx.Work, token);
					var previous = node is null ? null : new IasRole(node.Id.Value.ToString("N"), node.Metadata.Name,
						IasRoleSource.IasPackage, node.Metadata.CreatedUtc, [node.Id.Value],
						[node.Id.Value, .. IasLibraryScan.PackagedOptions(next, node).Select(id => id.Value)]);
					var imported = await tx.ImportAsync(next, input, package.Name, OfficialRoleTag.TrimEnd(), null, token,
						roleReplacement: previous, labelWithId: true).ConfigureAwait(false);
					if (imported.Roots.Length != 1) throw new InvalidDataException("IAS 2.0 包含有多个主体，请分别拖入。");
					if (previous?.OwnedModIds is { } owned)
					{
						if (!owned.ToHashSet().SetEquals(imported.All.Select(id => id.Value)))
							throw new InvalidDataException("已有角色与新包选项不同，无法安全补入材质。");
						foreach (var id in imported.All) tx.VerifyPreservedPatches(next.Nodes[id], token);
					}
					next = imported.Snapshot;
					node = next.Nodes[imported.Roots[0]];
					importedIds.Add(node.Id.Value);
				}
				var current = RequireActive(next);
				next = SetEntries(next, current, current.Entries.Select(entry => entry.NodeId).Where(id => id != node.Id).Append(node.Id));
				added.Add((node.Id.Value, node.Metadata.Name));
			}
			return (next, true, added);
		}, token, captureRuntime: false, validate: verifyOrigin).ConfigureAwait(false);
		foreach (var id in importedIds)
		{
			WriteRoleOrigin(id, ordinaryClient is null ? ReadyOrigin : OrdinaryOrigin);
			if (version is not null) WriteConverterStamp(id, version);
		}
		return result;
	}

	/// <summary>从库里移除这些 Mod（转换失败后清理刚登记的临时条目）。</summary>
	public Task RemoveLibraryModsAsync(IEnumerable<Guid> ids, CancellationToken token)
	{
		var list = ids.ToArray();
		return ChangeAsync((tx, snapshot) => Task.FromResult((tx.RemoveMods(snapshot, list), false)), token, captureRuntime: false);
	}

	/// <summary>当前配置里已启用的 2.0 角色所占的原版护甲（来自各角色配套包），给底子分配避让用。</summary>
	public IReadOnlyList<IasArchiveOwner> ReadOfficialArchiveOwners(LibrarySnapshot snapshot, CancellationToken token)
	{
		var owners = new List<IasArchiveOwner>();
		foreach (var role in ReadOfficialRoles(snapshot, token).Where(role => role.Enabled))
		{
			if (!snapshot.Nodes.TryGetValue(new(role.SourceId), out var source)) continue;
			var archives = ReadLibraryRole(source, token)?.Archives ?? [];
			if (archives.Length != 0)
				owners.Add(new(role.SourceId.ToString("N"), role.Mod.Metadata.Name, true, archives));
		}
		return owners;
	}

	/// <summary>
	/// 打包源模型 / 普通护甲需要 1.x 的 Generator。已装 IAS 1.x 就用它；没有就把它单独下载到
	/// <c>ias/packaging-tools</c>（官方整包里取 Generator，不激活、不部署、不碰任何配置）。
	/// </summary>
	public async Task<string> EnsurePackagingGeneratorAsync(IProgress<IasProgress>? progress, CancellationToken token) =>
		(await EnsurePackagingToolsAsync(progress, token, false).ConfigureAwait(false)).Generator;

	/// <summary>
	/// 材质默认模板所在的 <c>ArmorAssets</c> 目录（含 <c>assets.json</c>）。已装 IAS 1.x 就用它的；没有就和 Generator 一起
	/// 从官方整包取到 <c>ias/packaging-tools</c>，不激活、不部署、不碰任何配置。
	/// </summary>
	public async Task<string> EnsurePackagingAssetsAsync(IProgress<IasProgress>? progress, CancellationToken token) =>
		(await EnsurePackagingToolsAsync(progress, token, true).ConfigureAwait(false)).Assets!;

	/// <summary>打包与换绑用的 Generator / ArmorAssets 目录及其版本；已装 IAS 1.x 用已装的，否则用 packaging-tools 里的。</summary>
	public async Task<IasPackagingTools> EnsurePackagingToolsAsync(IProgress<IasProgress>? progress, CancellationToken token,
		bool needAssets = true)
	{
		var installed = _components.GetInstalled();
		string? installedAssets = installed is null ? null : IasPaths.Expanded(installed, "ArmorAssets");
		if (installedAssets is not null && !File.Exists(Path.Combine(installedAssets, "assets.json"))) installedAssets = null;
		if (installed is not null && GeneratorDirectory is { } generatorDirectory && Directory.Exists(generatorDirectory) &&
			(!needAssets || installedAssets is not null))
			return new(installed.Version, generatorDirectory, installedAssets);
		var root = At("packaging-tools");
		Directory.CreateDirectory(root);
		IasPaths.RejectLink(root);
		var cached = Directory.EnumerateDirectories(root, "generator-*").Where(IsComplete).OrderDescending()
			.Select(directory => (Generator: directory, Assets: AssetsFor(directory)))
			.FirstOrDefault(item => !needAssets || IsComplete(item.Assets));
		if (cached.Generator is not null)
			return new(VersionOf(cached.Generator), cached.Generator, IsComplete(cached.Assets) ? cached.Assets : null);

		var feed = await _feed.GetLatestAsync(progress, token).ConfigureAwait(false);
		var release = feed.Latest ?? throw new InvalidDataException(feed.Message);
		var store = new IasComponentStore(new StoragePaths(root), _http, _game);
		var package = await store.DownloadAsync(release, progress, token).ConfigureAwait(false);
		var export = Path.Combine(root, "core-" + Guid.NewGuid().ToString("N"));
		var target = Path.Combine(root, "generator-" + release.Version);
		var assets = AssetsFor(target);
		var stage = target + ".staging";
		var assetsStage = assets + ".staging";
		try
		{
			await store.ExportCoreAsync(release, package, export, progress, token).ConfigureAwait(false);
			IasFileTree.Delete(stage);
			IasFileTree.Delete(assetsStage);
			IasFileTree.Extract(IasFileTree.Under(export, IasPaths.RuntimeArchive("Generator")), stage, token);
			IasFileTree.Extract(IasFileTree.Under(export, IasPaths.RuntimeArchive("ArmorAssets")), assetsStage, token);
			if (!File.Exists(Path.Combine(assetsStage, "assets.json")))
				throw new InvalidDataException("官方整包里的 ArmorAssets 缺少 assets.json，无法读取材质默认模板。");
			IasFileTree.Delete(target);
			IasFileTree.Delete(assets);
			Directory.Move(stage, target);
			Directory.Move(assetsStage, assets);
			File.WriteAllText(Path.Combine(assets, ".complete"), release.Version);
			File.WriteAllText(Path.Combine(target, ".complete"), release.Version);
			return new(release.Version, target, assets);
		}
		finally
		{
			IasFileTree.Delete(export);
			IasFileTree.Delete(stage);
			IasFileTree.Delete(assetsStage);
			try { File.Delete(package); } catch (IOException) { } catch (UnauthorizedAccessException) { }
		}

		static bool IsComplete(string directory) => File.Exists(Path.Combine(directory, ".complete"));
		static string VersionOf(string generatorDirectory) => Path.GetFileName(generatorDirectory)["generator-".Length..];
		static string AssetsFor(string generatorDirectory) =>
			Path.Combine(Path.GetDirectoryName(generatorDirectory)!, "assets-" + Path.GetFileName(generatorDirectory)["generator-".Length..]);
	}

	private static Guid? ReadManifestId(string input)
	{
		var manifest = Path.Combine(input, "manifest.json");
		if (!File.Exists(manifest)) return null;
		try
		{
			using var document = JsonDocument.Parse(File.ReadAllBytes(manifest));
			return document.RootElement.ValueKind == JsonValueKind.Object &&
				document.RootElement.TryGetProperty("Guid", out var id) && id.TryGetGuid(out var guid) ? guid : null;
		}
		catch (JsonException) { return null; }
	}

	private static IEnumerable<(Guid Source, ModNode Node)> ConvertedRoles(LibrarySnapshot snapshot) =>
		snapshot.Nodes.Values.Where(node => node.Metadata.Kind == ModNodeKind.Standard)
			.Select(node => (Source: ReadOfficialRoleSource(node), Node: node))
			.Where(item => item.Source.HasValue).Select(item => (item.Source!.Value, item.Node));

	private static Guid? ReadOfficialRoleSource(ModNode node)
	{
		var notes = node.Metadata.Notes;
		var prefix = "[" + OfficialRoleTag;
		return notes is not null && notes.StartsWith(prefix, StringComparison.Ordinal) && notes.IndexOf(']') == prefix.Length + 32 &&
			Guid.TryParseExact(notes.AsSpan(prefix.Length, 32), "N", out var id) ? id : null;
	}
}
