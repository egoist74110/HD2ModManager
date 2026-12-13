#if WINDOWS
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.Lua;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2GameItemAssets;
using HD2ModCore.Domain;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using HD2ModManager.Services.Ias;
using Xunit;
using Xunit.Abstractions;
using AssetKey = HD2ModAdaptation.PatchReconstruction.AssetKey;
using PatchEntryPayloadReader = HD2ModAdaptation.PatchReconstruction.PatchEntryPayloadReader;
using PatchTocEntry = HD2ModAdaptation.PatchReconstruction.PatchTocEntry;
using PatchTocScanner = HD2ModAdaptation.PatchReconstruction.PatchTocScanner;

namespace HD2ModCore.Tests;

public sealed class IasOfficialUpdateRegression(ITestOutputHelper output)
{
	private const string ConfigVariable = "HD2_IAS_REGRESSION_CONFIG";
	private static readonly string[] Roles = ["Airi", "Wendy", "Milfy", "Bremerton"];
	private static readonly PatchTocScanner Scanner = new();
	private static readonly PatchEntryPayloadReader Payloads = new();

	// Set HD2_IAS_PACKAGE_FIXTURES to a semicolon-separated list of packaging output
	// directories. Include the manager's allocated targets as well as CLI defaults.
	private sealed class PackagedRoleFactAttribute : FactAttribute
	{
		public PackagedRoleFactAttribute()
		{
			if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HD2_IAS_PACKAGE_FIXTURES")))
				Skip = "设置 HD2_IAS_PACKAGE_FIXTURES 后验证实际官方角色转换。";
		}
	}

	[PackagedRoleFact]
	public async Task PackagedRolesCompleteOfficialConversion()
	{
		var game = Environment.GetEnvironmentVariable("HD2_IAS_GAME_DATA")!;
		var client = Environment.GetEnvironmentVariable("HD2_IAS_CLIENT")!;
		Assert.True(Directory.Exists(game) && Path.GetFileName(Path.TrimEndingDirectorySeparator(game)) == "data");
		var version = IasDeploymentService.ReadClientVersion(client);
		Assert.False(string.IsNullOrEmpty(version));
		var fixtures = Environment.GetEnvironmentVariable("HD2_IAS_PACKAGE_FIXTURES")!
			.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		var workerRoot = Environment.GetEnvironmentVariable("HD2_IAS_DEV_ROOT") ?? AppContext.BaseDirectory;
		var workerSource = IasProcessWorker.Locate(workerRoot);
		var exe = Path.Combine(workerSource, "HD2IasWorker.exe");
		Assert.True(File.Exists(exe), exe);
		output.WriteLine($"Worker {exe} · {System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion}");
		Assert.NotEmpty(fixtures);
		var root = Environment.GetEnvironmentVariable("HD2_IAS_DIFFERENTIAL_OUTPUT")
			?? Directory.CreateTempSubdirectory("ias-differential-").FullName;
		Assert.Empty(Directory.CreateDirectory(root).EnumerateFileSystemInfos());
		output.WriteLine($"IAS reports {root}");
		var failures = new List<string>();
		var number = 0;
		foreach (var fixture in fixtures)
		{
			var dir = Directory.CreateDirectory(Path.Combine(root, (++number).ToString("D4"))).FullName;
			var work = Directory.CreateTempSubdirectory("ias-role-regression-");
			try
			{
				var worker = new IasProcessWorker(workerSource, work.FullName)
					{ Diagnostics = output.WriteLine };
				var export = Path.Combine(dir, "official.zip");
				output.WriteLine($"IAS {version} · {fixture}");
				var result = await IasDifferential.CompareAsync(worker, new IasWorkerRequest("convert-official-role",
					Directory.GetParent(Path.TrimEndingDirectorySeparator(game))!.FullName, client, "",
					work.FullName, export, "", version)
				{
					NativeRole = new(Path.Combine(fixture, "IAS_MainMod.zip"), Path.Combine(fixture, "IAS_Companion.hd2irpack.zip"))
				}, dir, dir, output.WriteLine, default);
				if (!result.Success) failures.Add($"{fixture} {result.Error}");
			}
			finally { work.Delete(recursive: true); }
		}
		Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
	}

