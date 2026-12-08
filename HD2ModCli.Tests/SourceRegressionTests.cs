using System.Text.Json;
using HD2ModCli.Regression;
using HD2ModCore.Infrastructure;
using HD2SourceModel;
using Xunit;

namespace HD2ModCli.Tests;

public sealed class SourceRegressionTests
{
	[Fact]
	public void RecognizesOnlyBonesThatHavePositiveVertexWeights()
	{
		var bones = new SourceBone[]
		{
			new(0, "ValveBiped.Bip01_Pelvis", -1, Mat4.Identity, Mat4.Identity, null) { OriginalName = "下半身" },
			new(1, "ValveBiped.Bip01_L_Calf", 0, Mat4.Identity, Mat4.Identity, null)
		};
		var vertex = new SourceVertex(Vec3.Zero, Vec3.Zero, 0, 0, new(0, 0.7f), new(0, 0.3f), new(1, 0));
		var character = new SourceCharacter(new(0, "model", 0, bones, [], [], []), new([vertex], [], []), 1, false);

		var parts = RegressionMetrics.Identify(character);

		Assert.Equal(17, parts.Length);
		Assert.Equal(new BoneMatch("下半身", "ValveBiped.Bip01_Pelvis", 1), Assert.Single(parts[0].Bones));
		Assert.Equal(0, Assert.Single(parts.Single(part => part.Part == "L_Calf").Bones).Vertices);
		Assert.Empty(parts.Single(part => part.Part == "R_Calf").Bones);
	}

	[Fact]
	public void ClassifiesLegsBySpaceAndKneeHeightBeforeLookingAtWeights()
	{
		var result = RegressionMetrics.Legs(
			[
				Vertex(-1, 0.4, new("l_ball", 0.9f), new("hips", 0.1f)),
				Vertex(-1, 0.2, new FinalInfluence("r_foot", 1)),
				Vertex(-1, 0.1, new FinalInfluence("hips", 1)),
				Vertex(1, 0.6, new FinalInfluence("hips", 1)),
				Vertex(1, 0.35, new FinalInfluence("r_knee", 1)),
				Vertex(-1, 0.6, new FinalInfluence("l_knee", 1))
			], new Vec3(-1, 0, 0.5), new Vec3(1, 0, 0.7));
		Assert.Equal(new LegResult("L", 3, 1, 1), result[0]);
		Assert.Equal(new LegResult("R", 2, 1, 1), result[1]);
		Assert.All(RegressionMetrics.Legs([], null, Vec3.Zero), leg => Assert.Null(leg.Ratio));
	}

	[Fact]
	public void RejectsUnnormalizedNonFiniteUnboundAndOverLimitWeights()
	{
		var weights = RegressionMetrics.Weights(
		[
			Vertex(0, 0, new FinalInfluence("hips", 1), new FinalInfluence(null, 0)),
			Vertex(0, 0, new FinalInfluence("hips", 0.99995f)),
			Vertex(0, 0, new FinalInfluence("hips", 0.9998f)),
			Vertex(0, 0, new FinalInfluence("hips", float.NaN)),
			Vertex(0, 0, new FinalInfluence(null, 1)),
			Vertex(0, 0, Enumerable.Repeat(new FinalInfluence("hips", 0.2f), 5).ToArray()),
			Vertex(0, 0, new FinalInfluence("hips", 1.5f), new FinalInfluence("l_foot", -0.5f))
		]);
		Assert.Equal(7, weights.Vertices);
		Assert.Equal(5, weights.Invalid);
		Assert.Equal(5, weights.MaxInfluences);
		Assert.InRange(weights.MaxError, 0.00019, 0.00021);
	}

	[Fact]
	public void MeasuresPixelEndpointsAfterCutoutAndScalingWithoutFlippingRows()
	{
		byte[] rgba = [0, 0, 0, 255, 0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 128];
		var scaled = RegressionMetrics.Alpha("hair", "pixels", 2, 2, rgba, 1, 2, [128, 127], 128, 127);
		Assert.Equal(2, scaled.OpaquePixels);
		Assert.Equal(1d, scaled.OpaqueRatio);
		Assert.Equal(1d, scaled.TransparentRatio);

		var holes = RegressionMetrics.Alpha("hair", "pixels", 2, 2, rgba, 2, 2, [255, 0, 0, 255], 128, 127);
		Assert.Equal(0.5, holes.OpaqueRatio);
		Assert.Equal(1d, holes.TransparentRatio);
		var opaque = RegressionMetrics.Alpha("hair", "pixels", 2, 2, rgba, 1, 1, [], 255, 0);
		Assert.Equal(0d, opaque.TransparentRatio);
	}

	[Fact]
	public void CountsUniquePhysicsBonesAndRootsPresentInFinalUnit()
	{
		PhysBoneSpringRig.BoneBinding[] bones =
		[
			new(0, -1, "hair1", "head"), new(1, 0, "hair2", "hair1"), new(2, -1, "tail", "hips"),
			new(3, -1, "removed", "hips"), new(0, -1, "hair1", "head")
		];
		Assert.Equal(new PhysicsResult(3, 2, true),
			RegressionMetrics.Physics(bones, new HashSet<string>(["head", "hips", "hair1", "hair2", "tail"]), true));
	}

