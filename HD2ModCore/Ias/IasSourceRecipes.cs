using System.IO.Compression;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Ias;

/// <summary>角色当初怎么转换的：原始文件在哪、选了哪个模型。选区由管理器序列化，这里原样保存。</summary>
public sealed record IasSourceRecipe(string[] Inputs, string? ModelStem)
{
	public Dictionary<string, string> Accessories { get; init; } = [];
	public int[]? Included { get; init; }
	public string? Regions { get; init; }
	/// <summary>部位菜单的预设，null 表示没配过。</summary>
	public string? Parts { get; init; }
}

public sealed partial class IasDeploymentService
{
	private sealed record SourceBackups(string? Last, string? Original);
	private sealed record SourceBackup(string? Converter, IasSourceRecipe? Recipe, string Origin);

	private string RecipePath(Guid source) => IasFileTree.Under(_root, $"library/role-sources/{source:N}.json");
	private string SourceBackupPath(Guid source) => IasFileTree.Under(_root, $"physics-sources/{source:N}");

	/// <summary>Sources whose physics the manager identifies itself, so it can be tuned from the original file.</summary>
	public static bool TunesPhysics(string? origin) => origin is "PMX" or "VRChat" or "Unity 包" or "VRM" or "FBX" or "GLB" or "Blender";

	public IasSourceRecipe? ReadSourceRecipe(Guid source) => ReadJson<IasSourceRecipe>(RecipePath(source));

	/// <summary>只是方便下次直接用，写不进去不影响转换结果。</summary>
	public void WriteSourceRecipe(Guid source, IasSourceRecipe? recipe)
	{
		try
		{
			if (recipe is null) File.Delete(RecipePath(source));
			else WriteJson(RecipePath(source), recipe);
		}
		catch (Exception error) when (error is IOException or UnauthorizedAccessException)
		{
			IasTiming.Record($"记录角色来源失败：{error.Message}", TimeSpan.Zero);
		}
	}

	private static T? ReadJson<T>(string path) where T : class
	{
		try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
		catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
	}

