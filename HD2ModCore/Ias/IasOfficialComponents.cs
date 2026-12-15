using System.IO.Compression;
using System.Security.Cryptography;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using PatchScanner = HD2ModAdaptation.PatchReconstruction.PatchTocScanner;

namespace HD2ModCore.Ias;

public sealed record IasOfficialComponents(string? BootstrapWarning, bool FirstPersonAvailable, bool FirstPersonEnabled);

public sealed partial class IasDeploymentService
{
	private const string FirstPersonLabel = "IAS 手动第一人称";
	private static string FirstPersonPackage(string gamePackage) =>
		Path.Combine(Path.GetDirectoryName(gamePackage)!, "FirstPerson.zip");

	private static ModNodeId? ManagedFirstPerson(LibrarySnapshot snapshot)
	{
		var found = snapshot.Nodes.Values.Where(n => n.Metadata.Kind == ModNodeKind.Standard &&
			Guid.TryParse(n.Metadata.SourcePackageGuid, out var guid) &&
			n.Metadata.Notes?.StartsWith($"[{FirstPersonLabel} {guid:N}]", StringComparison.Ordinal) == true).Take(2).ToArray();
		return found.Length == 1 ? found[0].Id : null;
	}

	private LibrarySnapshot DetachFirstPerson(LibrarySnapshot snapshot, ModNodeId id)
	{
		foreach (var profile in snapshot.Profiles.Where(p => p.Entries.Any(e => e.NodeId == id)).ToArray())
			snapshot = SetEntries(snapshot, profile, profile.Entries.Select(e => e.NodeId).Where(node => node != id));
		return snapshot;
	}

	public async Task<IasOfficialComponents> ReadOfficialComponentsAsync(LibrarySnapshot snapshot, string? gamePackage,
		CancellationToken token)
	{
		var enabled = ManagedFirstPerson(snapshot) is { } fp && Active(snapshot)?.Entries.Any(e => e.NodeId == fp) == true;
		if (gamePackage is null) return new("未找到 IAS 客户端，无法核对引导包。", false, enabled);
		var available = File.Exists(FirstPersonPackage(gamePackage));
		try
		{
			if (FindOfficialBootstrap(snapshot) is { } bootstrap &&
				await MatchesPackageAsync(snapshot, bootstrap, gamePackage, token).ConfigureAwait(false))
				return new(null, available, enabled);
			return new("模组库引导包与当前客户端不一致，请重新部署 IAS。", available, enabled);
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
		{
			return new($"无法核对 IAS 引导包，{e.Message}", available, enabled);
		}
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
			var matches = true;
			foreach (var (name, entry) in entries.OrderBy(p => p.Value.Length))
			{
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

	public Task SetFirstPersonAsync(string? gamePackage, bool enabled, CancellationToken token) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var profile = RequireActive(snapshot);
			var previous = ManagedFirstPerson(snapshot);
			var entries = profile.Entries.Select(e => e.NodeId).Where(id => id != previous).ToArray();
			if (!enabled) return (SetEntries(snapshot, profile, entries), true);
			if (gamePackage is null || FindOfficialBootstrap(snapshot) is not { } bootstrap || !entries.Contains(bootstrap))
				throw new InvalidOperationException("请先在当前配置启用 IAS。");
			var status = await ReadOfficialComponentsAsync(snapshot, gamePackage, token).ConfigureAwait(false);
			if (status.BootstrapWarning is { } warning) throw new InvalidOperationException(warning);
			if (!status.FirstPersonAvailable) throw new InvalidOperationException("当前客户端未提供手动第一人称组件。");
			var target = Path.Combine(tx.Work, "first-person");
			var id = UnpackOfficialBootstrap(FirstPersonPackage(gamePackage), target, false, token);
			if (previous is { } old && (!Guid.TryParse(snapshot.Nodes[old].Metadata.SourcePackageGuid, out var source) ||
				source != id.Value))
				throw new InvalidOperationException("官方第一人称组件标识已更换，请先在模组库核对旧组件。");
			if (snapshot.Nodes.Values.Any(n => n.Id != previous && (n.Id == id ||
				Guid.TryParse(n.Metadata.SourcePackageGuid, out var guid) && guid == id.Value)))
				throw new InvalidOperationException("库中已有手动导入的第一人称组件，请先在模组库检查，原包未覆盖。");
			await CheckFirstPersonConflictsAsync(snapshot, profile, previous, target, token).ConfigureAwait(false);
			if (previous is { } existing && await MatchesPackageAsync(snapshot, existing, FirstPersonPackage(gamePackage), token)
				.ConfigureAwait(false))
				return (SetEntries(snapshot, profile, entries.Append(existing)), true);
			var imported = await tx.ImportAsync(snapshot, target, FirstPersonLabel, $"{FirstPersonLabel} {id.Value:N}", previous?.Value, token)
				.ConfigureAwait(false);
			if (imported.All.Length != 1 || ManagedFirstPerson(imported.Snapshot) != imported.Roots.Single())
				throw new InvalidDataException("第一人称组件的主体与官方清单不一致。");
			return (SetEntries(imported.Snapshot, profile, entries.Append(imported.Roots.Single())), true);
		}, token, captureRuntime: false);

	private async Task CheckFirstPersonConflictsAsync(LibrarySnapshot snapshot, Profile profile, ModNodeId? previous,
		string target, CancellationToken token)
	{
		var scanner = new PatchScanner();
		var sources = Directory.EnumerateFiles(target).Where(IasPackageDetector.IsPatchPayload).ToArray();
		if (sources.Length == 0) throw new InvalidDataException("第一人称组件缺少补丁。");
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
						throw new InvalidOperationException($"「{snapshot.Nodes[entry.NodeId].Metadata.Name}」占用了第一人称组件的资源，请先停用冲突的 Mod。");
				}
			}
		}
	}
}
