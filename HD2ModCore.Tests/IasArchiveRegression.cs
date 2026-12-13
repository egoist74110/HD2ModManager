#if WINDOWS
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2ModCore.Infrastructure.Sectional;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasPackaging;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public sealed class IasArchiveRegression(ITestOutputHelper output)
{
	private const string Variable = "HD2_IAS_ARCHIVE_CONFIG";
	private sealed class LocalFactAttribute : FactAttribute
	{
		public LocalFactAttribute()
		{
			if (Environment.GetEnvironmentVariable(Variable) is null)
				Skip = "设置 HD2_IAS_ARCHIVE_CONFIG 运行原包回归。";
		}
	}

	private sealed record Sample(string Path, string Sha256, string? ExpectedModel = null, string[]? RequiredLayers = null);
	private sealed record Config(string Output, string GameData, string Client, string Version, string Bootstrap,
		string Sdk, string Index, Sample Repi, Sample Springfield, string? BoneHashes = null, int TimeoutMinutes = 30,
		bool InjectFailure = false);
	private sealed record Scenario(string Name, string[][] Drops, bool Inject = false, IasVpkTargets? Targets = null);
	private sealed class SkippedInputException(string message) : Exception(message);
	private sealed class ReadyFactAttribute : FactAttribute
	{
		public ReadyFactAttribute()
		{
			if (Environment.GetEnvironmentVariable(Variable) is null || Environment.GetEnvironmentVariable("HD2_IAS_READY_FIXTURE") is null)
				Skip = "设置原包配置及 HD2_IAS_READY_FIXTURE 验证带独立材质的成品。";
		}
	}

	private sealed class OrdinaryFactAttribute : FactAttribute
	{
		public OrdinaryFactAttribute()
		{
			if (Environment.GetEnvironmentVariable(Variable) is null || Environment.GetEnvironmentVariable("HD2_IAS_ORDINARY_SOURCE") is null)
				Skip = "设置原包配置及 HD2_IAS_ORDINARY_SOURCE 验证混合外观。";
		}
	}

	[Fact]
	public async Task StaticChoicesUseOnePromptWithOneDefaultPerGroup()
	{
		IasStaticChoice[] groups = [new(2, "material", ["a", "b"]), new(6, "skin", ["c", "d"])];
		Assert.Equal(new[] { 0, 0 }, await IasModuleService.SelectStaticChoicesAsync("fixture", groups, null, default));
		int prompts = 0;
		var result = await IasModuleService.SelectStaticChoicesAsync("fixture", groups, (prompt, _) =>
		{
			prompts++;
			var vm = new HD2ModManager.ViewModels.IasOptionPromptViewModel(prompt, 1, 1);
			Assert.True(vm.CanConfirm);
			Assert.Equal(new[] { "2.0", "6.0" }, vm.SelectedKeys);
			Assert.All(vm.Groups, group => Assert.True(group.IsExclusive));
			return Task.FromResult<string[]?>(["6.0", "2.1"]);
		}, default);
		Assert.Equal(1, prompts);
		Assert.Equal(new[] { 1, 0 }, result);
		await Assert.ThrowsAsync<InvalidDataException>(() => IasModuleService.SelectStaticChoicesAsync("fixture",
			groups, (_, _) => Task.FromResult<string[]?>(["2.0", "2.1"]), default));
		await Assert.ThrowsAsync<OperationCanceledException>(() => IasModuleService.SelectStaticChoicesAsync("fixture",
			groups, (_, _) => Task.FromResult<string[]?>(null), default));
	}

	private sealed class SplitRigFactAttribute : FactAttribute
	{
		public SplitRigFactAttribute()
		{
			if (Environment.GetEnvironmentVariable(Variable) is null || Environment.GetEnvironmentVariable("HD2_IAS_SPLIT_SOURCE") is null)
				Skip = "设置原包配置及 HD2_IAS_SPLIT_SOURCE 验证独立骨架分包。";
		}
	}

	[SplitRigFact]
	public async Task SplitRigImportsFromOriginalArchive()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), JsonSerializerOptions.Web)!;
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		var source = Environment.GetEnvironmentVariable("HD2_IAS_SPLIT_SOURCE")!;
		var root = Directory.CreateDirectory(Path.Combine(config.Output, "split-" + Guid.NewGuid().ToString("N"))).FullName;
		output.WriteLine(root);
		var work = Directory.CreateTempSubdirectory("ias-split-");
		try
		{
			var storage = new StoragePaths(Path.Combine(work.FullName, "manager"));
			var profile = new Profile(ProfileId.New(), "split", DateTimeOffset.UtcNow, null, []);
			await new JsonModLibraryStore(storage, allowLegacyMigration: false).SaveAsync(
				new(1, DateTimeOffset.UtcNow, new Dictionary<ModNodeId, ModNode>(), [profile], profile.Id));
			var game = Path.Combine(work.FullName, "game");
			Directory.CreateDirectory(Path.Combine(game, "data"));
			using var http = new HttpClient();
			var real = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), Path.Combine(work.FullName, "worker")) { Diagnostics = output.WriteLine };
			var worker = new SplitRigWorker(real, Directory.GetParent(config.GameData)!.FullName, root, output.WriteLine);
			var service = new IasDeploymentService(storage, game, http, worker, () => false);
			await service.DeployOfficialBootstrapAsync(config.Bootstrap, (_, _, _) => Task.FromResult(false), default);
			var module = new IasModuleService(() => storage, () => game, http, getOfficialDirectory: () => config.Client)
			{
				Probe = new(config.GameData, config.Sdk, _ => { }, (_, _, _, _) => { }, _ => { })
			};
			var result = await module.AddInOfficialModeAsync(service, storage, [source], new Progress(output.WriteLine), default, null);
			Assert.True(result.Success, result.Message);
			output.WriteLine(string.Join(", ", result.Warnings));
			Assert.True(File.Exists(Path.Combine(root, "official.zip")));
			var snapshot = await service.LoadModsAsync(default);
			Assert.True(Assert.Single(service.ReadOfficialRoles(snapshot, default)).Enabled);
		}
		finally { Cleanup(work); }
	}

	private sealed class SplitRigWorker(IIasWorker worker, string game, string root, Action<string> log) : IIasWorker
	{
		public async Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken token)
		{
			if (request.Command != "convert-official-role") return await worker.RunAsync(request, token);
			Assert.NotNull(request.NativeRole!.Companion);
			File.Copy(request.NativeRole.Companion, Path.Combine(root, "companion.zip"));
			File.Copy(request.NativeRole.Model, Path.Combine(root, "model.zip"));
			var result = await IasDifferential.CompareAsync(worker, request with { GameRoot = game }, root, root, log, token, checkLegParents: true);
			Assert.True(result.Success, result.Error);
			File.Copy(request.Export, Path.Combine(root, "official.zip"));
			return result;
		}
	}

	[OrdinaryFact]
	public async Task NativeOrdinaryVariants()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), JsonSerializerOptions.Web)!;
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		var source = Environment.GetEnvironmentVariable("HD2_IAS_ORDINARY_SOURCE")!;
		var root = Directory.CreateDirectory(Path.Combine(config.Output, "ordinary-" + Guid.NewGuid().ToString("N"))).FullName;
		output.WriteLine(root);
		var work = Directory.CreateTempSubdirectory("ias-ordinary-");
		try
		{
			var storage = new StoragePaths(Path.Combine(work.FullName, "manager"));
			var profile = new Profile(ProfileId.New(), "ordinary", DateTimeOffset.UtcNow, null, []);
			await new JsonModLibraryStore(storage, allowLegacyMigration: false).SaveAsync(
				new(1, DateTimeOffset.UtcNow, new Dictionary<ModNodeId, ModNode>(), [profile], profile.Id));
			var game = Path.Combine(work.FullName, "game");
			Directory.CreateDirectory(Path.Combine(game, "data"));
			using var http = new HttpClient();
			var real = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), Path.Combine(work.FullName, "worker")) { Diagnostics = output.WriteLine };
			var worker = new OrdinaryWorker(real, Directory.GetParent(config.GameData)!.FullName, root);
			var service = new IasDeploymentService(storage, game, http, worker, () => false);
			await service.DeployOfficialBootstrapAsync(config.Bootstrap, (_, _, _) => Task.FromResult(false), default);
			int prompts = 0;
			var module = new IasModuleService(() => storage, () => game, http, getOfficialDirectory: () => config.Client)
			{
				Probe = new(config.GameData, config.Sdk, _ => { }, (_, _, _, _) => { }, _ => { }),
				OptionChooser = (prompt, _) =>
				{
					prompts++;
					output.WriteLine(string.Join(", ", prompt.Options.Select(o => o.GroupTitle).Distinct()));
					Assert.Equal(prompt.Options.Select(o => o.ParentKey).Distinct().Count(), prompt.Preselected.Count);
					return Task.FromResult<string[]?>(prompt.Preselected.ToArray());
				}
			};
			var result = await module.AddInOfficialModeAsync(service, storage, [source], new Progress(output.WriteLine), default, null);
			Assert.True(result.Success, result.Message);
			Assert.InRange(prompts, 0, 1);
			Assert.True(File.Exists(Path.Combine(root, "official.zip")));
			var snapshot = await service.LoadModsAsync(default);
			Assert.True(Assert.Single(service.ReadOfficialRoles(snapshot, default)).Enabled);
			var script = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../tools/ias_verify_ordinary.py"));
			var info = new ProcessStartInfo("python")
			{
				WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true,
				ArgumentList = { "-B", "-X", "utf8", script, "baseline.zip", "official.zip", "--groups", "groups.json" }
			};
			using var verifier = Process.Start(info)!;
			var report = await verifier.StandardOutput.ReadToEndAsync();
			await verifier.WaitForExitAsync();
			Assert.Equal(0, verifier.ExitCode);
			File.WriteAllText(Path.Combine(root, "comparison.json"), report);
			output.WriteLine(report);
		}
		finally { Cleanup(work); }
	}

	private sealed class OrdinaryWorker(IIasWorker worker, string game, string root) : IIasWorker
	{
		public async Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken token)
		{
			if (request.Command != "convert-official-role") return await worker.RunAsync(request, token);
			Assert.Null(request.NativeRole!.Companion);
			Assert.NotNull(request.NativeRole.OrdinaryVariants);
			File.Copy(request.NativeRole.OrdinaryVariants, Path.Combine(root, "groups.json"));
			var baseline = await worker.RunAsync(request with
			{
				GameRoot = game, DisableLegacyRoleAdaptation = true, NativeRole = new(request.NativeRole.Model, null),
				Export = Path.Combine(root, "baseline.zip"), Backup = Path.Combine(root, "baseline")
			}, token);
			Assert.True(baseline.Success, baseline.Error);
			var result = await worker.RunAsync(request with { GameRoot = game }, token);
			Assert.True(result.Success, result.Error);
			Assert.True(string.IsNullOrEmpty(result.Value), result.Value);
			File.Copy(request.Export, Path.Combine(root, "official.zip"));
			return result;
		}
	}

	[ReadyFact]
	public async Task ReadyWithMaterialsImportsWithoutConversion()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), JsonSerializerOptions.Web)!;
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		var path = Environment.GetEnvironmentVariable("HD2_IAS_READY_FIXTURE")!;
		var work = Directory.CreateTempSubdirectory("ias-ready-");
		try
		{
			var storage = new StoragePaths(Path.Combine(work.FullName, "manager"));
			var profile = new Profile(ProfileId.New(), "ready", DateTimeOffset.UtcNow, null, []);
			await new JsonModLibraryStore(storage, allowLegacyMigration: false).SaveAsync(
				new(1, DateTimeOffset.UtcNow, new Dictionary<ModNodeId, ModNode>(), [profile], profile.Id));
			var game = Path.Combine(work.FullName, "game");
			var data = Directory.CreateDirectory(Path.Combine(game, "data")).FullName;
			using var http = new HttpClient();
			var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), Path.Combine(work.FullName, "worker"));
			var service = new IasDeploymentService(storage, game, http, worker, () => false);
			await service.DeployOfficialBootstrapAsync(config.Bootstrap, (_, _, _) => Task.FromResult(false), default);
			var module = new IasModuleService(() => storage, () => game, http, getOfficialDirectory: () => config.Client);
			var result = await module.AddInOfficialModeAsync(service, storage, [path], new Progress(output.WriteLine), default, null);
			Assert.True(result.Success, result.Message);
			var snapshot = await service.LoadModsAsync(default);
			var role = Assert.Single(service.ReadOfficialRoles(snapshot, default));
			Assert.True(role.Converted && role.Enabled);
			Assert.Equal(role.Mod.Id.Value, role.SourceId);
			Assert.Equal("IAS 2.0 成品", service.ReadRoleOrigin(role.SourceId));
			using var archive = ZipFile.OpenRead(path);
			foreach (var entry in archive.Entries.Where(e => e.Name.Contains(".patch_") && e.Length > 0))
			{
				using var source = entry.Open();
				var hash = Convert.ToHexString(SHA256.HashData(source));
				var matches = Directory.GetFiles(data, entry.Name.Split('.')[0] + ".patch_*")
					.Where(file => new FileInfo(file).Length == entry.Length && Hash(file) == hash).ToArray();
				output.WriteLine($"{entry.FullName} -> {string.Join(", ", matches)}");
				Assert.NotEmpty(matches);
			}
		}
		finally { Cleanup(work); }
	}
	private static readonly Scenario[] Cases =
	[
		new("forward", [["repi"], ["springfield"]]),
		new("reverse", [["springfield"], ["repi"]]),
		new("repi", [["repi"]]),
		new("springfield", [["springfield"]]),
		new("batch", [["repi", "springfield"]]),
		new("rollback", [["repi"], ["springfield"]], true)
	];

	private static string Hash(string file)
	{
		using var stream = File.OpenRead(file);
		return Convert.ToHexString(SHA256.HashData(stream));
	}

	internal static object Provenance()
	{
		var assemblies = new[] { typeof(IasArchiveRegression), typeof(IasModuleService), typeof(IasDeploymentService),
			typeof(IasPackagingService) }.Select(t => t.Assembly).Select(a => new
		{
			Name = a.GetName().Name,
			Version = a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
			Sha256 = Hash(a.Location)
		}).ToArray();
		string? Git(params string[] args)
		{
			var info = new ProcessStartInfo("git") { WorkingDirectory = AppContext.BaseDirectory,
				UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
			info.ArgumentList.Add("--no-optional-locks");
			foreach (var arg in args) info.ArgumentList.Add(arg);
			try
			{
				using var process = Process.Start(info)!;
				var value = process.StandardOutput.ReadToEnd();
				process.WaitForExit();
				return process.ExitCode == 0 ? value.TrimEnd() : null;
			}
			catch (System.ComponentModel.Win32Exception) { return null; }
		}
		var root = Git("rev-parse", "--show-toplevel");
		var changes = root == null ? null : Git("status", "--porcelain=v1", "--untracked-files=normal");
		return new { Worktree = root, Commit = root == null ? null : Git("rev-parse", "HEAD"),
			Dirty = changes == null ? (bool?)null : changes.Length > 0, Assemblies = assemblies };
	}

	internal sealed class Outcome
	{
		private bool _retried;
		private readonly System.Collections.Concurrent.ConcurrentQueue<string> _degradations = new();
		public string[] Degradations => _degradations.ToArray();
		public void Observe(string message)
		{
			if (message.Contains("合并权重后重试") || message.Contains("按骨骼预算由") ||
				message.Contains("重试保留差分=") || message.Contains("降级") || message.Contains("缺少 MaterialLut") ||
				message.Contains("未导出") || message.Contains("固定为首项") || message.Contains("未合并「") ||
				message.Contains("另一组使用首项") ||
				message.StartsWith("已跳过「", StringComparison.Ordinal) && !message.Contains("感染者版本"))
				_degradations.Enqueue(message);
			if (message.Contains("重新打包") || message.Contains("重试") || message.StartsWith("登记前复核 ", StringComparison.Ordinal))
				_retried = true;
		}

		public string Result(string status, bool expectedRejection) => status switch
		{
			"BLOCKED" => "阻塞",
			"SKIPPED" => "未运行",
			"PASS" when expectedRejection => "预期拒绝",
			"PASS" when !_degradations.IsEmpty => "带降级完成",
			"PASS" when _retried => "恢复后成功",
			"PASS" => "首次成功",
			_ => "意外失败"
		};
	}

	[LocalFact]
	public async Task ImportArchives()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!),
			new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
		var game = string.IsNullOrWhiteSpace(config.GameData) ? "" :
			Directory.GetParent(Path.TrimEndingDirectorySeparator(config.GameData))?.FullName ?? "";
		var root = Path.Combine(Path.GetFullPath(config.Output), $"ias-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}");
		foreach (var source in new[] { game, config.Client, config.Sdk }.Where(path => !string.IsNullOrWhiteSpace(path)))
			Assert.False(root.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)) + Path.DirectorySeparatorChar,
				StringComparison.OrdinalIgnoreCase));
		Directory.CreateDirectory(root);
		output.WriteLine(root);
		var summary = Path.Combine(root, "summary.tsv");
		File.WriteAllText(summary, "case\tstatus\tallocations\tverifiedExports\tdetail\toutcome\n");
		string? blocked = null;
		try
		{
			Assert.False(string.IsNullOrWhiteSpace(game), "缺少游戏 data 目录。");
			Assert.InRange(config.TimeoutMinutes, 1, 1440);
			var version = IasDeploymentService.ReadClientVersion(config.Client);
			Assert.False(string.IsNullOrWhiteSpace(version));
			Assert.Equal(config.Version, version);
			Assert.Equal("data", Path.GetFileName(Path.TrimEndingDirectorySeparator(config.GameData)));
			foreach (var path in new[] { config.GameData, config.Sdk }) Assert.True(Directory.Exists(path), path);
			foreach (var path in new[] { config.Index, config.Bootstrap }) Assert.True(File.Exists(path), path);
			if (config.BoneHashes != null) Assert.True(File.Exists(config.BoneHashes), config.BoneHashes);
			foreach (var (name, sample) in new[] { ("repi", config.Repi), ("springfield", config.Springfield) })
			{
				if (sample == null || !File.Exists(sample.Path) || string.IsNullOrWhiteSpace(sample.Sha256))
					throw new InvalidDataException($"缺少必跑样本 {name}、原包或 SHA-256：{sample?.Path}");
				Assert.Equal(sample.Sha256.ToUpperInvariant(), Hash(sample.Path));
			}
			Assert.EndsWith(".zip", config.Repi.Path, StringComparison.OrdinalIgnoreCase);
			Assert.EndsWith(".rar", config.Springfield.Path, StringComparison.OrdinalIgnoreCase);
			File.WriteAllText(Path.Combine(root, "inputs.json"), JsonSerializer.Serialize(new
			{
				version, Worker = Hash(Path.Combine(config.Client, "app", "Assets", "Patch", "Worker.zip")),
				Bootstrap = Hash(config.Bootstrap), config.Repi, config.Springfield, config.InjectFailure, Code = Provenance()
			}));
		}
		catch (Exception e) { blocked = e.Message; }

		var failures = new List<string>();
		var matrix = Environment.GetEnvironmentVariable("HD2_IAS_ARCHIVE_MATRIX") == "1";
		Scenario[] cases = Cases;
		if (matrix && blocked == null)
		{
			try
			{
				cases = await MatrixAsync(config, root);
				var shard = Environment.GetEnvironmentVariable("HD2_IAS_ARCHIVE_SHARD");
				var subset = Environment.GetEnvironmentVariable("HD2_IAS_ARCHIVE_PAIRS");
				if (shard != null || subset != null)
				{
					if (shard != null && subset != null)
						throw new InvalidDataException("指定组合复测时请取消分片设置。");
					var indices = shard != null ? Shard(cases.Length, shard) : Replay(cases.Length, subset!);
					cases = indices.Select(i => cases[i]).ToArray();
					File.WriteAllLines(Path.Combine(root, "shard.txt"), new[] { shard ?? $"replay {subset}" }.Concat(cases.Select(c => c.Name)));
				}
			}
			catch (Exception e) { blocked = e.Message; }
		}
		if (matrix && blocked != null) cases = [new("matrix", [])];
		var passed = new List<IasVpkTargets>();
		var converted = new List<IasVpkTargets>();
		foreach (var scenario in cases)
		{
			if (File.Exists(Path.Combine(root, "STOP")))
			{
				foreach (var pending in cases.SkipWhile(item => item != scenario))
					File.AppendAllText(summary, $"{pending.Name}\tSKIPPED\t\t\tSTOP\t未运行\n");
				throw new OperationCanceledException($"已停止，尚未完成 {scenario.Name} 及后续场景。");
			}
			var dir = Directory.CreateDirectory(Path.Combine(root, scenario.Name)).FullName;
			var logPath = Path.Combine(dir, "report.txt");
			var logGate = new object();
			void Log(string line)
			{
				lock (logGate) File.AppendAllText(logPath, $"{DateTime.Now:HH:mm:ss} {line}\n");
			}
			var outcome = new Outcome();
			using var timing = IasTiming.Observe(line =>
			{
				if (line.Contains("重试保留差分=")) outcome.Observe(line);
				Log(line);
			});
			var rows = new List<string>();
			var verified = new List<string>();
			var status = "PASS";
			var detail = "";
			using var timeout = new CancellationTokenSource();
			try
			{
				if (blocked != null) throw new InvalidOperationException(blocked);
				timeout.CancelAfter(TimeSpan.FromMinutes(config.TimeoutMinutes));
				// texconv 在 Windows 不能以超过 MAX_PATH 的目录为工作目录。
				var work = Directory.CreateTempSubdirectory("h2r-");
				try
				{
					await RunAsync(config, scenario, scenario.Name == "forward" ? dir : work.FullName,
						dir, game, work.FullName, rows, verified, outcome, Log, timeout.Token);
				}
				catch (Exception error) when (matrix)
				{
					Log($"矩阵失败：{error.Message}");
					try
					{
						var source = Path.Combine(work.FullName, "repi");
						foreach (var file in new[] { "IAS_MainMod.zip", "IAS_Companion.hd2irpack.zip" })
							if (File.Exists(Path.Combine(source, file)))
								File.Copy(Path.Combine(source, file), Path.Combine(dir, file));
					}
					catch (IOException copyError) { Log($"保留失败样本时出错：{copyError.Message}"); }
					throw;
				}
				finally
				{
					Cleanup(work);
				}
				if (scenario.Targets is { } targets) passed.Add(targets);
			}
			catch (Exception e)
			{
				status = blocked != null ? "BLOCKED"
					: timeout.IsCancellationRequested || e is TimeoutException ? "TIMEOUT"
					: e is SkippedInputException or OperationCanceledException ? "SKIPPED" : "FAIL";
				detail = e.Message.ReplaceLineEndings(" ").Replace('\t', ' ');
				failures.Add($"{scenario.Name} {status} {detail}");
				Log(e.ToString());
			}
			if (scenario.Inject && status == "PASS") detail = "injected-official-failure: rollback verified";
			var result = outcome.Result(status, scenario.Inject);
			File.WriteAllText(Path.Combine(dir, "degradations.json"), JsonSerializer.Serialize(outcome.Degradations));
			Log($"{status} {result}");
			File.AppendAllText(summary, $"{scenario.Name}\t{status}\t{string.Join(" ", rows)}\t{string.Join(" ", verified)}\t{detail}\t{result}\n");
			if (matrix && blocked == null)
			{
				var planned = cases.Select(item => item.Targets!).ToArray();
				if (verified.Contains("repi")) converted.Add(scenario.Targets!);
				File.WriteAllText(Path.Combine(root, "coverage.tsv"), "domain\tconverted\tpassed\tplanned\n" +
					$"body\t{converted.Select(p => p.Body).Distinct().Count()}\t{passed.Select(p => p.Body).Distinct().Count()}\t{planned.Select(p => p.Body).Distinct().Count()}\n" +
					$"helmet\t{converted.Select(p => p.Helmet).Distinct().Count()}\t{passed.Select(p => p.Helmet).Distinct().Count()}\t{planned.Select(p => p.Helmet).Distinct().Count()}\n" +
					$"pair\t{converted.Count}\t{passed.Count}\t{planned.Length}\n");
			}
		}
		Assert.True(failures.Count == 0, summary + "\n" + string.Join("\n", failures));
	}

	internal static int[] Replay(int length, string text)
	{
		var indices = new List<int>();
		foreach (var value in text.Split(',', StringSplitOptions.TrimEntries))
		{
			if (!int.TryParse(value, out var i) || i < 0 || i >= length || indices.Contains(i))
				throw new InvalidDataException("复测组合必须为 pairs.tsv 中的唯一编号，以逗号分隔。");
			indices.Add(i);
		}
		return indices.ToArray();
	}

	internal static int[] Shard(int length, string shard)
	{
		var parts = shard.Split('/');
		if (parts.Length != 2 || !int.TryParse(parts[0], out var number) || !int.TryParse(parts[1], out var count)
			|| number < 1 || number > count || count > length)
			throw new InvalidDataException("分片须为 1/N 至 N/N，且 N 不得超过组合数。");
		return Enumerable.Range(0, length).Where(i => i % count == number - 1).ToArray();
	}

	private static void Cleanup(DirectoryInfo work)
	{
		var storage = new StoragePaths(Path.Combine(work.FullName, "manager"));
		using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={storage.DbPath};Mode=ReadOnly;Cache=Shared");
		Microsoft.Data.Sqlite.SqliteConnection.ClearPool(db);
		work.Delete(recursive: true);
	}

	private static async Task<Scenario[]> MatrixAsync(Config config, string root)
	{
		var work = Directory.CreateTempSubdirectory("h2m-");
		try
		{
			var storage = new StoragePaths(Path.Combine(work.FullName, "manager"));
			Directory.CreateDirectory(storage.IndexDirectory);
			File.Copy(config.Index, storage.DbPath);
			using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(config.TimeoutMinutes));
			var token = timeout.Token;
			var game = (await new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(config.GameData)
				.GetPackageNamesAsync(token)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			var sdk = IasAssets.ReadBindingTargets(new IasPackagingDependencies("", config.Sdk, null).BindingCatalog);
			var targets = await IasPackagingService.GetVpkTargetsAsync(config.Sdk, config.GameData, token);
			var manager = await CoreServices.CreateRuntimeArmorRegistryService(storage).ReadArmorCatalogAsync(token);
			var picker = ArmorMappingPickerPlanner.BuildBaseCatalog(manager);
			var catalog = await IasEquipmentCatalog.ReadAsync(storage, token);
			var exclusions = Path.Combine(root, "catalog.tsv");
			File.WriteAllText(exclusions, "domain\tarchive\tstatus\n");
			var bodies = Domain("body", GameDataEquipmentKitKind.Armor, targets.BodyArchives);
			var helmets = Domain("helmet", GameDataEquipmentKitKind.Helmet, targets.HelmetArchives);
			var pairs = Pair(bodies, helmets);
			File.WriteAllLines(Path.Combine(root, "pairs.tsv"), new[] { "case\tbody\thelmet" }
				.Concat(pairs.Select((pair, i) => $"pair-{i:D3}\t{pair.Body}\t{pair.Helmet}")));
			return pairs.Select((pair, i) => new Scenario($"pair-{i:D3}", [["repi"]], Targets: pair)).ToArray();

			string[] Domain(string domain, GameDataEquipmentKitKind kind, IReadOnlyList<string> supported)
			{
				var ids = manager.Where(item => item.KitKind == kind).Select(item => item.ArchiveId)
					.ToHashSet(StringComparer.OrdinalIgnoreCase);
				var selectable = (kind == GameDataEquipmentKitKind.Helmet ? picker.Helmets : picker.Armors)
					.SelectMany(row => row.MemberItemIds).ToHashSet();
				var selectableArchives = manager.Where(item => item.KitKind == kind && selectable.Contains(item.ItemId))
					.Select(item => item.ArchiveId).ToHashSet(StringComparer.OrdinalIgnoreCase);
				var allocated = catalog.ByArchive(kind == GameDataEquipmentKitKind.Helmet, supported)
					.SelectMany(c => c.Members).Select(m => m.ArchiveId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
				var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (var id in sdk.Values.Where(item => item.Domain == domain).Select(item => item.Archive)
					.Union(ids, StringComparer.OrdinalIgnoreCase).Order())
				{
					var reason = !sdk.TryGetValue(id, out var target) || target.Domain != domain ? "missing SDK binding"
						: target.OwnedUnits.Count == 0 ? "no common unit" : !game.Contains(id) ? "missing game archive"
						: !ids.Contains(id) ? "missing manager kit"
						: !selectableArchives.Contains(id) ? "excluded by equipment picker" : "available";
					if (reason == "available") expected.Add(id);
					File.AppendAllText(exclusions, $"{domain}\t{id}\t{reason}\n");
				}
				Assert.True(expected.SetEquals(allocated), $"{domain} 分配目录与交集不一致：" +
					string.Join(",", expected.Except(allocated, StringComparer.OrdinalIgnoreCase)));
				return allocated;
			}
		}
		finally { Cleanup(work); }
	}

	internal static IasVpkTargets[] Pair(string[] bodies, string[] helmets)
	{
		if (bodies.Length == 0 || helmets.Length == 0) throw new InvalidDataException("可用身体或头盔为空。");
		return Enumerable.Range(0, Math.Max(bodies.Length, helmets.Length))
			.Select(i => new IasVpkTargets(bodies[i % bodies.Length], helmets[i % helmets.Length])).ToArray();
	}

	private sealed class Progress(Action<string> log) : IProgress<IasPageProgress>
	{
		public void Report(IasPageProgress value) => log(value.Title + " " + value.Detail);
	}

	private sealed record Allocation(string Role, string Body, string Helmet);
	private sealed class Worker(IIasWorker real, string game, string dir, string reports, Action<string> log) : IIasWorker
	{
		public List<Allocation> Planned { get; } = [];
		public List<string> Completed { get; } = [];
		public bool Inject { get; set; }
		public bool Injected { get; private set; }

		public async Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken token)
		{
			Assert.Equal("convert-official-role", request.Command);
			var role = Planned.Last().Role;
			var target = Directory.CreateDirectory(Path.Combine(dir, role)).FullName;
			Assert.True(File.Exists(request.NativeRole!.Model) && File.Exists(request.NativeRole.Companion));
			log($"{request.Command} {role}");
			if (Inject)
			{
				Injected = true;
				return new(false, Error: "injected-official-failure");
			}
			var result = await IasDifferential.CompareAsync(real, request with { GameRoot = game },
				target, Path.Combine(reports, role), log, token);
			if (result.Success)
			{
				File.Copy(request.Export, Path.Combine(target, "official.zip"));
				Completed.Add(role);
			}
			else log(result.Error ?? "worker failed");
			return result;
		}
	}

	private static async Task RunAsync(Config config, Scenario scenario, string dir, string reports, string game, string work, List<string> rows,
		List<string> verified, Outcome outcome, Action<string> log, CancellationToken token)
	{
		var storage = new StoragePaths(Path.Combine(work, "manager"));
		Directory.CreateDirectory(storage.IndexDirectory);
		File.Copy(config.Index, storage.DbPath);
		if (config.BoneHashes is not null)
		{
			Directory.CreateDirectory(storage.ResourcesDirectory);
			File.Copy(config.BoneHashes, storage.BoneHashesPath);
		}
		var profile = new Profile(ProfileId.New(), "regression", DateTimeOffset.UtcNow, null, []);
		await new JsonModLibraryStore(storage, allowLegacyMigration: false).SaveAsync(
			new(1, DateTimeOffset.UtcNow, new Dictionary<ModNodeId, ModNode>(), [profile], profile.Id));
		var isolated = Path.Combine(work, "game");
		var data = Directory.CreateDirectory(Path.Combine(isolated, "data")).FullName;
		using var http = new HttpClient();
		var worker = new Worker(new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory),
			Path.Combine(work, "worker")) { Diagnostics = log }, game, dir, reports, log);
		var service = new IasDeploymentService(storage, isolated, http, worker, () => false);
		await service.DeployOfficialBootstrapAsync(config.Bootstrap, (_, _, _) => Task.FromResult(false), token);
		var module = new IasModuleService(() => storage, () => isolated, http, getOfficialDirectory: () => config.Client)
		{
			Probe = new(config.GameData, config.Sdk, inputs =>
			{
				foreach (var item in inputs)
				{
					log($"{item.OriginalPath} VPK={item.Vpks.Count} sources={item.Sources.Count}");
					if (item.OriginalPath == config.Repi.Path) Assert.Equal(44, item.Vpks.Count);
					else Assert.Single(item.Sources);
				}
			}, (conversion, targets, owners, reserved) =>
			{
				var role = conversion.Kind == IasDropItemKind.L4d2Vpk ? "repi" : "springfield";
				var sample = role == "repi" ? config.Repi : config.Springfield;
				var allocation = new Allocation(role, targets.Body!, targets.Helmet!);
				if (scenario.Targets != null) Assert.Equal(scenario.Targets, targets);
				rows.Add($"{role}={allocation.Body}/{allocation.Helmet}");
				log($"{rows.Last()} {conversion.Path} {conversion.ModelStem} {string.Join(",", conversion.MaterialVpks)}");
				log(JsonSerializer.Serialize(new { owners, reserved }));
				if (sample.ExpectedModel is { } expected)
					Assert.Contains(expected, Path.GetFileName(conversion.Path), StringComparison.OrdinalIgnoreCase);
				foreach (var layer in sample.RequiredLayers ?? [])
					Assert.Contains(conversion.MaterialVpks, file => Path.GetFileName(file).Contains(layer, StringComparison.OrdinalIgnoreCase));
				Assert.Equal(worker.Completed.Count, owners.Count);
				if (scenario.Name == "batch" && worker.Completed.Count == 1)
				{
					Assert.Contains(worker.Planned[0].Body, reserved.Keys);
					Assert.Contains(worker.Planned[0].Helmet, reserved.Keys);
				}
				else Assert.Empty(reserved);
				worker.Planned.Add(allocation);
			}, package =>
			{
				var target = Directory.CreateDirectory(Path.Combine(dir, worker.Planned.Last().Role)).FullName;
				File.Copy(package.MainModZip!, Path.Combine(target, "IAS_MainMod.zip"));
				File.Copy(package.CompanionZip!, Path.Combine(target, "IAS_Companion.hd2irpack.zip"));
				foreach (var warning in package.Warnings) outcome.Observe(warning);
				log(JsonSerializer.Serialize(new { package.ModelId, package.AutoPhysics, package.Warnings }));
			})
		};

		foreach (var drop in scenario.Drops)
		{
			var paths = drop.Select(role => role == "repi" ? config.Repi.Path : config.Springfield.Path).ToArray();
			Assert.Equal(paths.Length, module.Classify(paths).Supported);
			worker.Inject = (scenario.Inject || config.InjectFailure && scenario.Name == "forward") && worker.Completed.Count == 1;
			var before = await service.LoadModsAsync(token);
			var previous = worker.Inject ? Fingerprint(before) : null;
			var count = worker.Completed.Count;
			var result = await module.AddInOfficialModeAsync(service, storage, paths, new Progress(log), token, scenario.Targets);
			foreach (var warning in result.Warnings) outcome.Observe(warning);
			log(result.Message + " " + string.Join(" | ", result.Warnings));
			var after = await service.LoadModsAsync(token);
			if (worker.Inject)
			{
				Assert.True(worker.Injected);
				Assert.False(result.Success);
				Assert.Contains("injected-official-failure", result.Message);
				Assert.Equal(previous, Fingerprint(after));
				log("注入转换失败，已确认库节点、来源、配置、占用、部署文件不变");
				if (!scenario.Inject) throw new InvalidDataException(result.Message);
			}
			else
			{
				Assert.True(result.Success, result.Message);
				if (worker.Completed.Count - count < drop.Length)
				{
					var reason = string.Join(" | ", result.Warnings);
					if (worker.Planned.Count > worker.Completed.Count) throw new InvalidDataException(reason);
					throw new SkippedInputException($"必跑输入未全部处理：{string.Join(",", drop)}。{reason}");
				}
				Assert.Equal(drop.Order(), worker.Completed.Skip(count).Order());
				Assert.Equal(worker.Completed.Count, worker.Planned.Count);
			}
			var owners = service.ReadOfficialArchiveOwners(after, token);
			var roles = service.ReadOfficialRoles(after, token);
			log(JsonSerializer.Serialize(new { owners, roles = roles.Select(r => new { r.SourceId, r.Enabled, r.Converted }) }));
			Assert.Equal(worker.Completed.Count, roles.Count);
			Assert.Equal(roles.Count, owners.Count);
			Assert.All(roles, role =>
			{
				Assert.True(role.Enabled && role.Converted);
				Assert.False(string.IsNullOrEmpty(service.ReadRoleOrigin(role.SourceId)));
				Assert.Equal(config.Version, service.ReadConvertedVersion(role.Mod.Id.Value));
			});
			var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var item in worker.Planned.Take(roles.Count))
			{
				Assert.True(used.Add(item.Body) && used.Add(item.Helmet));
				Assert.Single(owners, owner => owner.Archives.Contains(item.Body, StringComparer.OrdinalIgnoreCase)
					&& owner.Archives.Contains(item.Helmet, StringComparer.OrdinalIgnoreCase));
			}
		}

		foreach (var role in worker.Completed)
		{
			var official = Path.Combine(dir, role, "official.zip");
			using var zip = ZipFile.OpenRead(official);
			Assert.Contains(zip.Entries, entry => entry.Name.Contains(".patch_", StringComparison.Ordinal) && entry.Length > 0);
			foreach (var entry in zip.Entries)
				using (var stream = entry.Open()) await stream.CopyToAsync(Stream.Null, token);
			verified.Add(role);
			if (role == "repi")
				await IasPatchVisibility.CheckRepiAsync(official, Path.Combine(dir, role, "IAS_Companion.hd2irpack.zip"), log, token, config.Sdk);
		}

		string Fingerprint(LibrarySnapshot snapshot) => JsonSerializer.Serialize(new
		{
			Nodes = snapshot.Nodes.Values.OrderBy(n => n.Id.Value), snapshot.Profiles, snapshot.ActiveProfileId,
			Owners = service.ReadOfficialArchiveOwners(snapshot, token),
			Origins = Hash(Path.Combine(storage.IasDirectory, "library", "role-origins.json")),
			Files = Directory.GetFiles(data, "*", SearchOption.AllDirectories).Order().Select(path => new { path, Hash = Hash(path) })
		});
	}
}
#endif