	[LocalIasFact]
	public async Task CompareInstalledWorkerWithAndWithoutLegacyAdaptation()
	{
		var config = ReadConfig();
		var workerZip = Path.Combine(config.Client, "app", "Assets", "Patch", "Worker.zip");
		using (var stream = File.OpenRead(workerZip))
			output.WriteLine($"IAS {IasDeploymentService.ReadClientVersion(config.Client)} · Worker.zip SHA-256 {Convert.ToHexString(SHA256.HashData(stream))}");
		Assert.True(Directory.Exists(Path.Combine(config.GameRoot, "data")), "找不到 Helldivers 2 的 data 目录。");
		var failures = new List<string>();
		foreach (var role in Roles)
		{
			foreach (var officialOnly in new[] { true, false })
			{
				var mode = officialOnly ? "官方原样" : "管理器适配";
				var fixture = config.Roles.GetValueOrDefault(role) ?? [];
				try
				{
					Assert.True(fixture.Length > 0, $"回归配置缺少 {role} 的原包路径。");
					var result = await RunRoleAsync(config, role, fixture, officialOnly);
					output.WriteLine($"{role} | {mode} | 通过 | {result}");
				}
				catch (Exception error)
				{
					var line = $"{role} | {mode} | 失败 | {error.Message}";
					output.WriteLine(line);
					if (!officialOnly) failures.Add(line);
				}
			}
		}
		Assert.True(failures.Count == 0, string.Join('\n', failures));
	}

	[LocalIasFact]
	public async Task ExportDlssLaunchPackWithoutDeployingToGame()
	{
		var config = ReadConfig();
		var work = Directory.CreateTempSubdirectory("ias-dlss-reg-").FullName;
		try
		{
			var paths = new StoragePaths(work, Path.Combine(work, "mods"));
			await InitializeLibraryAsync(paths, default);
			using var http = new HttpClient();
			var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), Path.Combine(work, "worker"), http);
			var service = new IasDeploymentService(paths, config.GameRoot, http, worker, () => false, (_, _, _) => Task.CompletedTask);
			await service.DeployOfficialBootstrapAsync(Bootstrap(config), (_, _, _) => Task.FromResult(false), default);
			await service.SetOfficialGraphicsEnabledAsync(config.Client, true, default);
			var snapshot = await service.LoadModsAsync(default);
			var profile = IasDeploymentService.Active(snapshot)!;
			var pack = Assert.Single(snapshot.Nodes.Values, node => node.Metadata.SourcePackageGuid == IasDeploymentService.DlssLaunchPackGuid);
			Assert.Contains(profile.Entries, entry => entry.NodeId == pack.Id);
			var boot = Assert.Single(await ReadPatchesAsync(paths, [pack], default), entry => LuaAssetKeys.IsLuaType(entry.AssetKey));
			var lua = Encoding.UTF8.GetString((await Payloads.ReadPayloadAsync(boot)).TocData);
			output.WriteLine($"DLSS 启动包 Guid {pack.Metadata.SourcePackageGuid}；Lua 标记 {LuaMarker(lua)}");
			Assert.Contains("-- HD2IAS_EXTERNAL_BOOT", lua);
			Assert.False(await IasModuleService.HasMdl3Async(paths, snapshot, profile, default));
			await service.SetOfficialGraphicsEnabledAsync(config.Client, false, default);
			Assert.DoesNotContain(IasDeploymentService.Active(await service.LoadModsAsync(default))!.Entries, entry => entry.NodeId == pack.Id);

