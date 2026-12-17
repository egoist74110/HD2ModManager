using System.IO.Compression;
using System.Text.Json.Nodes;
using HD2ModCore.Domain;

namespace HD2ModCore.Ias;

public sealed partial class IasDeploymentService
{
	public Task DeployOfficialBootstrapAsync(string package,
		Func<LibrarySnapshot, Profile, CancellationToken, Task<bool>> useMdl, CancellationToken token,
		ICollection<string>? warnings = null) =>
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
			// 引导包由所有配置共用。切到不提供相同组件的客户端时保留库文件，撤下不匹配的组件。
			if (ManagedFirstPerson(next) is { } fp && next.Profiles.Any(p => p.Entries.Any(e => e.NodeId == fp)))
			{
				var component = FirstPersonPackage(package);
				if (!File.Exists(component) || !await MatchesPackageAsync(next, fp, component, token).ConfigureAwait(false))
				{
					next = DetachComponent(next, fp);
					warnings?.Add("当前客户端未提供相同的第一人称组件，已在各配置中停用。");
				}
			}
			if (ManagedStock(next) is { } stock && next.Profiles.Any(p => p.Entries.Any(e => e.NodeId == stock)))
			{
				// Compare only this component. A new bootstrap alone need not invalidate it.
				var compatible = false;
				try
				{
					if (HasStockAssets(package))
					{
						var component = await ExportStockAsync(package, tx.Work, token).ConfigureAwait(false);
						compatible = await MatchesPackageAsync(next, stock, component, token).ConfigureAwait(false);
					}
				}
				catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
				{
					IasTiming.Record($"无法核对老 Mod 幻化组件，已停用：{e.Message}", TimeSpan.Zero);
				}
				if (!compatible)
				{
					next = DetachComponent(next, stock);
					warnings?.Add("无法匹配当前客户端的老 Mod 幻化组件，已在各配置中停用。原包仍在模组库，F4 不再显示这些外观。");
				}
			}
			tx.CaptureManagedModRegistration();
			Write(At("library/managed-mod.json"), root.Value);
			return (next, true);
		}, token, captureRuntime: false);

	private static ModNodeId UnpackOfficialBootstrap(string package, string target, bool useMdl, CancellationToken token)
	{
		IasPaths.RejectLink(package);
		using var archive = ZipFile.OpenRead(package);
		var layout = IasBootstrapLayout.Read(archive);
		_ = layout.Select(useMdl);
		IasFileTree.Extract(package, target, token);
		var variant = Path.Combine(target, "MDL");
		if (useMdl)
		{
			if (!Directory.Exists(variant)) throw new InvalidDataException("IAS 引导包缺少 MDL 变体。");
			foreach (var file in Directory.EnumerateFiles(variant, "*", SearchOption.AllDirectories))
			{
				token.ThrowIfCancellationRequested();
				var destination = IasFileTree.Under(target, Path.GetRelativePath(variant, file));
				if (destination.StartsWith(variant + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
					throw new InvalidDataException("IAS 引导包中的 MDL 变体不能嵌套。");
				if (!File.Exists(destination)) throw new InvalidDataException($"IAS 引导包中的 MDL 资源没有基础版本：{Path.GetFileName(file)}");
				File.Move(file, destination, overwrite: true);
			}
		}
		IasFileTree.Delete(variant);
		var path = Path.Combine(target, "manifest.json");
		var manifest = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject;
		if (manifest?["Guid"] is not JsonValue id || !id.TryGetValue<Guid>(out var guid) || guid == Guid.Empty)
			throw new InvalidDataException("IAS 官方引导包缺少模组标识。");
		// 只有一个默认资源目录时，将其作为引导包本体，避免导入器生成占位主体和独立选项。
		if (layout.Prefix.Length != 0)
		{
			var payload = IasFileTree.Under(target, layout.Prefix[..^1]);
			foreach (var file in Directory.EnumerateFiles(payload))
			{
				token.ThrowIfCancellationRequested();
				File.Move(file, Path.Combine(target, Path.GetFileName(file)));
			}
			IasFileTree.Delete(payload);
			manifest.Remove("Options");
			File.WriteAllText(path, manifest.ToJsonString());
		}
		return new(guid);
	}
}
