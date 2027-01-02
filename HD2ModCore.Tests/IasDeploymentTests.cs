using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using HD2ModCore.Application;
using HD2ModCore.Domain;
using HD2ModCore.Ias;
using HD2ModCore.Infrastructure;
using Xunit;

namespace HD2ModCore.Tests;

public sealed class IasDeploymentTests
{
	[Theory]
	[InlineData(true, true, true)]
	[InlineData(false, true, false)]
	[InlineData(true, false, false)]
	public async Task EquipmentRequiresWorkerBindingAndBootstrapSupport(bool bind, bool runtime, bool expected)
	{
		using var fixture = await Fixture.CreateAsync();
		var worker = Path.Combine(fixture.Root, "Worker.zip");
		var patch = Path.Combine(fixture.Root, "bootstrap.patch_0");
		await File.WriteAllTextAsync(patch, runtime ? "equipmentSockets" : "legacy");
		Assert.False(IasDeploymentService.HasSocketInterfaces(worker, [patch]));
		using (var zip = ZipFile.Open(worker, ZipArchiveMode.Create))
		{
			void Module(string name, string code)
			{
				using var writer = new StreamWriter(zip.CreateEntry("converter/" + name + ".py").Open());
				writer.Write(code);
			}
			Module("equipment_sockets", "HD2EquipmentSockets1 .hd2sockets def validate_frames( def read_equipment_sockets( def bind_equipment_sockets(");
			Module("export_appearance", "read_equipment_sockets(side, private, body)");
			Module("rc64_model", bind ? "descriptor['equipmentSockets'] = bind_equipment_sockets(data)" : "descriptor = {}");
			Module("unrelated", "other changes");
		}
		Assert.Equal(expected, IasDeploymentService.HasSocketInterfaces(worker, [patch]));
	}

	[Fact]
	public async Task LocalSocketComponentsSupportBothBootstrapLayouts()
	{
		if (Environment.GetEnvironmentVariable("HD2_IAS_SOCKET_GAME") is not { } game) return;
		using var fixture = await Fixture.CreateAsync();
		foreach (var mdl in new[] { false, true })
		{
			await fixture.Service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(mdl), default);
			var snapshot = await fixture.Service.LoadModsAsync(default);
			var status = await fixture.Service.ReadOfficialComponentsAsync(snapshot, game, default);
			Assert.True(status.EquipmentSocketsAvailable, status.BootstrapWarning);
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task FitsOnlyFreshOfficialProductAndFallsBackToOriginal(bool fail)
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		var service = fixture.Service;
		int calls = 0;
		string? original = null;
		service.FitConvertedEquipment = async (files,stage,ct) =>
		{
			calls++;
			original = await File.ReadAllTextAsync(files[0],ct);
			if (fail) throw new InvalidDataException("unsupported socket");
			var modified = Path.Combine(stage,"socket");
			await File.WriteAllTextAsync(modified,"fitted",ct);
			return new Dictionary<string,string> { [files[0]] = modified };
		};
		var source = (await service.RegisterOfficialLibraryRoleAsync(fixture.Pair,"Gear",default,origin:"PMX")).ModId;
		var (_, warning) = await service.SetOfficialRoleEnabledWithDiagnosticAsync(source,true,client,default);
		Assert.Equal(1,calls);
		if(fail) Assert.Contains("unsupported socket",warning);
		var stored = await service.ReadPhysicsSourceAsync(source,default);
		Assert.Equal(fail ? original : "fitted",await File.ReadAllTextAsync(stored.Files[0]));
		await service.SetOfficialRoleEnabledAsync(source,false,client,default);
		await service.SetOfficialRoleEnabledAsync(source,true,client,default);
		Assert.Equal(1,calls);
	}

#if WINDOWS
	[Fact]
	public void SnapshotMoveRetriesTransientLocksButNeverReplacesAnExistingSnapshot()
	{
		var root = Directory.CreateTempSubdirectory();
		try
		{
			var source = root.CreateSubdirectory("pending").FullName;
			var target = Path.Combine(root.FullName, "previous");
			var attempts = 0;
			IasModTransaction.PublishSnapshot(source, target, (from, to) =>
			{
				if (++attempts == 1) throw new UnauthorizedAccessException();
				Directory.Move(from, to);
			});
			Assert.Equal(2, attempts);
			Directory.CreateDirectory(source);
			Assert.Throws<UnauthorizedAccessException>(() => IasModTransaction.PublishSnapshot(source, target,
				(_, _) => { attempts++; throw new UnauthorizedAccessException(); }));
			Assert.Equal(3, attempts);
			Assert.True(Directory.Exists(target));
		}
		finally { root.Delete(true); }
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReadyPartsFromOneFolderCommitTogether(bool broken)
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = _ => new("", "ready");
		var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "parts")).FullName;
		var id = Guid.NewGuid();
		foreach (var part in new[] { "head", "body" })
		{
			using var zip = ZipFile.Open(Path.Combine(folder, part + ".zip"), ZipArchiveMode.Create);
			Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = broken ? id : Guid.NewGuid(), Name = part }));
			Write(zip, "a7c4c9d700000000.patch_0", part);
		}
		var before = fixture.DeployCalls;
		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [folder],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		Assert.Equal(!broken, result.Success);
		Assert.Equal(before + (broken ? 0 : 1), fixture.DeployCalls);
		var roles = fixture.Service.ReadOfficialRoles(await fixture.Service.LoadModsAsync(default), default);
		Assert.Equal(broken ? 0 : 2, roles.Count);
		Assert.All(roles, role => Assert.True(role.Enabled));
	}

	[Fact]
	public async Task MaterialPairingRequiresAnExternalUnitBindingAndOnlyMaterialAssets()
	{
		using var fixture = await Fixture.CreateAsync();
		var template = Path.Combine(fixture.Root, "123456789abcdef0.patch_0");
		var header = new byte[72];
		BitConverter.GetBytes(0xF0000011u).CopyTo(header, 0);
		File.WriteAllBytes(template, header);
		var unit = new byte[144];
		BitConverter.GetBytes(128).CopyTo(unit, 112);
		BitConverter.GetBytes(1).CopyTo(unit, 128);
		BitConverter.GetBytes(4711UL).CopyTo(unit, 136);
		var model = await Package("model", 0xe0a48d0be9a7453f, 6, unit);
		var match = await Package("provider", 0xeac0b497876adedf, 4711, [1]);
		var unrelated = await Package("unrelated", 0xeac0b497876adedf, 4712, [1]);
		var other = await Package("other", 0xe0a48d0be9a7453f, 4711, unit);
		Assert.True(await IasReadyMaterials.MatchesAsync(model, match, default));
		Assert.False(await IasReadyMaterials.MatchesAsync(model, unrelated, default));
		Assert.False(await IasReadyMaterials.MatchesAsync(model, other, default));

		async Task<string> Package(string name, ulong type, ulong id, byte[] data)
		{
			var path = Directory.CreateDirectory(Path.Combine(fixture.Root, name)).FullName;
			File.WriteAllText(Path.Combine(path, "manifest.json"), """{"Options":[{"Include":["Data"]}]}""");
			await new HD2ModAdaptation.PatchReconstruction.PatchArchiveWriter().WriteAsync(template,
				Path.Combine(path, "Data"), [], [new(new(type, id), data, [], [])]);
			return path;
		}
	}

	[Fact]
	public async Task LocalSplitReadyPackages()
	{
		if (Environment.GetEnvironmentVariable("HD2_SPLIT_READY_ROOT") is not { } root) return;
		var airi = Path.Combine(root, "Airi初代战斗员");
		var parts = Path.Combine(root, "ramune幽灵换b08");
		await VerifyReadyDeploymentAsync([Directory.GetFiles(airi, "*IAS*.zip").Single(), airi, airi,
			Directory.GetFiles(parts, "*头盔*.zip").Single(), parts, parts], 3,
			Directory.GetFiles(airi).Concat(Directory.GetFiles(parts)));
	}

	[Fact]
	public async Task LocalReadyWithPrerequisiteFirst()
	{
		if (Environment.GetEnvironmentVariable("HD2_READY_PREREQUISITE_ZIP") is not { } zip) return;
		await VerifyReadyDeploymentAsync([zip, zip], 1, [zip]);
	}

	private static async Task VerifyReadyDeploymentAsync(string[] inputs, int expectedRoles, IEnumerable<string> archives)
	{
		using var fixture = await Fixture.CreateAsync();
		var bootstrap = WriteBootstrap(fixture.Root);
		using (var zip = ZipFile.Open(bootstrap, ZipArchiveMode.Update))
		{
			zip.GetEntry("9ba626afa44a3aa3.patch_0")!.Delete();
			WriteEmptyPatch(zip, "9ba626afa44a3aa3.patch_0");
		}
		await fixture.Service.DeployOfficialBootstrapAsync(bootstrap, (_, _, _) => Task.FromResult(false), default);
		var client = Environment.GetEnvironmentVariable("HD2_READY_CLIENT") ??
			Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "HD2 IAS");
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http,
			getOfficialDirectory: () => client);
		var worker = new IasProcessWorker(Environment.GetEnvironmentVariable("HD2_SPLIT_WORKER")!, fixture.Root);
		var service = new IasDeploymentService(fixture.Paths, fixture.Game, fixture.Http, worker, () => false);
		foreach (var path in inputs)
		{
			var result = await module.AddInOfficialModeAsync(service, fixture.Paths, [path],
				new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
			Assert.True(result.Success && result.Warnings.Count == 0, path + result.Message + string.Join(";", result.Warnings));
		}
		var roles = service.ReadOfficialRoles(await service.LoadModsAsync(default), default);
		Assert.Equal(expectedRoles, roles.Count);
		Assert.All(roles, role => Assert.True(role.Enabled));
		foreach (var zipPath in archives)
		{
			using var zip = ZipFile.OpenRead(zipPath);
			foreach (var file in zip.Entries.Where(entry => entry.Length > 0 && IasPackageDetector.IsPatch(entry.Name)))
			{
				using var stream = file.Open();
				var hash = SHA256.HashData(stream);
				Assert.True(Directory.EnumerateFiles(Path.Combine(fixture.Game, "data"), "*", SearchOption.AllDirectories)
					.Any(candidate => new FileInfo(candidate).Length == file.Length && Hash(candidate).SequenceEqual(hash)), file.FullName);
			}
		}
		static byte[] Hash(string path)
		{
			using var input = File.OpenRead(path);
			return SHA256.HashData(input);
		}
	}

	[Theory]
	[InlineData(0, "缺少 IAS 配套包（.hd2irpack.zip），请和主包一起拖进来。")]
	[InlineData(1, "这是 IAS 配套包（hd2irpack），需要和同一个 Mod 的主包一起拖进来。")]
	public async Task IasPageReportsWhichHalfIsMissingWithoutAddingARole(int part, string hint)
	{
		using var fixture = await Fixture.CreateAsync();
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http, isGameRunning: () => false);
		var result = await module.AddAsync([fixture.Pair[part]], new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default);

		Assert.False(result.Success);
		Assert.Equal(hint, result.Message);
		Assert.Empty(fixture.Service.GetRoles());
		Assert.Single((await fixture.Service.LoadModsAsync(default)).Nodes);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task IasPageAddsPairedArchivesWithoutAHalfDropHint(bool combined)
	{
		using var fixture = await Fixture.CreateAsync();
		var inputs = fixture.Pair;
		if (combined)
		{
			var bundle = Path.Combine(fixture.Root, "pair.zip");
			using var zip = ZipFile.Open(bundle, ZipArchiveMode.Create);
			foreach (var path in inputs) zip.CreateEntryFromFile(path, Path.GetFileName(path));
			inputs = [bundle];
		}
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http);
		var result = await module.AddDroppedAsync(fixture.Service, fixture.Paths, inputs,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.Empty(result.Warnings);
		Assert.Single(fixture.Service.GetRoles());
	}

	[Theory]
	[InlineData("miku.gma")]
	[InlineData("luo.pmx.zip")]
	public async Task IasPageRoutesSourceModelsIntoTheVpkStyleConversionInsteadOfSkippingThem(string name)
	{
		using var fixture = await Fixture.CreateAsync();
		// 空的缓存 SDK：底子查询失败，说明源模型走了和求生 VPK 一样的“先找底子”流程，没有被当作不支持的文件跳过。
		Directory.CreateDirectory(Path.Combine(fixture.Ias, "dependencies", $"aqsdk-{IasAqSdk.Revision}"));
		var path = Path.Combine(fixture.Root, name);
		if (name.EndsWith(".zip", StringComparison.Ordinal))
		{
			using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
			using var stream = zip.CreateEntry("luo/model.pmx").Open();
			stream.WriteByte(1);
		}
		else WriteEmptyGma(path);
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http);
		var result = await module.AddDroppedAsync(fixture.Service, fixture.Paths, [path],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.False(result.Success);
		Assert.StartsWith($"添加「{name}」失败：", result.Message);
		Assert.DoesNotContain(result.Warnings, warning => warning.Contains("已跳过不支持的文件"));
		Assert.Empty(fixture.Service.GetRoles());
	}

	[Theory]
	[InlineData("ordinary.zip")]
	[InlineData("main")]
	public async Task IasPageKeepsOrdinaryPatchConversionForInputsWithoutAnExplicitMainName(string name)
	{
		using var fixture = await Fixture.CreateAsync();
		// 空的缓存 SDK 让普通转换在读取目标时失败，不下载依赖或启动生成器。
		Directory.CreateDirectory(Path.Combine(fixture.Ias, "dependencies", $"aqsdk-{IasAqSdk.Revision}"));
		var path = Path.Combine(fixture.Root, name);
		if (name.EndsWith(".zip", StringComparison.Ordinal))
			File.Copy(fixture.Pair[0], path);
		else
			ZipFile.ExtractToDirectory(fixture.Pair[0], path);
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http, isGameRunning: () => false);
		var result = await module.AddAsync([path], new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default);

		Assert.False(result.Success);
		Assert.StartsWith("添加「", result.Message);
		Assert.Contains("」失败：", result.Message);
		Assert.Empty(fixture.Service.GetRoles());
	}
#endif

