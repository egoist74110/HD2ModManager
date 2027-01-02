using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2SourceModel;
using HD2SourceMigration.IasConversion;

namespace HD2SourceMigration.IasPackaging;

public sealed class IasPackagingService
{
	private const string MainFileName = "IAS_MainMod.zip";
	private const string CompanionFileName = "IAS_Companion.hd2irpack.zip";
	private readonly IasDependencyLocator dependencyLocator;

	public IasPackagingService(IasDependencyLocator? dependencyLocator = null) =>
		this.dependencyLocator = dependencyLocator ?? new IasDirectoryDependencyLocator();

	public static async Task<IasPackagingTargets> GetVpkTargetsAsync(string sdkDirectory, string gameDataDirectory,
		CancellationToken ct = default)
	{
		var catalog = new IasPackagingDependencies("", sdkDirectory, null).BindingCatalog;
		var archives = (await new GameDataPackageResolver(gameDataDirectory).GetPackageNamesAsync(ct)
			.ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var targets = IasAssets.ReadBindingTargets(catalog).Values
			.Where(target => target.OwnedUnits.Count != 0 && archives.Contains(target.Archive))
			.OrderBy(target => target.Archive, StringComparer.Ordinal).ToArray();
		return new(targets.Where(target => target.Domain == "body").Select(target => target.Archive).ToArray(),
			targets.Where(target => target.Domain == "helmet").Select(target => target.Archive).ToArray());
	}

	public Task<IasPackagingResult> ConvertPatchModAsync(string patchDirectory, IasPackagingOptions options,
		IProgress<string>? progress = null, CancellationToken ct = default) =>
		ConvertAsync(patchDirectory, options, isVpk: false, progress, ct);

	public static Task<IReadOnlyList<string>> ReadPatchTargetArchivesAsync(IEnumerable<string> patchFiles, string sdkDirectory,
		CancellationToken token) =>
		PatchExtractor.ReadTargetArchivesAsync(patchFiles,
			new IasPackagingDependencies("", sdkDirectory, null).BindingCatalog, token);

	/// <summary>求生 VPK 入口；等同 <see cref="ConvertSourceAsync"/>，保留给既有调用方。</summary>
	public Task<IasPackagingResult> ConvertL4d2VpkAsync(string vpkPath, IasPackagingOptions options,
		IProgress<string>? progress = null, CancellationToken ct = default) =>
		ConvertSourceAsync(vpkPath, options, progress, ct);

	/// <summary>
	/// 源角色入口：支持散装 GMod 插件目录及 <see cref="SourceAssetArchive.IsSupportedPath"/> 认可的文件格式。
	/// </summary>
	public Task<IasPackagingResult> ConvertSourceAsync(string sourcePath, IasPackagingOptions options,
		IProgress<string>? progress = null, CancellationToken ct = default) =>
		ConvertAsync(sourcePath, options, isVpk: true, progress, ct);

	internal static string SourceProgressMessage(string input)
	{
		var format = Directory.Exists(input) ? "GMod 散装" : SourceAssetArchive.DescribeSourceFormat(input);
		var model = format == "源模型" ? format : $"{format} 模型";
		return $"正在提取{model}、重定向骨架并转换材质。";
	}

	internal const string SourceInputRequirement =
		"输入必须是散装 GMod 插件目录或受支持角色源文件（.vpk、.gma、.blend、.glb、.fbx、.vrm、.unitypackage、PMX / VRChat .zip）。";

	private async Task<IasPackagingResult> ConvertAsync(string input, IasPackagingOptions options, bool isVpk,
		IProgress<string>? progress, CancellationToken ct)
	{
		var warnings = new List<string>();
		IasPackagingWorkspace? workspace = null;
		string? output = null;
		string? name = null;
		Guid? id = null;
		IReadOnlyList<string> errors = [];
		IasAutoPhysicsResult? autoPhysics = null;
		JsonElement? previewCapacity = null;
		string? missingSlotArchive = null;
		var availableChoices = new Dictionary<int, string>();
		IReadOnlyDictionary<int, string>? adjustableChoices = null;
		var timing = new PackagingTiming(options?.RecordTiming);
		using var total = timing.Start("IAS 打包总计");
		try
		{
			ct.ThrowIfCancellationRequested();
			ArgumentNullException.ThrowIfNull(options);
			input = NormalizePath(input, "输入路径");
			var isDirectory = Directory.Exists(input);
			if (isVpk ? !(isDirectory ? SourceAssetArchive.GetGmodPlayerModels(input).Count != 0
				: File.Exists(input) && SourceAssetArchive.IsSupportedPath(input)) : !isDirectory)
				throw new ArgumentException(isVpk ? SourceInputRequirement : "输入必须是存在的 patch 目录。");
			// 自包含来源（GLB / FBX / VRM / Unity 包 / PMX zip / VRChat zip）自带材质；求生 VPK 与 GMod 才需要材质 VPK / L4D2 目录。
			var embedded = isVpk && SourceAssetArchive.IsEmbeddedCharacterPath(input);
			if ((options.UseSpareEyeSlot || options.UseSpareWingSlot) &&
				(!isVpk || !Path.GetExtension(input).Equals(".vpk", StringComparison.OrdinalIgnoreCase)))
				throw new ArgumentException("独立眼饰和光翼实验仅支持 VPK。");
			if (options.PmxAccessories.Count > 0 && (!embedded || options.AutoIasPhysics))
				throw new ArgumentException("PMX 配件需要同包的 PMX 角色，不能与自动补 IAS 物理同时使用。");
			if (options.PhysicsRegions.Count > 0 && (!embedded || !options.WithIasPhys || options.PmxPhysicsTrial != IasPmxPhysicsTrial.Automatic))
				throw new ArgumentException("按选区生成物理需要 PMX 来源并启用 IAS 物理。");
			if (embedded && (options.L4d2Directory is not null || options.MaterialVpkPaths.Count != 0))
				warnings.Add($"「{Path.GetFileName(input)}」是自包含的角色来源，已忽略 Left 4 Dead 2 目录与材质 VPK 参数。");
			var gameData = NormalizePath(options.GameDataDirectory, "游戏 data 目录");
			if (!Directory.Exists(gameData))
				throw new DirectoryNotFoundException($"找不到游戏 data 目录：{gameData}");
			name = options.Name ?? (isVpk ? SourceDisplayName(input) : Path.GetFileName(input));
			if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
				throw new ArgumentException("模型名称不能为空或包含控制字符。");
			if (!Enum.IsDefined(options.RigGender))
				throw new ArgumentException("骨架性别必须是 Female 或 Male。");
			if (options.AutoIasPhysics && !options.WithIasPhys)
				throw new ArgumentException("自动补 IAS 物理需要启用 IAS 物理配套。");
			if (!Enum.IsDefined(options.PmxPhysicsTrial))
				throw new ArgumentException("PMX 物理模式无效。");
			if (options.PmxPhysicsTrial is IasPmxPhysicsTrial.Contacts or IasPmxPhysicsTrial.Strips
				&& (!embedded || !options.WithIasPhys))
				throw new ArgumentException("PMX 碰撞试验仅用于启用 IAS 物理的 PMX 来源。");
			if (options.ModelId == Guid.Empty)
				throw new ArgumentException("复用的模型 UUID 不能是全零。");

			var destination = NormalizePath(options.OutputDirectory, "输出目录");
			if (Path.Exists(destination))
				throw new IOException($"输出路径已存在：{destination}");
			var l4d2Directory = isVpk && !embedded && options.L4d2Directory is not null
				? NormalizePath(options.L4d2Directory, "Left 4 Dead 2 目录") : null;
			var materialVpks = isVpk && !embedded ? options.MaterialVpkPaths
				.Select(path => NormalizePath(path, "材质 VPK 路径")).ToArray() : [];
			foreach (var path in materialVpks)
			{
				if (!File.Exists(path) || !Path.GetExtension(path).Equals(".vpk", StringComparison.OrdinalIgnoreCase))
					throw new ArgumentException($"材质来源必须是存在的 .vpk 文件：{path}");
			}
			if (l4d2Directory is not null && !File.Exists(Path.Combine(l4d2Directory, "pak01_dir.vpk")))
				throw new FileNotFoundException($"在指定的 Left 4 Dead 2 目录中找不到 pak01_dir.vpk：{l4d2Directory}");

			var resolution = dependencyLocator.Locate(options, isVpk);
			if (resolution.Dependencies is not { } tools || resolution.Errors.Count > 0)
				return new(null, null, null, name, warnings.ToArray(), resolution.Errors);

			foreach (var directory in new[] { gameData, tools.GeneratorDirectory, tools.AqSdkDirectory,
				isDirectory ? input : null, l4d2Directory, options.GeneratorDirectory })
			{
				if (!string.IsNullOrWhiteSpace(directory) && IsWithin(directory, destination))
					throw new ArgumentException($"输出目录必须位于输入或依赖目录之外：{directory}");
			}

			// 随程序分发在 data\resources\ias：应用内更新只认 bin、third_party、hd2mod-docs、data\resources，别的目录整包会被拒。
			var scripts = Path.Combine(AppContext.BaseDirectory, "data", "resources", "ias");
			var script = Path.Combine(scripts, "ias_package.py");
			var bundledBoneHash = Path.Combine(scripts, "bonehash.txt");
			var boneHash = options.BoneHashPath is not null ? NormalizePath(options.BoneHashPath, "骨名哈希表")
				: File.Exists(bundledBoneHash) ? bundledBoneHash
				: Path.Combine(AppContext.BaseDirectory, "data", "resources", "bonehash.txt");
			if (!File.Exists(script) || !File.Exists(Path.Combine(scripts, "package_model.py")) ||
				!File.Exists(Path.Combine(scripts, "ias_unit_identity.py")))
				throw new FileNotFoundException($"找不到随程序分发的 IAS 打包脚本：{scripts}");
			if (!File.Exists(boneHash))
				throw new FileNotFoundException($"找不到 IAS 转换所需的 bonehash.txt：{boneHash}");

			ct.ThrowIfCancellationRequested();
			// 同卷暂存，整目录发布。并发创建同名目标时，Directory.Move 会保留已有目录。
			var parent = Path.GetDirectoryName(destination)
				?? throw new ArgumentException("输出目录必须有父目录。");
			workspace = new IasPackagingWorkspace(parent, warnings);
			var staging = workspace.Staging;
			progress?.Report("正在准备 IAS 打包工具。");
			var generator = tools.WorkerArchive is { } worker
				? timing.Measure("解压 IAS Worker", () => workspace.ExtractWorkerOnce(worker))
				: tools.GeneratorDirectory;
			ProcessStartInfo Start(string exe, string directory) =>
				CreateStart(tools, generator, exe, script, directory, options.WithIasPhys);
			var bundled = tools.WorkerArchive is null ? tools.PythonPath : Path.Combine(generator, "runtime", "python.exe");
			var environment = tools.WorkerArchive is null ? null : timing.Measure("核对打包工具", () =>
				EnvironmentKey(tools.WorkerArchive, tools.AqSdkDirectory, scripts, options.WithIasPhys));
			var reuse = environment != null && environment == Volatile.Read(ref verifiedEnvironment) && File.Exists(bundled);
			var python = reuse ? bundled : await timing.MeasureAsync("预检 IAS 打包环境", () =>
				SelectPackagingPythonAsync(PackagingCandidates(bundled), exe => Start(exe, staging), ct)).ConfigureAwait(false);
			if (reuse) timing.Record("复用 IAS 内置环境预检", TimeSpan.Zero);
			if (python == bundled && environment != null) Volatile.Write(ref verifiedEnvironment, environment);
			var raw = Path.Combine(staging, "raw");
			var packaged = Path.Combine(staging, "output");
			Func<string, IasBudgetPass, Task<IReadOnlyList<string>>> extractSource;
			int sourceWarningStart = warnings.Count;
			if (isVpk)
			{
				var targets = await timing.MeasureAsync("核对 IAS 底子",
					() => GetVpkTargetsAsync(tools.AqSdkDirectory, gameData, ct)).ConfigureAwait(false);
				progress?.Report(SourceProgressMessage(input));
				var extraction = new Dictionary<string, string>
				{
					["--vpk"] = input,
					["--game-data"] = gameData,
					["--bone-hash"] = boneHash,
					["--part-catalog"] = tools.PartCatalog,
					["--binding-catalog"] = tools.BindingCatalog,
					["--avatar-source"] = Path.Combine(tools.AqSdkDirectory, "hd2_system", "avatar_source.json"),
					["--body-archive"] = RequireTarget(options.BodyArchive, targets.BodyArchives, "body", "护甲"),
					["--helmet-archive"] = RequireTarget(options.HelmetArchive, targets.HelmetArchives, "helmet", "头盔"),
					["--texconv"] = tools.TexconvPath ?? throw new InvalidOperationException("依赖定位结果缺少 texconv.exe。"),
				};
				if (options.UseSpareEyeSlot)
					extraction.Add("--ias-eye-slot", "true");
				if (options.UseSpareWingSlot)
					extraction.Add("--ias-wing-slot", "true");
				if (l4d2Directory is not null)
					extraction.Add("--l4d2-root", l4d2Directory);
				if (options.ModelStem is not null)
					extraction.Add("--model-stem", options.ModelStem);
				if (options.TwoSidedMaterials is not null)
					extraction.Add("--two-sided-materials", options.TwoSidedMaterials);
				if (options.MeshSwitchesPath is not null)
					extraction.Add("--mesh-switches", options.MeshSwitchesPath);
				if (options.JiggleChainsPath is not null)
					extraction.Add("--jiggle-chains", options.JiggleChainsPath);
				var pmxPhysics = options.PmxPhysicsTrial;
				extractSource = (target, budgetPass) =>
				{
					var attempt = new Dictionary<string, string>(extraction) { ["--out"] = target };
					return VpkExtractor.RunAsync(attempt, materialVpks, options.WithIasPhys, options.TextureEncodingDevice,
						timing, ct, pmxPhysics, budgetPass, options.PmxAccessories,
						options.IncludedVisibilityChoices, availableChoices, options.AutoFitEquipment, options.PhysicsRegions,
						options.PartMenu, progress);
				};
			}
			else
			{
				progress?.Report("正在提取护甲与头盔资源。");
				extractSource = async (target, budgetPass) =>
				{
					using var extractTiming = timing.Start("提取普通 Mod 补丁");
					var diagnostics = new List<string>();
					await PatchExtractor.ExtractAsync(input, gameData, boneHash, tools.PartCatalog, tools.BindingCatalog,
						target, SearchOption.TopDirectoryOnly, ct, diagnostics, tools.AqSdkDirectory,
						budgetPass == IasBudgetPass.Runtime, options.PatchLooksPerSlot).ConfigureAwait(false);
					return diagnostics;
				};
			}

			id = options.ModelId ?? Guid.NewGuid();
			var pass = IasBudgetPass.Original;
			var attemptDirectory = staging;
			while (true)
			{
				try
				{
					warnings.AddRange(await extractSource(raw, pass).ConfigureAwait(false));
					if (options.AutoIasPhysics)
						autoPhysics = await timing.MeasureAsync("自动补 IAS 物理",
							() => IasAutoPhysics.ApplyAsync(input, raw, boneHash, isVpk, ct)).ConfigureAwait(false);
					progress?.Report("正在生成 IAS 主包与配套包。");
					Task<IReadOnlyList<string>> Pack() => PackageAsync(Start(python, attemptDirectory), raw,
						packaged, id.Value, name, options, timing, ReadCapacity, ct);
					try
					{
						warnings.AddRange(await timing.MeasureAsync("Python 打包", Pack).ConfigureAwait(false));
					}
					catch (Exception error) when (reuse && error is PackagingEnvironmentException or Win32Exception)
					{
						// The script rejected the environment before writing any package. Reuse the raw export.
						reuse = false;
						Volatile.Write(ref verifiedEnvironment, null);
						progress?.Report("内置环境已变化，正在重新检查 Python 依赖。");
						python = await SelectPackagingPythonAsync(PackagingCandidates(bundled),
							exe => Start(exe, attemptDirectory), ct).ConfigureAwait(false);
						warnings.AddRange(await timing.MeasureAsync("Python 重新打包", Pack).ConfigureAwait(false));
					}
					break;
				}
				catch (IasUnitRigBudgetException error) when (pass != IasBudgetPass.Conservative &&
					(isVpk || pass == IasBudgetPass.Original && error.RuntimeOverflow))
				{
					pass = pass == IasBudgetPass.Original && error.RuntimeOverflow
						? IasBudgetPass.Runtime : IasBudgetPass.Conservative;
					progress?.Report(pass == IasBudgetPass.Runtime ? "正在按各部位的运行时骨骼需求重新打包。" : "正在按保守骨骼预算重新打包。");
					attemptDirectory = workspace.Attempt(pass);
					raw = Path.Combine(attemptDirectory, "raw");
					packaged = Path.Combine(attemptDirectory, "output");
					warnings.RemoveRange(sourceWarningStart, warnings.Count - sourceWarningStart);
					availableChoices.Clear();
					previewCapacity = null;
				}
			}
			if (!File.Exists(Path.Combine(packaged, MainFileName)) || !File.Exists(Path.Combine(packaged, CompanionFileName)))
				throw new InvalidDataException("IAS 打包未生成完整的两份 ZIP。");
			ct.ThrowIfCancellationRequested();
			Directory.Move(packaged, destination);
			output = destination;
		}
		catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
			or InvalidOperationException or JsonException or KeyNotFoundException or FormatException
			or OverflowException or Win32Exception or NotSupportedException)
		{
			missingSlotArchive = (error as VpkExtractor.MissingSlotException)?.Archive;
			Volatile.Write(ref verifiedEnvironment, null);
			errors = [error.Message];
		}
		finally
		{
			workspace?.Dispose();
		}

		return new(output is null ? null : Path.Combine(output, MainFileName),
			output is null ? null : Path.Combine(output, CompanionFileName),
			output is null ? null : id, name, warnings.ToArray(), errors)
		{
			AutoPhysics = autoPhysics,
			PreviewCapacity = previewCapacity,
			MissingSlotArchive = missingSlotArchive,
			AdjustableVisibilityChoices = adjustableChoices,
		};

		void ReadCapacity(JsonElement report)
		{
			previewCapacity = report;
			foreach (var domain in report.GetProperty("domains").EnumerateArray())
			{
				if (domain.GetProperty("status").GetString() != "exceeded") continue;
				if (availableChoices.Count > 0 && domain.GetProperty("adjustable").GetBoolean())
					adjustableChoices = availableChoices;
				throw new InvalidDataException(domain.GetProperty("error").GetString());
			}
		}
	}

