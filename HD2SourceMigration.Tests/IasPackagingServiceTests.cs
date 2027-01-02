using HD2SourceMigration.IasPackaging;
using Xunit;

namespace HD2SourceMigration.Tests;

public sealed class IasPackagingServiceTests : IDisposable
{
	private readonly string root = Directory.CreateTempSubdirectory("ias-pack-tests-").FullName;

	[Fact]
	public void WorkerAndSdkChangesInvalidatePreflight()
	{
		var archive = Path.Combine(root, "worker.zip");
		var sdk = Directory.CreateDirectory(Path.Combine(root, "hd2_system")).FullName;
		string Key(bool physics = true) => IasPackagingService.EnvironmentKey(archive, root, root, physics);
		File.WriteAllText(archive, "a");
		var original = Key();
		Assert.Equal(original, Key());
		Assert.NotEqual(original, Key(false));
		File.WriteAllText(archive, "b");
		Assert.NotEqual(original, Key());
		var updated = Key();
		File.WriteAllText(Path.Combine(sdk, "physics.py"), "new");
		Assert.NotEqual(updated, Key());
	}

	[Fact]
	public void EncodedTexturesAreIsolatedAndEvictedBySize()
	{
		var cache = new HD2SourceMigration.VpkConversion.EncodedTextureCache(4);
		byte[] bytes = [1, 2];
		cache.Store("a", bytes);
		bytes[0] = 3;
		cache.Store("b", bytes);
		cache.Read("a")![0] = 4;
		cache.Store("c", bytes);
		Assert.Null(cache.Read("b"));
		Assert.Equal(1, cache.Read("a")![0]);
		cache.Store("large", new byte[5]);
		Assert.Null(cache.Read("large"));
	}

