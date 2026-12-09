using System.Text.Json;
using HD2ModCli.Regression;
using HD2ModCore.Infrastructure;
using HD2ModManager.Services;
using HD2SourceMigration.VpkConversion;
using HD2SourceMigration.Retarget;
using HD2SourceModel;
using Microsoft.Data.Sqlite;

namespace HD2ModCli;

internal static class CliSourceRegress
{
	public static async Task<int> RunAsync(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Output))
			throw new CliUserException("OutputRequired", "source regress 需要 --out <目录>。");
		var output = Path.GetFullPath(options.Output);
		var resultPath = Path.Combine(output, "regress-result.json");
		var reportPath = Path.Combine(output, "regress-report.md");
		var baselinePath = options.RegressBaseline is null
			? Path.Combine(output, "regress-baseline.json") : Path.GetFullPath(options.RegressBaseline);
		var manifestPath = Path.GetFullPath(options.RegressManifest ?? RegressionManifest.DefaultPath);

		var inputs = RegressionManifest.Read(manifestPath, options.RegressOnly);
		if (options.RegressBlender && inputs.Any(sample =>
			!System.Text.RegularExpressions.Regex.IsMatch(sample.Id, "^[A-Za-z0-9][A-Za-z0-9_-]*$")))
			throw new InvalidDataException("--blender 的样本 ID 只接受字母、数字、连字符和下划线。");
		var protectedPaths = inputs.SelectMany(sample => sample.Files).Append(manifestPath)
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (protectedPaths.Contains(reportPath) || protectedPaths.Contains(resultPath) || protectedPaths.Contains(baselinePath) ||
			baselinePath.Equals(reportPath, StringComparison.OrdinalIgnoreCase) ||
			baselinePath.Equals(resultPath, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("清单、样本、基线和报告路径不能重叠。");
		var baseline = options.RegressBaseline is not null && (!options.RegressAccept || File.Exists(baselinePath))
			? RegressionReport.Read(baselinePath) : null;
		if (options.RegressAccept && baseline is null && File.Exists(baselinePath))
			baseline = RegressionReport.Read(baselinePath);

		Directory.CreateDirectory(output);
		using var cancellation = new CancellationTokenSource();
		ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
		Console.CancelKeyPress += cancel;
		var scratch = Directory.CreateDirectory(Path.Combine(output, ".work-" + Guid.NewGuid().ToString("N")[..8])).FullName;
		var results = new List<RegressionSampleResult>();
		try
		{
			var temp = Directory.CreateDirectory(Path.Combine(scratch, "temp")).FullName;
			var environment = new Dictionary<string, string>
			{
				["TEMP"] = temp,
				["TMP"] = temp,
				["TMPDIR"] = temp,
				[RuntimeArmorRegistryService.RegistryRootEnvironmentVariable] = Path.Combine(scratch, "registry"),
			};
			var previousEnvironment = environment.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
			try
			{
				foreach (var (key, value) in environment) Environment.SetEnvironmentVariable(key, value);
				var host = new Lazy<(CliWorkspace Workspace, string Manager, string? Texconv)>(() => PrepareHost(options, scratch));
				var motion = new Lazy<Task<RegressionMotion>>(() => RegressionMotion.ReadAsync(host.Value.Workspace.GameDataRoot!,
					SourceRetargetPipeline.ReadBoneHash(new StoragePaths(host.Value.Manager).BoneHashesPath), cancellation.Token));
				foreach (var sample in inputs)
				{
					cancellation.Token.ThrowIfCancellationRequested();
					Console.Error.WriteLine($"[{sample.Id}]");
					var result = await RunSampleAsync(sample, host, motion, scratch, options.RegressBlender ? output : null,
						cancellation.Token).ConfigureAwait(false);
					results.Add(result);
					Console.Error.WriteLine(result.Error is { } error ? $"  {result.Stage} · {error}"
						: $"  最终补丁回读：{result.ReadbackUnits} Unit");
				}
			}
			finally
			{
				foreach (var (key, value) in previousEnvironment) Environment.SetEnvironmentVariable(key, value);
			}
		}
		finally
		{
			Console.CancelKeyPress -= cancel;
			DeleteScratch(scratch);
		}

		var current = new RegressionReport(2, results);
		var compared = baseline is null ? current : current.Compare(baseline);
		await WriteAsync(resultPath, JsonSerializer.Serialize(compared, RegressionReport.Json)).ConfigureAwait(false);
		await WriteAsync(reportPath, compared.ToMarkdown()).ConfigureAwait(false);
		if (options.RegressAccept)
		{
			var accepted = (baseline?.Samples ?? []).ToDictionary(sample => sample.Id, StringComparer.OrdinalIgnoreCase);
			foreach (var sample in current.Samples)
				if (sample.Status != RegressionStatus.Missing || !accepted.ContainsKey(sample.Id))
					accepted[sample.Id] = sample;
			await WriteAsync(baselinePath, JsonSerializer.Serialize(new RegressionReport(current.Version, [.. accepted.Values]), RegressionReport.Json)).ConfigureAwait(false);
			Console.Error.WriteLine($"基线：{baselinePath}");
		}
		Console.WriteLine(reportPath);
		return compared.HasFailures ? 2 : 0;
	}

	private static (CliWorkspace, string, string?) PrepareHost(CliGlobalOptions options, string scratch)
	{
		var workspace = CliWorkspace.Open(options);
		var manager = Path.Combine(scratch, "manager");
		var local = new StoragePaths(manager);
		var installed = new StoragePaths(workspace.ManagerRoot ?? throw new InvalidDataException("无法定位管理器目录。"));
		if (workspace.GameDataRoot is not { } gameData || !Directory.Exists(gameData))
			throw new InvalidDataException("没有可读的游戏 data 目录。请用已有管理器设置或 --game-data。");

		Directory.CreateDirectory(local.ResourcesDirectory);
		Directory.CreateDirectory(local.IndexDirectory);
		if (Directory.Exists(installed.ResourcesDirectory))
			foreach (var file in Directory.EnumerateFiles(installed.ResourcesDirectory))
				File.Copy(file, Path.Combine(local.ResourcesDirectory, Path.GetFileName(file)));
		File.Copy(CliApplication.ResolveBoneHashPath(options, workspace), local.BoneHashesPath, overwrite: true);
		if (File.Exists(installed.DbPath))
		{
			// Snapshot committed rows, including the WAL, without copying a moving pair of SQLite files.
			using var source = new SqliteConnection(new SqliteConnectionStringBuilder
				{ DataSource = installed.DbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
			using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
				{ DataSource = local.DbPath, Pooling = false }.ToString());
			source.Open();
			copy.Open();
			source.BackupDatabase(copy);
		}
		if (workspace.SettingsPath is { } settings && File.Exists(settings))
			File.Copy(settings, Path.Combine(manager, "settings.json"));
		VpkRebuildService.HeadScale = workspace.Settings?.HeadScale is { } scale && double.IsFinite(scale)
			? Math.Clamp(scale, 0.5, 2.0) : null; // SettingsService.ApplyToVpkBuild
		VpkRebuildService.LegRefit = workspace.Settings?.LegRefit;
		return (workspace, manager, Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV")));
	}

	private static async Task<RegressionSampleResult> RunSampleAsync(RegressionSample sample,
		Lazy<(CliWorkspace Workspace, string Manager, string? Texconv)> host, Lazy<Task<RegressionMotion>> motion,
		string scratch, string? blenderOutput, CancellationToken token)
	{
		var stage = "读取";
		var details = new List<string>();
		var metrics = new List<RegressionMetric>();
		SourceBoneResult[] sourceBones = [];
		LegResult[] legs = [];
		WeightResult? weights = null;
		AlphaResult[] alpha = [];
		PhysicsResult? physics = null;
		IReadOnlyList<string>? blenderFiles = null;
		var units = 0;
		if (!string.IsNullOrWhiteSpace(sample.Unsupported))
			return Result(RegressionStatus.Unavailable, stage, "暂不支持：" + sample.Unsupported);
		var missing = sample.Files.Where(file => !File.Exists(file)).ToArray();
		if (missing.Length > 0) return Result(RegressionStatus.Missing, stage, string.Join("，", missing));

		try
		{
			using var archive = sample.Format switch
			{
				"glb" => (ISourceAssetArchive)GlbAssetArchive.Open(sample.Files[0], retainOriginalImages: true),
				"pmx" => PmxAssetArchive.Open(sample.Files[0], sample.Entry),
				_ => SourceAssetArchive.Open(sample.Files[0]),
			};
			var (character, _, _, _) = SourceAssetArchive.ReadCharacter(archive, sample.Files[0], null);
			stage = "识别";
			var recognition = character.RecognizeRig();
			sourceBones = RegressionMetrics.Identify(recognition);
			var recognized = sourceBones.Count(part => part.Bones.Any(bone => bone.IncludingChildren > 0));
			metrics.Add(new("识别完整", recognized == sourceBones.Length ? RegressionStatus.Pass : RegressionStatus.Fail,
				$"{recognized}/{sourceBones.Length}", sourceBones.ToDictionary(part => part.Part,
					part => part.Bones.Any(bone => bone.IncludingChildren > 0) ? 1d : 0d)));
			metrics.Add(new("识别把握", recognition.HighConfidence ? RegressionStatus.Pass : RegressionStatus.Fail,
				recognition.HighConfidence
					? archive is GlbAssetArchive ? "静态网格推定骨架，17 项结构检查通过" : "源骨架 17 项结构检查通过"
					: "低 · " + string.Join("；", recognition.Parts.Select(part => part.Problem).OfType<string>())));
			recognition.ThrowIfLowConfidence();
			var (workspace, manager, texconv) = host.Value;
			var sampleRoot = Directory.CreateDirectory(Path.Combine(scratch, "sample-" + Guid.NewGuid().ToString("N")[..8])).FullName;
			var paths = new StoragePaths(manager, Path.Combine(sampleRoot, "mods"));
			Directory.CreateDirectory(paths.ModsDirectory);
			var sourceFiles = sample.Files;
			if (sample.Entry is not null && archive is PmxAssetArchive pmx)
			{
				var selected = Path.Combine(sampleRoot, Path.GetFileName(sourceFiles[0]));
				pmx.CopySelectedModel(selected);
				sourceFiles = [selected];
				details.Add($"PMX 入口 · {pmx.ModelPath}");
			}
			var source = new VpkImportSource(sourceFiles[0], sampleRoot, sourceFiles, ownsStaging: false);
			var (import, packages) = await new VpkImportService(paths, workspace.GameDataRoot!, details.Add)
				.ConvertAsync(source, Progress, token).ConfigureAwait(false);
			var main = import.Items.FirstOrDefault(item => string.Equals(item.VpkPath, sourceFiles[0], StringComparison.OrdinalIgnoreCase));
			var package = packages.SingleOrDefault(item => item.IsModel &&
				string.Equals(Path.GetFileName(item.Directory), main?.ModDirectoryName, StringComparison.OrdinalIgnoreCase));
			if (package is null) throw new InvalidDataException(main?.Reason ?? "导入服务没有产出该主体的角色包。");
			var store = new JsonModLibraryStore(paths);
			var importer = new ModLibraryImporter(paths, CoreServices.CreateObjectTreeImporter(),
				CoreServices.CreateArchiveObjectTreeImporter(), store);
			var imported = await importer.ImportFolderAsync(package.Directory, token).ConfigureAwait(false);
			var node = imported.Snapshot.Nodes[imported.ImportedRootId];
			var mod = Path.Combine(paths.ModsDirectory, node.RelativePath);

			stage = "重定向";
			var rebuilt = await VpkRebuildService.RunAsync(node.Id.Value.ToString("N"), mod,
				new VpkHostContext(workspace.GameDataRoot, paths) { LowPollutionMode = true, OnConversionWarning = details.Add },
				null, null, text =>
				{
					if (text.Contains("写", StringComparison.Ordinal) || text.Contains("编译生效层", StringComparison.Ordinal))
						stage = "写包";
					Progress(text);
				}, token).ConfigureAwait(false);
			details.AddRange(rebuilt.Notes);
			if (!rebuilt.Ok || rebuilt.IncompleteReason is not null)
				throw new InvalidDataException(rebuilt.Error ?? rebuilt.IncompleteReason);

			stage = "写包";
			var overwrite = ModNodePayloadLayout.GetOverwriteDirectory(mod);
			if (!File.Exists(Path.Combine(overwrite, "low-pollution-layout.json")))
				throw new InvalidDataException("重构建没有产出低污染布局。");
			stage = "回读";
			var readback = await RegressionPatch.ReadAsync(overwrite,
				SourceRetargetPipeline.ReadBoneHash(paths.BoneHashesPath), token).ConfigureAwait(false);
			units = readback.Units;
			var mappedModel = SourceRigRecognition.ApplySelection(character.Model, recognition);
			var legMeasurement = RegressionLegs.Measure(character with { Model = mappedModel }, readback.Surfaces, mod,
				archive is EmbeddedCharacterArchive);
			legs = legMeasurement.Legs;
			metrics.Add(ReadKneeSurfaceCoverage(mod, sourceFiles[0]));
			weights = RegressionMetrics.Weights(readback.Vertices);
			physics = RegressionMetrics.Physics(readback.Springs, readback.Bones,
				character.HasAuthoredPhysics || character.Model.Bones.Any(bone => bone.Jiggle is not null));
			metrics.AddRange(RegressionMetrics.MeshMetrics(legs, weights, physics));
			var textureResult = await RegressionTextures.MeasureAsync(sample, archive, character, mod, readback,
				texconv, token).ConfigureAwait(false);
			alpha = textureResult.Alpha;
			metrics.Add(textureResult.Transparency);
			metrics.Add(textureResult.Textures);
			details.AddRange(textureResult.Diagnostics);
			stage = "动作";
			RegressionMotion? actions = null;
			try
			{
				actions = await motion.Value.ConfigureAwait(false);
				metrics.AddRange(actions.Measure(readback.Surfaces, legMeasurement.Feet, token));
			}
			catch (Exception error) when (error is InvalidDataException or IOException)
			{
				details.Add($"潜兵动作读取或测量失败 · {error.Message}");
				metrics.AddRange(RegressionMotion.MetricNames.Select(name => new RegressionMetric(name, RegressionStatus.Unavailable, error.Message)));
			}
			if (blenderOutput is not null)
			{
				stage = "Blender";
				if (actions is null) throw new InvalidDataException("缺少游戏 avatar 动作，无法生成姿势回放。");
				var cutout = VpkConversionReport.TryRead(mod)?.Settings.Cutout;
				blenderFiles = await RegressionBlender.RunAsync(readback, actions, sample.Id, sampleRoot,
					blenderOutput, texconv, cutout, token).ConfigureAwait(false);
			}
			if (character.Model.VisibilityOptions.Count != 0)
				metrics.Add(await RegressionVisibility.MeasureAsync(character.Model, readback, node.Id.Value.ToString("N"),
					mod, new VpkHostContext(workspace.GameDataRoot, paths) { LowPollutionMode = true }, details, token));
			return Result(metrics.Any(metric => metric.Status == RegressionStatus.Fail) ? RegressionStatus.Fail : RegressionStatus.Pass, null, null);
		}
		catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException)
		{
			if (RegressionTextures.IsTextureFailure(error.Message))
				metrics.Add(new("贴图", RegressionStatus.Fail, "贴图错误", new() { ["failures"] = 1 }));
			return Result(RegressionStatus.Fail, stage, $"{error.GetType().Name} · {error.Message}");
		}

		RegressionSampleResult Result(RegressionStatus status, string? at, string? error) =>
			new(sample.Id, sample.Format, status, at, error, units, metrics, sourceBones, legs, weights, alpha, physics, [.. details.Distinct()], blenderFiles,
				MeasurementVersion: 2);
	}

	private static RegressionMetric ReadKneeSurfaceCoverage(string directory, string sourcePath)
	{
		using var report = JsonDocument.Parse(File.ReadAllText(VpkConversionReport.GetPath(directory)));
		foreach (var patch in report.RootElement.GetProperty("patches").EnumerateArray())
		{
			if (!string.Equals(patch.GetProperty("name").GetString(), Path.GetFileName(sourcePath), StringComparison.OrdinalIgnoreCase) ||
				!patch.TryGetProperty("legFit", out var field)) continue;
			var sides = field.Deserialize<NativeLegFitResult[]>(RegressionReport.Json) ?? [];
			var counts = sides.ToDictionary(s => s.Side, s => (double)s.KneeSurfacePoints);
			var summary = string.Join(" / ", sides.Select(s => s.KneeSurfacePoints == 0
				? $"{s.Side} 0 点（{s.Reason}）" : $"{s.Side} {s.KneeSurfacePoints} 点"));
			return new("可露凯膝面", counts.GetValueOrDefault("l") > 0 && counts.GetValueOrDefault("r") > 0 ?
				RegressionStatus.Pass : RegressionStatus.Fail, summary, counts);
		}
		return new("可露凯膝面", RegressionStatus.Unavailable, "转换包缺少左右膝面拟合记录");
	}

	private static void Progress(string message) => Console.Error.WriteLine("  " + message);

	private static async Task WriteAsync(string path, string text)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			await File.WriteAllTextAsync(temporary, text).ConfigureAwait(false);
			File.Move(temporary, path, overwrite: true);
		}
		finally
		{
			File.Delete(temporary);
		}
	}

	private static void DeleteScratch(string path)
	{
		SqliteConnection.ClearAllPools();
		foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
			if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
				File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
		Directory.Delete(path, recursive: true);
	}
}