	private static void WriteJson<T>(string path, T value)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			File.WriteAllText(temporary, JsonSerializer.Serialize(value));
			File.Move(temporary, path, overwrite: true);
		}
		finally { File.Delete(temporary); }
	}

	/// <summary>在库外把新打的主包和配套包转成成品，供窗口先看效果。不改动库。</summary>
	public async Task<(IasRebuiltPackage Package, string? Warning)> ConvertRebuiltAsync(Guid source, IasRebuiltPackage package,
		string officialDirectory, string work, CancellationToken token)
	{
		var snapshot = await LoadModsAsync(token).ConfigureAwait(false);
		var name = snapshot.Nodes.TryGetValue(new(source), out var node) ? node.Metadata.Name
			: throw new InvalidOperationException("找不到这个 IAS 角色的原始模型，角色可能已卸载。");
		var backup = Directory.CreateDirectory(Path.Combine(work, "backup")).FullName;
		var output = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "product")).FullName, "official-role.zip");
		var (branches, warning) = await ConvertWithChoiceAsync(source, name, officialDirectory, backup, output,
			package.MainZip, package.CompanionZip, token).ConfigureAwait(false);
		var prepared = await PrepareConvertedProductAsync(output, work, FitConvertedEquipment, token, RenderingFor(package.Origin),
			CalibrationFor(package.Origin)).ConfigureAwait(false);
		return (package with { Product = prepared.Input, Branches = branches },
			warning is null ? prepared.Warning : prepared.Warning is null ? warning : warning + "；" + prepared.Warning);
	}

	/// <summary>把 <see cref="ConvertRebuiltAsync"/> 的结果换进库，先备份现在的来源和成品。</summary>
	public async Task ApplyRebuiltAsync(IasPhysicsRevision expected, IasRebuiltPackage package, IasSourceRecipe recipe,
		string officialDirectory, CancellationToken token)
	{
		if (package.Product is null) throw new ArgumentException("候选还没有转换。", nameof(package));
		await VerifyRevisionAsync(expected, token).ConfigureAwait(false);
		var folder = SourceBackupPath(expected.Source);
		var index = Path.Combine(folder, "index.json");
		var state = ReadJson<SourceBackups>(index) ?? new(null, null);
		var id = Guid.NewGuid().ToString("N");
		var target = Path.Combine(folder, id);
		try
		{
			await BackupSourceAsync(expected, target, package.Origin, token).ConfigureAwait(false);
			await SetOfficialRoleEnabledWithDiagnosticAsync(expected.Source, true, officialDirectory, token,
				rebuildProduct: expected.Product, replacement: package).ConfigureAwait(false);
		}
		catch
		{
			IasFileTree.Delete(target);
			throw;
		}
		WriteJson(index, new SourceBackups(id, state.Original ?? id));
		if (state.Last is { } old && old != state.Original) IasFileTree.Delete(Path.Combine(folder, old));
		WriteSourceRecipe(expected.Source, recipe);
	}

	public (bool CanUndo, bool CanRestore) RebuiltHistory(Guid source)
	{
		var folder = SourceBackupPath(source);
		var state = ReadJson<SourceBackups>(Path.Combine(folder, "index.json"));
		bool Exists(string? id) => id is not null && File.Exists(Path.Combine(folder, id, "index.json"));
		return (Exists(state?.Last), Exists(state?.Original));
	}

	public async Task RestoreRebuiltAsync(IasPhysicsRevision expected, bool original, string officialDirectory, CancellationToken token)
	{
		await VerifyRevisionAsync(expected, token).ConfigureAwait(false);
		var folder = SourceBackupPath(expected.Source);
		var state = ReadJson<SourceBackups>(Path.Combine(folder, "index.json"));
		var id = original ? state?.Original : state?.Last;
		if (state is null || id is null || ReadJson<SourceBackup>(Path.Combine(folder, id, "index.json")) is not { } backup)
			throw new InvalidOperationException("当前版本没有可恢复的物理备份。");
		string File(string name) => Path.Combine(folder, id, name);
		// A product made by an older converter would be converted again on the next start anyway.
		var product = backup.Converter is not null && backup.Converter == ReadClientVersion(officialDirectory) ? File("product.zip") : null;
		await SetOfficialRoleEnabledWithDiagnosticAsync(expected.Source, true, officialDirectory, token,
			rebuildProduct: expected.Product,
			replacement: new(File("main.zip"), File("companion.zip"), backup.Origin) { Product = product }).ConfigureAwait(false);
		WriteSourceRecipe(expected.Source, backup.Recipe);
		if (original || id == state.Original) IasFileTree.Delete(folder);
		else
		{
			WriteJson(Path.Combine(folder, "index.json"), state with { Last = null });
			IasFileTree.Delete(Path.Combine(folder, id));
		}
	}

	/// <summary>角色换成了别的来源，旧备份不再对应。</summary>
	public void ForgetRebuilt(Guid source) => IasFileTree.Delete(SourceBackupPath(source));

	private async Task VerifyRevisionAsync(IasPhysicsRevision expected, CancellationToken token)
	{
		var current = await ReadPhysicsSourceAsync(expected.Source, token).ConfigureAwait(false);
		if (current.Product != expected.Product || current.Revision != expected.Revision)
			throw new InvalidOperationException("角色在预览后发生了变化，请重新打开预览。");
	}

	private async Task BackupSourceAsync(IasPhysicsRevision role, string target, string origin, CancellationToken token)
	{
		var work = At("temp/backup-" + Guid.NewGuid().ToString("N"));
		try
		{
			await StageOfficialSourceAsync(role.Source, work, token).ConfigureAwait(false);
			// The library's own markers belong to the outgoing role. A restored one gets new ones on import.
			foreach (var marker in Directory.EnumerateFiles(Path.Combine(work, "main"), ".hd2modmanager-*", SearchOption.AllDirectories).ToArray())
				File.Delete(marker);
			File.Delete(Path.Combine(work, "main", IasLibraryScan.CompanionFile));
			Directory.CreateDirectory(target);
			ZipFile.CreateFromDirectory(Path.Combine(work, "main"), Path.Combine(target, "main.zip"), CompressionLevel.Fastest, false);
			ZipFile.CreateFromDirectory(Path.Combine(work, "companion"), Path.Combine(target, "companion.zip"), CompressionLevel.Fastest, false);
			token.ThrowIfCancellationRequested();
			var product = await ExportPhysicsCopyAsync(role.Source, Directory.CreateDirectory(Path.Combine(work, "product")).FullName,
				new Dictionary<string, string>(), token).ConfigureAwait(false);
			File.Move(product, Path.Combine(target, "product.zip"));
			WriteJson(Path.Combine(target, "index.json"), new SourceBackup(ReadConverterStamp(role.Product), ReadSourceRecipe(role.Source), origin));
		}
		finally { IasFileTree.Delete(work); }
	}
}
