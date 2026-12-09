using System.Text.Json;
using HD2ModCore.Domain;

namespace HD2ModCore.Ias;

/// <summary>画面增强页要显示的状态：官方客户端读出的组件状态，加上管理器里 DLSS 启动包的部署情况。</summary>
public sealed record IasOfficialGraphicsStatus(IasOfficialGraphics Components, bool PackInLibrary, bool PackDeployed)
{
	public bool Installed => Components.Variant is not null;
}

public sealed partial class IasDeploymentService
{
	/// <summary>官方客户端导出的「IAS DLSS 启动包」的模组标识（manifest.json 里的 Guid）。</summary>
	internal const string DlssLaunchPackGuid = "9be7ef8e-e166-46de-94ef-b1b54c4c53cb";
	private const string DlssLaunchPackName = "IAS DLSS 启动包";

	private ModNodeId? FindDlssLaunchPack(LibrarySnapshot snapshot) => snapshot.Nodes.Values.FirstOrDefault(node =>
		string.Equals(node.Metadata.SourcePackageGuid, DlssLaunchPackGuid, StringComparison.OrdinalIgnoreCase))?.Id;

	public async Task<IasOfficialGraphicsStatus> ReadOfficialGraphicsAsync(string officialDirectory, CancellationToken token)
	{
		var snapshot = await LoadModsAsync(token).ConfigureAwait(false);
		var json = await RunWorkerAsync(GraphicsRequest("official-graphics-read", officialDirectory), token, measure: false).ConfigureAwait(false)
			?? throw new InvalidDataException("IAS 画面组件状态为空。");
		var components = JsonSerializer.Deserialize<IasOfficialGraphics>(json) ?? throw new InvalidDataException("IAS 画面组件状态无效。");
		var pack = FindDlssLaunchPack(snapshot);
		return new(components, pack is not null,
			pack is { } id && Active(snapshot)?.Entries.Any(entry => entry.NodeId == id) == true);
	}

	public async Task<string[]> CheckOfficialGraphicsAsync(string officialDirectory, CancellationToken token)
	{
		var json = await RunWorkerAsync(GraphicsRequest("official-graphics-check", officialDirectory), token, measure: false).ConfigureAwait(false);
		return JsonSerializer.Deserialize<string[]>(json ?? "[]") ?? [];
	}

	/// <summary>
	/// 安装（或按新的开关重装）画面组件，并把官方生成的 DLSS 启动包导入模组库、加进当前配置。
	/// 组件由官方客户端自己部署并带回执；失败时库回滚，组件按官方事务处理。
	/// </summary>
	public Task InstallOfficialGraphicsAsync(string officialDirectory, bool shader, bool fog, bool cape, CancellationToken token) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var profile = RequireActive(snapshot);
			await RunWorkerAsync(GraphicsRequest("official-graphics-install", officialDirectory) with
			{
				Argument = string.Join(',', new[] { shader, shader && fog, shader && cape }.Select(flag => flag ? "1" : "0"))
			}, token).ConfigureAwait(false);
			return (await ImportLaunchPackAsync(tx, snapshot, officialDirectory, replace: true, token).ConfigureAwait(false), true);
		}, token, captureRuntime: false);

	/// <summary>
	/// 只开关画面增强，不动组件文件：启动包在当前配置里 = 开，撤下 = 关（启动包留在库里，再开不用重装）。
	/// 库里还没有启动包时，开启会让官方客户端生成一份并导入。
	/// </summary>
	public Task SetOfficialGraphicsEnabledAsync(string officialDirectory, bool enabled, CancellationToken token) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			var profile = RequireActive(snapshot);
			var pack = FindDlssLaunchPack(snapshot);
			var inProfile = pack is { } id && profile.Entries.Any(entry => entry.NodeId == id);
			if (enabled == inProfile && (!enabled || pack is not null)) return (snapshot, false);
			if (!enabled)
				return (SetEntries(snapshot, profile, profile.Entries.Select(entry => entry.NodeId).Where(entry => entry != pack)), true);
			if (pack is null)
				return (await ImportLaunchPackAsync(tx, snapshot, officialDirectory, replace: false, token).ConfigureAwait(false), true);
			return (SetEntries(snapshot, profile, profile.Entries.Select(entry => entry.NodeId).Append(pack.Value)), true);
		}, token, captureRuntime: false);

	private async Task<LibrarySnapshot> ImportLaunchPackAsync(IasModTransaction tx, LibrarySnapshot snapshot, string officialDirectory,
		bool replace, CancellationToken token)
	{
		var pack = Path.Combine(tx.Export, "dlss-launch-pack.zip");
		await RunWorkerAsync(GraphicsRequest("official-graphics-pack", officialDirectory) with { Export = pack }, token).ConfigureAwait(false);
		var next = snapshot;
		if (replace && FindDlssLaunchPack(next) is { } old) next = tx.RemoveMods(next, [old.Value]);
		var imported = await tx.ImportAsync(next, pack, DlssLaunchPackName, SystemLabel, null, token).ConfigureAwait(false);
		var root = imported.Roots.Single();
		var profile = RequireActive(imported.Snapshot);
		return SetEntries(imported.Snapshot, profile, profile.Entries.Select(entry => entry.NodeId).Append(root));
	}

	public Task UninstallOfficialGraphicsAsync(string officialDirectory, CancellationToken token) =>
		ChangeAsync(async (tx, snapshot) =>
		{
			await RunWorkerAsync(GraphicsRequest("official-graphics-uninstall", officialDirectory), token).ConfigureAwait(false);
			if (FindDlssLaunchPack(snapshot) is not { } pack) return (snapshot, false);
			var deploy = Active(snapshot)?.Entries.Any(entry => entry.NodeId == pack) == true;
			var next = tx.RemoveMods(snapshot, [pack.Value]);
			foreach (var profile in next.Profiles.ToArray())
			{
				var current = next.Profiles.Single(p => p.Id == profile.Id);
				if (current.Entries.Any(entry => entry.NodeId == pack))
					next = SetEntries(next, current, current.Entries.Select(entry => entry.NodeId).Where(id => id != pack));
			}
			return (next, deploy);
		}, token, captureRuntime: false);

	private IasWorkerRequest GraphicsRequest(string command, string officialDirectory) =>
		new(command, _game, officialDirectory, string.Empty, string.Empty, string.Empty, string.Empty, "2.0");
}
