using System.IO.Compression;
using System.Security.Cryptography;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using PatchScanner = HD2ModAdaptation.PatchReconstruction.PatchTocScanner;
using HD2ModCore.Localization;

namespace HD2ModCore.Ias;

public sealed record IasOfficialComponents(string? BootstrapWarning, bool FirstPersonAvailable, bool FirstPersonEnabled)
{
	public bool SquadAvailable { get; init; }
	public bool SquadEnabled { get; init; }
	public string? SquadWarning { get; init; }
	public bool StockAvailable { get; init; }
	public bool EquipmentSocketsAvailable { get; init; }
	public bool StockEnabled { get; init; }
}

public sealed partial class IasDeploymentService
{
	private const string StockLabel = "IAS 老 Mod 注入幻化";
	private const string FirstPersonLabel = "IAS 手动第一人称";
	private const string SquadLabel = "IAS 队友幻化";
	private sealed record ZipComponent(string Label, string FileName, string Feature)
	{
		public string Package(string gamePackage) => Path.Combine(Path.GetDirectoryName(gamePackage)!, FileName);
	}

	private static readonly ZipComponent FirstPerson = new(FirstPersonLabel, "FirstPerson.zip", "第一人称");
	private static readonly ZipComponent Squad = new(SquadLabel, "Squad.zip", "队友幻化");

	private static HashSet<ModNodeId> ManagedComponents(LibrarySnapshot snapshot) =>
		new[] { ManagedFirstPerson(snapshot), ManagedStock(snapshot), ManagedComponent(snapshot, SquadLabel) }
			.OfType<ModNodeId>().ToHashSet();

	private static ModNodeId? ManagedFirstPerson(LibrarySnapshot snapshot) => ManagedComponent(snapshot, FirstPersonLabel);
	private static ModNodeId? ManagedStock(LibrarySnapshot snapshot) => ManagedComponent(snapshot, StockLabel);
	public static bool StockEnabled(LibrarySnapshot snapshot) =>
		ManagedStock(snapshot) is { } stock && Active(snapshot)?.Entries.Any(e => e.NodeId == stock) == true;

	private static bool HasStockAssets(string gamePackage) =>
		new[] { "Stock.lua", "IASStock.dll" }.All(name => File.Exists(Path.Combine(Path.GetDirectoryName(gamePackage)!, name)));

	private static ModNodeId? ManagedComponent(LibrarySnapshot snapshot, string label)
	{
		var found = snapshot.Nodes.Values.Where(n => n.Metadata.Kind == ModNodeKind.Standard &&
			Guid.TryParse(n.Metadata.SourcePackageGuid, out var guid) &&
			n.Metadata.Notes?.StartsWith($"[{label} {guid:N}]", StringComparison.Ordinal) == true).Take(2).ToArray();
		return found.Length == 1 ? found[0].Id : null;
	}

	private LibrarySnapshot DetachComponent(LibrarySnapshot snapshot, ModNodeId id)
	{
		foreach (var profile in snapshot.Profiles.Where(p => p.Entries.Any(e => e.NodeId == id)).ToArray())
			snapshot = SetEntries(snapshot, profile, profile.Entries.Select(e => e.NodeId).Where(node => node != id));
		return snapshot;
	}

