#if WINDOWS
using System.Security.Cryptography;
using System.Text.Json;
using HD2ModCore.Ias;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public sealed class IasLayerRegression(ITestOutputHelper output)
{
	private const string Variable = "HD2_IAS_LAYER_CONFIG";
	private sealed class LocalFactAttribute : FactAttribute
	{
		public LocalFactAttribute()
		{
			if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable)))
				Skip = "设置 HD2_IAS_LAYER_CONFIG 指向原包回归清单。";
		}
	}

	private sealed record Sample(string Path, string Sha256, string ExpectedModel, string[] RequiredLayers);
	private sealed record Config(string Client, string Version, string GameData, string Sdk, string Output, Sample Repi, string? BoneHashes);
	private sealed record Resolution(string? Provider, string? Shader, bool Test, bool Blend, string? Template, string? MissingInclude, bool Hidden);

	private static string Hash(string path)
	{
		using var stream = File.OpenRead(path);
		return Convert.ToHexString(SHA256.HashData(stream));
	}

	[LocalFact]
	public async Task CompareMaterialLayers()
	{
		var config = JsonSerializer.Deserialize<Config>(File.ReadAllText(Environment.GetEnvironmentVariable(Variable)!), JsonSerializerOptions.Web)!;
		Assert.Equal(config.Version, IasDeploymentService.ReadClientVersion(config.Client));
		Assert.Equal(config.Repi.Sha256, Hash(config.Repi.Path));
		using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
		var token = deadline.Token;
		using var workspace = new IasDropWorkspace();
		var archive = await workspace.InspectAsync(config.Repi.Path, token);
		var plan = IasModuleService.PlanDroppedVpks(archive.Vpks, []);
		var group = Assert.Single(plan.Groups, g => Path.GetFileName(g.ModelVpkPath) == config.Repi.ExpectedModel);
		var layers = group.MaterialVpkPaths.ToArray();
		foreach (var name in config.Repi.RequiredLayers)
			Assert.Contains(layers, path => Path.GetFileName(path).Contains(name, StringComparison.OrdinalIgnoreCase));
		var partial = layers.Where(path => !new[] { "组件材质b1", "组件材质c1" }.Any(name =>
			Path.GetFileName(path).Contains(name, StringComparison.OrdinalIgnoreCase))).ToArray();
		Assert.Equal(layers.Length - 2, partial.Length);
		var inputs = SourceRetargetPipeline.LoadSource(group.ModelVpkPath);
		var names = inputs.Geometry.Triangles.Select(t => inputs.Model.MaterialPaths[t.MaterialIndex]).Distinct().Order().ToArray();
		var temp = Directory.CreateTempSubdirectory("h2l-");
		var report = Path.Combine(config.Output, $"layers-{Guid.NewGuid():N}.txt");
		try
		{
			Directory.CreateDirectory(config.Output);
			output.WriteLine(report);
			void Log(string line) => File.AppendAllText(report, line + Environment.NewLine);
			var options = new IasPackagingOptions(temp.FullName, config.GameData)
			{
				BodyArchive = "460f2faee22f5850", HelmetArchive = "44c466a6cf09718b",
				GeneratorDirectory = config.Client, AqSdkDirectory = config.Sdk, BoneHashPath = config.BoneHashes,
				ModelId = Guid.NewGuid()
			};
			Log($"IAS {config.Version} Worker.zip SHA256={Hash(Path.Combine(config.Client, "app", "Assets", "Patch", "Worker.zip"))}");
			Log($"{config.Repi.ExpectedModel} ZIP SHA256={config.Repi.Sha256} body={options.BodyArchive} helmet={options.HelmetArchive}");
			var full = await Run("full", layers);
			var reduced = await Run("partial", partial);
			var missing = names.Where(n => reduced[n].MissingInclude != null).ToArray();
			var changed = names.Where(n => full[n] != reduced[n]).ToArray();
			Log($"解析差异 {changed.Length}/{names.Length}，缺失 include 影响 {missing.Length} 个材质");
			foreach (var set in missing.GroupBy(n => reduced[n].MissingInclude))
				Log($"{set.Key}.vmt ({set.Count()}) {string.Join(", ", set)}");
			Assert.Equal(35, names.Length);
			Assert.Equal(33, missing.Length);
			Assert.Equal(new[] { "body_phong", "face_phong", "part_emiss", "part_selfillum" },
				missing.Select(n => reduced[n].MissingInclude!).Distinct().Order());
			Assert.All(names, name =>
			{
				Assert.NotNull(full[name].Provider);
				Assert.Null(full[name].MissingInclude);
				Assert.Equal(full[name].Provider, reduced[name].Provider);
				Assert.Equal(full[name].Template, reduced[name].Template);
				Assert.Equal(full[name].Hidden, reduced[name].Hidden);
				Assert.Equal(full[name].Test, reduced[name].Test);
				Assert.Equal(full[name].Blend, reduced[name].Blend);
			});
			Assert.All(missing, name =>
			{
				Assert.Equal("vertexlitgeneric", full[name].Shader, ignoreCase: true);
				Assert.Equal("patch", reduced[name].Shader, ignoreCase: true);
			});
			Assert.Equal(32, full.Values.Count(r => r.Template == "advanced"));
			Assert.Equal(2, full.Values.Count(r => r.Hidden));
			Assert.Equal("alphaclip", Assert.Single(full.Values, r => r.Blend).Template);

			async Task<Dictionary<string, Resolution>> Run(string label, string[] selected)
			{
				var switches = VpkImportPlanner.FindComponentSwitches(selected).Select(s => s.VpkPath).ToArray();
				var order = selected.Except(switches, StringComparer.OrdinalIgnoreCase).Append(group.ModelVpkPath)
					.OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).ToArray();
				Log($"{label} {string.Join(" -> ", order.Select(Path.GetFileName))} F4={string.Join(",", switches.Select(Path.GetFileName))}");
				var source = SourceMaterialSource.Open(order.Reverse());
				Assert.Empty(source.Failures);
				var converter = new SourceMaterialConverter(source, new Bc7Encoder(Bc7Encoder.Locate()!), Hd2MaterialTemplateLibrary.Locate());
				converter.SetModelAlphaGeometry(inputs.Geometry, inputs.Model.MaterialPaths);
				var resolved = names.ToDictionary(name => name, name =>
				{
					string? missingInclude = null;
					var read = source.CreateIncludeReader();
					var vmt = source.TryReadVmt(name, out var bytes) ? VmtDocument.Parse(bytes, stem =>
					{
						var data = read(stem);
						if (data == null) missingInclude = stem;
						return data;
					}) : null;
					var result = converter.Resolve(name);
					return new Resolution(source.TryGetVmtSource(name, out var provider, out _) ? Path.GetFileName(provider) : null,
						vmt?.Shader, vmt?.WantsAlphaTest ?? false, vmt?.WantsTranslucency ?? false, result.Identity?.TemplateName,
						missingInclude, vmt?.IsEnabled("$no_draw") == true);
				});
				foreach (var set in resolved.GroupBy(p => p.Value.Hidden ? "$no_draw" : p.Value.Template ?? "未验证"))
					Log($"{label} {set.Key} {set.Count()} {string.Join(",", set.Select(p => Path.GetFileName(p.Key)))}");
				var packaged = await new IasPackagingService().ConvertL4d2VpkAsync(group.ModelVpkPath, options with
				{
					OutputDirectory = Path.Combine(temp.FullName, label), MaterialVpkPaths = selected
				}, ct: token);
				var diagnostics = packaged.Warnings.Where(w => w.StartsWith("SOURCE_ALPHA_UNVERIFIED", StringComparison.Ordinal)).ToArray();
				Log($"{label} SOURCE_ALPHA_UNVERIFIED={diagnostics.Length}");
				foreach (var warning in packaged.Warnings.Where(w => w.StartsWith("SOURCE_ALPHA_", StringComparison.Ordinal)
					&& new[] { "repi_body.vmt", "repi_hair.vmt", "repi_face_eye_alpha.vmt" }.Any(w.Contains)))
					Log($"{label} {warning}");
				Log($"{label} packaged={packaged.IsSuccess} {string.Join("；", packaged.Errors)}");
				Assert.True(packaged.IsSuccess, string.Join("；", packaged.Errors));
				Assert.Contains(packaged.Warnings, w => w.Contains("$no_draw") && w.Contains("antiblock") && w.Contains("repi_body2"));
				var unresolved = resolved.Where(p => p.Value.MissingInclude != null).ToArray();
				Assert.Equal(unresolved.Length, diagnostics.Length);
				foreach (var (name, item) in unresolved)
					Assert.Contains(diagnostics, warning =>
						warning.Contains(Path.GetFileNameWithoutExtension(name) + ".vmt", StringComparison.OrdinalIgnoreCase)
						&& warning.Contains(item.MissingInclude + ".vmt", StringComparison.OrdinalIgnoreCase));
				return resolved;
			}
		}
		finally { temp.Delete(true); }
	}
}
#endif