	private sealed class PackagingEnvironmentException(string message) : InvalidOperationException(message);
	private static string? verifiedEnvironment;

	// Only remember the bundled interpreter. The actual pack always runs check_sdk again.
	internal static string EnvironmentKey(string worker, string sdk, string scripts, bool physics)
	{
		using var stream = File.OpenRead(worker);
		var key = new StringBuilder(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)));
		key.Append('|').Append(physics);
		foreach (var folder in new[] { Path.Combine(sdk, "hd2_system"), scripts })
		{
			key.Append('|').Append(folder);
			if (!Directory.Exists(folder)) continue;
			foreach (var file in Directory.EnumerateFiles(folder, "*.py").Order(StringComparer.Ordinal))
			{
				using var input = File.OpenRead(file);
				key.Append('|').Append(file).Append(':').Append(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)));
			}
		}
		return key.ToString();
	}

	private static IEnumerable<string> PackagingCandidates(string bundled)
	{
		yield return bundled;
		yield return IasPreviewPython.PrivateExe;
		foreach (var path in IasPreviewPython.SystemCandidates()) yield return path;
	}

	internal static async Task<string> SelectPackagingPythonAsync(IEnumerable<string> candidates,
		Func<string, ProcessStartInfo> create, CancellationToken ct)
	{
		var failures = new List<string>();
		foreach (var path in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
		{
			ct.ThrowIfCancellationRequested();
			if (!File.Exists(path) || IasPreviewPython.IsStoreAlias(path)) continue;
			var start = create(path);
			start.ArgumentList.Add("--check-interface");
			using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
			limit.CancelAfter(TimeSpan.FromSeconds(30));
			try
			{
				var (code, logs) = await RunPythonAsync(start, limit.Token).ConfigureAwait(false);
				if (code == 0 && logs[0].Split('\n', StringSplitOptions.TrimEntries).Contains("IAS_PACKAGING_OK")) return path;
				failures.Add($"{path}：{string.Join(Environment.NewLine, logs).Trim()}");
			}
			catch (OperationCanceledException) when (!ct.IsCancellationRequested) { failures.Add($"{path}：检查超时"); }
			catch (Win32Exception error) { failures.Add($"{path}：{error.Message}"); }
		}
		throw new InvalidOperationException("IAS 打包环境检查失败。请检查 IAS 组件，缺少 Python 依赖时可在「环境管理」修复内置环境。"
			+ Environment.NewLine + (failures.Count == 0 ? "未找到 Python。" : string.Join(Environment.NewLine, failures)));
	}

	private static ProcessStartInfo CreateStart(IasPackagingDependencies tools, string generator, string python,
		string script, string staging, bool physics)
	{
		var start = new ProcessStartInfo(python)
		{
			WorkingDirectory = staging,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
		};
		start.Environment["TEMP"] = staging;
		start.Environment["TMP"] = staging;
		if (tools.WorkerArchive is not null)
			start.Environment["HD2_ADDONS"] = Path.Combine(generator, "addons");
		foreach (var argument in new[]
		{
			"-I", "-B", "-X", "utf8", script,
			"--generator", generator, "--aqsdk", tools.AqSdkDirectory,
			"--generator-version", tools.GeneratorVersion,
		})
			start.ArgumentList.Add(argument);
		if (tools.WorkerArchive is not null)
			start.ArgumentList.Add("--worker");
		if (physics)
			start.ArgumentList.Add("--with-physics");
		return start;
	}

	private static async Task<(int Code, string[] Logs)> RunPythonAsync(ProcessStartInfo start, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动模型打包环境，请检查 IAS 页的「环境管理」。");
		var stdout = process.StandardOutput.ReadToEndAsync();
		var stderr = process.StandardError.ReadToEndAsync();
		try
		{
			await process.WaitForExitAsync(ct).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			try { process.Kill(entireProcessTree: true); }
			catch (InvalidOperationException) when (process.HasExited) { }
			await process.WaitForExitAsync().ConfigureAwait(false);
			await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
			throw;
		}
		return (process.ExitCode, await Task.WhenAll(stdout, stderr).ConfigureAwait(false));
	}

	private static async Task<IReadOnlyList<string>> PackageAsync(ProcessStartInfo start,
		string raw, string output, Guid id, string name, IasPackagingOptions options,
		PackagingTiming timing, Action<JsonElement> readCapacity, CancellationToken ct)
	{
		var staging = start.WorkingDirectory;
		var warningsPath = Path.Combine(staging, "warnings.json");
		foreach (var argument in new[] { "--raw", raw, "--out", output, $"--name={name}", "--id", id.ToString("D"),
			"--rig-gender", options.RigGender.ToString().ToUpperInvariant(), "--warnings", warningsPath })
			start.ArgumentList.Add(argument);
		if (options.FullPhysics)
			start.ArgumentList.Add("--full-physics");
		var (code, logs) = await RunPythonAsync(start, ct).ConfigureAwait(false);
		var report = Path.Combine(staging, "preview-capacity.json");
		if (File.Exists(report))
			readCapacity(JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(report, ct).ConfigureAwait(false)));
		foreach (var line in logs[0].Split('\n'))
		{
			var fields = line.Split('\t');
			if (fields.Length == 3 && fields[0] == "IAS_TIMING" &&
				long.TryParse(fields[2].Trim(), out var milliseconds) && milliseconds >= 0)
				timing.Record(fields[1], TimeSpan.FromMilliseconds(milliseconds));
		}
		if (code != 0)
		{
			var message = $"IAS 打包失败（退出码 {code}，{start.FileName}）。{Environment.NewLine}{string.Join(Environment.NewLine, logs).Trim()}";
			if (code == 2) throw new PackagingEnvironmentException(message);
			if (logs[1].Contains("UnitRigProfileError: Unit Rig Profile 骨骼超过运行时上限 256", StringComparison.Ordinal)
				|| logs[1].Contains("SharedPhysicsError: 共享规范骨架超过本轮 256 骨上限", StringComparison.Ordinal))
				throw new IasUnitRigBudgetException(message, runtimeOverflow: true);
			throw new InvalidOperationException(message);
		}
		return JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(warningsPath, ct).ConfigureAwait(false))
			?? throw new InvalidDataException("IAS 打包警告文件格式无效。");
	}

	// 默认模型名：文件名去扩展名；"xxx.pmx.zip" 同时去掉 ".pmx"。
	private static string SourceDisplayName(string input)
	{
		var stem = Path.GetFileNameWithoutExtension(input);
		return input.EndsWith(".pmx.zip", StringComparison.OrdinalIgnoreCase) && stem.EndsWith(".pmx", StringComparison.OrdinalIgnoreCase)
			? stem[..^4] : stem;
	}

	private static string NormalizePath(string path, string label) =>
		string.IsNullOrWhiteSpace(path) ? throw new ArgumentException($"{label}不能为空。")
			: Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

	private static string RequireTarget(string? selected, IReadOnlyList<string> candidates, string domain, string label)
	{
		if (selected is null && candidates.Count == 1) return candidates[0];
		if (selected is null)
			throw new ArgumentException($"请选择 IAS 底子{label}（--{domain}-archive）。兼容归档：{string.Join("、", candidates)}");
		return candidates.FirstOrDefault(candidate => candidate.Equals(selected.Trim(), StringComparison.OrdinalIgnoreCase))
			?? throw new ArgumentException($"IAS 底子{label}归档 {selected} 不在绑定目录与当前游戏数据的交集中。");
	}

	private static bool IsWithin(string directory, string destination)
	{
		var relative = Path.GetRelativePath(directory, destination);
		return !Path.IsPathRooted(relative) && relative != ".."
			&& !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
	}
}