	[Fact]
	public void DeepDestinationKeepsOneShortWorkerAcrossBudgetRetries()
	{
		// Exercise separate volumes when the checkout and TEMP are on different drives.
		var warnings = new List<string>();
		using var destination = new IasPackagingWorkspace(AppContext.BaseDirectory, warnings);
		var parent = Path.Combine(destination.Staging, new string('a', 90), new string('b', 85));
		var archive = Path.Combine(root, "worker.zip");
		const string module = "runtime/site-packages/numpy/_core/_multiarray_umath.cp312-win_amd64.pyd";
		using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Create))
			zip.CreateEntry(module);
		string worker, staging;
		using (var workspace = new IasPackagingWorkspace(parent, warnings))
		{
			staging = workspace.Staging;
			Assert.Equal(parent, Path.GetDirectoryName(staging));
			Assert.True(Path.Combine(staging, "worker", module).Length >= 260);
			worker = workspace.ExtractWorkerOnce(archive);
			Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), Path.GetDirectoryName(worker));
			Assert.True(Path.Combine(worker, module).Length < 260);
			File.Delete(archive);
			var runtime = workspace.Attempt(IasBudgetPass.Runtime);
			var conservative = workspace.Attempt(IasBudgetPass.Conservative);
			Assert.NotEqual(runtime, conservative);
			Assert.Equal(worker, workspace.ExtractWorkerOnce(archive));
			Assert.True(File.Exists(Path.Combine(worker, module)));
			var output = Directory.CreateDirectory(Path.Combine(conservative, "output"));
			output.MoveTo(Path.Combine(parent, "published"));
		}
		Assert.Empty(warnings);
		Assert.False(Directory.Exists(worker));
		Assert.False(Directory.Exists(staging));
		Assert.True(Directory.Exists(Path.Combine(parent, "published")));
	}

	[Theory]
	[InlineData("avatar.PMX.ZIP", "PMX")]
	[InlineData("avatar.vpk", "求生 VPK")]
	[InlineData("avatar.gma", "GMod")]
	[InlineData("avatar.glb", "GLB")]
	[InlineData("avatar.fbx", "FBX")]
	[InlineData("avatar.vrm", "VRM")]
	[InlineData("avatar.unitypackage", "Unity 包")]
	public void ProgressNamesSourceFormat(string path, string format)
	{
		Assert.Contains($"{format} 模型", IasPackagingService.SourceProgressMessage(path));
	}

	[Theory]
	[InlineData("folder/model.PMX", "PMX")]
	[InlineData("folder/model.fbx", "VRChat")]
	public void ProgressIdentifiesSourceInsideZip(string entry, string format)
	{
		var path = Path.Combine(root, "avatar.zip");
		using (var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create))
			zip.CreateEntry(entry);
		Assert.Contains($"{format} 模型", IasPackagingService.SourceProgressMessage(path));
	}

	[Theory]
	[InlineData("extension", "受支持角色源文件")]
	[InlineData("name", "模型名称")]
	[InlineData("id", "全零")]
	[InlineData("gender", "骨架性别")]
	public async Task InvalidArgumentsReturnAnError(string invalid, string expected)
	{
		var source = Path.Combine(root, invalid == "extension" ? "input.zip" : "input.vpk");
		File.WriteAllBytes(source, []);
		var options = Options();
		options = invalid switch
		{
			"name" => options with { Name = " " },
			"id" => options with { ModelId = Guid.Empty },
			"gender" => options with { RigGender = (IasRigGender)99 },
			_ => options,
		};

		var result = await new IasPackagingService().ConvertL4d2VpkAsync(source, options);

		Assert.False(result.IsSuccess);
		Assert.Contains(expected, Assert.Single(result.Errors));
		Assert.False(Directory.Exists(options.OutputDirectory));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task MissingDependenciesIncludeDownloadLocations(bool isVpk)
	{
		var source = Path.Combine(root, "input.vpk");
		File.WriteAllBytes(source, []);
		var service = new IasPackagingService();
		var result = isVpk
			? await service.ConvertL4d2VpkAsync(source, Options())
			: await service.ConvertPatchModAsync(root, Options());

		Assert.False(result.IsSuccess);
		Assert.Equal(isVpk ? 3 : 2, result.Errors.Count);
		Assert.Contains(result.Errors, error => error.Contains("IAS Generator") && error.Contains("archive_payloads.py") && error.Contains("github.com/Estecsky"));
		Assert.Contains(result.Errors, error => error.Contains("HD2SDK-AQ-Edition") && error.Contains("resource_binding_targets.json"));
		if (isVpk)
			Assert.Contains(result.Errors, error => error.Contains("texconv.exe") && error.Contains("github.com/microsoft/DirectXTex"));
	}

	[Theory]
	[InlineData("a.gma")]
	[InlineData("a.glb")]
	[InlineData("a.fbx")]
	[InlineData("a.vrm")]
	[InlineData("a.unitypackage")]
	[InlineData("a.pmx.zip")]
	[InlineData("a.vpk")]
	public async Task SourceFormatsPassInputValidation(string fileName)
	{
		var source = Path.Combine(root, fileName);
		File.WriteAllBytes(source, []);

		var result = await new IasPackagingService(new FailingLocator()).ConvertSourceAsync(source, Options());

		Assert.Equal("stub-dependencies", Assert.Single(result.Errors));
	}

	[Theory]
	[InlineData("a.txt")]
	[InlineData("a.zip")]
	[InlineData("a.obj")]
	public async Task UnsupportedSourceExtensionIsRejectedWithSupportedList(string fileName)
	{
		var source = Path.Combine(root, fileName);
		File.WriteAllBytes(source, []);

		var result = await new IasPackagingService(new FailingLocator()).ConvertSourceAsync(source, Options());

		var error = Assert.Single(result.Errors);
		Assert.Contains("受支持角色源文件", error);
		Assert.Contains(".gma", error);
		Assert.Contains(".unitypackage", error);
	}

	[Fact]
	public async Task EmbeddedSourceIgnoresMaterialVpksAndL4d2DirectoryWithWarning()
	{
		var source = Path.Combine(root, "model.glb");
		File.WriteAllBytes(source, []);
		var options = Options() with
		{
			MaterialVpkPaths = [Path.Combine(root, "missing_material.vpk")],
			L4d2Directory = Path.Combine(root, "missing-l4d2"),
		};

		var result = await new IasPackagingService(new FailingLocator()).ConvertSourceAsync(source, options);

		Assert.Equal("stub-dependencies", Assert.Single(result.Errors));
		Assert.Contains(result.Warnings, warning => warning.Contains("自包含") && warning.Contains("已忽略"));
	}

	[Fact]
	public async Task GmaAndVpkStillValidateMaterialVpks()
	{
		foreach (var fileName in new[] { "a.gma", "a.vpk" })
		{
			var source = Path.Combine(root, fileName);
			File.WriteAllBytes(source, []);
			var options = Options() with { MaterialVpkPaths = [Path.Combine(root, "missing_material.vpk")] };

			var result = await new IasPackagingService(new FailingLocator()).ConvertSourceAsync(source, options);

			Assert.Contains("材质来源必须是存在的 .vpk 文件", Assert.Single(result.Errors));
			Assert.Empty(result.Warnings);
		}
	}

	[Theory]
	[InlineData("a.vpk", false)]
	[InlineData("a.gma", false)]
	[InlineData("a.glb", true)]
	[InlineData("a.fbx", true)]
	[InlineData("a.vrm", true)]
	[InlineData("a.unitypackage", true)]
	[InlineData("a.pmx.zip", true)]
	public void UvVerticalFlipFollowsNormalModRule(string fileName, bool flips) =>
		Assert.Equal(flips, VpkExtractor.FlipsV(fileName));

	[Fact]
	public void UnitTipBonesFollowOnlyTheExtraBonesTheUnitCarries()
	{
		var choker = new HD2SourceMigration.Retarget.RetargetExtraBone("sameDisplayName", 1, 0, default) { SourceIndex = 3 };
		var hair = choker with { SourceIndex = 7 };
		var spine = choker with { SourceIndex = 9 };
		var tips = new Dictionary<int, HD2SourceMigration.Retarget.RetargetExtraBone>
		{
			[3] = choker with { Name = "Choker_HD2PB_Tip" },
			[7] = hair with { Name = "Hair_HD2PB_Tip" },
		};

		Assert.Equal(["Hair_HD2PB_Tip"], VpkExtractor.TipNamesForSelectedExtras([hair, hair], tips));
		Assert.Empty(VpkExtractor.TipNamesForSelectedExtras([spine], tips));
		Assert.Equal(["Choker_HD2PB_Tip", "Hair_HD2PB_Tip"], VpkExtractor.TipNamesForSelectedExtras([choker, hair], tips));
	}

	[Fact]
	public void PmxOutputNamesReserveNativeHashesAndKeepDistinctTipOwners()
	{
		const string scope = "pmx_sample";
		uint nativeHash = Hd2NameHash.Of(scope + "_bone_3");
		var names = new IasBoneNames([nativeHash]);
		var source = new HD2SourceModel.SourceBone(3, "ValveBiped." + new string('裙', 80), 0, default, default, null, scope);
		var extra = new HD2SourceMigration.Retarget.RetargetExtraBone(source.DisplayName, 0, 0, default) { SourceIndex = 3 };

		var first = names.PmxNode(extra, source);
		var second = names.PmxNode(extra with { SourceIndex = 7 }, source with { Index = 7 });
		var firstTip = names.Tip(first);
		var secondTip = names.Tip(second);
		Assert.Equal(5, new[] { nativeHash, first.NameHash, second.NameHash, firstTip.Hash, secondTip.Hash }.Distinct().Count());
		Assert.All(new[] { first.Name, second.Name, firstTip.Name, secondTip.Name },
			name => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(name), 1, 63));
		Assert.Equal(3, first.SourceIndex);
		Assert.Equal(7, second.SourceIndex);
	}

	[Fact]
	public void GeneratorVersionUsesInstallationBundleWithoutMatchingItsFingerprint()
	{
		var components = Path.Combine(root, "components");
		var generator = Path.Combine(components, "expanded", "Generator");
		var sdk = Path.Combine(root, "sdk");
		Write(generator, "python/python.exe", "");
		Write(generator, "runtime/companion/archive_payloads.py", "# fixture");
		Write(generator, "runtime/companion/library_catalog.py", "# fixture");
		Write(components, "ExternalRuntime/bundle.json", """{"versions":{"armor":"9.8.7"}}""");
		Write(sdk, "hd2_system/__init__.py", "");
		Write(sdk, "hd2_system/armor_table/armor_part_unit_ids.json", "{}");
		Write(sdk, "hd2_system/resource_binding_targets.json", "{}");
		var options = Options() with { GeneratorDirectory = generator, AqSdkDirectory = sdk };

		var located = new IasDirectoryDependencyLocator().Locate(options, requiresTexconv: false);

		Assert.Empty(located.Errors);
		Assert.Equal("9.8.7", located.Dependencies?.GeneratorVersion);

		File.Delete(Path.Combine(generator, "runtime", "companion", "archive_payloads.py"));
		var error = Assert.Single(new IasDirectoryDependencyLocator().Locate(options, requiresTexconv: false).Errors);
		Assert.Contains("9.8.7", error);
		Assert.Contains("runtime/companion/archive_payloads.py", error);
	}

	[Fact]
	public async Task VpkTargetsUseCatalogAndAvailableGameArchives()
	{
		var sdk = Path.Combine(root, "sdk");
		Write(sdk, "hd2_system/resource_binding_targets.json", """
			{"targets":{
			  "0000000000000001":{"domain":"BODY","equipment":[{"unit_ids":["a","b"]},{"unit_ids":["b"]}]},
			  "0000000000000002":{"domain":"HELMET","equipment":[{"unit_ids":["c"]}]},
			  "0000000000000003":{"domain":"BODY","equipment":[{"unit_ids":["d"]}]},
			  "0000000000000004":{"domain":"BODY","equipment":[{"unit_ids":["e"]},{"unit_ids":["f"]}]}
			}}
			""");
		var game = Path.Combine(root, "game");
		foreach (var archive in new[] { 1, 2, 4, 5 }) Write(game, archive.ToString("x16"), "fixture");

		var targets = await IasPackagingService.GetVpkTargetsAsync(sdk, game);

		Assert.Equal("0000000000000001", Assert.Single(targets.BodyArchives));
		Assert.Equal("0000000000000002", Assert.Single(targets.HelmetArchives));
	}

	[Fact]
	public async Task ExistingOutputDirectoryIsPreserved()
	{
		var options = Options();
		var existing = Directory.CreateDirectory(options.OutputDirectory);
		var marker = Path.Combine(existing.FullName, "keep.txt");
		await File.WriteAllTextAsync(marker, "existing");

		var result = await new IasPackagingService().ConvertPatchModAsync(root, options);

		Assert.False(result.IsSuccess);
		Assert.Contains("输出路径已存在", Assert.Single(result.Errors));
		Assert.Equal("existing", await File.ReadAllTextAsync(marker));
	}

	[Fact]
	public async Task MissingPackagingDependenciesFailBeforeExtractionAndClearStaging()
	{
		var patch = Directory.CreateDirectory(Path.Combine(root, "patch")).FullName;
		var gameData = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
		var options = Options() with { GameDataDirectory = gameData };
		var service = new IasPackagingService(new StubLocator(patch));

		var result = await service.ConvertPatchModAsync(patch, options);

		Assert.False(result.IsSuccess);
		Assert.Contains("IAS 打包环境检查失败", Assert.Single(result.Errors));
		Assert.Null(result.MainModZip);
		Assert.Null(result.CompanionZip);
		Assert.False(Directory.Exists(options.OutputDirectory));
		Assert.Empty(Directory.EnumerateFileSystemEntries(root, ".ias-pack-*"));
	}

	[Fact]
	public async Task PackagingRejectsMissingInterpreterAndHonorsCancellation()
	{
		var missing = Path.Combine(root, "missing.exe");
		var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
			IasPackagingService.SelectPackagingPythonAsync([missing], _ => throw new Exception(), default));
		Assert.Contains("未找到 Python", error.Message);
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			IasPackagingService.SelectPackagingPythonAsync([missing], _ => throw new Exception(), new CancellationToken(true)));
	}

	private IasPackagingOptions Options() => new(Path.Combine(root, "output"), root);

	private static void Write(string directory, string relativePath, string content)
	{
		var path = Path.Combine(directory, relativePath);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
	}

	public void Dispose() => Directory.Delete(root, recursive: true);

	private sealed class FailingLocator : IasDependencyLocator
	{
		public IasDependencyResolution Locate(IasPackagingOptions options, bool requiresTexconv) =>
			new(null, ["stub-dependencies"]);
	}

	private sealed class StubLocator(string path) : IasDependencyLocator
	{
		public IasDependencyResolution Locate(IasPackagingOptions options, bool requiresTexconv) =>
			new(new(path, path, null), []);
	}
}