	public async Task<IasOfficialComponents> ReadOfficialComponentsAsync(LibrarySnapshot snapshot, string? gamePackage,
		CancellationToken token)
	{
		var stock = StockEnabled(snapshot);
		var squad = ManagedComponent(snapshot, SquadLabel);
		var squadEnabled = squad is { } id && Active(snapshot)?.Entries.Any(e => e.NodeId == id) == true;
		var squadAvailable = gamePackage != null && File.Exists(gamePackage) && File.Exists(Squad.Package(gamePackage));
		string? squadWarning = null;
		if (squadEnabled && squad is { } current &&
			(!squadAvailable || !await MatchesZipComponentAsync(snapshot, current, Squad.Package(gamePackage!), token).ConfigureAwait(false)))
			squadWarning = L.T("当前客户端未提供相同的队友幻化组件，请重新部署 IAS。");
		IasOfficialComponents Status(string? warning, bool available, bool enabled) => new(warning, available, enabled)
		{
			StockEnabled = stock, StockAvailable = gamePackage != null && File.Exists(gamePackage) && HasStockAssets(gamePackage),
			SquadEnabled = squadEnabled, SquadAvailable = squadAvailable, SquadWarning = squadWarning
		};
		var enabled = ManagedFirstPerson(snapshot) is { } fp && Active(snapshot)?.Entries.Any(e => e.NodeId == fp) == true;
		if (gamePackage is null || !File.Exists(gamePackage))
			return Status(L.T("未找到 IAS 客户端或引导包，请检查安装并重新部署。"), false, enabled);
		var available = File.Exists(FirstPerson.Package(gamePackage));
		try
		{
			if (FindOfficialBootstrap(snapshot) is { } bootstrap &&
				await MatchesBootstrapAsync(snapshot, bootstrap, gamePackage, token).ConfigureAwait(false))
				return Status(null, available, enabled) with
				{
					EquipmentSocketsAvailable = SupportsEquipmentSockets(snapshot, gamePackage)
				};
			return Status(L.T("模组库引导包与当前客户端不一致，请重新部署 IAS。"), available, enabled);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
		{
			return Status(L.F($"无法核对 IAS 引导包，{e.Message}"), available, enabled);
		}
	}

	public bool SupportsEquipmentSockets(LibrarySnapshot snapshot, string gamePackage)
	{
		if (FindOfficialBootstrap(snapshot) is not { } bootstrap) return false;
		var root = ModDirectory(snapshot, bootstrap.Value);
		if (!Directory.Exists(root)) return false;
		try
		{
			var files = ModNodePayloadLayout.EnumerateEffectiveFilesByName(root)
				.Where(p => IasPackageDetector.IsPatch(p.Key)).Select(p => p.Value);
			return HasSocketInterfaces(Path.Combine(Path.GetDirectoryName(gamePackage)!, "Worker.zip"), files);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
		{
			IasTiming.Diagnostic($"跳过自动适配挂点，无法读取组件：{error.Message}");
			return false;
		}
	}

	internal static bool HasSocketInterfaces(string worker, IEnumerable<string> bootstrapFiles)
	{
		if (!File.Exists(worker)) return false;
		using var zip = ZipFile.OpenRead(worker);
		bool Contains(string module, params string[] markers)
		{
			var entries = zip.Entries.Where(e => e.FullName == "converter/" + module + ".py").Take(2).ToArray();
			if (entries.Length != 1 || entries[0].Length > 4 * 1024 * 1024) return false;
			using var reader = new StreamReader(entries[0].Open());
			var source = reader.ReadToEnd();
			return markers.All(m => source.Contains(m, StringComparison.Ordinal));
		}
		// Check both ends of the protocol, including the actual native or MDL bootstrap in the library.
		return Contains("equipment_sockets", "HD2EquipmentSockets1", ".hd2sockets", "def validate_frames(",
				"def read_equipment_sockets(", "def bind_equipment_sockets(")
			&& Contains("export_appearance", "read_equipment_sockets(")
			&& Contains("rc64_model", "equipmentSockets", "bind_equipment_sockets(")
			&& bootstrapFiles.Any(path => new FileInfo(path).Length <= 32 * 1024 * 1024 &&
				File.ReadAllBytes(path).AsSpan().IndexOf("equipmentSockets"u8) >= 0);
	}

	private async Task<bool> MatchesPackageAsync(LibrarySnapshot snapshot, ModNodeId node, string package, CancellationToken token)
	{
		var directory = ModDirectory(snapshot, node.Value);
		if (!Directory.Exists(directory)) return false;
		var files = ModNodePayloadLayout.EnumerateEffectiveFilesByName(directory);
		IasPaths.RejectLink(package);
		using var archive = ZipFile.OpenRead(package);
		var layout = IasBootstrapLayout.Read(archive);
		var variants = layout.Mdl.Keys.Any(IasBootstrapLayout.IsPatch)
			? new[] { layout.Native, layout.Select(true) } : [layout.Native];
		var actual = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
		var expected = new Dictionary<ZipArchiveEntry, byte[]>();
		foreach (var variant in variants)
		{
			var entries = variant.Where(p => IasPackageDetector.IsPatch(p.Key)).ToArray();
			if (entries.Length == 0 || entries.Length != files.Keys.Count(IasPackageDetector.IsPatch)) continue;
			// The library compacts per-archive indices, including the two sidecars.
			var names = new PatchFileNormalizer(new PatchFileNameParser())
				.NormalizedNames(entries.Select(p => p.Key), token).ToDictionary(p => p.Source, p => p.Target);
			if (names.Count != entries.Length || names.Values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != entries.Length)
				continue;
			var matches = true;
			foreach (var (sourceName, entry) in entries.OrderBy(p => p.Value.Length))
			{
				var name = names[sourceName];
				token.ThrowIfCancellationRequested();
				if (!files.TryGetValue(name, out var path) || new FileInfo(path).Length != entry.Length)
				{
					matches = false;
					break;
				}
				if (!actual.TryGetValue(name, out var installed))
				{
					IasPaths.RejectLink(path);
					using var file = File.OpenRead(path);
					actual[name] = installed = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
				}
				if (!expected.TryGetValue(entry, out var original))
				{
					using var source = entry.Open();
					expected[entry] = original = await SHA256.HashDataAsync(source, token).ConfigureAwait(false);
				}
				if (!installed.AsSpan().SequenceEqual(original)) { matches = false; break; }
			}
			if (matches) return true;
		}
		return false;
	}

	private async Task<bool> MatchesZipComponentAsync(LibrarySnapshot snapshot, ModNodeId id, string package, CancellationToken token)
	{
		try
		{
			return File.Exists(package) && await MatchesPackageAsync(snapshot, id, package, token).ConfigureAwait(false);
		}
		catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
		{
			IasTiming.Diagnostic($"无法核对官方组件 {Path.GetFileName(package)}：{error.Message}");
			return false;
		}
	}

	public Task SetSquadAsync(string? gamePackage, bool enabled, CancellationToken token) =>
		SetComponentAsync(gamePackage, enabled, Squad, token);

	public Task SetFirstPersonAsync(string? gamePackage, bool enabled, CancellationToken token) =>
		SetComponentAsync(gamePackage, enabled, FirstPerson, token);

	public Task SetStockAsync(string? gamePackage, bool enabled, CancellationToken token) =>
		SetComponentAsync(gamePackage, enabled, null, token);

	private async Task<string> ExportStockAsync(string gamePackage, string work, CancellationToken token)
	{
		var package = Path.Combine(work, "stock.zip");
		var app = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(gamePackage)!, "..", ".."));
		await RunWorkerAsync(new("export-official-stock", _game, app, "", work, package, "", ""),
			token, measure: false).ConfigureAwait(false);
		return package;
	}

