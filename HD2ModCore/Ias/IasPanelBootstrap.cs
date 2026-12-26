using System.Security.Cryptography;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Ias;

public sealed partial class IasDeploymentService
{
	internal const string PanelBootstrapReceipt = "library/panel-bootstrap.json";
	private sealed record PanelBootstrap(Guid Node, string Inputs, string Payload, bool Mdl);
	private sealed record SkinInputs(string Installation, string Digest);

	// 官方导出会改写引导补丁。只记录输入和实际入库补丁的摘要，读状态时无需再次执行客户端。
	private static async Task<SkinInputs?> BootstrapSkinInputsAsync(string package, CancellationToken token)
	{
		var patch = new FileInfo(package).Directory;
		if (patch?.Parent?.Parent is not { } app ||
			!patch.Name.Equals("Patch", StringComparison.OrdinalIgnoreCase) ||
			!patch.Parent.Name.Equals("Assets", StringComparison.OrdinalIgnoreCase)) return null;
		var root = app.Name.Equals("app", StringComparison.OrdinalIgnoreCase) && app.Parent != null
			? app.Parent.FullName : app.FullName;
		IReadOnlyList<IasPanelSkin> skins;
		try { skins = IasPanelSkins.ReadAll(root); }
		catch (Exception error) when (error is JsonException or InvalidOperationException)
		{
			throw new InvalidDataException("IAS 面板皮肤清单无效。", error);
		}
		if (skins.Count == 0) return null;
		if (!Path.GetFullPath(package).Equals(IasOfficialClient.GamePackage(root), StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("面板皮肤与 IAS 引导包不属于同一安装目录。");
		var files = new Dictionary<string, string> { ["Game.zip"] = package };
		foreach (var skin in skins)
		{
			files.Add(Path.GetRelativePath(root, skin.ManifestPath), skin.ManifestPath);
			if (skin.BackgroundPath is { } background) files.Add(Path.GetRelativePath(root, background), background);
		}
		return new(root, await BootstrapHashAsync(files, token).ConfigureAwait(false));
	}

	private static Task<string> BootstrapPayloadHashAsync(string directory, CancellationToken token) =>
		BootstrapHashAsync(ModNodePayloadLayout.EnumerateEffectiveFilesByName(directory)
			.Where(p => IasPackageDetector.IsPatch(p.Key)), token);

	private static async Task<string> BootstrapHashAsync(IEnumerable<KeyValuePair<string, string>> files, CancellationToken token)
	{
		var hashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
		foreach (var (name, path) in files)
		{
			token.ThrowIfCancellationRequested();
			IasPaths.RejectLink(path);
			using var stream = File.OpenRead(path);
			hashes.Add(name, Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false)));
		}
		if (hashes.Count == 0) throw new InvalidDataException("IAS 面板引导包没有可用补丁。");
		return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(hashes)));
	}

	private async Task<bool> MatchesBootstrapAsync(LibrarySnapshot snapshot, ModNodeId node, string package, CancellationToken token)
	{
		var inputs = await BootstrapSkinInputsAsync(package, token).ConfigureAwait(false);
		var path = At(PanelBootstrapReceipt);
		IasPaths.RejectLink(path);
		if (inputs is null)
			return !File.Exists(path) && await MatchesPackageAsync(snapshot, node, package, token).ConfigureAwait(false);
		PanelBootstrap? receipt;
		try { receipt = Read<PanelBootstrap>(path); }
		catch (JsonException) { return false; }
		if (receipt is null || receipt.Node != node.Value || receipt.Inputs != inputs.Digest) return false;
		var directory = ModDirectory(snapshot, node.Value);
		return Directory.Exists(directory) &&
			receipt.Payload == await BootstrapPayloadHashAsync(directory, token).ConfigureAwait(false);
	}
}
