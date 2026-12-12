#if WINDOWS
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasPackaging;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

// HD2_IAS_AIRI_CONFIG uses the same dependency fields as the archive regression
// manifest. HD2_IAS_AIRI_7Z points directly to the unmodified source archive.
public sealed class IasAiriPreviewRegression(ITestOutputHelper output)
{
	private const string ConfigKey = "HD2_IAS_AIRI_CONFIG";
	private const string SourceKey = "HD2_IAS_AIRI_7Z";
	private const string SourceHash = "A7788E1DDCFF42F3D92CC19D8EEC2DD1749900D7DB61995EE9A5C0C02DC66501";
	private static readonly string[] Keep = ["airi初代战斗员大衣（关）", "airi初代战斗员臂甲（关）", "airi初代战斗员迪克（关）"];
	private sealed record Config(string Client, string Version, string GameData, string Sdk, string? BoneHashes);

	private sealed class LocalFactAttribute : FactAttribute
	{
		public LocalFactAttribute()
		{
			if (Environment.GetEnvironmentVariable(ConfigKey) is null && Environment.GetEnvironmentVariable(SourceKey) is null)
				Skip = $"设置 {ConfigKey} 和 {SourceKey} 运行 Airi 原包预览容量回归。";
		}
	}

	private static string Hash(string path)
	{
		using var file = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(file));
	}

	[LocalFact]
	public async Task OnlySelectedVersionIsPackagedAfterClearingAllSwitches()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(ConfigKey)!),
			JsonSerializerOptions.Web)!;
		var source = Environment.GetEnvironmentVariable(SourceKey)!;
		Assert.Equal(SourceHash, Hash(source));
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
		var token = deadline.Token;
		using var workspace = new IasDropWorkspace();
		var input = await workspace.InspectAsync(source, token);
		var origins = new Dictionary<string, IasSourceStamp> { [source] = await IasSourceStamp.CaptureAsync(source, "Airi", token) };
		var warnings = new List<string>();
		var plan = IasModuleService.PlanDropConversions([input], origins, null, warnings, new Progress<IasPageProgress>(), token);
		Assert.Equal(2, plan.Conversions.Count);
		var work = Directory.CreateTempSubdirectory("h2v-");
		try
		{
			int prompts = 0, models = 0, attempts = 0;
			Task<string[]?> Pick(IasOptionPrompt prompt, CancellationToken ct)
			{
				output.WriteLine($"{prompt.RoleName} {prompt.Reason}");
				var card = new HD2ModManager.ViewModels.IasOptionPromptViewModel(prompt, 1, 1);
				if (++prompts == 1)
					Assert.Single(card.Groups.Single().Options, option => option.Name.Contains("角色无动画")).ToggleCommand.Execute(null);
				else
				{
					Assert.True(prompt.Retry);
					foreach (var option in card.Groups.SelectMany(g => g.Options).Where(o => !o.Required && o.IsSelected))
						option.ToggleCommand.Execute(null);
					Assert.Equal("base", Assert.Single(card.SelectedKeys));
				}
				Assert.True(card.CanConfirm);
				card.ConfirmCommand.Execute(null);
				return card.Result;
			}
			var result = await IasModuleService.AddDropConversionsAsync(plan.Conversions, 0, warnings, plan.NoModels,
				async (model, ct) =>
				{
					Assert.Equal(1, ++models);
					Assert.Contains("角色无动画", model.Name);
					var options = new IasPackagingOptions(Path.Combine(work.FullName, "package"), config.GameData)
					{
						GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
						BodyArchive = "5717aeb23774a749", HelmetArchive = "dbe6c57c7e3b8747",
						MaterialVpkPaths = model.MaterialVpks
					};
					var packed = await IasModuleService.PackageWithPreviewRetryAsync(model.Name!, Pick, included =>
					{
						if (++attempts == 1) Assert.Null(included);
						else Assert.Empty(included!);
						return new IasPackagingService().ConvertSourceAsync(model.Path, options with { IncludedVisibilityChoices = included }, ct: ct);
					}, ct);
					Assert.True(packed.IsSuccess, string.Join("；", packed.Errors));
					using var rig = ZipFile.OpenRead(packed.CompanionZip!);
					Assert.DoesNotContain(rig.Entries, e => e.Name.EndsWith(".difference.ini", StringComparison.Ordinal));
					var worker = new IasProcessWorker(IasProcessWorker.Locate(AppContext.BaseDirectory), Path.Combine(work.FullName, "worker"));
					var final = Path.Combine(work.FullName, "official.zip");
					var response = await worker.RunAsync(new IasWorkerRequest("convert-official-role",
						Directory.GetParent(Path.TrimEndingDirectorySeparator(config.GameData))!.FullName,
						config.Client, "", work.FullName, final, "", config.Version)
						{ NativeRole = new(packed.MainModZip!, packed.CompanionZip!) }, ct);
					Assert.True(response.Success, response.Error);
					await IasPublishedPackage.CheckAsync(packed.MainModZip!, packed.CompanionZip!, final, output.WriteLine, ct);
					return packed.Warnings;
				}, token, Pick);
			Assert.True(result.Success, result.Message);
			Assert.Equal((1, 2, 2), (models, prompts, attempts));
		}
		finally { work.Delete(true); }
	}

	[LocalFact]
	public async Task OverflowThenKeepThreeChoicesThroughOfficialConversion()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(ConfigKey)!),
			JsonSerializerOptions.Web)!;
		var source = Environment.GetEnvironmentVariable(SourceKey)!;
		Assert.Equal(SourceHash, Hash(source));
		Assert.False(string.IsNullOrWhiteSpace(config.Version));
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		var workerHash = Hash(Path.Combine(config.Client, "app", "Assets", "Patch", "Worker.zip"));
		output.WriteLine($"IAS {config.Version} · Worker.zip {workerHash} · SDK {config.Sdk}");
		using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
		var token = deadline.Token;
		using var drop = new IasDropWorkspace();
		var files = (await drop.InspectAsync(source, token)).Vpks;
		string[] Folder(string name) => files.Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == name).ToArray();
		var model = Assert.Single(Folder("角色动画版"), path => path.EndsWith("bill.vpk", StringComparison.OrdinalIgnoreCase));
		var material = Assert.Single(Folder("基础材质"));
		var renderer = Assert.Single(Folder("渲染方式（二选一）"), path => path.EndsWith("neko.vpk", StringComparison.OrdinalIgnoreCase));
		var switches = Folder("开关");
		Assert.Equal(24, switches.Length);
		var work = Directory.CreateTempSubdirectory("h2a-");
		try
		{
			var options = new IasPackagingOptions(Path.Combine(work.FullName, "package"), config.GameData)
			{
				GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
				BodyArchive = "00cf0ef7df912a6e", HelmetArchive = "0121fd0e8370a1dc", AutoIasPhysics = true,
				ModelId = Guid.NewGuid(), MaterialVpkPaths = [material, renderer, .. switches]
			};
			var service = new IasPackagingService();
			var selection = new IasModuleService.PreviewSelection();
			var attempts = 0;
			var prompts = 0;
			var kept = new HashSet<int>();
			var result = await IasModuleService.PackageWithPreviewRetryAsync("Airi", (prompt, _) =>
			{
				Assert.Equal(1, ++prompts);
				Assert.True(prompt.Retry);
				Assert.Contains("2060/1024", prompt.Reason);
				Assert.Equal(25, prompt.Preselected.Count);
				Assert.Equal("base", Assert.Single(prompt.Options, o => o.Required).Key);
				var keys = Keep.Select(name => Assert.Single(prompt.Options, option => option.Name == name).Key).ToArray();
				foreach (var key in keys) kept.Add(int.Parse(key, System.Globalization.CultureInfo.InvariantCulture));
				return Task.FromResult<string[]?>(["base", .. keys]);
			}, async included =>
			{
				Assert.InRange(++attempts, 1, 2);
				if (attempts == 1) Assert.Null(included);
				else Assert.True(kept.SetEquals(included!));
				var packed = await service.ConvertSourceAsync(model, options with
				{
					IncludedVisibilityChoices = included,
					MaterialVpkPaths = included is null ? options.MaterialVpkPaths : [material, renderer, .. switches.Reverse()]
				}, ct: token);
				output.WriteLine($"第 {attempts} 次 {string.Join(" ", packed.Errors)}");
				Assert.NotNull(packed.PreviewCapacity);
				var domains = packed.PreviewCapacity.Value.GetProperty("domains").EnumerateArray().ToArray();
				var body = Assert.Single(domains, d => d.GetProperty("domain").GetString() == "BODY");
				Assert.Equal(1024, body.GetProperty("recordLimit").GetInt32());
				Assert.Equal(16 * 1024 * 1024, body.GetProperty("byteLimit").GetInt32());
				Assert.Equal(attempts == 1 ? "exceeded" : "verified", body.GetProperty("status").GetString());
				Assert.Equal(attempts == 1 ? 2060 : 704, body.GetProperty("records").GetInt32());
				Assert.Equal(attempts == 1 ? 4984800 : 2225904, body.GetProperty("bytes").GetInt32());
				var groups = body.GetProperty("choices").EnumerateArray().ToArray();
				Assert.Equal(472, Assert.Single(groups, g => g.GetProperty("id").GetString() is null).GetProperty("records").GetInt32());
				if (attempts == 1)
				{
					Assert.False(packed.IsSuccess);
					Assert.False(Directory.Exists(options.OutputDirectory));
					Assert.Equal(24, packed.AdjustableVisibilityChoices!.Count);
					Assert.Equal(19, groups.Length);
				}
				else
				{
					Assert.Equal(Keep.Order(), groups.Select(g => g.GetProperty("name").GetString()).OfType<string>().Order());
					Assert.Equal("no-preview", Assert.Single(domains, d => d.GetProperty("domain").GetString() == "HELMET")
						.GetProperty("status").GetString());
				}
				return packed;
			}, token, selection);
			Assert.True(result.IsSuccess, string.Join(" ", result.Errors));
			Assert.Equal(2, attempts);
			Assert.Equal(1, prompts);
			Assert.True(kept.SetEquals(selection.Included!));
			var workerRoot = Environment.GetEnvironmentVariable("HD2_IAS_DEV_ROOT") ?? AppContext.BaseDirectory;
			var worker = new IasProcessWorker(IasProcessWorker.Locate(workerRoot), Path.Combine(work.FullName, "worker"))
				{ Diagnostics = output.WriteLine };
			var final = Path.Combine(work.FullName, "official.zip");
			var response = await worker.RunAsync(new IasWorkerRequest("convert-official-role",
				Directory.GetParent(Path.TrimEndingDirectorySeparator(config.GameData))!.FullName,
				config.Client, "", work.FullName, final, "", config.Version)
				{ NativeRole = new(result.MainModZip!, result.CompanionZip!) }, token);
			Assert.True(response.Success, response.Error);
			await IasPublishedPackage.CheckAsync(result.MainModZip!, result.CompanionZip!, final, output.WriteLine, token);
			CheckChoices(result.CompanionZip!, final);
			output.WriteLine("全部 2060 条，保留三项后 704 条、2225904 字节。已回读三项 F4 分组。");
		}
		finally { work.Delete(true); }
	}

	private static void CheckChoices(string companion, string final)
	{
		using var rig = ZipFile.OpenRead(companion);
		var preview = Assert.Single(rig.Entries, e => e.Name.EndsWith(".hd2preview", StringComparison.Ordinal));
		Assert.Equal(2225904, preview.Length);
		using var witness = preview.Open();
		Span<byte> header = stackalloc byte[28];
		witness.ReadExactly(header);
		Assert.True(header[..8].SequenceEqual("HD2PRV1\0"u8));
		Assert.Equal(preview.Length, BinaryPrimitives.ReadInt32LittleEndian(header[16..]));
		Assert.Equal(704, BinaryPrimitives.ReadInt32LittleEndian(header[24..]));
		using var reader = new StreamReader(Assert.Single(rig.Entries,
			e => e.Name.EndsWith(".difference.ini", StringComparison.Ordinal)).Open());
		var groups = reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries)
			.Where(line => line.StartsWith("body_group_display_name=", StringComparison.Ordinal))
			.Select(line => line.Split('=', 2)[1].Split(',', 2)).ToArray();
		Assert.Equal(Keep.Order(), groups.Select(row => row[1]).Order());
		using var zip = ZipFile.OpenRead(final);
		var entries = zip.Entries.Where(e => e.FullName.StartsWith("Addon/", StringComparison.OrdinalIgnoreCase) &&
			int.TryParse(Path.GetExtension(e.Name).Replace(".patch_", ""), out _)).ToArray();
		var data = entries.Select(e =>
		{
			using var input = e.Open();
			using var bytes = new MemoryStream();
			input.CopyTo(bytes);
			return bytes.ToArray();
		}).ToArray();
		foreach (var group in groups)
			Assert.Contains(data, bytes => group.All(text => bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0));
	}
}
#endif