	private Task SetComponentAsync(string? gamePackage, bool enabled, ZipComponent? component, CancellationToken token) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var profile = RequireActive(snapshot);
			var label = component?.Label ?? StockLabel;
			var previous = ManagedComponent(snapshot, label);
			var entries = profile.Entries.Select(e => e.NodeId).Where(id => id != previous).ToArray();
			if (!enabled) return (SetEntries(snapshot, profile, entries), true);
			if (gamePackage is null || FindOfficialBootstrap(snapshot) is not { } bootstrap || !entries.Contains(bootstrap))
				throw new InvalidOperationException("请先在当前配置启用 IAS。");
			var status = await ReadOfficialComponentsAsync(snapshot, gamePackage, token).ConfigureAwait(false);
			if (status.BootstrapWarning is { } warning) throw new InvalidOperationException(warning);
			if (component is null ? !status.StockAvailable : !File.Exists(component.Package(gamePackage)))
				throw new InvalidOperationException($"当前客户端未提供{label}组件。");
			var package = component is null ? await ExportStockAsync(gamePackage, tx.Work, token).ConfigureAwait(false)
				: component.Package(gamePackage);
			var target = Path.Combine(tx.Work, "component");
			var id = UnpackOfficialBootstrap(package, target, false, token);
			if (previous is { } old && (!Guid.TryParse(snapshot.Nodes[old].Metadata.SourcePackageGuid, out var source) ||
				source != id.Value))
				throw new InvalidOperationException($"{label}组件标识已更换，请先在模组库核对旧组件。");
			if (snapshot.Nodes.Values.Any(n => n.Id != previous && (n.Id == id ||
				Guid.TryParse(n.Metadata.SourcePackageGuid, out var guid) && guid == id.Value)))
				throw new InvalidOperationException($"库中已有手动导入的{label}组件，请先在模组库检查，原包未覆盖。");
			await CheckComponentConflictsAsync(snapshot, profile, previous, target, component?.Feature ?? "注入幻化", token).ConfigureAwait(false);
			if (previous is { } existing && await MatchesPackageAsync(snapshot, existing, package, token)
				.ConfigureAwait(false))
				return (SetEntries(snapshot, profile, entries.Append(existing)), true);
			if (previous is { } shared && snapshot.Profiles.Any(p => p.Id != profile.Id && p.Entries.Any(e => e.NodeId == shared)))
				throw new InvalidOperationException($"其他配置仍在使用不同的{label}组件，请先重新部署 IAS。");
			var imported = await tx.ImportAsync(snapshot, target, label, $"{label} {id.Value:N}", previous?.Value, token)
				.ConfigureAwait(false);
			if (imported.All.Length != 1 || ManagedComponent(imported.Snapshot, label) != imported.Roots.Single())
				throw new InvalidDataException($"{label}组件的主体与官方清单不一致。");
			return (SetEntries(imported.Snapshot, profile, entries.Append(imported.Roots.Single())), true);
		}, token, captureRuntime: false);

	private async Task CheckComponentConflictsAsync(LibrarySnapshot snapshot, Profile profile, ModNodeId? previous,
		string target, string label, CancellationToken token)
	{
		var scanner = new PatchScanner();
		var sources = Directory.EnumerateFiles(target).Where(IasPackageDetector.IsPatchPayload).ToArray();
		if (sources.Length == 0) throw new InvalidDataException($"{label}组件缺少补丁。");
		var options = _optionActivations ?? CoreServices.CreateOptionActivationStore(_paths);
		var effective = ProfileEffectiveProfileResolver.Resolve(profile, snapshot, options.CreateSnapshot());
		foreach (var source in sources)
		{
			var keys = (await scanner.ScanEntriesAsync(source, token).ConfigureAwait(false)).Select(e => e.AssetKey).ToHashSet();
			var archive = Path.GetFileNameWithoutExtension(source);
			foreach (var entry in effective.Entries.Where(e => e.NodeId != previous))
			{
				token.ThrowIfCancellationRequested();
				var root = ModDirectory(snapshot, entry.NodeId.Value);
				if (!Directory.Exists(root)) continue;
				foreach (var (name, path) in ModNodePayloadLayout.EnumerateEffectiveFilesByName(root))
				{
					if (!IasPackageDetector.IsPatchPayload(name) ||
						!archive.Equals(Path.GetFileNameWithoutExtension(name), StringComparison.OrdinalIgnoreCase)) continue;
					if ((await scanner.ScanEntriesAsync(path, token).ConfigureAwait(false)).Any(e => keys.Contains(e.AssetKey)))
						throw new InvalidOperationException($"「{snapshot.Nodes[entry.NodeId].Metadata.Name}」占用了{label}组件的资源，请先停用冲突的 Mod。");
				}
			}
		}
	}
}