	[Fact]
	public void ComparesDirectionsWithMetricTolerancesAndReportsLostMeasurements()
	{
		var old = new RegressionMetric("双腿独立", RegressionStatus.Pass, "", new()
			{ ["L.sameSide"] = 0.92, ["L.pelvis"] = 0.02, ["R.sameSide"] = 0.99 });
		var current = old with { Values = new() { ["L.sameSide"] = 0.919, ["L.pelvis"] = 0.022 } };
		var changes = RegressionReport.Compare(current, old).Regressions!;
		Assert.Equal(2, changes.Count);
		Assert.Contains(changes, change => change.StartsWith("L.pelvis", StringComparison.Ordinal));
		Assert.Contains(changes, change => change.StartsWith("R.sameSide", StringComparison.Ordinal));
		Assert.Single(RegressionReport.Compare(new("物理链", RegressionStatus.Pass, "", new() { ["bones"] = 3 }),
			new("物理链", RegressionStatus.Pass, "", new() { ["bones"] = 2 })).Regressions!);
	}

	[Theory]
	[InlineData("""{"version":1,"root":"test\\mods","samples":[{"id":"v","format":"vpk","files":["parts\\m.vpk","parts\\n.vpk"]}]}""")]
	[InlineData("""{"version":1,"root":"test\mods","samples":[{"id":"v","format":"vpk","files":["parts\m.vpk","parts\n.vpk"]}]}""")]
	public void ParsesBothPathSpellingsAndKeepsMultiVpkOrder(string json)
	{
		if (!OperatingSystem.IsWindows()) return;
		var file = Path.GetTempFileName();
		try
		{
			File.WriteAllText(file, json);
			var sample = Assert.Single(RegressionManifest.Read(file, "V"));
			Assert.Equal(["m.vpk", "n.vpk"], sample.Files.Select(Path.GetFileName));
			Assert.Throws<InvalidDataException>(() => RegressionManifest.Read(file, "unknown"));
		}
		finally { File.Delete(file); }
	}

	[Fact]
	public void BaselineUsesTheResultSchemaAndFlagsDowngradesInMarkdown()
	{
		var sample = new RegressionSampleResult("demo", "glb", RegressionStatus.Pass, null, null, 1,
			[new("物理链", RegressionStatus.Pass, "1 链", new() { ["chains"] = 1 })], [], [], null, [], null, []);
		var old = new RegressionReport(1, [sample]);
		var current = new RegressionReport(1, [sample with
			{ Metrics = [new("物理链", RegressionStatus.Pass, "0 链", new() { ["chains"] = 0 })] }]);
		var baseline = JsonSerializer.Deserialize<RegressionReport>(JsonSerializer.Serialize(old, RegressionReport.Json), RegressionReport.Json)!;
		var compared = current.Compare(baseline);
		Assert.True(compared.HasFailures);
		Assert.Contains("**✗** 通过（0 链）", compared.ToMarkdown());

		var interrupted = new RegressionReport(1, [sample with { Stage = "写包", Metrics = [] }]);
		Assert.Contains("**✗** 无法计算（写包未取得本项结果）", interrupted.Compare(baseline).ToMarkdown());
	}

	private static FinalVertex Vertex(double x, double z, params FinalInfluence[] weights) =>
		new(new Vec3(x, 0, z), weights);
}

public sealed class LocalSourceRegressionFactAttribute : FactAttribute
{
	public LocalSourceRegressionFactAttribute()
	{
		var manager = Environment.GetEnvironmentVariable("HD2_REGRESS_MANAGER_ROOT");
		if (!OperatingSystem.IsWindows() || manager is null || !File.Exists(RegressionManifest.DefaultPath))
		{
			Skip = "需要 Windows、本机样本清单和 HD2_REGRESS_MANAGER_ROOT。";
			return;
		}
		var workspace = CliWorkspace.Open(CliArgumentParser.Parse(["source", "regress", "--manager-root", manager]).Options);
		if (!Directory.Exists(workspace.GameDataRoot) ||
			RegressionManifest.Read(RegressionManifest.DefaultPath, null).SelectMany(sample => sample.Files).Any(file => !File.Exists(file)))
			Skip = "缺少回归样本或游戏数据。";
	}
}

public sealed class LocalSourceRegressionTests
{
	[LocalSourceRegressionFact]
	public async Task ReadsBackEffectivePatchForEveryLocalSample()
	{
		var directory = new DirectoryInfo(AppContext.BaseDirectory);
		while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "WpfApp1.sln")))
			directory = directory.Parent;
		Assert.NotNull(directory);
		var output = Path.Combine(directory.FullName, "tmp", "regress", "test-" + Guid.NewGuid().ToString("N")[..8]);
		try
		{
			var entryPoint = Hd2ModCliLocator.TryResolve(AppContext.BaseDirectory);
			Assert.NotNull(entryPoint);
			var run = await Hd2ModProcess.RunAsync(entryPoint,
				["source", "regress", "--out", output, "--manager-root", Environment.GetEnvironmentVariable("HD2_REGRESS_MANAGER_ROOT")!]);
			Assert.True(File.Exists(Path.Combine(output, "regress-result.json")), run.Error);
			var report = RegressionReport.Read(Path.Combine(output, "regress-result.json"));
			Assert.Equal(RegressionManifest.Read(RegressionManifest.DefaultPath, null).Length, report.Samples.Count);
			Assert.All(report.Samples, sample => Assert.True(sample.ReadbackUnits > 0 && sample.Error is null, $"{sample.Id}: {sample.Error}"));
		}
		finally
		{
			if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
		}
	}
}
