using System.IO.Compression;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2ModCore.Localization;

namespace HD2ModCore.Ias;

/// <summary>
/// IAS 2.0 角色换护甲。换绑从原包的主包 + 配套包出发，得到新的两件套后换掉库里的源模型，再交官方转换器重新转换并换掉成品，
/// 整个过程在一次事务里，失败回滚。第一次换护甲前把原两件套存一份，之后每次都从原件换绑，换回原护甲也用它。
/// </summary>
public sealed partial class IasDeploymentService
{
	private string ArmorPath => At("library/role-armor.json");
	private string OriginalPackagePath(Guid source) => At("library/role-original/" + source.ToString("N"));

	/// <summary>角色当前护甲记录（原护甲、当前护甲、原作者）。从没换过为 null。</summary>
	public IasRoleArmor? ReadRoleArmor(Guid source)
	{
		try
		{
			if (!File.Exists(ArmorPath)) return null;
			var map = JsonSerializer.Deserialize<Dictionary<string, IasRoleArmor>>(File.ReadAllText(ArmorPath));
			return map is not null && map.TryGetValue(source.ToString("N"), out var armor) ? armor : null;
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
	}

	private void WriteRoleArmor(Guid source, IasRoleArmor? armor, Guid? previous = null)
	{
		try
		{
			Dictionary<string, IasRoleArmor> map = [];
			if (File.Exists(ArmorPath))
				map = JsonSerializer.Deserialize<Dictionary<string, IasRoleArmor>>(File.ReadAllText(ArmorPath)) ?? [];
			if (previous is { } old) map.Remove(old.ToString("N"));
			if (armor is null || SameArchive(armor.OriginalArchive, armor.CurrentArchive)) map.Remove(source.ToString("N"));
			else map[source.ToString("N")] = armor;
			if (map.Count == 0) { File.Delete(ArmorPath); return; }
			Directory.CreateDirectory(Path.GetDirectoryName(ArmorPath)!);
			var temporary = ArmorPath + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(map));
			File.Move(temporary, ArmorPath, overwrite: true);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
		{
			IasTiming.Record($"记录 IAS 角色护甲失败：{error.Message}", TimeSpan.Zero);
		}
	}

	/// <summary>该 2.0 角色库里有原始主包和配套包，可以换护甲。直接导入的成品没有，返回 false。</summary>
	public bool CanRetargetOfficial(LibrarySnapshot snapshot, Guid source, CancellationToken token) =>
		_retargeter is not null && (Directory.Exists(OriginalPackagePath(source)) ||
			snapshot.Nodes.TryGetValue(new(source), out var node) && ReadLibraryRole(node, token)?.CompanionPath is not null);

	private IasArchiveOwner[] OfficialOwners(LibrarySnapshot snapshot, CancellationToken token) =>
		ReadOfficialArchiveOwners(snapshot, token).ToArray();

	/// <summary>原两件套目录（main/ + companion/）：换过护甲的用存档，没换过的从库里的源模型还原到 <paramref name="work"/>。</summary>
	private async Task<(string Directory, bool Saved)> OriginalPairAsync(Guid source, string work, CancellationToken token)
	{
		var saved = OriginalPackagePath(source);
		if (Directory.Exists(saved)) return (saved, true);
		var stage = Path.Combine(work, "original");
		await StageOfficialSourceAsync(source, stage, token).ConfigureAwait(false);
		return (stage, false);
	}

	public async Task<IasRetargetAnalysis> GetOfficialRetargetChoicesAsync(Guid source, IasPackagingTools tools, CancellationToken token)
	{
		if (_retargeter is null) throw new InvalidOperationException("当前版本不支持换护甲。");
		var work = At("temp/armor-picker-" + Guid.NewGuid().ToString("N"));
		try
		{
			var snapshot = await LoadModsAsync(token).ConfigureAwait(false);
			var (directory, _) = await OriginalPairAsync(source, work, token).ConfigureAwait(false);
			IasRetargetAnalysis analysis;
			try { analysis = await _retargeter.AnalyzeAsync(tools, directory, Path.Combine(work, "analysis"), token).ConfigureAwait(false); }
			catch (Exception error) when (RetargetUnavailable(error)) { analysis = new(null, null, [], error.Message); }
			var archives = IasLibraryScan.ReadCompanionDirectory(Path.Combine(directory, "companion"))?.Archives ?? [];
			return DescribeChoices(analysis, ReadRoleArmor(source), source.ToString("N"), archives, OfficialOwners(snapshot, token));
		}
		finally { IasFileTree.Delete(work); }
	}

	/// <summary>换护甲并重新转换。<paramref name="displayedOccupants"/> 是界面上显示过的占用者，变了就要求重新选。</summary>
	public async Task<string> RetargetOfficialRoleAsync(Guid source, string archive, string? officialDirectory, IasPackagingTools tools,
		IReadOnlyCollection<string>? displayedOccupants, CancellationToken token)
	{
		EnsureGameStopped();
		if (_retargeter is null) throw new InvalidOperationException("当前版本不支持换护甲。");
		if (string.IsNullOrEmpty(officialDirectory)) throw new InvalidOperationException("找不到 IAS 2.0 客户端。");
		var clientVersion = ReadClientVersion(officialDirectory);
		var work = At("temp/change-armor-" + Guid.NewGuid().ToString("N"));
		Guid newSource = source;
		Guid? product = null;
		IasRoleArmor? configured = null;
		string[]? chosen = null;
		string? originalCopy = null;
		try
		{
			var message = await ChangeAsync(async (tx, snapshot) =>
			{
				var bootstrap = FindOfficialBootstrap(snapshot) ?? throw new InvalidOperationException("请先部署 IAS 2.0 引导包。");
				var profile = RequireActive(snapshot);
				if (!profile.Entries.Any(entry => entry.NodeId == bootstrap)) throw new InvalidOperationException("请先在当前配置启用 IAS。");
				if (!snapshot.Nodes.TryGetValue(new(source), out var node))
					throw new InvalidOperationException("找不到这个 IAS 角色的原始模型，角色可能已卸载。");
				var name = node.Metadata.Name;
				var id = source.ToString("N");
				var existing = ConvertedRoles(snapshot).Where(item => item.Source == source).Select(item => item.Node).FirstOrDefault();
				var enabled = existing is not null && profile.Entries.Any(entry => entry.NodeId == existing.Id);

				var (originalDirectory, saved) = await OriginalPairAsync(source, tx.Work, token).ConfigureAwait(false);
				if (!saved) originalCopy = originalDirectory;
				var analysis = await _retargeter.AnalyzeAsync(tools, originalDirectory, Path.Combine(tx.Work, "analysis"), token)
					.ConfigureAwait(false);
				var originalArchives = IasLibraryScan.ReadCompanionDirectory(Path.Combine(originalDirectory, "companion"))?.Archives ?? [];
				var owners = OfficialOwners(snapshot, token);
				var armor = ReadRoleArmor(source);
				var choices = DescribeChoices(analysis, armor, id, originalArchives, owners);
				var choice = choices.Choices.SingleOrDefault(item => item.Archive == archive)
					?? throw new InvalidDataException("目标护甲已失效或已是当前护甲。");
				if (choice.Reason is not null) throw new InvalidDataException(choice.Reason);
				if (enabled && displayedOccupants is not null &&
					!displayedOccupants.ToHashSet(StringComparer.Ordinal).SetEquals(choice.OccupantIds ?? []))
					throw new InvalidOperationException("护甲占用已变更，请重新选择。");
				var original = armor?.OriginalArchive ?? analysis.BodyArchive ?? throw new InvalidDataException(analysis.Reason ?? "无法识别原护甲。");
				var originalName = armor?.OriginalName ?? NameOf(analysis, original);
				var from = armor?.CurrentName ?? originalName;
				configured = new IasRoleArmor(original, archive, originalName, choice.Name, analysis.Author ?? armor?.Author);
				var archives = originalArchives.Where(item => !SameArchive(item, original)).Append(archive).ToArray();

				// 新两件套：换回原护甲直接用原件，否则由换绑引擎生成，并回读配套包核对归档。
				string mainDirectory, companionZip;
				if (choice.Original)
				{
					mainDirectory = Path.Combine(originalDirectory, "main");
					companionZip = Path.Combine(tx.Work, "companion-original.zip");
					ZipFile.CreateFromDirectory(Path.Combine(originalDirectory, "companion"), companionZip);
				}
				else
				{
					var result = await _retargeter.RetargetAsync(tools, originalDirectory, archive, Path.Combine(tx.Work, "retarget"), token)
						.ConfigureAwait(false);
					var derived = Path.Combine(tx.Work, "derived");
					mainDirectory = Path.Combine(derived, "main");
					IasFileTree.Extract(result.MainZip, mainDirectory, token);
					IasFileTree.Extract(result.CompanionZip, Path.Combine(derived, "companion"), token);
					var written = IasLibraryScan.ReadCompanionDirectory(Path.Combine(derived, "companion"))?.Archives ?? [];
					var expected = archives.ToHashSet(StringComparer.OrdinalIgnoreCase);
					if (!expected.SetEquals(result.Archives) || !expected.SetEquals(written))
						throw new InvalidDataException("换绑后的配套包归档与换绑计划不符。");
					companionZip = result.CompanionZip;
				}

				// 换护甲会占用新的护甲：已启用的占用者在当前配置里被换下，不删它们。
				var disabled = enabled
					? ConflictsFor(id, archives, owners).Select(owner => owner.Id).Distinct(StringComparer.Ordinal)
						.SelectMany(owner => ConvertedRoles(snapshot).Where(item => item.Source.ToString("N") == owner).Select(item => item.Node.Id))
						.ToHashSet()
					: [];

				var removed = new List<Guid>();
				if (existing is not null)
					removed.AddRange(IasLibraryScan.PackagedOptions(snapshot, existing).Select(option => option.Value).Append(existing.Id.Value));
				removed.AddRange(IasLibraryScan.PackagedOptions(snapshot, node).Select(option => option.Value).Append(node.Id.Value));
				var next = tx.RemoveMods(snapshot, removed);
				tx.SetPhysicsHistory(source, null);
				var registeredIds = GetRoles().SelectMany(role => role.OwnedModIds ?? role.ModIds).ToHashSet();
				var imported = await tx.ImportAsync(next, mainDirectory, name, RoleLabel, null, token, null, companionZip, registeredIds)
					.ConfigureAwait(false);
				if (imported.Roots.Length != 1) throw new InvalidDataException("换护甲后的 IAS 主包含有多个主体。");
				next = imported.Snapshot;
				newSource = imported.Roots[0].Value;

				if (existing is null)
					return (next, true, L.F($"已把『{name}』换到{choice.Name}，启用时会转换。"));

				// 重新转换：模型用换绑后的主包，配套用新配套包，沿用上次选择的外观。
				var mainZip = Path.Combine(tx.Work, "role-main.zip");
				ZipFile.CreateFromDirectory(mainDirectory, mainZip);
				var output = Path.Combine(tx.Export, "official-role.zip");
				string? warning;
				(chosen, warning) = await ConvertWithChoiceAsync(newSource, name, officialDirectory, tx.Backup, output, mainZip,
					companionZip, token).ConfigureAwait(false);
				var made = await tx.ImportAsync(next, output, name, OfficialRoleTag + newSource.ToString("N"), null, token).ConfigureAwait(false);
				next = made.Snapshot;
				product = made.Roots.Single().Value;
				var entries = RequireActive(next).Entries.Select(entry => entry.NodeId)
					.Where(entry => !disabled.Contains(entry) && entry.Value != product);
				next = SetEntries(next, RequireActive(next), enabled ? entries.Append(new ModNodeId(product.Value)) : entries);
				return (next, true, L.F($"已把『{name}』{(choice.Original ? L.T("换回") : L.T("换到"))}{choice.Name}") +
					(warning is null ? L.T("。") : L.F($"。\n{warning}")));
			}, token, captureRuntime: false).ConfigureAwait(false);

			// 事务成功后才记录，回滚时旧状态不变。
			WriteRoleArmor(newSource, configured, source);
			if (originalCopy is not null && !Directory.Exists(OriginalPackagePath(newSource)))
				IasFileTree.Copy(originalCopy, OriginalPackagePath(newSource));
			if (newSource != source)
			{
				if (ReadRoleOrigin(source) is { } origin) WriteRoleOrigin(newSource, origin);
				IasFileTree.Delete(OriginalPackagePath(source));
			}
			if (product is { } made2 && clientVersion is not null) WriteConverterStamp(made2, clientVersion);
			if (chosen is not null) WriteSelection(newSource, chosen);
			return message;
		}
		finally { IasFileTree.Delete(work); }
	}
}
