using System.Text.Json;
using HD2ModCore.Domain;

namespace HD2ModCore.Ias;

public sealed partial class IasDeploymentService
{
	public Task DeployOfficialBootstrapAsync(string package,
		Func<LibrarySnapshot, Profile, CancellationToken, Task<bool>> useMdl, CancellationToken token) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var profile = RequireActive(snapshot);
			var target = Path.Combine(tx.Work, "official-bootstrap");
			var mdl = await useMdl(snapshot, profile, token).ConfigureAwait(false);
			var officialId = UnpackOfficialBootstrap(package, target, mdl, token);
			var legacyRoles = GetRoles().SelectMany(role => role.ModIds).Select(id => new ModNodeId(id)).ToHashSet();
			var imported = await tx.ImportAsync(snapshot, target, "IAS 官方引导包", SystemLabel,
				ManagedModId ?? officialId.Value, token).ConfigureAwait(false);
			var root = imported.Roots.Single();
			var entries = profile.Entries.Select(entry => entry.NodeId)
				.Where(id => !legacyRoles.Contains(id) && (id != officialId || id == root));
			var next = SetEntries(imported.Snapshot, profile, entries.Append(root));
			tx.CaptureManagedModRegistration();
			Write(At("library/managed-mod.json"), root.Value);
			return (next, true);
		}, token, captureRuntime: false);

	private static ModNodeId UnpackOfficialBootstrap(string package, string target, bool useMdl, CancellationToken token)
	{
		IasPaths.RejectLink(package);
		IasFileTree.Extract(package, target, token);
		var variant = Path.Combine(target, "MDL");
		if (useMdl)
		{
			if (!Directory.Exists(variant)) throw new InvalidDataException("IAS 引导包缺少 MDL 变体。");
			foreach (var file in Directory.EnumerateFiles(variant))
			{
				token.ThrowIfCancellationRequested();
				var destination = Path.Combine(target, Path.GetFileName(file));
				if (!File.Exists(destination)) throw new InvalidDataException($"IAS 引导包中的 MDL 资源没有基础版本：{Path.GetFileName(file)}");
				File.Move(file, destination, overwrite: true);
			}
		}
		IasFileTree.Delete(variant);
		using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(target, "manifest.json")));
		if (!manifest.RootElement.TryGetProperty("Guid", out var id) || !id.TryGetGuid(out var guid) || guid == Guid.Empty)
			throw new InvalidDataException("IAS 官方引导包缺少模组标识。");
		return new(guid);
	}
}