#if WINDOWS
	// ---- IAS 2.0 模式拖入 ----

	private static async Task<(HD2ModManager.Services.Ias.IasModuleService Module, string Client)> OfficialAsync(Fixture fixture)
	{
		await fixture.Service.DeployOfficialBootstrapAsync(WriteBootstrap(fixture.Root), (_, _, _) => Task.FromResult(false), default);
		fixture.Worker.Requests.Clear();
		var client = Directory.CreateDirectory(Path.Combine(fixture.Root, "client")).FullName;
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http,
			getOfficialDirectory: () => client)
		{
			// 测试机上没有 Generator / AQ SDK：打包链路由这个接缝代替，每次给一份新的主包 + 配套包。
			OfficialPackaging = (request, _) =>
			{
				fixture.Packaged.Add(request);
				var directory = Directory.CreateDirectory(Path.Combine(fixture.Root, "packaged-" + Guid.NewGuid().ToString("N"))).FullName;
				var main = Path.Combine(directory, "IAS_MainMod.zip");
				var companion = Path.Combine(directory, "IAS_Companion.hd2irpack.zip");
				using (var zip = ZipFile.Open(main, ZipArchiveMode.Create))
					Write(zip, "a7c4c9d700000000.patch_0", "packaged-" + request.Name);
				using (var zip = ZipFile.Open(companion, ZipArchiveMode.Create))
					Write(zip, "mod_group.json", JsonSerializer.Serialize(new { name = request.Name, id = "packaged-" + request.Name }));
				return Task.FromResult(new HD2SourceMigration.IasPackaging.IasPackagingResult(main, companion, Guid.NewGuid(),
					request.Name, ["打包警告"], []));
			}
		};
		return (module, client);
	}

	private static string WriteOrdinaryMod(Fixture fixture, string name)
	{
		var path = Path.Combine(fixture.Root, name);
		File.Copy(fixture.Pair[0], path, overwrite: true);
		return path;
	}

	private static string[] OfficialNotes(LibrarySnapshot snapshot) =>
		snapshot.Nodes.Values.Select(node => node.Metadata.Notes ?? "").ToArray();

	[Fact]
	public async Task OfficialDropOfAnIasPairRegistersALibraryRoleAndConvertsItWithItsCompanion()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, client) = await OfficialAsync(fixture);
		const string warning = "IAS 旧角色适配已跳过：convert.py 的入口锚点缺失。";
		fixture.Worker.ConvertWarning = warning;

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, fixture.Pair,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.Contains(warning, result.Warnings);
		var conversion = Assert.Single(fixture.Worker.Conversions);
		Assert.NotNull(conversion.Companion);
		Assert.Equal(client, Assert.Single(fixture.Worker.Requests, request => request.Command == "convert-official-role").Components);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.Equal("IAS 原包", fixture.Service.ReadRoleOrigin(role.SourceId));
		Assert.True(role.Converted);
		Assert.True(role.Enabled);
		// 库里有：引导包、登记的 1.x 形角色（带配套包）、转换出的 2.0 包。
		Assert.Equal(3, snapshot.Nodes.Count);
		Assert.Contains(snapshot.Nodes.Values, node => node.Metadata.Notes?.StartsWith("[IAS 角色]", StringComparison.Ordinal) == true);
		// 不碰 IAS 1.x：没有登记、没有 1.x worker 命令。
		Assert.Empty(fixture.Service.GetRoles());
		Assert.DoesNotContain(fixture.Worker.Requests, request => request.Command is "import" or "set-enabled" or "regenerate");
		Assert.Empty(fixture.Packaged);
	}

	[Fact]
	public async Task OfficialDropOfAnOrdinaryModImportsItAndConvertsWithoutACompanion()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = _ => new("", "ordinary");

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [WriteOrdinaryMod(fixture, "armor.zip")],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.Null(Assert.Single(fixture.Worker.Conversions).Companion);
		Assert.Empty(fixture.Packaged);
		Assert.Single(fixture.Worker.Inspected);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.True(role.Converted && role.Enabled);
		// 原普通 Mod 留在库里作为转换源：引导包 + 原 Mod + 2.0 包。
		Assert.Equal(3, snapshot.Nodes.Count);
		Assert.Equal("armor", snapshot.Nodes[new(role.SourceId)].Metadata.Name);
	}

	private static IasWorkerResponse NeedsChoice() => new(false, Error: "IAS worker 失败", ErrorKind: IasWorkerErrorKind.OptionsRequired,
		Value: JsonSerializer.Serialize(new IasOptionsRequest("包内有多个贴图分辨率，请选择一个进行转换。",
			[new("0", "4K", ["1"]), new("1", "8K", ["0"])])));

	[Fact]
	public async Task OfficialRoleConversionAsksForOptionsAndRetriesWithTheChoice()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, client) = await OfficialAsync(fixture);
		fixture.Worker.ConvertResponse = inputs => inputs.Branches is null ? NeedsChoice() : null;
		IasOptionPrompt? shown = null;
		fixture.Service.OptionChooser = (prompt, _) => { shown = prompt; return Task.FromResult<string[]?>(["1"]); };

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, fixture.Pair,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.Equal(["8K", "4K"], shown!.Options.Select(option => option.Name).Reverse());
		Assert.False(shown.Retry);
		Assert.Equal([null, "1"], fixture.Worker.Conversions.Select(item => item.Branches?.SingleOrDefault()));
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.Contains(role.SourceId.ToString("N"), File.ReadAllText(Path.Combine(fixture.Paths.IasDirectory, "library", "role-selection.json")));

		// 再次启用沿用记下的选择，不再询问。
		shown = null;
		await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, false, client, default);
		await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, true, client, default);
		Assert.Null(shown);
	}

	[Fact]
	public async Task ReenablingOfficialIasRestoresRolesThatWereEnabledBeforeDisabling()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, fixture.Pair,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		Assert.True(result.Success, result.Message);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(await fixture.Service.LoadModsAsync(default), default));
		Assert.True(role.Enabled);

		await fixture.Service.SetOfficialBootstrapEnabledAsync(false, default);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		Assert.False(Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default)).Enabled);

		await fixture.Service.SetOfficialBootstrapEnabledAsync(true, default);
		snapshot = await fixture.Service.LoadModsAsync(default);
		var entries = IasDeploymentService.Active(snapshot)!.Entries.Select(entry => entry.NodeId).ToArray();
		Assert.Contains(fixture.Service.FindOfficialBootstrap(snapshot)!.Value, entries);
		Assert.True(Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default)).Enabled);
		Assert.False(File.Exists(Path.Combine(fixture.Paths.IasDirectory, "library", "suspended-roles.json")));

		// 停用前就是关着的角色，重新启用后仍然关着。
		await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, false, null, default);
		await fixture.Service.SetOfficialBootstrapEnabledAsync(false, default);
		await fixture.Service.SetOfficialBootstrapEnabledAsync(true, default);
		snapshot = await fixture.Service.LoadModsAsync(default);
		Assert.False(Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default)).Enabled);
	}

	[Fact]
	public async Task OfficialRoleConversionSkippedByTheUserLeavesNoRole()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.ConvertResponse = inputs => inputs.Branches is null ? NeedsChoice() : null;
		fixture.Service.OptionChooser = (_, _) => Task.FromResult<string[]?>(null);

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => module.AddInOfficialModeAsync(fixture.Service, fixture.Paths,
			fixture.Pair, new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null));

		var snapshot = await fixture.Service.LoadModsAsync(default);
		Assert.DoesNotContain(fixture.Service.ReadOfficialRoles(snapshot, default), role => role.Converted);
	}

	[Fact]
	public async Task OfficialRoleConversionNeedingOptionsWithoutAPromptFailsWithTheReason()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.ConvertResponse = inputs => inputs.Branches is null ? NeedsChoice() : null;

		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => module.AddInOfficialModeAsync(fixture.Service,
			fixture.Paths, fixture.Pair, new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null));

		Assert.Contains("贴图分辨率", error.Message);
	}

	[Fact]
	public void OptionGroupsPutMutuallyExclusiveOptionsTogetherAndLeaveTheRestAsChecks()
	{
		var groups = IasOptionGroups.Split([new("0", "4K", ["1"]), new("1", "8K", ["0"]), new("2", "金属边框")]);

		Assert.Equal(2, groups.Count);
		Assert.True(IasOptionGroups.IsExclusive(groups[0]));
		Assert.Equal(["4K", "8K"], groups[0].Select(option => option.Name));
		Assert.False(IasOptionGroups.IsExclusive(groups[1]));
	}

	[Fact]
	public async Task ModelEditAppliesRestoresAndCreatesDisabledCopy()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		var service = fixture.Service;
		var source = (await service.RegisterOfficialLibraryRoleAsync(fixture.Pair, "Test", default, origin: "PMX")).ModId;
		await service.SetOfficialRoleEnabledAsync(source, true, client, default);
		Task<IasPhysicsRevision> Read() => service.ReadPhysicsSourceAsync(source, default);
		var first = await Read();
		Assert.False(first.CanRestore);
		static IasPhysicsWriter Change(string text) => async (files, stage, token) =>
		{
			var output = Path.Combine(stage, "candidate");
			await File.WriteAllTextAsync(output, text, token);
			return new Dictionary<string,string> { [files[0]] = output };
		};
		var original = File.ReadAllBytes(first.Files[0]);
		await service.ChangeModelAsync(first, Change("edit"), null, default,
			new IasHairSettings(.65f,.24f,[123,456],[789]));
		var edited = await Read();
		Assert.NotNull(edited.Hair);
		Assert.Equal(.65f,edited.Hair.Front);
		Assert.Equal(new ulong[]{123,456},edited.Hair.FrontTextures);
		Assert.Equal(new ulong[]{789},edited.Hair.BackTextures);
		Assert.True(edited.CanRestoreModel);
		Assert.False(edited.CanRestore);
		Assert.Equal("edit", File.ReadAllText(first.Files[0]));
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.ChangeModelAsync(first, Change("old"), null, default));
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.ChangeModelAsync(edited, null, null, default));
		fixture.FailProfileDeploy = false;
		Assert.Equal(edited.Revision, (await Read()).Revision);
		await service.ChangeModelAsync(edited, null, null, default);
		Assert.Equal(original, File.ReadAllBytes(first.Files[0]));
		Assert.False((await Read()).CanRestoreModel);
		Assert.Null((await Read()).Hair);
		await service.ChangeModelAsync(await Read(), Change("copy"), "Edited", default);
		var roles = service.ReadOfficialRoles(await service.LoadModsAsync(default), default);
		var copy = Assert.Single(roles, r=>r.SourceId!=source && r.Converted);
		Assert.False(copy.Enabled);
		Assert.Equal("Edited", copy.Mod.Metadata.Name);
		Assert.Equal("copy", File.ReadAllText((await service.ReadPhysicsSourceAsync(copy.SourceId,default)).Files[0]));
		Assert.Equal(first.Revision, (await Read()).Revision);
	}

	[Fact]
	public async Task PhysicsEditIsBoundToTheWholeProductAndUndoSurvivesFailedDeployment()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		var service = fixture.Service;
		var source = (await service.RegisterOfficialLibraryRoleAsync(fixture.Pair, "Test", default, origin: "PMX")).ModId;
		await service.SetOfficialRoleEnabledAsync(source, true, client, default);
		Task<IasPhysicsRevision> Read() => service.ReadPhysicsSourceAsync(source, default);
		var first = await Read();
		Assert.False(first.CanRestore);
		static IasPhysicsWriter Change(string text) => async (files, stage, token) =>
		{
			var output = Path.Combine(stage, "candidate");
			await File.WriteAllTextAsync(output, text, token);
			return new Dictionary<string,string> { [files[0]] = output };
		};
		var original = File.ReadAllBytes(first.Files[0]);
		await service.ChangePhysicsAsync(first, IasPhysicsEdit.Apply, Change("v1"), default);
		var second = await Read();
		Assert.True(second.CanUndo && second.CanRestore);
		Assert.Equal(first.Product, second.Product);
		Assert.NotEqual(first.Revision, second.Revision);
		await Assert.ThrowsAsync<InvalidOperationException>(() =>
			service.ChangePhysicsAsync(first, IasPhysicsEdit.Apply, Change("stale"), default));
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() =>
			service.ChangePhysicsAsync(second, IasPhysicsEdit.Apply, Change("failed"), default));
		fixture.FailProfileDeploy = false;
		Assert.Equal(second.Revision, (await Read()).Revision);
		Assert.True((await Read()).CanUndo);
		await service.ChangePhysicsAsync(second, IasPhysicsEdit.Apply, Change("v2"), default);
		await service.ChangePhysicsAsync(await Read(), IasPhysicsEdit.Undo, null, default);
		var undone = await Read();
		Assert.False(undone.CanUndo);
		Assert.True(undone.CanRestore);
		Assert.Equal("v1", File.ReadAllText(first.Files[0]));
		await service.ChangePhysicsAsync(undone, IasPhysicsEdit.Restore, null, default);
		Assert.Equal(original, File.ReadAllBytes(first.Files[0]));
		Assert.Equal(first.Revision, (await Read()).Revision);
		Assert.False((await Read()).CanRestore);
	}

	[Fact]
	public async Task ReplacingOrUninstallingTheProductDropsOnlyItsOwnHistoryOnSuccess()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		var service = fixture.Service;
		var source = (await service.RegisterOfficialLibraryRoleAsync(fixture.Pair, "Test", default, origin: "PMX")).ModId;
		await service.SetOfficialRoleEnabledAsync(source, true, client, default);
		var history = Path.Combine(fixture.Paths.IasDirectory, "physics-history", source.ToString("N"));
		var other = Directory.CreateDirectory(Path.Combine(fixture.Paths.IasDirectory, "physics-history",
			Guid.NewGuid().ToString("N"))).FullName;
		async Task<IasPhysicsRevision> Apply()
		{
			var v = await service.ReadPhysicsSourceAsync(source, default);
			await service.ChangePhysicsAsync(v, IasPhysicsEdit.Apply, async (files, stage, ct) =>
			{
				var output = Path.Combine(stage, "candidate");
				await File.WriteAllTextAsync(output, "new physics", ct);
				return new Dictionary<string,string> { [files[0]] = output };
			}, default);
			Assert.True(Directory.Exists(history));
			return await service.ReadPhysicsSourceAsync(source, default);
		}
		var old = await Apply();
		await service.SetOfficialRoleEnabledWithDiagnosticAsync(source, true, client, default, rebuildProduct: old.Product);
		Assert.False(Directory.Exists(history));
		var current = await Apply();
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.RemoveOfficialRoleAsync(source, default));
		fixture.FailProfileDeploy = false;
		Assert.True((await service.ReadPhysicsSourceAsync(source, default)).CanRestore);
		Assert.Equal(current.Revision, (await service.ReadPhysicsSourceAsync(source, default)).Revision);
		await service.RemoveOfficialRoleAsync(source, default);
		Assert.False(Directory.Exists(history));
		Assert.True(Directory.Exists(other));
	}

	[Fact]
	public async Task RebuildReviewsStagedFilesBeforePublishAndCanRestoreTheFreshPhysicalBaseline()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		var service = fixture.Service;
		var source = (await service.RegisterOfficialLibraryRoleAsync(fixture.Pair, "Test", default, origin: "求生 VPK")).ModId;
		await service.SetOfficialRoleEnabledAsync(source, true, client, default);
		await service.SetOfficialRoleEnabledAsync(source, false, client, default);
		var first = await service.ReadPhysicsSourceAsync(source, default);
		var calls = fixture.DeployCalls;
		await Assert.ThrowsAsync<OperationCanceledException>(() =>
			service.SetOfficialRoleEnabledWithDiagnosticAsync(source, true, client, default,
				rebuildProduct: first.Product, rebuildPhysics: (_,_,_) => throw new OperationCanceledException()));
		Assert.Equal(first.Revision, (await service.ReadPhysicsSourceAsync(source, default)).Revision);
		byte[]? fresh = null;
		await service.SetOfficialRoleEnabledWithDiagnosticAsync(source, true, client, default,
			rebuildProduct: first.Product, rebuildPhysics: async (files, stage, token) =>
			{
				Assert.DoesNotContain(files[0], first.Files);
				fresh = await File.ReadAllBytesAsync(files[0], token);
				var output = Path.Combine(stage, "replayed");
				await File.WriteAllTextAsync(output, "reviewed", token);
				return new Dictionary<string,string> { [files[0]] = output };
			});
		var reviewed = await service.ReadPhysicsSourceAsync(source, default);
		Assert.True(reviewed.CanRestore);
		Assert.Equal("reviewed", File.ReadAllText(reviewed.Files[0]));
		await service.ChangePhysicsAsync(reviewed, IasPhysicsEdit.Restore, null, default);
		Assert.Equal(fresh, File.ReadAllBytes(reviewed.Files[0]));
		Assert.Equal(calls, fixture.DeployCalls);
	}

	[Fact]
	public async Task RawRebuildReplacesPairAndProductTogether()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		void Marker(string archive, string id)
		{
			using var zip = ZipFile.Open(fixture.Pair[1], ZipArchiveMode.Update);
			zip.GetEntry("mod_group.json")!.Delete();
			Write(zip, "mod_group.json", JsonSerializer.Serialize(new { name = "Sample", id, archive }));
		}
		const string original = "a7c4c9d700000000";
		Marker(original, "old");
		var registered = await fixture.Service.RegisterOfficialLibraryRoleAsync(fixture.Pair, "Sample", default, origin: "PMX");
		await fixture.Service.SetOfficialRoleEnabledAsync(registered.ModId, true, client, default);
		async Task<IasOfficialRole> Role() => Assert.Single(fixture.Service.ReadOfficialRoles(await fixture.Service.LoadModsAsync(default), default));
		var before = await Role();
		Task Replace() => fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(before.SourceId, true, client, default,
			rebuildProduct: before.Mod.Id.Value, replacement: new(fixture.Pair[0], fixture.Pair[1], "PMX"));
		Marker("0123456789abcdef", "wrong");
		Assert.Contains("护甲", (await Record.ExceptionAsync(Replace))?.Message);
		Marker(original, "fresh");
		var applied = new List<string>();
		fixture.Service.ApplyAnimeRendering = (_,_,_) => RecordSetting(applied,"anime");
		fixture.Service.FitConvertedEquipment = (_,_,_) => RecordSetting(applied,"gear");
		fixture.Worker.ConvertFailure = _ => "转换失败";
		Assert.NotNull(await Record.ExceptionAsync(Replace));
		Assert.Equal(before.Mod.Id, (await Role()).Mod.Id);
		fixture.Worker.ConvertFailure = null;
		await Replace();
		Assert.Equal(new[]{"anime","gear"},applied);
		var after = await Role();
		Assert.Equal(before.SourceId, after.SourceId);
		Assert.True(after.Enabled);
		// 来源没有勾选时只跳过渲染，其他处理照常。
		var asked = new List<string?>();
		fixture.Service.RendersOrigin = origin => { asked.Add(origin); return false; };
		applied.Clear();
		await fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(after.SourceId, true, client, default,
			rebuildProduct: after.Mod.Id.Value);
		Assert.Equal(new[]{"gear"},applied);
		Assert.Equal(new[]{"PMX"},asked);
		after = await Role();
		var stage = Path.Combine(fixture.Root, "verify-raw");
		await fixture.Service.StageOfficialSourceAsync(after.SourceId, stage, default);
		Assert.Contains("fresh", File.ReadAllText(Path.Combine(stage, "companion", "mod_group.json")));
	}

	[Fact]
	public void RenderSourcesCoverEveryFormatAndKeepDefaults()
	{
		var none = new Dictionary<string,bool>();
		foreach (var file in new[]{"a.pmx.zip","a.blend","a.BLEND","a.glb","a.fbx","a.vrm","a.unitypackage","a.rar"})
			Assert.True(IasRenderSources.Applies(none,IasPackageDetector.DescribeSourceFormat(file)),file);
		foreach (var file in new[]{"a.vpk","a.gma"})
			Assert.False(IasRenderSources.Applies(none,IasPackageDetector.DescribeSourceFormat(file)),file);
		foreach (var origin in new[]{"VRChat","源模型目录",IasDeploymentService.OrdinaryOrigin,"普通 Mod"}) Assert.True(IasRenderSources.Applies(none,origin),origin);
		foreach (var origin in new[]{"GMod 散装","IAS 原包",IasDeploymentService.ReadyOrigin,null}) Assert.False(IasRenderSources.Applies(none,origin),origin);
		var changes = new Dictionary<string,bool>{["l4d2"]=true,["pmx"]=false};
		Assert.True(IasRenderSources.Applies(changes,"求生 VPK"));
		Assert.False(IasRenderSources.Applies(changes,"PMX"));
		Assert.True(IasRenderSources.Applies(changes,"VRM"));
		var blender = IasPackageDetector.DescribeSourceFormat("a.blend");
		Assert.True(IasRenderSources.Applies(changes,blender));
		Assert.False(IasRenderSources.Applies(new Dictionary<string,bool> { ["blender"] = false },blender));
		Assert.Equal(IasRenderSources.All.Count,IasRenderSources.All.Select(s=>s.Key).Distinct().Count());
	}

	private static Task<IReadOnlyDictionary<string,string>> RecordSetting(List<string> calls,string name)
	{
		calls.Add(name);
		return Task.FromResult<IReadOnlyDictionary<string,string>>(new Dictionary<string,string>());
	}

	[Fact]
	public async Task RebuildUsesStoredSourceEvenOnSameVersionAndPreservesActivation()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		var added = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, fixture.Pair,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		Assert.True(added.Success, added.Message);
		async Task<IasOfficialRole> Role() => Assert.Single(fixture.Service.ReadOfficialRoles(await fixture.Service.LoadModsAsync(default), default));
		var first = await Role();
		await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(
			first.SourceId, true, client, default, rebuildProduct: Guid.NewGuid()));
		Assert.Single(fixture.Worker.Conversions);
		var applied = new List<string>();
		fixture.Service.ApplyAnimeRendering = (_,_,_) => RecordSetting(applied,"anime");
		fixture.Service.FitConvertedEquipment = (_,_,_) => RecordSetting(applied,"gear");
		foreach (var enabled in new[] { true, false })
		{
			if (!enabled) await fixture.Service.SetOfficialRoleEnabledAsync(first.SourceId, false, client, default);
			var current = await Role();
			var result = await fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(current.SourceId, true,
				client, default, rebuildProduct: current.Mod.Id.Value);
			Assert.Contains("重构", result.Message);
			Assert.Equal(new[]{"anime","gear"},applied);
			applied.Clear();
			var after = await Role();
			Assert.Equal(first.SourceId, after.SourceId);
			Assert.Equal(enabled, after.Enabled);
		}
		Assert.Equal(3, fixture.Worker.Conversions.Count);
		var saved = await Role();
		fixture.Worker.ConvertFailure = _ => "模拟重构失败";
		var failure = await Record.ExceptionAsync(() => fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(
			saved.SourceId, true, client, default, rebuildProduct: saved.Mod.Id.Value));
		Assert.Contains("模拟重构失败", failure?.Message);
		var retained = await Role();
		Assert.Equal(saved.Mod.Id, retained.Mod.Id);
		Assert.False(retained.Enabled);
	}

	[Fact]
	public async Task OfficialRoleConvertedByAnOlderClientIsReconvertedWhenEnabledAgain()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, client) = await OfficialAsync(fixture);
		fixture.Worker.OfficialLayout = true;
		// 版本只读 exe 的产品版本；测试用两个版本不同的程序集顶替客户端 exe。
		var exe = Path.Combine(client, "HD2综合护甲系统.exe");
		File.Copy(typeof(HD2ModCore.Ias.IasDeploymentService).Assembly.Location, exe, overwrite: true);
		var older = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion!.Split('+')[0];

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, fixture.Pair,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		Assert.True(result.Success, result.Message);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, false, client, default);

		// 同版本客户端再次启用：沿用成品，不再转换。
		await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, true, client, default);
		Assert.Single(fixture.Worker.Conversions);
		await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, false, client, default);

		// 客户端升级后再启用：从原模型重新转换，旧成品被换掉，仍然只有一个角色。
		File.Copy(typeof(System.Text.Json.JsonSerializer).Assembly.Location, exe, overwrite: true);
		var newer = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion!.Split('+')[0];
		Assert.NotEqual(older, newer);
		var message = await fixture.Service.SetOfficialRoleEnabledAsync(role.SourceId, true, client, default);

		Assert.Contains("重新转换", message);
		Assert.Equal(2, fixture.Worker.Conversions.Count);
		snapshot = await fixture.Service.LoadModsAsync(default);
		var after = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.True(after.Converted && after.Enabled);
		Assert.Equal(role.SourceId, after.SourceId);
	}

	[Fact]
	public async Task OfficialOrdinaryModFallsBackToTheCompanionPackagingWhenTheConverterNeedsARigPack()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = _ => new("", "ordinary");
		fixture.Worker.ConvertFailure = inputs => inputs.Companion is null ? "无法从原装备匹配模型骨骼，请选择配套 IAS 骨骼包" : null;

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [WriteOrdinaryMod(fixture, "armor.zip")],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.Equal(2, fixture.Worker.Conversions.Count);
		Assert.Null(fixture.Worker.Conversions[0].Companion);
		Assert.NotNull(fixture.Worker.Conversions[1].Companion);
		var request = Assert.Single(fixture.Packaged);
		Assert.Equal("PatchMod", request.Kind.ToString());
		Assert.Contains(result.Warnings, warning => warning.Contains("改用 IAS 打包"));
		var snapshot = await fixture.Service.LoadModsAsync(default);
		Assert.True(Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default)).Converted);
		// 试官方「普通替换」时导入的原 Mod 已清掉：引导包 + 登记的角色 + 2.0 包。
		Assert.Equal(3, snapshot.Nodes.Count);
	}

	[Fact]
	public async Task OfficialModelPatchesSkipTheOrdinaryAttemptAndPackageDirectly()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = _ => new("", "model");

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [WriteOrdinaryMod(fixture, "model.zip")],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.NotNull(Assert.Single(fixture.Worker.Conversions).Companion);
		Assert.Single(fixture.Packaged);
	}

	[Fact]
	public async Task OfficialUnsupportedModReportsTheInspectorReasonAndLeavesTheLibraryAlone()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = _ => new("", "unsupported", "未找到可识别的护甲部件。");

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [WriteOrdinaryMod(fixture, "weapon.zip")],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.False(result.Success);
		Assert.Contains("未找到可识别的护甲部件。", result.Message);
		Assert.Empty(fixture.Worker.Conversions);
		Assert.Single((await fixture.Service.LoadModsAsync(default)).Nodes);
	}

	[Fact]
	public async Task OfficialReadyPackageIsImportedAsAnAlreadyConvertedRoleAndEnabled()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = _ => new("", "ready");
		var ready = Path.Combine(fixture.Root, "ready.zip");
		var id = Guid.NewGuid();
		using (var zip = ZipFile.Open(ready, ZipArchiveMode.Create))
		{
			Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = id, Name = "Ready" }));
			Write(zip, "a7c4c9d700000000.patch_0", "ready-patch");
		}

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [ready],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		Assert.Empty(fixture.Worker.Conversions);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.True(role.Converted && role.Enabled);
		Assert.Equal(role.Mod.Id.Value, role.SourceId);
		Assert.StartsWith($"[IAS 2.0 角色 {role.SourceId:N}]", role.Mod.Metadata.Notes);

		// 再拖一次同一个成品包只是启用，不重复导入也不报错。
		var again = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [ready],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		Assert.True(again.Success, again.Message);
		Assert.Equal(2, (await fixture.Service.LoadModsAsync(default)).Nodes.Count);
	}

	[Theory]
	[InlineData("miku.gma", "SourceModel")]
	[InlineData("luo.pmx.zip", "SourceModel")]
	public async Task OfficialSourceModelsGoThroughPackagingThenTheSharedRegisterAndConvertStep(string name, string kind)
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		var path = Path.Combine(fixture.Root, name);
		if (name.EndsWith(".zip", StringComparison.Ordinal))
		{
			using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
			using var stream = zip.CreateEntry("luo/model.pmx").Open();
			stream.WriteByte(1);
		}
		else WriteEmptyGma(path);

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [path],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		var request = Assert.Single(fixture.Packaged);
		Assert.Equal(kind, request.Kind.ToString());
		Assert.Equal(Path.GetFullPath(path), Path.GetFullPath(request.Input));
		Assert.NotNull(Assert.Single(fixture.Worker.Conversions).Companion);
		Assert.Contains("打包警告", result.Warnings);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.True(role.Converted && role.Enabled);
		Assert.Equal(Path.GetFileNameWithoutExtension(name.Replace(".pmx.zip", "")), snapshot.Nodes[new(role.SourceId)].Metadata.Name);
	}

	[Theory]
	[InlineData(1, false)]
	[InlineData(2, false)]
	[InlineData(2, true)]
	public async Task OfficialLooseGmodDropConvertsOnlyTheSelectedPlayerModel(int players, bool skip)
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		var path = Path.Combine(fixture.Root, "loose-gmod.zip");
		const string root = "外层/addon/";
		const string first = "models/player/default";
		const string second = "models/player/alternate";
		using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
		{
			var lua = $"player_manager.AddValidModel('Default', '{first}.mdl')\n" +
				"player_manager.AddValidHands('Default', 'models/hands.mdl', 0, '00000000')\n" +
				"-- player_manager.AddValidModel('Ignored', 'models/hands.mdl')\n";
			if (players == 2) lua += $"player_manager.AddValidModel('Alternate', '{second}.mdl')\n";
			Write(zip, root + "lua/autorun/register.lua", lua);
			foreach (var stem in new[] { first, second, "models/hands" })
				foreach (var ext in new[] { ".mdl", ".vvd", ".dx90.vtx" })
					Write(zip, root + stem + ext, "fixture");
		}
		IasOptionPrompt? shown = null;
		module.OptionChooser = (prompt, _) =>
		{
			shown = prompt;
			return Task.FromResult<string[]?>(skip ? null : [second + ".mdl"]);
		};
		Task<HD2ModManager.Services.Ias.IasOperationResult> AddAsync() => module.AddInOfficialModeAsync(fixture.Service,
			fixture.Paths, [path], new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		if (skip)
		{
			await Assert.ThrowsAnyAsync<OperationCanceledException>(AddAsync);
			Assert.Empty(fixture.Packaged);
			Assert.Empty(fixture.Worker.Conversions);
		}
		else
		{
			var result = await AddAsync();
			Assert.True(result.Success, result.Message);
			var request = Assert.Single(fixture.Packaged);
			Assert.Equal((players == 1 ? first : second) + ".mdl", request.ModelStem);
			Assert.Equal("loose-gmod", request.Name);
			Assert.False(Directory.Exists(request.Input));
		}
		if (players == 1) Assert.Null(shown);
		else
		{
			Assert.NotNull(shown);
			Assert.True(shown.SingleChoice);
			Assert.Equal([second + ".mdl", first + ".mdl"], shown.Options.Select(option => option.Key).ToArray());
		}
	}

	private static void WriteEmptyGma(string path)
	{
		using var writer = new BinaryWriter(File.Create(path));
		writer.Write("GMAD"u8);
		writer.Write((byte)3);
		writer.Write(0UL);
		writer.Write(0UL);
		writer.Write(0U); // Four empty null-terminated header fields.
		writer.Write(1U);
		writer.Write(0U);
		writer.Write(0U);
	}

	[Fact]
	public async Task OfficialOriginWriteErrorDoesNotUndoOrMisreportEnabledRole()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		Directory.CreateDirectory(Path.Combine(fixture.IasLibrary, "role-origins.json"));
		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, fixture.Pair,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.True(result.Success, result.Message);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.True(role.Enabled && role.Converted);
		Assert.True(snapshot.Nodes.ContainsKey(new(role.SourceId)));
		Assert.Null(fixture.Service.ReadRoleOrigin(role.SourceId));
		Assert.Empty(Directory.GetFiles(fixture.IasLibrary, "role-origins.json*.tmp"));
	}

	[Fact]
	public async Task OfficialConversionFailureKeepsTheConverterTextAndRemovesTheRegisteredEntry()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		fixture.Worker.ConvertFailure = _ => "转换失败：（model_profile.py 第 166 行）";
		var path = Path.Combine(fixture.Root, "miku.gma");
		WriteEmptyGma(path);

		var result = await module.AddInOfficialModeAsync(fixture.Service, fixture.Paths, [path],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);

		Assert.False(result.Success);
		Assert.Contains("model_profile.py 第 166 行", result.Message);
		Assert.StartsWith("添加「miku.gma」失败：", result.Message);
		Assert.Single((await fixture.Service.LoadModsAsync(default)).Nodes);
		Assert.False(File.Exists(Path.Combine(fixture.IasLibrary, "role-origins.json")));
	}

	[Fact]
	public async Task OrdinaryBundleWithoutGroupsCanRetryAfterRemovingAnAccessory()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		var folder = Path.Combine(fixture.Root, "bundle");
		foreach (var part in new[] { "a", "b", "c" })
		{
			var dir = Directory.CreateDirectory(Path.Combine(folder, part)).FullName;
			File.WriteAllText(Path.Combine(dir, "1234567890abcdef.patch_0"), part);
		}
		File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""
			{"Version":1,"Guid":"{{Guid.NewGuid()}}","Name":"Example","Options":[
			  {"Name":"Accessories","Include":["c"]},{"Name":"Set","Include":["a","b"]}]}
			""");
		var source = await fixture.Service.ImportLibraryModAsync(folder, "示例", default);
		var prompts = new List<IasOptionPrompt>();
		fixture.Service.OptionChooser = (prompt, _) =>
		{
			prompts.Add(prompt);
			Assert.Equal(["Accessories", "Set"], prompt.Options.Select(item => item.Name));
			return Task.FromResult<string[]?>(prompt.Retry ? [prompt.Options[1].Key] : [.. prompt.Options.Select(item => item.Key)]);
		};
		fixture.Worker.ConvertFailure = inputs =>
		{
			using var zip = ZipFile.OpenRead(inputs.Model);
			Assert.Equal(prompts.Count == 1 ? 3 : 2, zip.Entries.Count);
			return prompts.Count == 1 ? "这个包包含护甲外观以外的资源" : null;
		};
		await fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(source.ModId, true, client, default);
		Assert.Equal(2, prompts.Count);
		Assert.True(prompts[1].Retry);
		Assert.Equal(prompts[0].Options.Select(item => item.Key), prompts[1].Preselected);
	}

	[Theory]
	[InlineData(true, "avatar.zip")]
	[InlineData(true, "addon.gma")]
	[InlineData(true, "model.vpk")]
	[InlineData(false, "avatar.zip")]
	[InlineData(false, "addon.gma")]
	[InlineData(false, "model.vpk")]
	public async Task LibrarySourceDispatchUsesOriginalAlongsideOrdinaryPatches(bool official, string filename)
	{
		using var fixture = await Fixture.CreateAsync();
		var inspected = new List<IasInputContents>();
		var module = official ? (await OfficialAsync(fixture)).Module :
			new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http)
			{
				Probe = new(fixture.Game, fixture.Root, items => inspected.AddRange(items), (_, _, _, _) => { }, _ => { })
			};
		var folder = Path.Combine(fixture.Root, "plain");
		ZipFile.ExtractToDirectory(fixture.Pair[0], folder);
		var imported = await fixture.Service.ImportLibraryModAsync(folder, "库里的护甲", default);
		var node = (await fixture.Service.LoadModsAsync(default)).Nodes[new(imported.ModId)];
		var dir = Path.Combine(fixture.Paths.ModsDirectory, node.RelativePath);
		var original = Path.Combine(dir, filename);
		if (filename.EndsWith(".zip", StringComparison.Ordinal))
		{
			using var zip = ZipFile.Open(original, ZipArchiveMode.Create);
			Write(zip, "avatar/model.pmx", "mock");
		}
		else if (filename.EndsWith(".gma", StringComparison.Ordinal)) WriteEmptyGma(original);
		else
		{
			using var vpk = new IasVpkDropTests();
			File.Copy(vpk.WriteModel("bill", 3), original);
		}
		File.WriteAllText(Path.Combine(dir, "vpk2patch.json"), JsonSerializer.Serialize(new
			{ patches = new[] { new { name = filename, kind = "model" } } }));
		var facts = await HD2ModManager.Services.Ias.IasLibraryCandidateReader.InspectAsync(dir, default);
		Assert.Null(facts.Error);
		Assert.True(facts.HasRootPatches);
		Assert.Equal([original], facts.Files);
		var selected = Assert.Single(await module.GetConvertibleLibraryModsAsync(default),
			item => item.ModId == imported.ModId.ToString("D"));
		Assert.Null(selected.UnavailableReason);
		Assert.Contains(filename, selected.ConfirmationText);
		selected.Input!.Verify(facts);
		var result = await module.AddLibraryModAsync(fixture.Service, fixture.Paths, official, node, facts, dir,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default,
			new(null, null) { Error = "测试在分配装备前停止" }, (_, _) => Task.CompletedTask);
		if (official)
		{
			Assert.True(result.Success, result.Message);
			var request = Assert.Single(fixture.Packaged);
			Assert.Equal(original, request.Input);
			Assert.Equal(filename.EndsWith(".vpk", StringComparison.Ordinal) ? "L4d2Vpk" : "SourceModel", request.Kind.ToString());
		}
		else
		{
			Assert.False(result.Success);
			Assert.Contains("测试在分配装备前停止", result.Message);
			var item = Assert.Single(inspected);
			Assert.Empty(item.Main);
			Assert.Equal(original, Assert.Single(item.Sources.Concat(item.Vpks)));
		}
		Assert.True(File.Exists(original));
	}

	[Fact]
	public async Task OfficialAddFromTheLibraryConvertsTheLibraryEntryItselfAndFallsBackToPackaging()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		var folder = Path.Combine(fixture.Root, "plain");
		ZipFile.ExtractToDirectory(fixture.Pair[0], folder);
		var imported = await fixture.Service.ImportLibraryModAsync(folder, "库里的护甲", default);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var node = snapshot.Nodes[new(imported.ModId)];
		var dir = Path.Combine(fixture.Paths.ModsDirectory, node.RelativePath);
		var facts = await HD2ModManager.Services.Ias.IasLibraryCandidateReader.InspectAsync(dir, default);
		fixture.Worker.ConvertFailure = inputs => inputs.Companion is null ? "使用私有部件编号的模型请选择配套 IAS 骨骼包" : null;

		var result = await module.AddLibraryModAsync(fixture.Service, fixture.Paths, true, node, facts, dir,
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null, (_, _) => Task.CompletedTask);

		Assert.True(result.Success, result.Message);
		Assert.Equal(2, fixture.Worker.Conversions.Count);
		Assert.NotNull(fixture.Worker.Conversions[1].Companion);
		// 库里的原 Mod 是用户自己的，回退打包后仍然保留。
		var after = await fixture.Service.LoadModsAsync(default);
		Assert.Contains(after.Nodes.Values, item => item.Id == node.Id);
		Assert.Equal("库里的护甲", after.Nodes[node.Id].Metadata.Name);
		Assert.True(Assert.Single(fixture.Service.ReadOfficialRoles(after, default)).Converted);
	}

	[Fact]
	public async Task OfficialAddNeedsTheClientAndAnEnabledBootstrapBeforeDoingAnyWork()
	{
		using var fixture = await Fixture.CreateAsync();
		var noClient = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http);
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => noClient.AddInOfficialModeAsync(fixture.Service,
			fixture.Paths, fixture.Pair, new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null));
		Assert.Contains("找不到 IAS 2.0 客户端", error.Message);

		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http,
			getOfficialDirectory: () => fixture.Root);
		error = await Assert.ThrowsAsync<InvalidOperationException>(() => module.AddInOfficialModeAsync(fixture.Service,
			fixture.Paths, fixture.Pair, new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null));
		Assert.Contains("请先部署 IAS 2.0 引导包", error.Message);
		Assert.Empty(fixture.Worker.Conversions);
	}

	[Fact]
	public async Task RegisteringALibraryRoleIsTheSharedStepAndTheRoleIsFoundAsAnUnconvertedOfficialRole()
	{
		using var fixture = await Fixture.CreateAsync();
		await OfficialAsync(fixture);

		var registered = await fixture.Service.RegisterOfficialLibraryRoleAsync(fixture.Pair, "示例角色", default);

		Assert.True(registered.Created);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var role = Assert.Single(fixture.Service.ReadOfficialRoles(snapshot, default));
		Assert.False(role.Converted);
		Assert.Equal(registered.ModId, role.SourceId);
		Assert.Equal("示例角色", role.Mod.Metadata.Name);
		Assert.Empty(fixture.Worker.Conversions);
		Assert.Empty(fixture.Service.GetRoles());
	}

	[Fact]
	public async Task OfficialInputInspectionGoesThroughTheWorkerVerbAndReturnsKindAndDetail()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		fixture.Worker.Inspect = path => new(path, path.EndsWith("a", StringComparison.Ordinal) ? "rig" : "unsupported", "细节");

		var items = await fixture.Service.InspectOfficialInputsAsync(client, ["x/a", "x/b"], default);

		Assert.Equal(["rig", "unsupported"], items.Select(item => item.Kind));
		Assert.Equal("细节", items[1].Detail);
		var request = Assert.Single(fixture.Worker.Requests, item => item.Command == "inspect-official-inputs");
		Assert.Equal(client, request.Components);
		Assert.Equal(["x/a", "x/b"], request.InspectPaths!);
	}

	[Fact]
	public async Task OfficialModeNoLongerReturnsTheNotReadySeamMessage()
	{
		var source = File.ReadAllText(FindRepoFile("HD2ModManager/Services/Ias/IasModuleService.cs"));
		Assert.DoesNotContain("将在下一步接入", source);
		Assert.DoesNotContain("OfficialModeNotReadyMessage", source);
	}

	private static string FindRepoFile(string relative)
	{
		var dir = AppContext.BaseDirectory;
		while (dir is not null && !File.Exists(Path.Combine(dir, relative))) dir = Path.GetDirectoryName(dir);
		return Path.Combine(dir ?? throw new FileNotFoundException(relative), relative);
	}
#endif

	private const string ReShadeConflict = "游戏 bin/dxgi.dll 无法识别为 ReShade，可能属于其他 Mod。请先核对这个文件的来源；本次安装未覆盖任何文件。";
	private const string Dp8Helmet = "59d238094a164c88";
	private const string RetargetOriginal = "b186eae3f2b61509";
	private const string RetargetBody = "e4e41c5f9c3848f0";
	private const string RetargetOther = "74bc9cf98d65b1bf";
	private const string RetargetRejected = "27d61c15acfeaa0e";

	[Theory]
	[InlineData(false, "native-boot")]
	[InlineData(true, "mdl-boot")]
	public async Task OfficialBootstrapReplacesManagedDataAndDeploysTheSelectedVariant(bool useMdl, string expected)
	{
		using var fixture = await Fixture.CreateAsync();
		var role = (await fixture.AddDirectAsync()).Role;
		var before = fixture.DeployCalls;
		fixture.Worker.Requests.Clear();
		var package = WriteBootstrap(fixture.Root);

		await fixture.Service.DeployOfficialBootstrapAsync(package, (_, _, _) => Task.FromResult(useMdl), default);

		Assert.Equal(before + 1, fixture.DeployCalls);
		Assert.Empty(fixture.Worker.Requests);
		Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
		Assert.Equal(role.Id, Assert.Single(fixture.Service.GetRoles()).Id);
		var actual = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath, "9ba626afa44a3aa3.patch_0");
		Assert.Equal(expected, File.ReadAllText(actual));
		Assert.False(Directory.Exists(fixture.Snapshot));
	}

	[Fact]
	public async Task OfficialBootstrapRestoresTheOldPackageWhenDeploymentFails()
	{
		using var fixture = await Fixture.CreateAsync();
		var profiles = File.ReadAllBytes(fixture.Paths.ProfilesPath);
		var package = WriteBootstrap(fixture.Root);
		fixture.FailProfileDeploy = true;

		await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.DeployOfficialBootstrapAsync(
			package, (_, _, _) => Task.FromResult(false), default));

		Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
		Assert.Equal(profiles, File.ReadAllBytes(fixture.Paths.ProfilesPath));
		var actual = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath, "9ba626afa44a3aa3.patch_0");
		Assert.Equal("original", File.ReadAllText(actual));
		Assert.False(Directory.Exists(fixture.Snapshot));
	}

	[Fact]
	public async Task OfficialGraphicsInstallImportsTheLaunchPackAndUninstallRemovesIt()
	{
		using var fixture = await Fixture.CreateAsync();
		await fixture.Service.DeployOfficialBootstrapAsync(WriteBootstrap(fixture.Root), (_, _, _) => Task.FromResult(false), default);
		var client = Directory.CreateDirectory(Path.Combine(fixture.Root, "client")).FullName;

		async Task<LibrarySnapshot> Snapshot() => await fixture.Service.LoadModsAsync(default);
		static IEnumerable<ModNode> Packs(LibrarySnapshot snapshot) => snapshot.Nodes.Values.Where(node =>
			node.Metadata.SourcePackageGuid == "9be7ef8e-e166-46de-94ef-b1b54c4c53cb");

		await fixture.Service.InstallOfficialGraphicsAsync(client, true, true, false, default);
		Assert.Contains(fixture.Worker.Requests, request => request.Command == "official-graphics-install" && request.Argument == "1,1,0");
		var snapshot = await Snapshot();
		var pack = Assert.Single(Packs(snapshot));
		Assert.Contains(IasDeploymentService.Active(snapshot)!.Entries, entry => entry.NodeId == pack.Id);

		// 改开关重装：旧启动包被换掉，库里始终只有一份；关掉着色器时去雾和披风一起关。
		await fixture.Service.InstallOfficialGraphicsAsync(client, false, true, true, default);
		Assert.Contains(fixture.Worker.Requests, request => request.Command == "official-graphics-install" && request.Argument == "0,0,0");
		snapshot = await Snapshot();
		pack = Assert.Single(Packs(snapshot));
		Assert.Single(IasDeploymentService.Active(snapshot)!.Entries, entry => entry.NodeId == pack.Id);

		await fixture.Service.UninstallOfficialGraphicsAsync(client, default);
		Assert.Contains(fixture.Worker.Requests, request => request.Command == "official-graphics-uninstall");
		snapshot = await Snapshot();
		Assert.Empty(Packs(snapshot));
		Assert.DoesNotContain(IasDeploymentService.Active(snapshot)!.Entries, entry => entry.NodeId == pack.Id);
		Assert.NotNull(fixture.Service.FindOfficialBootstrap(snapshot));
	}

	[Fact]
	public async Task OfficialGraphicsCanBeTurnedOffAndOnWithoutReinstallingComponents()
	{
		using var fixture = await Fixture.CreateAsync();
		await fixture.Service.DeployOfficialBootstrapAsync(WriteBootstrap(fixture.Root), (_, _, _) => Task.FromResult(false), default);
		var client = Directory.CreateDirectory(Path.Combine(fixture.Root, "client")).FullName;
		const string guid = "9be7ef8e-e166-46de-94ef-b1b54c4c53cb";

		async Task<(ModNode? Pack, bool InProfile)> State()
		{
			var snapshot = await fixture.Service.LoadModsAsync(default);
			var pack = snapshot.Nodes.Values.SingleOrDefault(node => node.Metadata.SourcePackageGuid == guid);
			return (pack, pack is not null && IasDeploymentService.Active(snapshot)!.Entries.Any(entry => entry.NodeId == pack.Id));
		}

		// 还没装组件时开启：官方生成启动包并导入。
		await fixture.Service.SetOfficialGraphicsEnabledAsync(client, true, default);
		var (pack, inProfile) = await State();
		Assert.NotNull(pack);
		Assert.True(inProfile);

		fixture.Worker.Requests.Clear();
		await fixture.Service.SetOfficialGraphicsEnabledAsync(client, false, default);
		var (closed, closedInProfile) = await State();
		Assert.Equal(pack!.Id, closed!.Id);   // 启动包留在库里
		Assert.False(closedInProfile);          // 但已从当前配置撤下
		Assert.Empty(fixture.Worker.Requests);  // 关闭不碰官方组件

		await fixture.Service.SetOfficialGraphicsEnabledAsync(client, true, default);
		var (reopened, reopenedInProfile) = await State();
		Assert.Equal(pack.Id, reopened!.Id);    // 复用同一份，不重新生成
		Assert.True(reopenedInProfile);
		Assert.DoesNotContain(fixture.Worker.Requests, request => request.Command is "official-graphics-pack" or "official-graphics-install");

		// 重复同一状态不动配置。
		await fixture.Service.SetOfficialGraphicsEnabledAsync(client, true, default);
		Assert.True((await State()).InProfile);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task OfficialBootstrapRoundTripsFlatAndDefaultPayloadPackages(bool useMdl)
	{
		using var fixture = await Fixture.CreateAsync();
		var role = (await fixture.AddDirectAsync()).Role;
		var flat = WriteBootstrap(fixture.Root);
		var package = Path.Combine(fixture.Root, "Options.zip");
		const string patch = "9ba626afa44a3aa3.patch_0";
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
		{
			var manifest = JsonSerializer.Serialize(new { Version = 1, Guid = Guid.NewGuid(), Name = "Boot",
				Options = new[] { new { Name = "Main", Include = new[] { "Payload" }, Default = true } } });
			Write(zip, "manifest.json", manifest);
			Write(zip, "MDL/manifest.json", manifest);
			Write(zip, "Payload/" + patch, "native");
			Write(zip, "MDL/Payload/" + patch, "mdl");
			Write(zip, "Payload/" + patch + ".gpu_resources", "shared");
			Write(zip, "Payload/007e093ca718ca1a.patch_0", "second");
		}
		var installed = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath);
		var gpu = Path.Combine(installed, patch + ".gpu_resources");
		var second = Path.Combine(installed, "007e093ca718ca1a.patch_0");
		Task Deploy(string archive, bool mdl) =>
			fixture.Service.DeployOfficialBootstrapAsync(archive, (_, _, _) => Task.FromResult(mdl), default);
		async Task Check(string expected, bool hasExtras)
		{
			Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
			Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
			Assert.Equal(role.Id, Assert.Single(fixture.Service.GetRoles()).Id);
			Assert.Equal(expected, File.ReadAllText(Path.Combine(installed, patch)));
			if (hasExtras)
			{
				Assert.Equal("shared", File.ReadAllText(gpu));
				Assert.Equal("second", File.ReadAllText(second));
			}
			else
			{
				Assert.False(File.Exists(gpu));
				Assert.False(File.Exists(second));
			}
		}

		await Deploy(flat, !useMdl);
		await Check(useMdl ? "native-boot" : "mdl-boot", false);
		await Deploy(package, useMdl);
		await Check(useMdl ? "mdl" : "native", true);

		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => Deploy(flat, useMdl));
		await Check(useMdl ? "mdl" : "native", true);
		fixture.FailProfileDeploy = false;
		await Deploy(flat, useMdl);
		await Check(useMdl ? "mdl-boot" : "native-boot", false);
		await Deploy(package, !useMdl);
		await Check(useMdl ? "native" : "mdl", true);
	}

	[Fact]
	public async Task OfficialBootstrapRejectsNestedMdlFileWithoutBase()
	{
		using var fixture = await Fixture.CreateAsync();
		var package = WriteBootstrap(fixture.Root);
		using (var zip = ZipFile.Open(package, ZipArchiveMode.Update))
			Write(zip, "MDL/Extra/9ba626afa44a3aa3.patch_0", "unexpected");
		var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
			fixture.Service.DeployOfficialBootstrapAsync(package, (_, _, _) => Task.FromResult(true), default));
		Assert.Contains("没有基础版本", error.Message);
	}

	[Theory]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public async Task PanelBootstrapTracksInputsAndInstalledPayloadWithRollback(bool nested, bool mdl)
	{
		using var fixture = await Fixture.CreateAsync();
		var service = fixture.Service;
		var client = Path.Combine(fixture.Root, "client");
		var patch = Directory.CreateDirectory(Path.Combine(nested ? Path.Combine(client, "app") : client, "Assets", "Patch")).FullName;
		var game = WriteBootstrap(patch);
		var original = File.ReadAllBytes(game);
		WriteSquad(patch, Guid.NewGuid());
		Task Deploy() => service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(mdl), default);
		async Task<IasOfficialComponents> Read() =>
			await service.ReadOfficialComponentsAsync(await service.LoadModsAsync(default), game, default);
		await Deploy();
		var skin = Directory.CreateDirectory(Path.Combine(IasPanelSkins.Folder(client), "sample")).FullName;
		var manifest = Path.Combine(skin, "skin.json");
		var background = Path.Combine(skin, "background.mp4");
		var json = JsonSerializer.Serialize(new { id = "sample", name = "A", colors = new { accent = "#ffeedd" } });
		File.WriteAllText(manifest, json);
		File.WriteAllBytes(background, "0000ftyp1"u8.ToArray());
		Assert.NotNull((await Read()).BootstrapWarning);
		await Deploy();
		var request = Assert.Single(fixture.Worker.Requests, r => r.Command == "export-official-bootstrap");
		Assert.Equal(client, request.Components);
		Assert.Equal(mdl, request.Enabled);
		Assert.Null((await Read()).BootstrapWarning);
		Assert.Equal(original, File.ReadAllBytes(game));
		fixture.Worker.MismatchBootstrapGuid = true;
		await Assert.ThrowsAsync<InvalidDataException>(Deploy);
		fixture.Worker.MismatchBootstrapGuid = false;
		Assert.Null((await Read()).BootstrapWarning);
		await service.SetSquadAsync(game, true, default);
		Assert.True((await Read()).SquadEnabled);
		var installed = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath, "9ba626afa44a3aa3.patch_0");
		var content = File.ReadAllText(installed);
		Assert.Equal(mdl ? "skin-mdl" : "skin-boot", content);
		File.WriteAllText(installed, content.Replace("skin", "edit"));
		Assert.NotNull((await Read()).BootstrapWarning);
		File.WriteAllText(installed, content);
		File.WriteAllBytes(background, "0000ftyp2"u8.ToArray());
		Assert.NotNull((await Read()).BootstrapWarning);
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSquadAsync(game, true, default));
		File.WriteAllBytes(background, "0000ftyp1"u8.ToArray());
		File.WriteAllText(manifest, json.Replace("#ffeedd", "#aabbcc"));
		Assert.NotNull((await Read()).BootstrapWarning);
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(Deploy);
		fixture.FailProfileDeploy = false;
		File.WriteAllText(manifest, json);
		Assert.Null((await Read()).BootstrapWarning);
		using (var update = ZipFile.Open(game, ZipArchiveMode.Update))
			Write(update, "9ba626afa44a3aa3.patch_0.gpu_resources", "new");
		Assert.NotNull((await Read()).BootstrapWarning);
		File.WriteAllBytes(game, original);
		File.Delete(manifest);
		Assert.NotNull((await Read()).BootstrapWarning);
		await Deploy();
		Assert.Null((await Read()).BootstrapWarning);
		Assert.Equal(mdl ? "mdl-boot" : "native-boot", File.ReadAllText(installed));
		Assert.True((await Read()).SquadEnabled);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task OfficialComponentsComparePayloadAndDetectSameSizeEdits(bool mdl)
	{
		using var fixture = await Fixture.CreateAsync();
		var game = WriteBootstrap(fixture.Root);
		using (var zip = ZipFile.Open(game, ZipArchiveMode.Update))
			Write(zip, "9ba626afa44a3aa3.patch_0.gpu_resources", "shared");
		await fixture.Service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(mdl), default);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		Task<IasOfficialComponents> Read() => fixture.Service.ReadOfficialComponentsAsync(snapshot, game, default);
		Assert.Null((await Read()).BootstrapWarning);
		var gpu = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath, "9ba626afa44a3aa3.patch_0.gpu_resources");
		File.WriteAllText(gpu, "broken");
		Assert.NotNull((await Read()).BootstrapWarning);
		File.Delete(gpu);
		Assert.NotNull((await Read()).BootstrapWarning);
	}

#if WINDOWS
	[Fact]
	public async Task StockDropKeepsOriginalOutOfConversionAndDetachesOnDowngrade()
	{
		using var fixture = await Fixture.CreateAsync();
		var (module, _) = await OfficialAsync(fixture);
		var game = Path.Combine(fixture.Root, "Game.zip");
		using (var zip = ZipFile.Open(game, ZipArchiveMode.Update))
		{
			zip.GetEntry("9ba626afa44a3aa3.patch_0")!.Delete();
			WriteEmptyPatch(zip, "9ba626afa44a3aa3.patch_0");
		}
		var service = fixture.Service;
		File.WriteAllText(Path.Combine(fixture.Root, "Stock.lua"), "test");
		File.WriteAllText(Path.Combine(fixture.Root, "IASStock.dll"), "test");
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		Assert.False(IasDeploymentService.StockEnabled(await service.LoadModsAsync(default)));
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetStockAsync(game, true, default));
		Assert.Single(await ActiveEntriesAsync(fixture));
		fixture.FailProfileDeploy = false;
		await service.SetStockAsync(game, true, default);
		Assert.True(IasDeploymentService.StockEnabled(await service.LoadModsAsync(default)));
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(true), default);
		Assert.True(IasDeploymentService.StockEnabled(await service.LoadModsAsync(default)));
		var path = WriteOrdinaryMod(fixture, "armor.zip");
		var result = await module.AddInOfficialModeAsync(service, fixture.Paths, [path],
			new Progress<HD2ModManager.Services.Ias.IasPageProgress>(), default, null);
		Assert.True(result.Success, result.Message);
		Assert.Contains("原包导入模组库", result.Message);
		Assert.Contains("F4", result.Message);
		Assert.Contains("不支持", result.Message);
		Assert.Empty(fixture.Worker.Conversions);
		Assert.Empty(fixture.Packaged);
		var snapshot = await service.LoadModsAsync(default);
		Assert.Empty(service.ReadOfficialRoles(snapshot, default));
		Assert.Equal(3, snapshot.Nodes.Count);
		await service.SetStockAsync(null, false, default);
		Assert.Single(await ActiveEntriesAsync(fixture));
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		await service.SetStockAsync(game, true, default);
		var older = WriteBootstrap(Directory.CreateDirectory(Path.Combine(fixture.Root, "older")).FullName);
		var warnings = new List<string>();
		await service.DeployOfficialBootstrapAsync(older, (_, _, _) => Task.FromResult(false), default, warnings);
		Assert.Contains("F4", Assert.Single(warnings));
		Assert.Single(await ActiveEntriesAsync(fixture));
		Assert.Equal(3, (await service.LoadModsAsync(default)).Nodes.Count);
	}

#endif

	[Fact]
	public async Task FirstPersonIsOptInAndRollsBackWithProfile()
	{
		using var fixture = await Fixture.CreateAsync();
		var game = WriteBootstrap(fixture.Root);
		using (var zip = ZipFile.Open(game, ZipArchiveMode.Update))
		{
			zip.GetEntry("9ba626afa44a3aa3.patch_0")!.Delete();
			WriteEmptyPatch(zip, "9ba626afa44a3aa3.patch_0");
		}
		using (var zip = ZipFile.Open(Path.Combine(fixture.Root, "FirstPerson.zip"), ZipArchiveMode.Create))
		{
			Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = Guid.NewGuid(), Name = "Optional",
				Options = new[] { new { Name = "View", Include = new[] { "View" }, Default = true } } }));
			WriteEmptyPatch(zip, "View/9ba626afa44a3aa3.patch_1");
		}
		await VerifyFirstPersonAsync(fixture, game);
	}

	private static string WriteSquad(string directory, Guid guid, string archive = "1234567812345678")
	{
		var package = Path.Combine(directory, "Squad.zip");
		using var zip = ZipFile.Open(package, ZipArchiveMode.Create);
		Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = guid, Name = "Squad",
			Options = new[] { new { Name = "Squad", Include = new[] { "Squad" }, Default = true } } }));
		WriteEmptyPatch(zip, $"Squad/{archive}.patch_1");
		return package;
	}

	[Fact]
	public async Task SquadRequiresAnActiveBootstrapAndKeepsManualImports()
	{
		using var fixture = await Fixture.CreateAsync();
		var game = WriteBootstrap(fixture.Root);
		var service = fixture.Service;
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		Assert.False((await service.ReadOfficialComponentsAsync(await service.LoadModsAsync(default), game, default)).SquadAvailable);
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSquadAsync(game, true, default));
		WriteSquad(fixture.Root, fixture.ManagedId);
		var before = File.ReadAllBytes(fixture.Paths.ProfilesPath);
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSquadAsync(game, true, default));
		Assert.Contains("原包未覆盖", error.Message);
		Assert.Equal(before, File.ReadAllBytes(fixture.Paths.ProfilesPath));
		Assert.Null((await service.ReadOfficialComponentsAsync(await service.LoadModsAsync(default), game, default)).BootstrapWarning);
	}

	[Theory]
	[InlineData("missing")]
	[InlineData("changed")]
	[InlineData("corrupt")]
	public async Task SquadIsPerProfileAndClientChangesDetachWithoutDeleting(string mode)
	{
		using var fixture = await Fixture.CreateAsync();
		var service = fixture.Service;
		var game = WriteBootstrap(fixture.Root);
		var guid = Guid.NewGuid();
		var package = WriteSquad(fixture.Root, guid);
		async Task<IasOfficialComponents> Read() =>
			await service.ReadOfficialComponentsAsync(await service.LoadModsAsync(default), game, default);
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		Assert.True((await Read()).SquadAvailable);
		Assert.False((await Read()).SquadEnabled);
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSquadAsync(game, true, default));
		Assert.Single((await service.LoadModsAsync(default)).Nodes);
		fixture.FailProfileDeploy = false;
		await service.SetSquadAsync(game, true, default);
		var enabled = await ActiveEntriesAsync(fixture);
		await service.SetSquadAsync(game, true, default);
		Assert.Equal(enabled, await ActiveEntriesAsync(fixture));
		Assert.True((await Read()).SquadEnabled);
		Assert.Null((await Read()).SquadWarning);
		var snapshot = await service.LoadModsAsync(default);
		Assert.Equal(2, snapshot.Nodes.Count);
		var node = Assert.Single(snapshot.Nodes.Values, n => n.Id.Value != fixture.ManagedId);
		var root = Path.Combine(fixture.Paths.ModsDirectory, node.RelativePath);
		var original = Directory.EnumerateFiles(root).Single(IasPackageDetector.IsPatchPayload);
		var bytes = File.ReadAllBytes(original);
		var active = Assert.Single(snapshot.Profiles);
		var other = active with { Id = ProfileId.New(), Name = "Other" };
		await new JsonModLibraryStore(fixture.Paths, allowLegacyMigration: false)
			.SaveAsync(snapshot with { Profiles = [active, other] });
		await service.SetSquadAsync(null, false, default);
		Assert.False((await Read()).SquadEnabled);
		Assert.Contains((await service.LoadModsAsync(default)).Profiles.Single(p => p.Id == other.Id).Entries,
			e => e.NodeId == node.Id);
		await service.SetSquadAsync(game, true, default);
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		Assert.All((await service.LoadModsAsync(default)).Profiles, p => Assert.Contains(p.Entries, e => e.NodeId == node.Id));
		File.Delete(package);
		if (mode == "changed")
		{
			WriteSquad(fixture.Root, guid, "1234567812345679");
			await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSquadAsync(game, true, default));
		}
		if (mode == "corrupt") File.WriteAllText(package, "broken");
		Assert.NotNull((await Read()).SquadWarning);
		var warnings = new List<string>();
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default, warnings);
		Assert.Contains("队友幻化", Assert.Single(warnings));
		Assert.All((await service.LoadModsAsync(default)).Profiles, p => Assert.DoesNotContain(p.Entries, e => e.NodeId == node.Id));
		Assert.Equal(bytes, File.ReadAllBytes(original));
		if (mode != "changed") return;
		await service.SetSquadAsync(game, true, default);
		await service.SetOfficialBootstrapEnabledAsync(false, default);
		Assert.Empty(await ActiveEntriesAsync(fixture));
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetSquadAsync(game, true, default));
		await service.SetOfficialBootstrapEnabledAsync(true, default);
		await service.SetSquadAsync(game, true, default);
		await service.RemoveOfficialBootstrapAsync(default);
		Assert.Empty(await ActiveEntriesAsync(fixture));
		Assert.True(Directory.Exists(root));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task OfficialComponentRejectsAnActiveResourceCollisionWithoutChangingProfile(bool squad)
	{
		using var fixture = await Fixture.CreateAsync();
		var game = WriteBootstrap(fixture.Root);
		const string toc = "9ba626afa44a3aa3.patch_0";
		var template = Path.Combine(fixture.Root, toc);
		var header = new byte[72];
		BitConverter.GetBytes(0xF0000011u).CopyTo(header, 0);
		File.WriteAllBytes(template, header);
		var patch = await new HD2ModAdaptation.PatchReconstruction.PatchArchiveWriter().WriteAsync(template,
			Path.Combine(fixture.Root, "collision"), [], [new(new(77, 123), [1, 2], [], [])]);
		using (var zip = ZipFile.Open(game, ZipArchiveMode.Update))
		{
			zip.GetEntry(toc)!.Delete();
			zip.CreateEntryFromFile(patch.TocFilePath, toc);
		}
		using (var zip = ZipFile.Open(Path.Combine(fixture.Root, squad ? "Squad.zip" : "FirstPerson.zip"), ZipArchiveMode.Create))
		{
			Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = Guid.NewGuid(), Name = "Camera" }));
			zip.CreateEntryFromFile(patch.TocFilePath, "9ba626afa44a3aa3.patch_9");
		}
		await fixture.Service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		var before = File.ReadAllBytes(fixture.Paths.ProfilesPath);
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => squad
			? fixture.Service.SetSquadAsync(game, true, default) : fixture.Service.SetFirstPersonAsync(game, true, default));
		Assert.Contains(squad ? "占用了队友幻化组件的资源" : "占用了第一人称组件的资源", error.Message);
		Assert.Equal(before, File.ReadAllBytes(fixture.Paths.ProfilesPath));
		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
	}

	[Fact]
	public async Task LocalPanelExportsMatchInstalledClientAndKeepSquadAvailable()
	{
		if (Environment.GetEnvironmentVariable("HD2_IAS_COMPONENT_FIXTURE") is not { } game) return;
		using var fixture = await Fixture.CreateAsync();
		var client = Path.Combine(fixture.Root, "client");
		var patch = Directory.CreateDirectory(Path.Combine(client, "app", "Assets", "Patch")).FullName;
		var assets = new FileInfo(game).Directory!;
		const string dll = "HD2综合护甲系统.dll";
		File.Copy(Path.Combine(assets.Parent!.Parent!.FullName, dll), Path.Combine(client, "app", dll));
		foreach (var name in new[] { "Game.zip", "Squad.zip" })
			File.Copy(Path.Combine(assets.FullName, name), Path.Combine(patch, name));
		var skin = Directory.CreateDirectory(Path.Combine(IasPanelSkins.Folder(client), "sample")).FullName;
		File.WriteAllText(Path.Combine(skin, "skin.json"), """{"id":"sample","name":"Sample","colors":{"accent":"#ffeedd"}}""");
		var package = IasOfficialClient.GamePackage(client);
		var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), fixture.Root);
		fixture.Worker.BootstrapWorker = worker;
		var service = fixture.Service;
		foreach (var mdl in new[] { false, true })
		{
			await service.DeployOfficialBootstrapAsync(package, (_, _, _) => Task.FromResult(mdl), default);
			await service.SetSquadAsync(package, true, default);
			var status = await service.ReadOfficialComponentsAsync(await service.LoadModsAsync(default), package, default);
			Assert.Null(status.BootstrapWarning);
			Assert.True(status.SquadEnabled);
		}
		var export = Path.Combine(fixture.Root, "check.zip");
		var result = await worker.RunAsync(new("export-official-bootstrap", "", client, "", "", export, "", "", Enabled: true), default);
		Assert.True(result.Success, result.Error);
		using var original = ZipFile.OpenRead(package);
		using var current = ZipFile.OpenRead(export);
		var installed = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath);
		var matches = 0;
		foreach (var file in Directory.EnumerateFiles(installed).Where(IasPackageDetector.IsPatchPayload))
			if (await IasBootSource.ReadMatchingStarterAsync(original, File.ReadAllBytes(file), new(), default, current) != null)
				matches++;
		Assert.Equal(1, matches);
	}

	[Fact]
	public async Task LocalOfficialComponentsUseInstalledArchives()
	{
		if (Environment.GetEnvironmentVariable("HD2_IAS_COMPONENT_FIXTURE") is not { } game) return;
		using var fixture = await Fixture.CreateAsync();
		await fixture.Service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(true), default);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		Assert.Null((await fixture.Service.ReadOfficialComponentsAsync(snapshot, game, default)).BootstrapWarning);
		using var zip = ZipFile.OpenRead(game);
		var installed = Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath);
		var matched = 0;
		foreach (var path in Directory.EnumerateFiles(installed).Where(IasPackageDetector.IsPatchPayload))
			if (await IasBootSource.ReadMatchingStarterAsync(zip, File.ReadAllBytes(path), new(), default) is not null) matched++;
		Assert.Equal(1, matched);
		if (Environment.GetEnvironmentVariable("HD2_IAS_STOCK_FIXTURE") is { } stock)
		{
			fixture.Worker.StockPackage = stock;
			await fixture.Service.SetStockAsync(game, true, default);
			await fixture.Service.SetFirstPersonAsync(game, true, default);
			Assert.Equal(3, (await ActiveEntriesAsync(fixture)).Length);
			await fixture.Service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
			Assert.Equal(3, (await ActiveEntriesAsync(fixture)).Length);
			await fixture.Service.SetStockAsync(null, false, default);
			Assert.Equal(2, (await ActiveEntriesAsync(fixture)).Length);
			await fixture.Service.SetFirstPersonAsync(null, false, default);
		}
		if (File.Exists(Path.Combine(Path.GetDirectoryName(game)!, "Squad.zip")))
		{
			await fixture.Service.SetSquadAsync(game, true, default);
			await fixture.Service.SetFirstPersonAsync(game, true, default);
			Assert.Equal(3, (await ActiveEntriesAsync(fixture)).Length);
			await fixture.Service.SetSquadAsync(null, false, default);
			await fixture.Service.SetFirstPersonAsync(null, false, default);
		}
		await VerifyFirstPersonAsync(fixture, game);
	}

	private static async Task VerifyFirstPersonAsync(Fixture fixture, string game)
	{
		var service = fixture.Service;
		async Task<IasOfficialComponents> Read() =>
			await service.ReadOfficialComponentsAsync(await service.LoadModsAsync(default), game, default);
		await service.DeployOfficialBootstrapAsync(game, (_, _, _) => Task.FromResult(false), default);
		var status = await Read();
		Assert.Null(status.BootstrapWarning);
		Assert.True(status.FirstPersonAvailable);
		Assert.False(status.FirstPersonEnabled);
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetFirstPersonAsync(game, true, default));
		Assert.Single(await ActiveEntriesAsync(fixture));
		fixture.FailProfileDeploy = false;
		await service.SetFirstPersonAsync(game, true, default);
		var enabled = await ActiveEntriesAsync(fixture);
		Assert.Equal(2, enabled.Length);
		Assert.True((await Read()).FirstPersonEnabled);
		await service.SetFirstPersonAsync(null, false, default);
		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
		await service.SetFirstPersonAsync(game, true, default);
		Assert.Equal(enabled, await ActiveEntriesAsync(fixture));
		await service.SetOfficialBootstrapEnabledAsync(false, default);
		Assert.Empty(await ActiveEntriesAsync(fixture));
		await service.SetOfficialBootstrapEnabledAsync(true, default);
		await service.SetFirstPersonAsync(game, true, default);
		var old = WriteBootstrap(Directory.CreateDirectory(Path.Combine(fixture.Root, "flat")).FullName);
		await service.DeployOfficialBootstrapAsync(old, (_, _, _) => Task.FromResult(false), default);
		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
		Assert.False((await Read()).FirstPersonEnabled);
	}

	private static string WriteBootstrap(string directory)
	{
		var package = Path.Combine(directory, "Game.zip");
		var id = Guid.NewGuid();
		using var zip = ZipFile.Open(package, ZipArchiveMode.Create);
		Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = id, Name = "Native" }));
		Write(zip, "9ba626afa44a3aa3.patch_0", "native-boot");
		Write(zip, "MDL/manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = id, Name = "MDL" }));
		Write(zip, "MDL/9ba626afa44a3aa3.patch_0", "mdl-boot");
		return package;
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task LinkedManagerSettingsReuseIasRegistrationWithoutChangingProfileOrRoleState(bool enabled)
	{
		using var fixture = await Fixture.CreateAsync();
		var devRoot = Directory.CreateDirectory(Path.Combine(fixture.Root, "dev")).FullName;
		var settings = Path.Combine(fixture.Paths.AppRootDirectory, Hd2ModCliLocator.SettingsFileName);
		var linkedSettings = Path.Combine(devRoot, Hd2ModCliLocator.SettingsFileName);
		File.WriteAllText(settings, "{}");
		try
		{
			File.CreateSymbolicLink(linkedSettings, settings);
		}
		catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
		{
			return; // Creating symlinks may require Windows Developer Mode.
		}

		try
		{
			var role = (await fixture.AddDirectAsync()).Role;
			if (!enabled)
				await fixture.Service.SetCharacterEnabledAsync(role.Id, false, default);
			var profilesBefore = File.ReadAllBytes(fixture.Paths.ProfilesPath);
			var rolesPath = Path.Combine(fixture.IasLibrary, "roles.json");
			var rolesBefore = File.ReadAllBytes(rolesPath);
			var devPaths = new StoragePaths(devRoot, fixture.Paths.ModsDirectory);
			var staleLibrary = Directory.CreateDirectory(Path.Combine(devRoot, "ias", "library")).FullName;
			var staleRegistration = Path.Combine(staleLibrary, "managed-mod.json");
			var staleId = JsonSerializer.Serialize(Guid.NewGuid());
			File.WriteAllText(staleRegistration, staleId);
			var dev = new IasDeploymentService(devPaths, fixture.Game, fixture.Http, fixture.Worker, () => false);

			Assert.Equal(fixture.ManagedId, dev.ManagedModId);
			Assert.Equal("1.6.4", dev.GetInstalled()?.Version);
			Assert.True(dev.HasManagedMod(IasDeploymentService.Active(await dev.LoadModsAsync(default))));
			var reopenedRole = Assert.Single(await dev.GetRolesWithStateAsync(default));
			Assert.Equal(role.Id, reopenedRole.Role.Id);
			Assert.Equal(enabled, reopenedRole.Enabled);
			Assert.Equal(profilesBefore, File.ReadAllBytes(fixture.Paths.ProfilesPath));
			Assert.Equal(rolesBefore, File.ReadAllBytes(rolesPath));
			Assert.Equal(staleId, File.ReadAllText(staleRegistration));
		}
		finally
		{
			File.Delete(linkedSettings);
		}
	}

	[Fact]
	public async Task DroppedPairRetargetsBodyAndRedropUsesOriginalIdentityAndContent()
	{
		var engine = new FakeRetargeter();
		using var fixture = await Fixture.CreateAsync(retargeter: engine);
		fixture.UseManifestMain();
		fixture.SetArchiveOwner("sdkgroup.blocker", true, RetargetOriginal);
		var added = await fixture.AddDirectAsync();

		Assert.Equal(IasAddDisposition.Installed, added.Disposition);
		Assert.Equal(RetargetBody, added.Retarget!.Armor.CurrentArchive);
		Assert.Equal(new[] { "sdkgroup.blocker" }, added.Retarget.Occupants);
		Assert.Equal("sdkgroup.moved", added.Role.Id);
		Assert.Equal("fixture-group", added.Role.PackageIdentity);
		Assert.True(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.True(File.Exists(Path.Combine(fixture.Service.Sources(added.Role.Id), "retarget-original", "main", "manifest.json")));
		Assert.Empty((await fixture.Service.ScanRolesAsync(default)).Library);
		Assert.Single(fixture.Worker.Requests, request => request.Command == "regenerate");

		var same = await fixture.AddDirectAsync();
		Assert.Equal(IasAddDisposition.Identical, same.Disposition);
		Assert.Equal(1, engine.Builds);

		fixture.ChangeCompanion("新版", "fixture-group");
		var updated = await fixture.AddDirectAsync();
		Assert.Equal(IasAddDisposition.Updated, updated.Disposition);
		Assert.Equal(RetargetBody, updated.Role.Armor!.CurrentArchive);
		Assert.Equal(added.Role.Name, updated.Role.Name);
		Assert.Equal(added.Role.ModIds, updated.Role.ModIds);
		Assert.Equal(2, engine.Builds);

		engine.BlockAll = true;
		fixture.ChangeCompanion("不能换的新版本", "fixture-group");
		var fallback = await fixture.AddDirectAsync();
		Assert.Equal(IasAddDisposition.Updated, fallback.Disposition);
		Assert.Contains("已退回原护甲", fallback.RetargetHint);
		Assert.Equal(RetargetOriginal, fallback.Role.Armor!.CurrentArchive);
		Assert.Equal(added.Role.ModIds, fallback.Role.ModIds);
		Assert.False(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.False(File.Exists(Path.Combine(fixture.IasLibrary, "sdkgroup.moved.json")));
	}

	[Theory]
	[InlineData(false, "没有能换的空闲护甲")]
	[InlineData(true, "原头盔也被占用")]
	public async Task DropFallsBackWithoutEnablingWhenNoBodyMoveCanResolveConflict(bool helmet, string hint)
	{
		var engine = new FakeRetargeter { BlockAll = !helmet };
		using var fixture = await Fixture.CreateAsync(retargeter: engine);
		fixture.SetArchiveOwner("sdkgroup.blocker", true, helmet ? [RetargetOriginal, Dp8Helmet] : [RetargetOriginal]);
		var added = await fixture.AddDirectAsync();

		Assert.Equal(IasAddDisposition.InstalledDisabled, added.Disposition);
		Assert.Contains(hint, added.RetargetHint);
		Assert.Equal(0, engine.Builds);
		Assert.False(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.True(bool.Parse(File.ReadAllText(Path.Combine(fixture.IasLibrary, "sdkgroup.blocker.json"))));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ReturningToOccupiedOriginalUsesOneRegenerateAndRollsBackAllStoresOnFailure(bool fail)
	{
		var engine = new FakeRetargeter();
		using var fixture = await Fixture.CreateAsync(retargeter: engine);
		fixture.UseManifestMain();
		fixture.SetArchiveOwner("sdkgroup.blocker", true, RetargetOriginal);
		var added = await fixture.AddDirectAsync();
		var choices = await fixture.Service.GetRetargetChoicesAsync(added.Role.Id, default);
		Assert.Equal(new[] { "sdkgroup.blocker" }, choices.Choices.Single(choice => choice.Original).Occupants);
		Assert.Null(choices.Choices.Single(choice => choice.Archive == RetargetOther).Reason);
		Assert.NotNull(choices.Choices.Single(choice => choice.Archive == RetargetRejected).Reason);
		var rolesPath = Path.Combine(fixture.IasLibrary, "roles.json");
		var beforeRoles = File.ReadAllText(rolesPath);
		var beforeProfile = await ActiveEntriesAsync(fixture);
		var beforeRuntime = Path.Combine(fixture.Runtime, "prior");
		File.WriteAllText(beforeRuntime, "prior runtime");
		fixture.Worker.FailRegenerate = fail;
		fixture.Worker.BeforeRegenerateFailure = () => File.Delete(beforeRuntime);
		fixture.Worker.Requests.Clear();
		if (fail)
		{
			await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.RetargetAsync(added.Role.Id, RetargetOriginal, default));
			Assert.Equal(beforeRoles, File.ReadAllText(rolesPath));
			Assert.Equal(beforeProfile, await ActiveEntriesAsync(fixture));
			Assert.True(File.Exists(Path.Combine(fixture.IasLibrary, "sdkgroup.moved.json")));
			Assert.False(File.Exists(Path.Combine(fixture.IasLibrary, "sdkgroup.role.json")));
			Assert.Equal("prior runtime", File.ReadAllText(beforeRuntime));
			Assert.True(bool.Parse(File.ReadAllText(Path.Combine(fixture.IasLibrary, "sdkgroup.blocker.json"))));
		}
		else
		{
			var returned = await fixture.Service.RetargetAsync(added.Role.Id, RetargetOriginal, default);
			Assert.True(returned.Retarget!.ReturnedToOriginal);
			Assert.Equal(added.Role.ModIds, returned.Role.ModIds);
			Assert.Equal("sdkgroup.role", returned.Role.Id);
			Assert.False(File.Exists(Path.Combine(fixture.IasLibrary, "sdkgroup.moved.json")));
			Assert.False(bool.Parse(File.ReadAllText(Path.Combine(fixture.IasLibrary, "sdkgroup.blocker.json"))));
			Assert.True(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		}
		Assert.Single(fixture.Worker.Requests, request => request.Command == "regenerate");
		Assert.Equal(1, engine.Builds);
	}

	[Fact]
	public async Task DisabledRoleManualRetargetToOccupiedArmorKeepsOccupantEnabledAndStaysDisabled()
	{
		var engine = new FakeRetargeter();
		using var fixture = await Fixture.CreateAsync(retargeter: engine);
		fixture.UseManifestMain();
		fixture.SetArchiveOwner("sdkgroup.blocker", true, RetargetOriginal);
		var added = await fixture.AddDirectAsync();
		await fixture.Service.SetCharacterEnabledAsync(added.Role.Id, false, default);
		fixture.SetArchiveOwner("sdkgroup.blocker", true, RetargetOriginal, Dp8Helmet);
		fixture.Worker.Requests.Clear();

		var choices = await fixture.Service.GetRetargetChoicesAsync(added.Role.Id, default);
		var target = choices.Choices.Single(choice => choice.Original);
		Assert.Null(target.Reason);
		Assert.Equal(new[] { "sdkgroup.blocker" }, target.Occupants);

		var moved = await fixture.Service.RetargetAsync(added.Role.Id, RetargetOriginal, default, target.OccupantIds);

		Assert.True(moved.Retarget!.ReturnedToOriginal);
		Assert.Empty(moved.Retarget.Occupants);
		Assert.Equal("sdkgroup.role", moved.Role.Id);
		Assert.False(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.True(bool.Parse(File.ReadAllText(Path.Combine(fixture.IasLibrary, "sdkgroup.blocker.json"))));
		Assert.DoesNotContain(fixture.Worker.Requests, request => request.Command == "set-enabled");
	}

	[Fact]
	public async Task DirectPairWithConflictInstallsDisabled()
	{
		using var fixture = await Fixture.CreateAsync();
		fixture.SetArchiveOwner("sdkgroup.existing", enabled: true, Dp8Helmet);
		fixture.Worker.RoleArchives["sdkgroup.role"] = [Dp8Helmet];

		var added = await fixture.AddDirectAsync();

		Assert.Equal(IasAddDisposition.InstalledDisabled, added.Disposition);
		Assert.Equal($"和『sdkgroup.existing』占同一件护甲（{Dp8Helmet}）", added.Conflict!.Hint);
		Assert.Equal(new[] { "import", "archive-occupancy", "regenerate", "status" }, fixture.Worker.Requests.Select(request => request.Command));
		Assert.False(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.DoesNotContain(Assert.Single(added.Role.ModIds), await ActiveEntriesAsync(fixture));
		Assert.False(Directory.Exists(fixture.Snapshot));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task EnablingConflictingRoleSwapsOnceAndRollsBackOnFailure(bool fail)
	{
		using var fixture = await Fixture.CreateAsync();
		fixture.Worker.RoleArchives["sdkgroup.role"] = [Dp8Helmet];
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		await fixture.Service.SetCharacterEnabledAsync(role.Id, false, default);
		Assert.Empty(await fixture.Service.GetArchiveOccupancyAsync(default));
		await fixture.Service.PreflightArchivesAsync([Dp8Helmet], default);
		fixture.ChangeCompanion("Second", "other");
		fixture.Worker.RoleArchives["sdkgroup.second"] = [Dp8Helmet];
		var other = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		fixture.Worker.Requests.Clear();

		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory);
		fixture.Worker.FailRegenerate = fail;
		if (fail)
		{
			await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetCharacterEnabledAsync(role.Id, true, default));
			Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory));
		}
		else
		{
			var message = await fixture.Service.SetCharacterEnabledAsync(role.Id, true, default);
			Assert.Equal($"已启用『Sample』，并停用了『Second』（它们占同一件护甲：{Dp8Helmet}）。", message);
		}
		Assert.Single(fixture.Worker.Requests, request => request.Command == "regenerate");
		Assert.Collection(fixture.Worker.Requests.Where(item => item.Command == "set-enabled"),
			request => { Assert.Equal(other.Id, request.Argument); Assert.False(request.Enabled); },
			request => { Assert.Equal(role.Id, request.Argument); Assert.True(request.Enabled); });
		var enabled = Assert.Single(await fixture.Service.GetRolesWithStateAsync(default), item => item.Enabled == true);
		Assert.Equal(fail ? other.Id : role.Id, enabled.Role.Id);
		Assert.Equal(new[] { fixture.ManagedId, Assert.Single(enabled.Role.ModIds) }, await ActiveEntriesAsync(fixture));
	}

	[Fact]
	public async Task ArchiveAcquiredAfterPreflightIsRejectedBeforeRegenerate()
	{
		using var fixture = await Fixture.CreateAsync();
		fixture.SetArchiveOwner("sdkgroup.existing", enabled: false, Dp8Helmet);
		fixture.Worker.CandidateArchives = [Dp8Helmet];
		fixture.Worker.RoleArchives["sdkgroup.role"] = [Dp8Helmet];
		await fixture.Service.PreflightArchivesAsync([Dp8Helmet], default);

		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.AddAsync(fixture.Pair,
			IasRoleSource.PatchMod, default, (_, _) =>
			{
				fixture.SetArchiveOwner("sdkgroup.existing", enabled: true, Dp8Helmet);
				return Task.CompletedTask;
			}));

		Assert.Contains($"『sdkgroup.existing』占用同一装备（{Dp8Helmet}）", error.Message);
		Assert.Contains(fixture.Worker.Requests, request => request.Command == "import");
		Assert.DoesNotContain(fixture.Worker.Requests, request => request.Command == "regenerate");
		Assert.Empty(fixture.Service.GetRoles());
		Assert.Equal("sdkgroup.existing", Assert.Single(await fixture.Service.GetArchiveOccupancyAsync(default)).Id);
	}

	[Fact]
	public async Task OfficialArchiveFailureTranslatesOwnerAndEquipment()
	{
		using var fixture = await Fixture.CreateAsync();
		Directory.CreateDirectory(Path.GetDirectoryName(fixture.Paths.DbPath)!);
		using var readPool = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.Paths.DbPath};Mode=ReadOnly;Cache=Shared");
		using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={fixture.Paths.DbPath};Pooling=False"))
		{
			db.Open();
			using var command = db.CreateCommand();
			command.CommandText = $"""
				CREATE TABLE game_data_authority_kits (item_id, archive_id, display_name, kit_kind, set_id, dlc_id);
				INSERT INTO game_data_authority_kits VALUES (1, '{Dp8Helmet}', 'DP-8 头盔', 1, 0, 0);
				""";
			command.ExecuteNonQuery();
		}
		fixture.SetArchiveOwner("sdkgroup.existing", enabled: true, Dp8Helmet);
		fixture.Worker.RegenerateError = $"IAS worker regenerate 失败（退出码 1）：启用的 Mod 占用同一装备 Archive，请取消勾选其中一个：{Dp8Helmet}\n诊断日志：sandbox";

		try
		{
			var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
				fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default));
			Assert.Equal($"与已启用角色『sdkgroup.existing』占用同一装备（DP-8 头盔 / {Dp8Helmet}），请先停用其中一个。", error.Message);
			Assert.Contains("诊断日志：sandbox", error.InnerException!.Message);
		}
		finally { Microsoft.Data.Sqlite.SqliteConnection.ClearPool(readPool); }
	}

#if WINDOWS
	[Fact]
	public async Task PatchUnitTargetIsCheckedBeforeCallingPackager()
	{
		using var fixture = await Fixture.CreateAsync();
		fixture.SetArchiveOwner("sdkgroup.existing", enabled: true, Dp8Helmet);
		var sdk = Path.Combine(fixture.Root, "sdk");
		var bindings = Directory.CreateDirectory(Path.Combine(sdk, "hd2_system")).FullName;
		File.WriteAllText(Path.Combine(bindings, "resource_binding_targets.json"), $$"""
			{"targets": {"{{Dp8Helmet}}": {"domain":"HELMET","equipment":[{"unit_ids":["a"]}]} } }
			""");
		var patch = Directory.CreateDirectory(Path.Combine(fixture.Root, "patch-input")).FullName;
		// 补丁文件名与实际 Unit 目标不同，预检应以转换器选出的 Archive 为准。
		using (var output = File.Create(Path.Combine(patch, "0000000000000002.patch_0")))
		using (var writer = new BinaryWriter(output))
		{
			writer.Write(0xF0000011u);
			writer.Write(1u);
			writer.Write(1u);
			writer.Write(new byte[60]);
			writer.Write(0ul);
			writer.Write(0xe0a48d0be9a7453ful);
			writer.Write(1ul);
			writer.Write(0ul);
			writer.Write(10ul);
			writer.Write(0xe0a48d0be9a7453ful);
			writer.Write(new byte[64]);
		}
		var calls = 0;
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			HD2ModManager.Services.Ias.IasModuleService.ConvertPatchWithPreflightAsync(fixture.Service, Directory.GetFiles(patch), sdk, () =>
			{
				calls++;
				throw new InvalidOperationException("不应进入打包器");
			}, default));

		Assert.Contains(Dp8Helmet, error.Message);
		Assert.Equal(0, calls);
	}
#endif

	[Fact]
	public async Task GraphicsRequiresIasAndReShadeAndReplacesTheManagedDataAfterEachChange()
	{
		using var fixture = await Fixture.CreateAsync();
		await fixture.Service.SetEnabledInActiveProfileAsync(false, default);
		var disabled = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetReShadeAsync(true, default));
		Assert.Equal("请先打开 IAS。", disabled.Message);
		Assert.Empty(fixture.Worker.Requests);
		await fixture.Service.SetEnabledInActiveProfileAsync(true, default);
		var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetDlssAsync(IasDlssMode.FrameGeneration, default));
		Assert.Equal("请先打开 ReShade 滤镜。", missing.Message);
		fixture.Worker.Requests.Clear();
		var deployments = fixture.DeployCalls;

		Assert.False(await fixture.Service.SetReShadeAsync(true, default));
		await fixture.Service.SetDlssAsync(IasDlssMode.FrameGeneration, default);
		await fixture.Service.SetDlssAsync(IasDlssMode.NeuralRendering, default);
		await fixture.Service.SetDlssAsync(IasDlssMode.Off, default);
		await fixture.Service.SetDlssAsync(IasDlssMode.FrameGeneration, default);
		Assert.True(await fixture.Service.SetReShadeAsync(false, default));
		Assert.False(await fixture.Service.SetReShadeAsync(false, default));

		Assert.Equal(new[] { "reshade-install", "regenerate", "dlss-install", "regenerate", "dlss-install", "regenerate",
			"dlss-remove", "regenerate", "dlss-install", "regenerate", "reshade-remove", "regenerate" },
			fixture.Worker.Requests.Where(request => request.Command != "graphics-status").Select(request => request.Command));
		Assert.Equal(new[] { "fg", "nr", "fg" }, fixture.Worker.Requests.Where(request => request.Command == "dlss-install")
			.Select(request => request.Argument));
		Assert.Equal(new IasGraphicsState(false, IasDlssMode.Off), await fixture.Service.GetGraphicsStateAsync(default));
		Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
		Assert.Equal(deployments + 6, fixture.DeployCalls);
		Assert.False(File.Exists(Path.Combine(fixture.Game, "bin", "dxgi.dll")));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task GraphicsRollsBackRuntimeManagedModAndCapeSettings(bool failInWorker)
	{
		using var fixture = await Fixture.CreateAsync();
		if (failInWorker)
			File.WriteAllText(Path.Combine(fixture.Game, "bin", "ShaderToggler.ini"), "existing cape settings");
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory, fixture.Game);
		fixture.Worker.FailRegenerate = failInWorker;
		fixture.FailProfileDeploy = !failInWorker;

		await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetReShadeAsync(true, default));
		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory, fixture.Game));
		Assert.Equal(new IasGraphicsState(false, IasDlssMode.Off), await fixture.Service.GetGraphicsStateAsync(default));
	}

	[Fact]
	public async Task GraphicsRollsBackCascadeRemovalWhenRegenerationFails()
	{
		using var fixture = await Fixture.CreateAsync();
		await fixture.Service.SetReShadeAsync(true, default);
		await fixture.Service.SetDlssAsync(IasDlssMode.FrameGeneration, default);
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory, fixture.Game);
		fixture.Worker.FailRegenerate = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetReShadeAsync(false, default));

		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory, fixture.Game));
		Assert.Equal(new IasGraphicsState(true, IasDlssMode.FrameGeneration), await fixture.Service.GetGraphicsStateAsync(default));
	}

	[Fact]
	public async Task ReShadeConflictPreservesTheOfficialMessageAndGameDll()
	{
		using var fixture = await Fixture.CreateAsync();
		var dxgi = Path.Combine(fixture.Game, "bin", "dxgi.dll");
		File.WriteAllText(dxgi, "foreign ReShade");
		fixture.Worker.GraphicsError = ReShadeConflict;
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.SetReShadeAsync(true, default));
		Assert.Equal(ReShadeConflict, error.Message);
		Assert.Equal("foreign ReShade", File.ReadAllText(dxgi));
		Assert.DoesNotContain(fixture.Worker.Requests, request => request.Command == "regenerate");
		Assert.Equal(0, fixture.DeployCalls);
	}

	[Fact]
	public async Task GraphicsRiskAcknowledgementSurvivesAServiceRestart()
	{
		using var fixture = await Fixture.CreateAsync();
		Assert.False(fixture.Service.GraphicsRiskAcknowledged);
		await fixture.Service.AcknowledgeGraphicsRiskAsync(default);
		var reopened = new IasDeploymentService(fixture.Paths, fixture.Game, fixture.Http, fixture.Worker, () => false);
		Assert.True(reopened.GraphicsRiskAcknowledged);
	}

	[Fact]
	public async Task ChangeRegeneratesOnceAndReplacesTheManagedModInPlace()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		Assert.Equal("sdkgroup.role", role.Id);
		Assert.Equal(new[] { "import", "archive-occupancy", "set-enabled", "regenerate", "status" },
			fixture.Worker.Requests.Select(request => request.Command));
		var initial = await fixture.Service.LoadModsAsync(default);
		Assert.Equal(2, initial.Nodes.Count);
		Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
		Assert.Equal(2, IasDeploymentService.Active(initial)!.Entries.Count);
		var managed = initial.Nodes[new(fixture.ManagedId)];
		Assert.Equal(fixture.ManagedRelativePath, managed.RelativePath);
		Assert.Contains("IAS 系统", managed.Metadata.Notes);
		Assert.Contains("IAS 角色", initial.Nodes[new(Assert.Single(role.ModIds))].Metadata.Notes);
		Assert.True(File.Exists(Path.Combine(fixture.Service.Sources(role.Id), "main", "a7c4c9d700000000.patch_0")));
		Assert.False(Directory.Exists(fixture.Snapshot));

		await fixture.Service.RemoveAsync(role.Id, default);

		Assert.Equal(new[] { "remove", "regenerate" }, fixture.Worker.Requests.Skip(5).Select(request => request.Command));
		var after = await fixture.Service.LoadModsAsync(default);
		Assert.Single(after.Nodes);
		Assert.Equal(fixture.ManagedId, Assert.Single(IasDeploymentService.Active(after)!.Entries).NodeId.Value);
		Assert.Equal(fixture.ManagedRelativePath, after.Nodes[new(fixture.ManagedId)].RelativePath);
		Assert.Empty(fixture.Service.GetRoles());
		Assert.False(Directory.Exists(fixture.Service.Sources(role.Id)));
	}

	[Fact]
	public async Task UninstallKeepingRolesTakesRoleModsOutOfTheProfile()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		Assert.Contains(Assert.Single(role.ModIds), await ActiveEntriesAsync(fixture));
		var worker = Path.Combine(fixture.Paths.AppRootDirectory, "ias", "worker");
		Directory.CreateDirectory(worker);
		await File.WriteAllTextAsync(Path.Combine(worker, "WinRT.Runtime.dll"), "模拟按需下载的运行库");

		await fixture.Service.UninstallAsync(removeRoles: false, default);

		Assert.False(Directory.Exists(worker));
		Assert.Empty(await ActiveEntriesAsync(fixture));
		var nodes = (await fixture.Service.LoadModsAsync(default)).Nodes;
		Assert.Contains(nodes.Keys, id => id.Value == Assert.Single(role.ModIds));
		Assert.Single(fixture.Service.GetRoles());
	}

	[Fact]
	public async Task ModelFitSettingsBelongToTheRoleAndHeadCanFollowGlobalAgain()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		Assert.Equal(1, role.StandardModelScale);
		Assert.Null(role.ModelScaleOverride);
		Assert.Equal(1.2, (role with { StandardModelScale = 1.2 }).ModelScaleOverride);
		Assert.Null(role.StandardHeadScale);
		await fixture.Service.SaveStandardModelScaleAsync(role.Id, 1.03, 0.9, default);
		var saved = Assert.Single(fixture.Service.GetRoles());
		Assert.Equal(1.03, saved.StandardModelScale);
		Assert.Equal(1.03, saved.ModelScaleOverride);
		Assert.Equal(0.9, saved.StandardHeadScale);
		await fixture.Service.SaveStandardModelScaleAsync(role.Id, 1.03, null, default);
		Assert.Null(Assert.Single(fixture.Service.GetRoles()).StandardHeadScale);
		await fixture.Service.SaveStandardModelScaleAsync(role.Id, 1, null, default);
		Assert.Equal(1, Assert.Single(fixture.Service.GetRoles()).ModelScaleOverride);
		await fixture.Service.SaveStandardModelScaleAsync(role.Id, null, 0.95, default);
		var headOnly = Assert.Single(fixture.Service.GetRoles());
		Assert.Null(headOnly.ModelScaleOverride);
		Assert.Equal(0.95, headOnly.StandardHeadScale);
	}

	[Fact]
	public async Task TotalToggleRestoresOnlyEnabledRolesAndKeepsFiles()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var before = Inventory(fixture.Runtime, fixture.IasLibrary);

		await fixture.Service.SetEnabledInActiveProfileAsync(false, default);
		Assert.Empty(await ActiveEntriesAsync(fixture));
		Assert.Equal(2, (await fixture.Service.LoadModsAsync(default)).Nodes.Count);
		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary));
		await fixture.Service.SetEnabledInActiveProfileAsync(true, default);
		Assert.Equal(new[] { fixture.ManagedId, Assert.Single(role.ModIds) }, await ActiveEntriesAsync(fixture));

		await fixture.Service.SetCharacterEnabledAsync(role.Id, false, default);
		await fixture.Service.SetEnabledInActiveProfileAsync(false, default);
		await fixture.Service.SetEnabledInActiveProfileAsync(true, default);
		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));
	}

	[Fact]
	public async Task ReEnablingIasAfterManagedModDeletedRegeneratesAndRedeploys()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var deletedId = fixture.ManagedId;
		await DeleteModFromLibraryAsync(fixture, deletedId);
		var workerCalls = fixture.Worker.Requests.Count;
		var deployments = fixture.DeployCalls;

		await fixture.Service.SetEnabledInActiveProfileAsync(true, default);

		Assert.Contains(fixture.Worker.Requests.Skip(workerCalls), request => request.Command == "regenerate");
		var rebuiltId = Assert.NotNull(fixture.Service.ManagedModId);
		Assert.NotEqual(deletedId, rebuiltId);
		var entries = await ActiveEntriesAsync(fixture);
		Assert.Contains(rebuiltId, entries);
		Assert.Contains(Assert.Single(role.ModIds), entries);
		Assert.Equal(deployments + 1, fixture.DeployCalls);
	}

	[Fact]
	public async Task ReEnablingIasAfterRoleModDeletedSkipsMissingRoleWithoutGuidError()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var deletedRoleModId = Assert.Single(role.ModIds);
		await DeleteModFromLibraryAsync(fixture, deletedRoleModId);

		await fixture.Service.SetEnabledInActiveProfileAsync(false, default);
		await fixture.Service.SetEnabledInActiveProfileAsync(true, default);

		Assert.Equal(fixture.ManagedId, Assert.Single(await ActiveEntriesAsync(fixture)));

		var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			fixture.Service.SetCharacterEnabledAsync(role.Id, true, default));
		Assert.Contains("Mod 库文件已删除", error.Message);
		Assert.DoesNotContain(deletedRoleModId.ToString("N"), error.Message, StringComparison.OrdinalIgnoreCase);
	}

	private static async Task DeleteModFromLibraryAsync(Fixture fixture, Guid modId)
	{
		var store = new JsonModLibraryStore(fixture.Paths, allowLegacyMigration: false);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var target = new ModNodeId(modId);
		if (snapshot.Nodes.TryGetValue(target, out var node))
			IasFileTree.Delete(Path.Combine(fixture.Paths.ModsDirectory, node.RelativePath));
		var nodes = snapshot.Nodes.Where(pair => pair.Key != target).ToDictionary(pair => pair.Key, pair => pair.Value);
		var profiles = snapshot.Profiles.Select(profile => profile with
		{
			Entries = profile.Entries.Where(entry => entry.NodeId != target).ToArray()
		}).ToArray();
		await store.SaveAsync(snapshot with { Nodes = nodes, Profiles = profiles }, default);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RoleToggleRegeneratesManagedDataAndOnlyDeploysWhenIasIsOn(bool inProfile)
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		if (!inProfile) await fixture.Service.SetEnabledInActiveProfileAsync(false, default);
		var deployments = fixture.DeployCalls;
		var workerCalls = fixture.Worker.Requests.Count;

		await fixture.Service.SetCharacterEnabledAsync(role.Id, false, default);

		Assert.Equal(new[] { "set-enabled", "status", "regenerate" },
			fixture.Worker.Requests.Skip(workerCalls).Select(request => request.Command));
		Assert.False(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.True(Directory.Exists(fixture.Service.Sources(role.Id)));
		Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
		Assert.Equal("generated:0", File.ReadAllText(Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath, "9ba626afa44a3aa3.patch_0")));
		Assert.Equal(inProfile ? new[] { fixture.ManagedId } : [], await ActiveEntriesAsync(fixture));
		Assert.Equal(deployments + (inProfile ? 1 : 0), fixture.DeployCalls);

		await fixture.Service.SetCharacterEnabledAsync(role.Id, true, default);
		Assert.True(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.Equal(inProfile ? new[] { fixture.ManagedId, Assert.Single(role.ModIds) } : [], await ActiveEntriesAsync(fixture));
		Assert.Equal(deployments + (inProfile ? 2 : 0), fixture.DeployCalls);
	}

	[Theory]
	[InlineData("total")]
	[InlineData("worker")]
	[InlineData("deployment")]
	public async Task ToggleFailureRestoresOfficialFlagsAndExactLibraryBytes(string failure)
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory);
		fixture.Worker.FailRegenerate = failure == "worker";
		fixture.FailProfileDeploy = failure != "worker";

		await Assert.ThrowsAsync<InvalidOperationException>(() => failure == "total"
			? fixture.Service.SetEnabledInActiveProfileAsync(false, default)
			: fixture.Service.SetCharacterEnabledAsync(role.Id, false, default));

		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory));
		Assert.True(Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.Equal(new[] { fixture.ManagedId, Assert.Single(role.ModIds) }, await ActiveEntriesAsync(fixture));
	}

	private static async Task<Guid[]> ActiveEntriesAsync(Fixture fixture) =>
		IasDeploymentService.Active(await fixture.Service.LoadModsAsync(default))!.Entries.Select(entry => entry.NodeId.Value).ToArray();

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task SameIdentitySkipsIdenticalAndUpdatesChangedPackageInPlace(bool enabled)
	{
		using var fixture = await Fixture.CreateAsync();
		var installed = await fixture.AddDirectAsync();
		if (!enabled) await fixture.Service.SetCharacterEnabledAsync(installed.Role.Id, false, default);
		var modId = new ModNodeId(Assert.Single(installed.Role.ModIds));
		var node = (await fixture.Service.LoadModsAsync(default)).Nodes[modId];
		var directory = Path.Combine(fixture.Paths.ModsDirectory, node.RelativePath);
		var settings = ModSettingsFile.TryRead(directory)! with { EnabledMaterialPatches = ["custom-material"] };
		Assert.Null(ModSettingsFile.TryWrite(directory, settings));
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory);
		fixture.Worker.Requests.Clear();

		var same = await fixture.AddDirectAsync();

		Assert.Equal(IasAddDisposition.Identical, same.Disposition);
		Assert.Empty(fixture.Worker.Requests);
		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory));
		Assert.False(Directory.Exists(fixture.Snapshot));

		fixture.ChangeCompanion("Updated title", "fixture-group");
		var updated = await fixture.AddDirectAsync();
		Assert.Equal(IasAddDisposition.Updated, updated.Disposition);
		Assert.Equal(installed.Role.Name, updated.Role.Name);
		Assert.Equal(installed.Role.AddedAt, updated.Role.AddedAt);
		Assert.Equal(modId.Value, Assert.Single(updated.Role.ModIds));
		Assert.Equal(enabled, Assert.Single(await fixture.Service.GetRolesWithStateAsync(default)).Enabled);
		Assert.Equal(new[] { "custom-material" }, ModSettingsFile.TryRead(directory)!.EnabledMaterialPatches);
		Assert.Single(fixture.Worker.Requests, request => request.Command == "regenerate");
		Assert.Equal(enabled, (await ActiveEntriesAsync(fixture)).Contains(modId.Value));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task LibraryScanFindsAndAdoptsMarkedAndOrdinaryIasNodes(bool legacy)
	{
		using var fixture = await Fixture.CreateAsync();
		var id = ModNodeId.New();
		var directory = Path.Combine(fixture.Paths.ModsDirectory, "library-role");
		Directory.CreateDirectory(directory);
		File.WriteAllText(Path.Combine(directory, "a7c4c9d700000000.patch_0"), "main-patch");
		File.Copy(fixture.Pair[1], Path.Combine(directory, "Sample.hd2irpack.zip"));
		var snapshot = await fixture.Service.LoadModsAsync(default);
		var node = new ModNode(id, "library-role", new("库里旧角色", legacy ? "[IAS 角色]" : "旧版普通导入",
			DateTimeOffset.UnixEpoch, null), [new("a7c4c9d700000000", 0)], []);
		var store = new JsonModLibraryStore(fixture.Paths, allowLegacyMigration: false);
		await store.SaveAsync(snapshot with { Nodes = snapshot.Nodes.Append(KeyValuePair.Create(id, node)).ToDictionary() }, default);
		fixture.SetArchiveOwner("sdkgroup.existing", enabled: true, Dp8Helmet);
		fixture.Worker.RoleArchives["sdkgroup.role"] = [Dp8Helmet];

		var scan = await fixture.Service.ScanRolesAsync(default);
		var candidate = Assert.Single(scan.Library);
		Assert.Equal(id.Value, candidate.ModId);
		Assert.Equal(legacy, candidate.Legacy);
		Assert.NotNull(candidate.CompanionPath);
		Assert.Equal("archive-occupancy", Assert.Single(fixture.Worker.Requests).Command);
		Assert.Equal("sdkgroup.existing", Assert.Single(scan.Occupants).Id);

		var added = await fixture.Service.AdoptLibraryRoleAsync(candidate.ModId, default);
		Assert.Equal(id.Value, Assert.Single(added.Role.ModIds));
		Assert.Equal("库里旧角色", added.Role.Name);
		Assert.NotNull(added.Conflict);
		Assert.Single(fixture.Worker.Requests, request => request.Command == "regenerate");
		Assert.Equal(new[] { "sdkgroup.existing", added.Role.Id },
			fixture.Worker.Requests.Where(request => request.Command == "set-enabled").Select(request => request.Argument));
		scan = await fixture.Service.ScanRolesAsync(default);
		Assert.Empty(scan.Library);
		var registered = Assert.Single(scan.Registered);
		Assert.True(registered.Enabled);
		Assert.False(registered.MissingFromLibrary);
		Assert.Equal(registered.Role.LibraryRevision, registered.Revision);

		var patch = Path.Combine(directory, "a7c4c9d700000000.patch_0");
		File.AppendAllText(patch, "-modified");
		var changed = Assert.Single((await fixture.Service.ScanRolesAsync(default)).Registered);
		Assert.NotEqual(registered.Revision, changed.Revision);
		var renumbered = Path.Combine(directory, "a7c4c9d700000000.patch_2");
		File.Move(patch, renumbered);
		var normalized = Assert.Single((await fixture.Service.ScanRolesAsync(default)).Registered);
		Assert.False(normalized.MissingFromLibrary);
		File.Delete(renumbered);
		var missing = Assert.Single((await fixture.Service.ScanRolesAsync(default)).Registered);
		Assert.True(missing.MissingFromLibrary);
		Assert.True(missing.Enabled);
		Assert.Single(fixture.Worker.Requests, request => request.Command == "regenerate");
	}

	[Fact]
	public async Task RedropRecoversLegacyMainAndItsOptionsWithoutADuplicate()
	{
		using var fixture = await Fixture.CreateAsync();
		fixture.UseManifestMain();
		var original = (await fixture.AddDirectAsync()).Role;
		var root = new ModNodeId(Assert.Single(original.ModIds));
		var before = await fixture.Service.LoadModsAsync(default);
		Assert.True(original.OwnedModIds!.Length > 1);
		var originalDirectory = Path.Combine(fixture.Paths.ModsDirectory, before.Nodes[root].RelativePath);
		File.Delete(Path.Combine(originalDirectory, "IAS_Companion.hd2irpack.zip"));
		File.Delete(Path.Combine(fixture.IasLibrary, "roles.json"));
		File.Delete(Path.Combine(fixture.IasLibrary, original.Id + ".json"));
		IasFileTree.Delete(fixture.Service.Sources(original.Id));

		var legacy = Assert.Single((await fixture.Service.ScanRolesAsync(default)).Library);
		Assert.True(legacy.Legacy);
		Assert.Null(legacy.CompanionPath);
		var recovered = await fixture.AddDirectAsync();

		Assert.Equal(IasAddDisposition.Installed, recovered.Disposition);
		Assert.Equal(original.ModIds, recovered.Role.ModIds);
		Assert.Equal(original.OwnedModIds.Order(), recovered.Role.OwnedModIds!.Order());
		Assert.Equal(before.Nodes.Keys.OrderBy(key => key.Value),
			(await fixture.Service.LoadModsAsync(default)).Nodes.Keys.OrderBy(key => key.Value));
		Assert.Empty((await fixture.Service.ScanRolesAsync(default)).Library);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task RollbackRestoresDeletedRuntimeFileAndExactLibraryBytes(bool failInWorker)
	{
		using var fixture = await Fixture.CreateAsync();
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory);
		fixture.Worker.FailRegenerate = failInWorker;
		fixture.FailProfileDeploy = !failInWorker;

		await Assert.ThrowsAsync<InvalidOperationException>(() =>
			fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default));

		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory));
		Assert.False(Directory.Exists(fixture.Snapshot));
		Assert.Single((await fixture.Service.LoadModsAsync(default)).Nodes);
		Assert.Empty(fixture.Service.GetRoles());
		Assert.All(fixture.Worker.Requests, request =>
		{
			Assert.Equal(fixture.Game, request.GameRoot);
			Assert.Equal(fixture.IasLibrary, request.Library);
		});
		fixture.Worker.FailRegenerate = false;
		fixture.FailProfileDeploy = false;
		await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		Assert.False(Directory.Exists(fixture.Snapshot));
		Assert.Single(fixture.Service.GetRoles());
	}

	[Fact]
	public async Task RunningGameBlocksEveryWriteBeforeSnapshotOrWorker()
	{
		using var fixture = await Fixture.CreateAsync();
		fixture.GameRunning = true;
		Func<Task>[] operations =
		[
			() => fixture.Service.InstallAsync(null, null, default),
			() => fixture.Service.UninstallAsync(true, default),
			() => fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default),
			() => fixture.Service.RemoveAsync("role", default),
			() => fixture.Service.SetEnabledInActiveProfileAsync(false, default),
			() => fixture.Service.SetCharacterEnabledAsync("role", false, default),
			() => fixture.Service.SetReShadeAsync(true, default),
			() => fixture.Service.SetDlssAsync(IasDlssMode.Off, default),
			() => fixture.Service.AcknowledgeGraphicsRiskAsync(default),
			() => fixture.Service.ToStandardAsync("role", (_, _, _) => throw new InvalidOperationException(), default),
			() => fixture.Service.RecoverAsync(default)
		];
		foreach (var operation in operations)
			Assert.Equal(IasGameRunningException.Notice, (await Assert.ThrowsAsync<IasGameRunningException>(operation)).Message);

		Assert.False(Directory.Exists(fixture.Snapshot));
		Assert.False(fixture.Service.GraphicsRiskAcknowledged);
		Assert.Empty(fixture.Worker.Requests);
		Assert.Equal(0, fixture.DeployCalls);
	}

	[Fact]
	public async Task RollbackSkipsIdenticalFileWithAReadOnlyShare()
	{
		using var fixture = await Fixture.CreateAsync();
		var dll = Path.Combine(fixture.Runtime, "hd2ias_companion_launcher.dll");
		File.WriteAllText(dll, "mapped");
		using var readLock = File.Open(dll, FileMode.Open, FileAccess.Read, FileShare.Read);
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory);
		fixture.Worker.FailRegenerate = true;

		var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default));

		Assert.Equal("模拟更新运行目录后失败。", error.Message);
		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory));
		Assert.False(Directory.Exists(fixture.Snapshot));
	}

	[Fact]
	public async Task RollbackReportsLockedChangesAndNextWriteRecoversThroughANewService()
	{
		if (!OperatingSystem.IsWindows()) return;
		using var fixture = await Fixture.CreateAsync();
		var dll = Path.Combine(fixture.Runtime, "hd2ias_companion_launcher.dll");
		var second = Path.Combine(fixture.Runtime, "another.dll");
		File.WriteAllText(dll, "old");
		File.WriteAllText(second, "old");
		var before = Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory);
		fixture.Worker.FailRegenerate = true;

		var locks = new List<FileStream>();
		try
		{
			fixture.Worker.BeforeRegenerateFailure = () =>
			{
				foreach (var path in new[] { dll, second })
				{
					File.WriteAllText(path, "new");
					locks.Add(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
				}
			};
			var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
				fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default));
			Assert.Contains("IAS 恢复失败，快照已保留", error.Message);
			Assert.Contains(dll, error.Message);
			Assert.Contains(second, error.Message);
			Assert.Contains("诊断日志", error.Message);
			var log = Assert.Single(Directory.GetFiles(Path.Combine(fixture.Ias, "logs")));
			Assert.Contains(dll, File.ReadAllText(log));
			Assert.Contains(second, File.ReadAllText(log));
			Assert.True(Directory.Exists(fixture.Snapshot));
			Assert.False(File.Exists(Path.Combine(fixture.Runtime, "new")));
			Assert.True(File.Exists(Path.Combine(fixture.Runtime, "permanent")));
			Assert.Empty(fixture.Service.GetRoles());
			fixture.GameRunning = true;
			await Assert.ThrowsAsync<IasGameRunningException>(() => fixture.Service.RecoverAsync(default));
			Assert.True(Directory.Exists(fixture.Snapshot));
		}
		finally
		{
			foreach (var handle in locks) handle.Dispose();
		}

		var reopened = new IasDeploymentService(fixture.Paths, fixture.Game, fixture.Http, fixture.Worker, () => false);
		await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.RemoveAsync("不存在", default));
		Assert.Equal(before, Inventory(fixture.Runtime, fixture.IasLibrary, fixture.Paths.ModsDirectory));
		Assert.False(Directory.Exists(fixture.Snapshot));
	}

	[Fact]
	public async Task LegacyRuntimeSnapshotIsRestoredBeforeTheNextWrite()
	{
		using var fixture = await Fixture.CreateAsync();
		var missing = Path.Combine(fixture.Runtime, "permanent");
		var copy = Path.Combine(fixture.Snapshot, "Runtime", "fake-game", "permanent");
		Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
		File.Move(missing, copy);
		await fixture.Service.AcknowledgeGraphicsRiskAsync(default);
		Assert.Equal("恢复永久删除内容", File.ReadAllText(missing));
		Assert.True(fixture.Service.GraphicsRiskAcknowledged);
		Assert.False(Directory.Exists(fixture.Snapshot));
	}

	[Fact]
	public async Task LegacySnapshotWithUnknownTargetsKeepsCopiesAndReportsBothFailures()
	{
		using var fixture = await Fixture.CreateAsync();
		var oldNode = Path.Combine(fixture.Snapshot, "manager", "nodes", "2", "patch");
		var oldShader = Path.Combine(fixture.Snapshot, "game", "ShaderToggler.ini");
		Directory.CreateDirectory(Path.GetDirectoryName(oldNode)!);
		Directory.CreateDirectory(Path.GetDirectoryName(oldShader)!);
		File.WriteAllText(oldNode, "patch");
		File.WriteAllText(oldShader, "shader");

		var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.RecoverAsync(default));

		Assert.Contains("管理器 Mod 节点原路径", error.Message);
		Assert.Contains("原游戏目录", error.Message);
		Assert.Contains("诊断日志", error.Message);
		Assert.True(File.Exists(oldNode));
		Assert.True(File.Exists(oldShader));
		Assert.False(File.Exists(Path.Combine(fixture.Game, "bin", "ShaderToggler.ini")));
		Assert.Empty(fixture.Worker.Requests);
	}

	[Fact]
	public async Task ClassifiesZipDirectoriesWithoutInspectingPayloadsAndGroupsOneRole()
	{
		using var fixture = await Fixture.CreateAsync();
		Assert.Equal(IasInputKind.PatchMod, IasPackageDetector.Classify(fixture.Pair[0]));
		Assert.Equal(IasInputKind.IasPackage, IasPackageDetector.Classify(fixture.Pair[1]));
		var vpk = Path.Combine(fixture.Root, "sample.vpk");
		File.WriteAllBytes(vpk, []);
		Assert.Equal(IasInputKind.L4d2Vpk, IasPackageDetector.Classify(vpk));
		Assert.Equal(IasInputKind.Unsupported, IasPackageDetector.Classify(Path.Combine(fixture.Root, "missing.zip")));

		var combined = Path.Combine(fixture.Root, "combined.zip");
		using (var archive = ZipFile.Open(combined, ZipArchiveMode.Create))
			foreach (var part in fixture.Pair) archive.CreateEntryFromFile(part, Path.GetFileName(part));
		Assert.Equal(IasInputKind.IasPackage, IasPackageDetector.Classify(combined));
#if WINDOWS
		var module = new HD2ModManager.Services.Ias.IasModuleService(() => fixture.Paths, () => fixture.Game, fixture.Http);
		var classification = module.Classify(fixture.Pair);
		Assert.Equal(1, classification.Supported);
		Assert.Equal(0, classification.Unsupported);
#endif
		using var workspace = new IasDropWorkspace();
		var prepared = await workspace.InspectAsync(combined, default);
		await fixture.Service.AddPreparedAsync([prepared], default);
		Assert.Single(fixture.Service.GetRoles());
	}

	[Fact]
	public async Task ManifestRoleOptionSurvivesWindowRedeploymentAndLaterOptionWrites()
	{
		using var fixture = await Fixture.CreateAsync(shareOptionActivations: true);
		var windowOptions = fixture.SharedOptions!;
		fixture.Worker.UseEmptyDataPatch = true;
		await using var reader = CoreServices.CreateModInformationReader();
		await using var center = CoreServices.CreateModInformationCenter(fixture.Paths, reader);
		var executor = new RecordingExecutor();
		ProfileApplyService CreateApply(OptionActivationStore options) => new(center, CoreServices.CreateApplyPlanner(),
			executor, paths: fixture.Paths, optionActivations: options);
		var windowApply = CreateApply(windowOptions);
		var main = WriteManifestRole(fixture.Root);
		var preview = Path.Combine(fixture.Root, "preflight");
		IasFileTree.Extract(main, preview, default);
		var plan = await CoreServices.CreateModImportPlanner().PlanFolderAsync(preview);
		Assert.Single(plan.Items, item => item.Role == ImportPlanItemRole.PlaceholderHost);
		Assert.DoesNotContain(plan.Items, item => item.Role == ImportPlanItemRole.Host);
		Assert.Contains(plan.Items, item => item.Role == ImportPlanItemRole.Option);

		var role = await fixture.Service.AddAsync([main, fixture.Pair[1]], IasRoleSource.IasPackage, default);

		var snapshot = await fixture.Service.LoadModsAsync(default);
		var host = snapshot.Nodes[new(Assert.Single(role.ModIds))];
		Assert.True(host.Metadata.IsLogicalContainer);
		Assert.Contains(IasDeploymentService.Active(snapshot)!.Entries, entry => entry.NodeId == host.Id);
		var option = Assert.Single(OptionRelationshipGraph.Create(snapshot).GetDirectOptions(host.Id));
		Assert.True(File.Exists(Path.Combine(fixture.Paths.ModsDirectory, option.RelativePath, ManifestRolePatch)));

		var optionsPath = Path.Combine(fixture.Paths.ModsDirectory, "option-activations.json");
		var profile = IasDeploymentService.Active(snapshot)!;
		var gameData = Path.Combine(fixture.Game, "data");
		var freshOptions = CoreServices.CreateOptionActivationStore(fixture.Paths);
		Assert.True(freshOptions.CreateSnapshot().IsEnabled(option.Id.Value.ToString("N"), host.Id.Value.ToString("N")));
		var freshResult = await CreateApply(freshOptions).ApplyAsync(profile, snapshot, fixture.Paths.ModsDirectory, gameData);
		Assert.True(freshResult.Success, string.Join("；", freshResult.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));
		Assert.Contains(executor.Plan!.Operations, operation => operation.NodeId == option.Id && Path.GetFileName(operation.SourcePath) == ManifestRolePatch);

		var result = await windowApply.ApplyAsync(profile, snapshot, fixture.Paths.ModsDirectory, gameData);
		Assert.True(result.Success, string.Join("；", result.Issues.Select(issue => $"{issue.Code}: {issue.Message}")));
		Assert.Contains(executor.Plan!.Operations, operation => operation.NodeId == option.Id && Path.GetFileName(operation.SourcePath) == ManifestRolePatch);

		// 模拟窗口保存另一个选项时重写整份激活文件。
		var otherOption = Guid.NewGuid().ToString("N");
		var otherHost = Guid.NewGuid().ToString("N");
		await windowOptions.SetEnabledAsync(otherOption, otherHost, false);
		var saved = await OptionActivationStore.TryLoadReadOnlySnapshotAsync(optionsPath);
		Assert.True(saved.IsEnabled(option.Id.Value.ToString("N"), host.Id.Value.ToString("N")));
		Assert.True(saved.HasState(otherOption, otherHost));
	}

	[Fact]
	public async Task StandardConversionAndRoleRemovalKeepWindowOptionsInSyncIncludingRollback()
	{
		using var fixture = await Fixture.CreateAsync(shareOptionActivations: true);
		var options = fixture.SharedOptions!;
		var role = await fixture.Service.AddAsync([WriteManifestRole(fixture.Root), fixture.Pair[1]], IasRoleSource.IasPackage, default);
		var roleHost = new ModNodeId(Assert.Single(role.ModIds));
		var roleOption = Assert.Single(OptionRelationshipGraph.Create(await fixture.Service.LoadModsAsync(default)).GetDirectOptions(roleHost));
		var optionKey = roleOption.Id.Value.ToString("N");
		var hostKey = roleHost.Value.ToString("N");
		var optionsPath = Path.Combine(fixture.Paths.ModsDirectory, "option-activations.json");
		var beforeToggles = File.ReadAllBytes(optionsPath);
		await fixture.Service.SetCharacterEnabledAsync(role.Id, false, default);
		await fixture.Service.SetCharacterEnabledAsync(role.Id, true, default);
		await fixture.Service.SetEnabledInActiveProfileAsync(false, default);
		await fixture.Service.SetEnabledInActiveProfileAsync(true, default);
		Assert.Equal(beforeToggles, File.ReadAllBytes(optionsPath));
		Assert.True(options.CreateSnapshot().IsEnabled(optionKey, hostKey));

		var deployments = fixture.DeployCalls;
		var standardId = await fixture.Service.ToStandardAsync(role.Id, (_, output, token) =>
		{
			IasFileTree.Extract(WriteManifestRole(fixture.Root, "Standard.zip", Guid.NewGuid()), output, token);
			File.WriteAllText(Path.Combine(output, "ias-physics-report.txt"), "物理转换差异");
			return Task.FromResult(output);
		}, default);
		var standard = (await fixture.Service.LoadModsAsync(default)).Nodes[new(standardId)];
		Assert.Equal("物理转换差异", File.ReadAllText(Path.Combine(fixture.Paths.ModsDirectory, standard.RelativePath, "ias-physics-report.txt")));
		Assert.Equal(deployments, fixture.DeployCalls);
		var standardOption = Assert.Single(OptionRelationshipGraph.Create(await fixture.Service.LoadModsAsync(default)).GetDirectOptions(new(standardId)));
		var standardOptionKey = standardOption.Id.Value.ToString("N");
		var standardHostKey = standardId.ToString("N");
		Assert.True(options.CreateSnapshot().IsEnabled(standardOptionKey, standardHostKey));

		var before = File.ReadAllBytes(optionsPath);
		fixture.FailProfileDeploy = true;
		await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Service.RemoveAsync(role.Id, default));
		Assert.Equal(before, File.ReadAllBytes(optionsPath));
		Assert.True(options.CreateSnapshot().IsEnabled(optionKey, hostKey));
		Assert.True(options.CreateSnapshot().IsEnabled(standardOptionKey, standardHostKey));

		fixture.FailProfileDeploy = false;
		await fixture.Service.RemoveAsync(role.Id, default);
		Assert.False(options.HasState(optionKey, hostKey));
		await options.SetEnabledAsync(standardOptionKey, standardHostKey, false);
		var saved = await OptionActivationStore.TryLoadReadOnlySnapshotAsync(optionsPath);
		Assert.False(saved.HasState(optionKey, hostKey));
		Assert.True(saved.HasState(standardOptionKey, standardHostKey));
		Assert.False(saved.IsEnabled(standardOptionKey, standardHostKey));
	}

	[Fact]
	public async Task StandardConversionRetriesPublishingAfterTemporaryWindowsFileLock()
	{
		if (!OperatingSystem.IsWindows()) return;
		using var fixture = await Fixture.CreateAsync(shareOptionActivations: true);
		var role = await fixture.Service.AddAsync([WriteManifestRole(fixture.Root), fixture.Pair[1]], IasRoleSource.IasPackage, default);
		var optionsPath = Path.Combine(fixture.Paths.ModsDirectory, "option-activations.json");
		var prepared = 0;
		var deployments = fixture.DeployCalls;
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var rolledBack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var watcher = new FileSystemWatcher(Path.GetDirectoryName(fixture.Snapshot)!) { NotifyFilter = NotifyFilters.DirectoryName };
		watcher.Renamed += (_, change) =>
		{
			if (string.Equals(change.OldFullPath, fixture.Snapshot, StringComparison.OrdinalIgnoreCase))
				rolledBack.TrySetResult();
		};
		watcher.EnableRaisingEvents = true;
		Task<Guid> conversion;
		using (File.Open(optionsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
		{
			conversion = fixture.Service.ToStandardAsync(role.Id, (_, output, token) =>
			{
				prepared++;
				IasFileTree.Extract(WriteManifestRole(fixture.Root, "Standard.zip", Guid.NewGuid()), output, token);
				return Task.FromResult(output);
			}, timeout.Token);
			await rolledBack.Task.WaitAsync(timeout.Token);
		}

		var imported = new ModNodeId(await conversion.WaitAsync(timeout.Token));
		Assert.Equal(1, prepared);
		Assert.Equal(deployments, fixture.DeployCalls);
		Assert.Contains(imported, (await fixture.Service.LoadModsAsync(default)).Nodes.Keys);
		Assert.False(Directory.Exists(fixture.Snapshot));
		Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Ias, "temp")));
	}

	[Fact]
	public async Task StandardConversionReportsPersistentlyLockedPublishFileAndKeepsLibraryIntact()
	{
		if (!OperatingSystem.IsWindows()) return;
		using var fixture = await Fixture.CreateAsync(shareOptionActivations: true);
		var role = await fixture.Service.AddAsync([WriteManifestRole(fixture.Root), fixture.Pair[1]], IasRoleSource.IasPackage, default);
		var optionsPath = Path.Combine(fixture.Paths.ModsDirectory, "option-activations.json");
		var before = Inventory(fixture.Paths.ModsDirectory);
		var prepared = 0;
		using (File.Open(optionsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
		{
			var error = await Assert.ThrowsAnyAsync<IOException>(() => fixture.Service.ToStandardAsync(role.Id, (_, output, token) =>
			{
				prepared++;
				IasFileTree.Extract(WriteManifestRole(fixture.Root, "Standard.zip", Guid.NewGuid()), output, token);
				return Task.FromResult(output);
			}, default));
			Assert.Contains(optionsPath, error.Message);
			Assert.Contains("备份", error.Message);
		}
		Assert.Equal(1, prepared);
		Assert.Equal(before, Inventory(fixture.Paths.ModsDirectory));
		Assert.False(Directory.Exists(fixture.Snapshot));
		Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Ias, "temp")));
	}

	[Fact]
	public async Task StandardConversionTimingWithTwelveSecondPreparation()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		using (IasTiming.Begin("转为普通 Mod"))
			await fixture.Service.ToStandardAsync(role.Id, async (_, output, token) =>
			{
				await Task.Delay(TimeSpan.FromSeconds(12), token);
				IasFileTree.Extract(WriteManifestRole(fixture.Root, "Standard.zip", Guid.NewGuid()), output, token);
				return output;
			}, default);
		var log = Path.Combine(fixture.Paths.AppRootDirectory, "logs", "ias-timing.log");
		if (File.Exists(log))
			foreach (var line in File.ReadLines(log).Where(line => line.Contains("\t转为普通 Mod\t")))
				Console.WriteLine(line);
	}

	[Theory]
	[InlineData("delete")]
	[InlineData("edit")]
	[InlineData("uninstall")]
	public async Task StandardConversionDoesNotLeaseDuringPreparationAndRejectsChangedSourceBeforeImport(string change)
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var stageReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var finishConversion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var conversion = fixture.Service.ToStandardAsync(role.Id, async (_, output, token) =>
		{
			IasFileTree.Extract(WriteManifestRole(fixture.Root, "Standard.zip", Guid.NewGuid()), output, token);
			stageReady.TrySetResult();
			await finishConversion.Task.WaitAsync(token);
			return output;
		}, timeout.Token);

		await stageReady.Task.WaitAsync(timeout.Token);
		var source = fixture.Service.Sources(role.Id);
		if (change == "uninstall")
			await fixture.Service.RemoveAsync(role.Id, timeout.Token);
		else
		{
			await using var lease = await CoreServices.CreateLibraryWriteLeaseProvider()
				.AcquireAsync(fixture.Paths.ModsDirectory, timeout.Token);
			if (change == "delete") IasFileTree.Delete(source);
			else
			{
				var patch = Path.Combine(source, "main", ManifestRolePatch);
				var timestamp = File.GetLastWriteTimeUtc(patch);
				File.WriteAllText(patch, "evil-patch");
				File.SetLastWriteTimeUtc(patch, timestamp);
			}
		}
		var before = Inventory(fixture.Paths.ModsDirectory);
		finishConversion.SetResult();
		var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await conversion);
		Assert.Contains(change switch { "delete" => "已删除", "edit" => "已改动", _ => "已卸载" }, error.Message);
		Assert.Equal(before, Inventory(fixture.Paths.ModsDirectory));
		Assert.False(Directory.Exists(fixture.Snapshot));
		Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Ias, "temp")));
	}

	[Fact]
	public async Task CancellingStandardConversionRemovesTemporaryOutput()
	{
		using var fixture = await Fixture.CreateAsync();
		var role = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var before = Inventory(fixture.Paths.ModsDirectory);
		using var cancellation = new CancellationTokenSource();
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			fixture.Service.ToStandardAsync(role.Id, (_, output, token) =>
			{
				Directory.CreateDirectory(output);
				File.WriteAllText(Path.Combine(output, "partial"), "testing cancellation");
				cancellation.Cancel();
				return Task.FromCanceled<string>(token);
			}, cancellation.Token));
		Assert.Equal(before, Inventory(fixture.Paths.ModsDirectory));
		Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(fixture.Ias, "temp")));
	}

	private const string ManifestRolePatch = "a7c4c9d700000000.patch_0";

	private static string WriteManifestRole(string root, string name = "Manifest_IAS_MainMod.zip", Guid? id = null)
	{
		var path = Path.Combine(root, name);
		using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
		Write(zip, "manifest.json", $$"""
			{
			  "Version": 1,
			  "Guid": "{{id ?? Guid.Parse("949ac530-c171-53cc-bf6f-e12dfed34ac2")}}",
			  "Name": "Manifest role",
			  "Options": [{ "Name": "本体（必选）", "Include": ["本体"] }]
			}
			""");
		WriteEmptyPatch(zip, $"本体/{ManifestRolePatch}");
		return path;
	}

	[Fact]
	public async Task RemovingFirstRoleKeepsTheSecondRoleAndItsMainMod()
	{
		using var fixture = await Fixture.CreateAsync();
		var first = await fixture.Service.AddAsync(fixture.Pair, IasRoleSource.IasPackage, default);
		var secondCompanion = Path.Combine(fixture.Root, "Second_IAS_Companion.hd2irpack.zip");
		using (var zip = ZipFile.Open(secondCompanion, ZipArchiveMode.Create))
			Write(zip, "mod_group.json", "{\"name\":\"Second\"}");
		var second = await fixture.Service.AddAsync([fixture.Pair[0], secondCompanion], IasRoleSource.IasPackage, default);

		await fixture.Service.RemoveAsync(first.Id, default);

		Assert.Equal(second.Id, Assert.Single(fixture.Service.GetRoles()).Id);
		var snapshot = await fixture.Service.LoadModsAsync(default);
		Assert.Equal(2, snapshot.Nodes.Count);
		Assert.Contains(new ModNodeId(Assert.Single(second.ModIds)), snapshot.Nodes.Keys);
		Assert.Equal(fixture.ManagedId, fixture.Service.ManagedModId);
		Assert.Equal(3, fixture.Worker.Requests.Count(request => request.Command == "regenerate"));
	}

	private static string[] Inventory(params string[] roots) =>
		roots.SelectMany(root => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
			.Order(StringComparer.Ordinal).Select(path => $"{Path.GetRelativePath(root, path)}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}"))
			.ToArray();

	private sealed class RecordingExecutor : IApplyExecutor
	{
		internal ApplyPlan? Plan { get; private set; }

		public ValueTask<ApplyResult> ExecuteAsync(ApplyPlan plan, CancellationToken cancellationToken = default)
		{
			Plan = plan;
			return ValueTask.FromResult(new ApplyResult(true, [], null, plan.Issues));
		}

		public ValueTask<ApplyResult> DeactivateAsync(string gameDataDirectory, CancellationToken cancellationToken = default) =>
			throw new NotSupportedException();
	}

	[Fact]
	public async Task RemovingOfficialRoleIncludesNestedSourceChoicesAndTheirPayloads()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		var before = await fixture.Service.LoadModsAsync(default);
		var folder = Path.Combine(fixture.Root, "nested");
		foreach (var part in new[] { "base", "fabric", "black", "white" })
		{
			var dir = Directory.CreateDirectory(Path.Combine(folder, part)).FullName;
			File.WriteAllText(Path.Combine(dir, "1234567890abcdef.patch_0"), part);
		}
		File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""
			{"Version":1,"Guid":"{{Guid.NewGuid()}}","Name":"Example","Options":[
			  {"Name":"Main","Include":["base","fabric"]},
			  {"Name":"Color","Include":[],"SubOptions":[
			    {"Name":"Black","Include":["black"]},{"Name":"White","Include":["white"]}]}]}
			""");
		var source = await fixture.Service.ImportLibraryModAsync(folder, "示例", default);
		fixture.Service.OptionChooser = (prompt, _) => Task.FromResult<string[]?>(prompt.Preselected.ToArray());
		await fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(source.ModId, true, client, default);
		var added = (await fixture.Service.LoadModsAsync(default)).Nodes.Values.Where(n => !before.Nodes.ContainsKey(n.Id)).ToArray();
		Assert.Contains(added, n => n.Metadata.Name == "Black");
		await fixture.Service.RemoveOfficialRoleAsync(source.ModId, default);
		var after = await fixture.Service.LoadModsAsync(default);
		Assert.True(before.Nodes.Keys.ToHashSet().SetEquals(after.Nodes.Keys));
		Assert.All(added, n => Assert.False(Directory.Exists(Path.Combine(fixture.Paths.ModsDirectory, n.RelativePath))));
		Assert.True(File.Exists(Path.Combine(folder, "manifest.json")));
	}

	[Fact]
	public async Task RequiredAppearanceIsTrialConvertedAndRepairNeedsConfirmationWithoutRebuilding()
	{
		using var fixture = await Fixture.CreateAsync();
		var (_, client) = await OfficialAsync(fixture);
		var folder = Path.Combine(fixture.Root, "bundle");
		var dir = Directory.CreateDirectory(Path.Combine(folder, "base")).FullName;
		File.WriteAllText(Path.Combine(dir, "1234567890abcdef.patch_0"), "base");
		var extra = Directory.CreateDirectory(Path.Combine(folder, "trim")).FullName;
		var fabric = Directory.CreateDirectory(Path.Combine(folder, "fabric")).FullName;
		File.WriteAllText(Path.Combine(fabric, "1234567890abcdef.patch_0"), "fabric");
		File.WriteAllText(Path.Combine(extra, "1234567890abcdef.patch_0"), "trim");
		File.WriteAllText(Path.Combine(folder, "manifest.json"), $$"""
			{"Version":1,"Guid":"{{Guid.NewGuid()}}","Name":"Example","Options":[
			  {"Name":"Main","Description":"MUST SELECT","Include":["base","fabric"]},
			  {"Name":"Trim","Include":["trim"]}]}
			""");
		var source = await fixture.Service.ImportLibraryModAsync(folder, "示例", default);
		fixture.Worker.ConvertFailure = input => input.RepairRepeatedSkinIndex ? null : "分组 0 含无有效骨骼权重的顶点";
		int prompts = 0;
		fixture.Service.OptionChooser = (prompt, _) =>
		{
			prompts++;
			Assert.True(prompt.Verified);
			Assert.Equal("Main", Assert.Single(prompt.Options, o => o.Required).Name);
			Assert.Contains("权重", prompt.Description);
			return Task.FromResult<string[]?>(prompt.Preselected.ToArray());
		};
		await fixture.Service.SetOfficialRoleEnabledWithDiagnosticAsync(source.ModId, true, client, default);
		Assert.Equal(1, prompts);
		Assert.Equal(2, fixture.Worker.Conversions.Count);
		Assert.True((await fixture.Service.LoadModsAsync(default)).Nodes.ContainsKey(new(source.ModId)));
	}

	private sealed class Fixture : IDisposable
	{
		internal string Root { get; } = Path.Combine(Path.GetTempPath(), "ias-deploy-tests", Guid.NewGuid().ToString("N"));
		internal StoragePaths Paths => new(Path.Combine(Root, "manager"));
		internal string Game => Path.Combine(Root, "game");
		internal string Ias => Path.Combine(Paths.AppRootDirectory, "ias");
		internal string Runtime => Path.Combine(Ias, "Runtime", "fake-game");
		internal string IasLibrary => Path.Combine(Ias, "library");
		internal string Snapshot => Path.Combine(Ias, "snapshots", "previous");
		internal string ManagedRelativePath => "existing-ias-data";
		internal Guid ManagedId { get; } = Guid.NewGuid();
		internal HttpClient Http { get; } = new();
		internal bool FailProfileDeploy { get; set; }
#if WINDOWS
		internal List<HD2ModManager.Services.Ias.IasModuleService.OfficialPackagingRequest> Packaged { get; } = [];
#endif
		internal bool GameRunning { get; set; }
		internal int DeployCalls { get; private set; }
		internal FakeWorker Worker { get; private set; } = null!;
		internal OptionActivationStore? SharedOptions { get; private set; }
		internal IasDeploymentService Service { get; private set; } = null!;
		internal string[] Pair => [Path.Combine(Root, "Sample_IAS_MainMod.zip"), Path.Combine(Root, "Sample_IAS_Companion.hd2irpack.zip")];

		internal async Task<IasAddResult> AddDirectAsync()
		{
			using var workspace = new IasDropWorkspace();
			var main = await workspace.InspectAsync(Pair[0], default);
			var companion = await workspace.InspectAsync(Pair[1], default);
			return await Service.AddPreparedAsync([main, companion], default);
		}

		internal void ChangeCompanion(string name, string id)
		{
			using var zip = ZipFile.Open(Pair[1], ZipArchiveMode.Update);
			zip.GetEntry("mod_group.json")!.Delete();
			Write(zip, "mod_group.json", JsonSerializer.Serialize(new { name, id }));
		}

		internal void UseManifestMain()
		{
			using var zip = ZipFile.Open(Pair[0], ZipArchiveMode.Update);
			zip.GetEntry("a7c4c9d700000000.patch_0")!.Delete();
			Write(zip, "manifest.json", JsonSerializer.Serialize(new
			{
				Version = 1, Guid = Guid.NewGuid().ToString(), Name = "Fixture IAS Main",
				Options = new[] { new { Name = "Body", Include = new[] { "Files" } } }
			}));
			Write(zip, "Files/a7c4c9d700000000.patch_0", "main-patch");
		}

		internal void SetArchiveOwner(string id, bool enabled, params string[] archives)
		{
			Worker.RoleArchives[id] = archives;
			File.WriteAllText(Path.Combine(IasLibrary, id + ".json"), enabled ? "true" : "false");
		}

		internal static async Task<Fixture> CreateAsync(bool shareOptionActivations = false, FakeRetargeter? retargeter = null)
		{
			var fixture = new Fixture();
			try
			{
				fixture.Worker = new(fixture.Runtime);
				if (shareOptionActivations) fixture.SharedOptions = CoreServices.CreateOptionActivationStore(fixture.Paths);
				fixture.Service = new(fixture.Paths, fixture.Game, fixture.Http, fixture.Worker, () => fixture.GameRunning, (_, _, _) =>
				{
					fixture.DeployCalls++;
					return fixture.FailProfileDeploy ? Task.FromException(new InvalidOperationException("模拟部署失败。")) : Task.CompletedTask;
				}, fixture.SharedOptions, retargeter);
				if (retargeter is not null)
				{
					fixture.Worker.ReadRetargetArchives = true;
					fixture.Worker.CandidateArchives = [RetargetOriginal, Dp8Helmet];
					fixture.Worker.RoleArchives["sdkgroup.role"] = [RetargetOriginal, Dp8Helmet];
					fixture.Worker.RoleArchives["sdkgroup.moved"] = [RetargetBody, Dp8Helmet];
				}
				foreach (var path in new[] { fixture.Runtime, fixture.IasLibrary, Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath) })
					Directory.CreateDirectory(path);
				File.WriteAllText(Path.Combine(fixture.Runtime, "permanent"), "恢复永久删除内容");
				File.WriteAllText(Path.Combine(fixture.IasLibrary, "managed-mod.json"), JsonSerializer.Serialize(fixture.ManagedId));
				File.WriteAllText(Path.Combine(fixture.Paths.ModsDirectory, fixture.ManagedRelativePath, "9ba626afa44a3aa3.patch_0"), "original");
				var components = Path.Combine(fixture.Ias, "components");
				Directory.CreateDirectory(Path.Combine(components, "1.6.4", "ExternalRuntime"));
				File.WriteAllText(Path.Combine(components, "current.json"), "{\"version\":\"1.6.4\"}");
				var host = new Dictionary<string, string>();
				foreach (var relative in new[] { "bin/helldivers2.exe", "data/game/game.dll" })
				{
					var path = Path.Combine(fixture.Game, relative);
					Directory.CreateDirectory(Path.GetDirectoryName(path)!);
					File.WriteAllText(path, relative);
					host[relative] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
				}
				using (var zip = ZipFile.Open(Path.Combine(components, "1.6.4", "ExternalRuntime", "ArmorBase.zip"), ZipArchiveMode.Create))
					Write(zip, "base.json", JsonSerializer.Serialize(new { schema = "HD2ArmorBase1", host }));
				foreach (var name in new[] { "ReShade", "DLSSFrameGeneration", "DLSSNeuralRendering" })
				{
					var expanded = Directory.CreateDirectory(Path.Combine(components, "1.6.4", "expanded", name)).FullName;
					File.WriteAllText(Path.Combine(expanded, "external-runtime.json"), "{}");
				}
				using (var zip = ZipFile.Open(fixture.Pair[0], ZipArchiveMode.Create))
					Write(zip, "a7c4c9d700000000.patch_0", "main-patch");
				using (var zip = ZipFile.Open(fixture.Pair[1], ZipArchiveMode.Create))
					Write(zip, "mod_group.json", "{\"name\":\"Sample\",\"id\":\"fixture-group\"}");
				var id = new ModNodeId(fixture.ManagedId);
				var profile = new Profile(ProfileId.New(), "Test", DateTimeOffset.UtcNow, null,
					[new(id, 0, DateTimeOffset.UtcNow)]);
				var node = new ModNode(id, fixture.ManagedRelativePath,
					new("IAS 系统", null, DateTimeOffset.UtcNow, null), [new("9ba626afa44a3aa3", 0)], []);
				await new JsonModLibraryStore(fixture.Paths, allowLegacyMigration: false)
					.SaveAsync(new(1, DateTimeOffset.UtcNow, new Dictionary<ModNodeId, ModNode> { [id] = node }, [profile], profile.Id));
				return fixture;
			}
			catch (Exception)
			{
				fixture.Dispose();
				throw;
			}
		}

		public void Dispose()
		{
			Http.Dispose();
			TestDirectory.Delete(Root);
		}
	}

	private sealed class FakeRetargeter : IIasBodyRetargeter
	{
		internal int Builds { get; private set; }
		internal bool BlockAll { get; set; }
		public Task<IasRetargetAnalysis> AnalyzeAsync(IasPackagingTools tools, string source, string work, CancellationToken ct) =>
			Task.FromResult(new IasRetargetAnalysis(RetargetOriginal, "原作者",
			[
				new(RetargetOriginal, "SR-64 煤渣砖", "SR-64"),
				new(RetargetBody, "BP-20 思想矫正官", "BP-20", BlockAll ? "缺槽" : null),
				new(RetargetOther, "AD-49 阿波罗神", "AD-49", BlockAll ? "缺槽" : null),
				new(RetargetRejected, "RS-40 掠食凶兽", "RS-40", "缺可见槽")
			]));

		public Task<IasRetargetPair> RetargetAsync(IasPackagingTools tools, string source, string archive, string work, CancellationToken ct)
		{
			Builds++;
			Directory.CreateDirectory(work);
			var patch = Path.Combine(work, archive + ".patch_0");
			File.WriteAllText(patch, "derived");
			var main = Path.Combine(work, "IAS_MainMod.zip");
			using (var zip = ZipFile.Open(main, ZipArchiveMode.Create))
				zip.CreateEntryFromFile(patch, Path.GetFileName(patch));
			var companion = Path.Combine(work, "IAS_Companion.hd2irpack.zip");
			using (var zip = ZipFile.Open(companion, ZipArchiveMode.Create))
				Write(zip, "mod_group.json", JsonSerializer.Serialize(new { name = "Retargeted", id = "derived-group" }));
			return Task.FromResult(new IasRetargetPair(main, companion, [archive, Dp8Helmet], "原作者", patch, ["key"]));
		}
	}

	private sealed class FakeWorker(string runtime) : IIasWorker
	{
		internal string? StockPackage { get; set; }
		internal bool MismatchBootstrapGuid { get; set; }
		internal IIasWorker? BootstrapWorker { get; set; }
		private readonly Guid stockId = Guid.NewGuid();
		internal List<IasWorkerRequest> Requests { get; } = [];
		internal bool FailRegenerate { get; set; }
		internal Action? BeforeRegenerateFailure { get; set; }
		internal bool UseEmptyDataPatch { get; set; }
		internal string? GraphicsError { get; set; }
		internal string[] CandidateArchives { get; set; } = [];
		internal bool OfficialLayout { get; set; }
		internal bool ReadRetargetArchives { get; set; }
		internal Dictionary<string, string[]> RoleArchives { get; } = new(StringComparer.Ordinal);
		internal string? RegenerateError { get; set; }
		internal List<IasNativeRoleInputs> Conversions { get; } = [];
		internal List<string[]> Inspected { get; } = [];
		internal Func<string, IasOfficialInput>? Inspect { get; set; }
		internal Func<IasNativeRoleInputs, string?>? ConvertFailure { get; set; }
		internal Func<IasNativeRoleInputs, IasWorkerResponse?>? ConvertResponse { get; set; }
		internal string? ConvertWarning { get; set; }
		private string GraphicsPath => Path.Combine(runtime, "graphics.json");
		private IasGraphicsState ReadGraphics() => File.Exists(GraphicsPath)
			? JsonSerializer.Deserialize<IasGraphicsState>(File.ReadAllText(GraphicsPath))! : new(false, IasDlssMode.Off);

		public Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken cancellationToken)
		{
			// 走一遍与进程相同的 JSON 边界。
			request = JsonSerializer.Deserialize<IasWorkerRequest>(JsonSerializer.Serialize(request))!;
			Requests.Add(request);
			switch (request.Command)
			{
				case "export-official-bootstrap":
					if (BootstrapWorker != null) return BootstrapWorker.RunAsync(request, cancellationToken);
					using (var source = ZipFile.OpenRead(IasOfficialClient.GamePackage(request.Components)))
					using (var output = ZipFile.Open(request.Export, ZipArchiveMode.Create))
					{
						using var manifest = new StreamReader(source.GetEntry("manifest.json")!.Open());
						Write(output, "manifest.json", MismatchBootstrapGuid
							? JsonSerializer.Serialize(new { Version = 1, Guid = Guid.NewGuid(), Name = "Other" }) : manifest.ReadToEnd());
						Write(output, "9ba626afa44a3aa3.patch_0", request.Enabled ? "skin-mdl" : "skin-boot");
					}
					return Task.FromResult(new IasWorkerResponse(true));
				case "export-official-stock":
					if (StockPackage != null) File.Copy(StockPackage, request.Export);
					else
					{
						using var stock = ZipFile.Open(request.Export, ZipArchiveMode.Create);
						Write(stock, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = stockId, Name = "Stock" }));
						WriteEmptyPatch(stock, "9ba626afa44a3aa3.patch_2");
					}
					return Task.FromResult(new IasWorkerResponse(true));
				case "inspect-official-inputs":
					Inspected.Add(request.InspectPaths!);
					return Task.FromResult(new IasWorkerResponse(true, JsonSerializer.Serialize(request.InspectPaths!.Select(path =>
						Inspect is null ? new IasOfficialInput(path, "ordinary") : Inspect(path) with { Path = path }).ToArray())));
				case "convert-official-role":
					Conversions.Add(request.NativeRole!);
					if (ConvertFailure?.Invoke(request.NativeRole!) is { } failure)
						return Task.FromResult(new IasWorkerResponse(false, Error: failure));
					if (ConvertResponse?.Invoke(request.NativeRole!) is { } custom) return Task.FromResult(custom);
					using (var zip = ZipFile.Open(request.Export, ZipArchiveMode.Create))
					{
						if (OfficialLayout)
						{
							// 官方 2.0 成品的真实形状：固定编号、「启用」选项指向 Addon 目录。
							Write(zip, "manifest.json", JsonSerializer.Serialize(new
							{
								Version = 1,
								Guid = Guid.Parse("27ee2b8e-b0b2-5dbe-b49a-24d71551c476"),
								Name = "Converted",
								Options = new[] { new { Name = "启用", Include = new[] { "Addon" } } }
							}));
							Write(zip, "Addon/a7c4c9d700000000.patch_0", "converted-" + Conversions.Count);
							return Task.FromResult(new IasWorkerResponse(true, ConvertWarning));
						}
						Write(zip, "manifest.json", JsonSerializer.Serialize(new { Version = 1, Guid = Guid.NewGuid(), Name = "Converted" }));
						Write(zip, "a7c4c9d700000000.patch_0", "converted-" + Conversions.Count);
					}
					return Task.FromResult(new IasWorkerResponse(true, ConvertWarning));
				case "official-graphics-install":
				case "official-graphics-uninstall":
					return Task.FromResult(new IasWorkerResponse(true));
				case "official-graphics-pack":
					using (var zip = ZipFile.Open(request.Export, ZipArchiveMode.Create))
					{
						Write(zip, "manifest.json", JsonSerializer.Serialize(new
						{
							Version = 1,
							Guid = "9be7ef8e-e166-46de-94ef-b1b54c4c53cb",
							Name = "IAS DLSS 启动包"
						}));
						Write(zip, "9ba626afa44a3aa3.patch_0", "dlss-pack");
					}
					return Task.FromResult(new IasWorkerResponse(true));
				case "companion-archives":
					Assert.True(File.Exists(request.Argument));
					if (ReadRetargetArchives && request.Argument!.EndsWith("IAS_Companion.hd2irpack.zip", StringComparison.Ordinal))
						return Task.FromResult(new IasWorkerResponse(true, JsonSerializer.Serialize(RoleArchives["sdkgroup.moved"])));
					return Task.FromResult(new IasWorkerResponse(true, JsonSerializer.Serialize(CandidateArchives)));
				case "retarget-patch-keys":
					Assert.True(File.Exists(request.Argument));
					return Task.FromResult(new IasWorkerResponse(true, "[\"key\"]"));
				case "archive-occupancy":
					var owners = Directory.GetFiles(request.Library, "sdkgroup.*.json").Select(file =>
					{
						var id = Path.GetFileNameWithoutExtension(file);
						return new IasArchiveOwner(id, id, bool.Parse(File.ReadAllText(file)), RoleArchives.GetValueOrDefault(id) ?? []);
					}).Where(owner => owner.Enabled || owner.Id == request.Argument || request.Argument == "*");
					return Task.FromResult(new IasWorkerResponse(true, JsonSerializer.Serialize(owners)));
				case "graphics-status":
					return Task.FromResult(new IasWorkerResponse(true, JsonSerializer.Serialize(ReadGraphics())));
				case "reshade-install":
					if (GraphicsError is { } error) return Task.FromResult(new IasWorkerResponse(false, Error: error));
					File.WriteAllText(Path.Combine(request.GameRoot, "bin", "ShaderToggler.ini"), "new cape settings");
					File.WriteAllText(GraphicsPath, JsonSerializer.Serialize(ReadGraphics() with { ReShadeEnabled = true }));
					return Task.FromResult(new IasWorkerResponse(true));
				case "reshade-remove":
					File.Delete(GraphicsPath);
					return Task.FromResult(new IasWorkerResponse(true));
				case "dlss-install":
				case "dlss-remove":
					var mode = request.Argument switch
					{
						"fg" => IasDlssMode.FrameGeneration,
						"nr" => IasDlssMode.NeuralRendering,
						null when request.Command == "dlss-remove" => IasDlssMode.Off,
						_ => throw new InvalidOperationException(request.Argument)
					};
					File.WriteAllText(GraphicsPath, JsonSerializer.Serialize(ReadGraphics() with { Dlss = mode }));
					return Task.FromResult(new IasWorkerResponse(true));
				case "import":
					Assert.True(File.Exists(request.Argument));
					using (var zip = ZipFile.OpenRead(request.Argument!))
					using (var entry = zip.GetEntry("mod_group.json")!.Open())
					using (var group = JsonDocument.Parse(entry))
					{
						var id = group.RootElement.GetProperty("name").GetString() switch
						{
							"Second" => "sdkgroup.second",
							"Retargeted" => "sdkgroup.moved",
							_ => "sdkgroup.role"
						};
						File.WriteAllText(Path.Combine(request.Library, id + ".json"), request.Enabled ? "true" : "false");
						return Task.FromResult(new IasWorkerResponse(true, id));
					}
				case "remove":
					File.Delete(Path.Combine(request.Library, request.Argument + ".json"));
					return Task.FromResult(new IasWorkerResponse(true));
				case "set-enabled":
					File.WriteAllText(Path.Combine(request.Library, request.Argument + ".json"), request.Enabled ? "true" : "false");
					return Task.FromResult(new IasWorkerResponse(true));
				case "status":
					var entries = Directory.GetFiles(request.Library, "sdkgroup.*.json").Select(file => new
					{
						id = Path.GetFileNameWithoutExtension(file),
						enabled = bool.Parse(File.ReadAllText(file))
					});
					return Task.FromResult(new IasWorkerResponse(true, JsonSerializer.Serialize(new { Library = new { entries } })));
				case "regenerate":
					if (RegenerateError is not null)
						return Task.FromResult(new IasWorkerResponse(false, Error: RegenerateError));
					File.Delete(Path.Combine(runtime, "permanent"));
					File.WriteAllText(Path.Combine(runtime, "new"), "replacement");
					if (FailRegenerate)
					{
						BeforeRegenerateFailure?.Invoke();
						return Task.FromResult(new IasWorkerResponse(false, Error: "模拟更新运行目录后失败。"));
					}
					var path = Path.Combine(request.Export, "data.zip");
					using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
					{
						var enabledCount = Directory.GetFiles(request.Library, "sdkgroup.*.json").Count(file => File.ReadAllText(file) == "true");
						if (UseEmptyDataPatch) WriteEmptyPatch(zip, "data/9ba626afa44a3aa3.patch_0");
						else Write(zip, "data/9ba626afa44a3aa3.patch_0", $"generated:{enabledCount}");
					}
					return Task.FromResult(new IasWorkerResponse(true, path));
				default:
					throw new InvalidOperationException(request.Command);
			}
		}
	}

	private static void Write(ZipArchive archive, string name, string text)
	{
		using var writer = new StreamWriter(archive.CreateEntry(name).Open());
		writer.Write(text);
	}

	private static void WriteEmptyPatch(ZipArchive archive, string name)
	{
		using var entry = archive.CreateEntry(name).Open();
		using var writer = new BinaryWriter(entry);
		writer.Write(0xF0000011u);
		writer.Write(new byte[68]);
	}
}
