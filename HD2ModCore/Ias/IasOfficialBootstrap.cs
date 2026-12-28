using System.IO.Compression;
using System.Text.Json.Nodes;
using HD2ModCore.Domain;
using HD2ModCore.Localization;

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
			var skins = await BootstrapSkinInputsAsync(package, token).ConfigureAwait(false);
			var source = package;
			Guid? sourceId = null;
			if (skins is not null)
			{
				sourceId = ReadBootstrapSourceId(package, mdl);
				source = Path.Combine(tx.Work, "panel-bootstrap.zip");
				await RunWorkerAsync(new("export-official-bootstrap", _game, skins.Installation, "", tx.Work, source,
					"", "", Enabled: mdl), token).ConfigureAwait(false);
				if (skins != await BootstrapSkinInputsAsync(package, token).ConfigureAwait(false))
					throw new InvalidOperationException("导出期间 IAS 引导包或面板皮肤发生变化，请重新部署。");
			}
			var officialId = UnpackOfficialBootstrap(source, target, skins is null && mdl, token);
			if (sourceId is { } expected && expected != officialId.Value)
				throw new InvalidDataException("面板皮肤导出包与当前 IAS 引导包的模组标识不一致。");
			var legacyRoles = GetRoles().SelectMany(role => role.ModIds).Select(id => new ModNodeId(id)).ToHashSet();
			var imported = await tx.ImportAsync(snapshot, target, "IAS 官方引导包", SystemLabel,
				ManagedModId ?? officialId.Value, token).ConfigureAwait(false);
			var root = imported.Roots.Single();
			var entries = profile.Entries.Select(entry => entry.NodeId)
				.Where(id => !legacyRoles.Contains(id) && (id != officialId || id == root));
			var next = SetEntries(imported.Snapshot, profile, entries.Append(root));
			// 引导包由所有配置共用。切到不提供相同组件的客户端时保留库文件，撤下不匹配的组件。
			foreach (var component in new[] { FirstPerson, Squad })
			{
				if (ManagedComponent(next, component.Label) is not { } id ||
					!next.Profiles.Any(p => p.Entries.Any(e => e.NodeId == id))) continue;
				if (await MatchesZipComponentAsync(next, id, component.Package(package), token).ConfigureAwait(false)) continue;
				next = DetachComponent(next, id);
				warnings?.Add($"当前客户端未提供相同的{component.Feature}组件，已在各配置中停用。");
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
					warnings?.Add(L.T("无法匹配当前客户端的老 Mod 幻化组件，已在各配置中停用。原包仍在模组库，F4 不再显示这些外观。"));
				}
			}
			tx.CaptureManagedModRegistration();
			Write(At("library/managed-mod.json"), root.Value);
			if (skins is null) File.Delete(At(PanelBootstrapReceipt));
			else
			{
				var staged = tx.StagedDirectory(next.Nodes[root]);
				var digest = await BootstrapPayloadHashAsync(staged, token).ConfigureAwait(false);
				Write(At(PanelBootstrapReceipt), new PanelBootstrap(root.Value, skins.Digest, digest, mdl));
			}
			return (next, true);
		}, token, captureRuntime: false);

	private static Guid ReadBootstrapSourceId(string package, bool mdl)
	{
		using var archive = ZipFile.OpenRead(package);
		_ = IasBootstrapLayout.Read(archive).Select(mdl);
		var entry = (mdl ? archive.GetEntry("MDL/manifest.json") : null) ?? archive.GetEntry("manifest.json")
			?? throw new InvalidDataException("IAS 官方引导包缺少清单。");
		using var stream = entry.Open();
		return BootstrapGuid(JsonNode.Parse(stream) as JsonObject);
	}

	private static Guid BootstrapGuid(JsonObject? manifest) =>
		manifest?["Guid"] is JsonValue id && id.TryGetValue<Guid>(out var guid) && guid != Guid.Empty
			? guid : throw new InvalidDataException("IAS 官方引导包缺少模组标识。");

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
		var manifest = JsonNode.Parse(File.ReadAllBytes(path)) as JsonObject
			?? throw new InvalidDataException("IAS 官方引导包清单无效。");
		var guid = BootstrapGuid(manifest);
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