			if (config.Mdl3BootPatch is { } positive)
			{
				// Copy the real patch into the isolated library. Use a neutral name so detection has to read its Lua.
				var relative = "mdl-control";
				var directory = Directory.CreateDirectory(Path.Combine(paths.ModsDirectory, relative));
				File.Copy(positive, Path.Combine(directory.FullName, Path.GetFileName(positive)));
				var mdl = new ModNode(new(Guid.NewGuid()), relative, new("Lua 对照包", null, DateTimeOffset.UtcNow, null), [], []);
				var nodes = new Dictionary<ModNodeId, ModNode>(snapshot.Nodes) { [mdl.Id] = mdl };
				Assert.True(await IasModuleService.HasMdl3Async(paths, snapshot with { Nodes = nodes },
					profile with { Entries = [new(mdl.Id, 0)] }, default));
				output.WriteLine($"MDL3 Lua 阳性对照 {Path.GetFileName(positive)} 已识别。");
			}
		}
		finally { Directory.Delete(work, recursive: true); }
	}

	private static string LuaMarker(string lua) => lua.Split('\n').Select(line => line.Trim())
		.FirstOrDefault(line => line.StartsWith("-- HD2IAS_EXTERNAL_BOOT", StringComparison.Ordinal)) ?? "无 standalone 标记";

	private static string Bootstrap(Config config) => Path.Combine(config.Client, "app", "Assets", "Patch", "Game.zip");

	private static async Task InitializeLibraryAsync(StoragePaths paths, CancellationToken token)
	{
		var profile = new Profile(ProfileId.New(), "IAS 回归", DateTimeOffset.UtcNow, null, []);
		await new JsonModLibraryStore(paths, allowLegacyMigration: false)
			.SaveAsync(new(1, DateTimeOffset.UtcNow, new Dictionary<ModNodeId, ModNode>(), [profile], profile.Id), token);
	}

	private async Task<string> RunRoleAsync(Config config, string name, string[] source, bool officialOnly)
	{
		var work = Directory.CreateTempSubdirectory("ias-reg-").FullName;
		using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15));
		var token = deadline.Token;
		try
		{
			var paths = new StoragePaths(work, Path.Combine(work, "mods"));
			var options = CoreServices.CreateOptionActivationStore(paths);
			await InitializeLibraryAsync(paths, token);
			using var http = new HttpClient();
			var client = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), Path.Combine(work, "worker"), http)
			{
				Diagnostics = log => output.WriteLine(log),
			};
			var worker = new RoleWorker(client, officialOnly);
			var applied = new List<ModNodeId[]>();
			var service = new IasDeploymentService(paths, config.GameRoot, http, worker, () => false, (selected, snapshot, _) =>
			{
				var effective = ProfileEffectiveProfileResolver.Resolve(selected, snapshot, options.CreateSnapshot());
				applied.Add([.. effective.Entries.Where(entry => snapshot.Nodes[entry.NodeId].PatchGroups.Count > 0).Select(entry => entry.NodeId)]);
				return Task.CompletedTask;
			}, options)
			{
				OptionChooser = (prompt, _) => Task.FromResult<string[]?>(DefaultBranches(prompt)),
			};
			await service.DeployOfficialBootstrapAsync(Bootstrap(config),
				(_, _, _) => Task.FromResult(false), token);
			var registered = await service.RegisterOfficialLibraryRoleAsync(source, name, token);
			var enabledMessage = await service.SetOfficialRoleEnabledAsync(registered.ModId, true, config.Client, token);
			var snapshot = await service.LoadModsAsync(token);
			var role = Assert.Single(service.ReadOfficialRoles(snapshot, token), item => item.SourceId == registered.ModId);
			Assert.True(role is { Converted: true, Enabled: true });
			await service.SetOfficialRoleEnabledAsync(registered.ModId, false, config.Client, token);
			Assert.False(Assert.Single(service.ReadOfficialRoles(await service.LoadModsAsync(token), token),
				item => item.SourceId == role.SourceId).Enabled);
			await service.SetOfficialRoleEnabledAsync(registered.ModId, true, config.Client, token);
			Assert.True(Assert.Single(service.ReadOfficialRoles(await service.LoadModsAsync(token), token),
				item => item.SourceId == role.SourceId).Enabled);
			Assert.Equal(1, worker.CompletedConversions);
			Assert.Equal(4, applied.Count);
			Assert.Equal(applied[0], applied[2]);
			Assert.Equal(applied[1], applied[3]);
			Assert.NotEmpty(applied[1].Except(applied[0]));
			var enabledNodes = applied[1].Except(applied[0]).Select(id => snapshot.Nodes[id]).ToArray();
			var groups = enabledNodes.SelectMany(node => node.PatchGroups).Select(group => $"{group.ArchiveHex16}.patch_{group.PatchIndex}");
			output.WriteLine($"{name} | {enabledMessage} 启用、停用、再次启用，转换 1 次。生效补丁分组 [{string.Join(", ", groups)}]");
			return name switch
			{
				"Airi" => await CheckAiriAsync(paths, snapshot, role, enabledNodes, source[0], options, token),
				"Wendy" => await CheckWendyAsync(paths, snapshot, role, enabledNodes, token),
				"Milfy" => await CheckMilfyAsync(paths, snapshot, role, enabledNodes, token),
				_ => "启停及补丁分组符合预期",
			};
		}
		finally { Directory.Delete(work, recursive: true); }
	}

	private string[] DefaultBranches(IasOptionPrompt prompt)
	{
		if (prompt.Retry) throw new InvalidDataException($"官方检查器拒绝了默认外观：{prompt.Reason}");
		var options = prompt.Options;
		var selected = new List<IasConversionOption>();
		foreach (var option in options.OrderByDescending(option => option.Name.Contains("必选", StringComparison.Ordinal)))
		{
			if (selected.Any(chosen => option.Conflicts?.Contains(chosen.Key) == true || chosen.Conflicts?.Contains(option.Key) == true)) continue;
			selected.Add(option);
		}
		output.WriteLine($"转换选项 [{string.Join(", ", selected.Select(option => option.Name))}]");
		return [.. selected.Select(option => option.Key)];
	}

	private static async Task<string> CheckAiriAsync(StoragePaths paths, LibrarySnapshot snapshot, IasOfficialRole role,
		ModNode[] enabledNodes, string originalMain, OptionActivationStore options, CancellationToken token)
	{
		var graph = OptionRelationshipGraph.Create(snapshot);
		var host = Assert.Single(graph.GetDirectOptions(role.Mod.Id));
		var colors = graph.GetDirectOptions(host.Id);
		Assert.True(colors.Count == 8, $"成品只保留了 {colors.Count} 个配色选项，预期 8 个。");
		var red = Assert.Single(colors, color => color.Metadata.Name.Contains("巫女红", StringComparison.Ordinal));
		var blue = Assert.Single(colors, color => color.Metadata.Name.Contains("晴空蓝", StringComparison.Ordinal));
		var hostKey = host.Id.Value.ToString("N");
		Assert.Equal(red, Assert.Single(colors, color => options.CreateSnapshot().IsEnabled(color.Id.Value.ToString("N"), hostKey)));
		await options.SetEnabledAsync(red.Id.Value.ToString("N"), hostKey, false, token);
		await options.SetEnabledAsync(blue.Id.Value.ToString("N"), hostKey, true, token);
		var effective = ProfileEffectiveProfileResolver.Resolve(IasDeploymentService.Active(snapshot)!, snapshot, options.CreateSnapshot());
		Assert.NotEmpty(blue.PatchGroups);
		Assert.Contains(effective.Entries, entry => entry.NodeId == blue.Id);
		Assert.Equal(blue.Id, Assert.Single(effective.Entries, entry => colors.Any(color => color.Id == entry.NodeId)).NodeId);

		using var authorZip = ZipFile.OpenRead(originalMain);
		using var authorManifestData = authorZip.GetEntry("manifest.json")!.Open();
		using var authorManifest = JsonDocument.Parse(authorManifestData);
		var branches = authorManifest.RootElement.GetProperty("Options").EnumerateArray().ToArray();
		foreach (var branch in branches.Skip(1))
		{
			var baseMaterial = branch.GetProperty("Name").GetString()!.Contains("巫女红", StringComparison.Ordinal);
			var folders = branch.GetProperty("Include").EnumerateArray().Select(folder => folder.GetString() + "/").ToArray();
			var archive = Assert.Single(authorZip.Entries, entry => folders.Any(folder => entry.FullName.StartsWith(folder, StringComparison.Ordinal))
				&& IasPackageDetector.IsPatchPayload(entry.Name));
			var authorArchive = archive.Name[..archive.Name.IndexOf(".patch_", StringComparison.Ordinal)];
			var nodes = baseMaterial ? enabledNodes : [Assert.Single(colors, color => color.Metadata.Name == branch.GetProperty("Name").GetString())];
			var candidates = PatchFiles(paths, nodes).Where(file => Path.GetFileName(file).StartsWith(authorArchive + ".patch_", StringComparison.Ordinal)).ToArray();
			using var authorData = archive.Open();
			var authorHash = await SHA256.HashDataAsync(authorData, token);
			var final = Assert.Single(candidates, file => HashFile(file).SequenceEqual(authorHash));
			foreach (var suffix in new[] { ".gpu_resources", ".stream" })
			{
				var sidecar = authorZip.GetEntry(archive.FullName + suffix);
				if (sidecar is null or { Length: 0 })
				{
					Assert.False(File.Exists(final + suffix) && new FileInfo(final + suffix).Length > 0);
					continue;
				}
				using var data = sidecar.Open();
				Assert.Equal(await SHA256.HashDataAsync(data, token), HashFile(final + suffix));
			}
		}
		return "8 个配色，默认巫女红，晴空蓝进入有效配置，基础材质主补丁和 7 个替换层含侧车与作者原件逐字节一致";
	}

	private static async Task<string> CheckWendyAsync(StoragePaths paths, LibrarySnapshot snapshot, IasOfficialRole role,
		ModNode[] enabledNodes, CancellationToken token)
	{
		var original = snapshot.Nodes[new(role.SourceId)];
		var sourceNodes = IasLibraryScan.PackagedOptions(snapshot, original).Select(id => snapshot.Nodes[id]).Append(original);
		var source = await ReadPatchesAsync(paths, sourceNodes, token);
		var result = (await ReadPatchesAsync(paths, enabledNodes, token)).ToLookup(entry => entry.AssetKey);
		var overlaps = source.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId)
			.GroupBy(entry => entry.AssetKey).Where(group => group.Count() > 1);
		var checkedUnits = 0;
		foreach (var group in overlaps)
		{
			var ordered = group.OrderBy(entry => int.Parse(Path.GetFileName(entry.SourceFilePath).Split(".patch_")[1])).ToArray();
			var expected = await Payloads.ReadPayloadAsync(ordered[^1], token);
			if (expected.GpuResourceData.Length == 0) continue;
			var privateUnit = PrivateUnit(role, group.Key.FileId);
			var final = Assert.Single(result[new(PatchUnitMeshReader.UnitTypeId, privateUnit)]);
			Assert.Equal(expected.GpuResourceData, (await Payloads.ReadPayloadAsync(final, token)).GpuResourceData);
			checkedUnits++;
		}
		Assert.True(checkedUnits > 0, "找不到可比较的同 ID Unit 差分层。");
		return $"{checkedUnits} 个重叠 Unit 的成品 GPU 几何与最高原版编号补丁一致";
	}

	private static async Task<string> CheckMilfyAsync(StoragePaths paths, LibrarySnapshot snapshot, IasOfficialRole role,
		ModNode[] enabledNodes, CancellationToken token)
	{
		var candidate = IasLibraryScan.ReadCandidate(paths, snapshot.Nodes[new(role.SourceId)], token)!;
		using var companion = ZipFile.OpenRead(candidate.CompanionPath!);
		var head = Assert.Single(companion.Entries, entry => entry.Name.Contains(".Head.", StringComparison.Ordinal) &&
			entry.Name.EndsWith(".hd2phys", StringComparison.Ordinal));
		var name = head.Name.Split('.');
		var helmetArchive = name[^4];
		var originalId = Convert.ToUInt64(name[^2], 16);
		var privateId = PrivateUnit(role, originalId);
		var physicsId = StingrayHash.Murmur64A($"mods/lc/ias_patch_physics/profiles/v1/{privateId:x16}");
		var output = await ReadPatchesAsync(paths, enabledNodes, token);
		var privateUnit = Assert.Single(output, entry => entry.AssetKey == new AssetKey(PatchUnitMeshReader.UnitTypeId, privateId));
		var rig = UnitMeshReader.ReadTransformInfoFromUnitToc((await Payloads.ReadPayloadAsync(privateUnit, token)).TocData);
		Assert.NotEmpty(rig.NameHashes);
		Assert.Contains(output, entry => entry.AssetKey == new AssetKey(LuaAssetKeys.LuaTypeId, physicsId) && entry.TocDataSize > 8);
		var previewNodes = new List<int>();
		foreach (var entry in output.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId &&
			Path.GetFileName(entry.SourceFilePath).StartsWith(helmetArchive + ".patch_", StringComparison.Ordinal)))
		{
			var count = UnitMeshReader.ReadTransformInfoFromUnitToc((await Payloads.ReadPayloadAsync(entry, token)).TocData).NameHashes.Count;
			if (count > 0) previewNodes.Add(count);
		}
		Assert.True(previewNodes.Count > 0,
			$"私有头盔骨架 {rig.NameHashes.Count} 节点，已生成物理 Lua。成品未生成军械库头盔预览，请看官方转换日志。");
		Assert.InRange(previewNodes.Max(), 1, 256);
		return $"私有头盔骨架 {rig.NameHashes.Count} 节点，含私有头盔物理 Lua，军械库头盔补丁最大 {previewNodes.Max()} 节点";
	}

	private static ulong PrivateUnit(IasOfficialRole role, ulong originalId) => StingrayHash.Murmur64A(
		$"mods/ias_port/ias_{Guid.Parse(role.Mod.Metadata.SourcePackageGuid!):N}/{PatchUnitMeshReader.UnitTypeId:x16}/{originalId:x16}");

	private static IEnumerable<string> PatchFiles(StoragePaths paths, IEnumerable<ModNode> nodes) => nodes.SelectMany(node =>
		Directory.EnumerateFiles(Path.Combine(paths.ModsDirectory, node.RelativePath)).Where(IasPackageDetector.IsPatchPayload));

	private static async Task<List<PatchTocEntry>> ReadPatchesAsync(StoragePaths paths, IEnumerable<ModNode> nodes, CancellationToken token)
	{
		var entries = new List<PatchTocEntry>();
		foreach (var file in PatchFiles(paths, nodes)) entries.AddRange(await Scanner.ScanEntriesAsync(file, token));
		return entries;
	}

	private static byte[] HashFile(string path)
	{
		using var stream = File.OpenRead(path);
		return SHA256.HashData(stream);
	}

	private static Config ReadConfig()
	{
		var path = Path.GetFullPath(Environment.GetEnvironmentVariable(ConfigVariable)!);
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))
			?? throw new InvalidDataException($"回归配置为空：{path}");
		var install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "HD2 IAS");
		return config with { Client = string.IsNullOrWhiteSpace(config.Client) ? install : config.Client };
	}

	private sealed record Config(string GameRoot, Dictionary<string, string[]> Roles)
	{
		public string Client { get; init; } = "";
		public string? Mdl3BootPatch { get; init; }
	}

	private sealed class LocalIasFactAttribute : FactAttribute
	{
		public LocalIasFactAttribute()
		{
			if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConfigVariable)))
				Skip = $"设置 {ConfigVariable} 后才使用本机 IAS 和角色原包。";
		}
	}

	private sealed class RoleWorker(IasProcessWorker client, bool officialOnly) : IIasWorker
	{
		public int CompletedConversions { get; private set; }

		public async Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken cancellationToken)
		{
			var result = await client.RunAsync(request with { DisableLegacyRoleAdaptation = officialOnly }, cancellationToken);
			if (request.Command == "convert-official-role" && result.Success) CompletedConversions++;
			return result;
		}
	}
}
#endif
