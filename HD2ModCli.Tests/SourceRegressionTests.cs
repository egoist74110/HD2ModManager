using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCli.Regression;
using HD2ModCore.Infrastructure;
using HD2SourceMigration;
using HD2SourceModel;
using Xunit;

namespace HD2ModCli.Tests;

public sealed class SourceRegressionTests
{
	[Theory]
	[InlineData(0, 0)]
	[InlineData(.9f, .45)]
	public void MidShinDetectsFootInfluenceDespitePerfectShoeTracking(float footWeight, double expected)
	{
		var ankle = Mat4.FromSource3x4([1,0,0,0, 0,1,0,.2f, 0,0,1,0]);
		var sample = new FinalVertex(new(0, 0, .2), [new("l_knee", 1 - footWeight, 0), new("l_foot", footWeight, 1)]);
		Assert.Equal(expected, RegressionMotion.SegmentError(sample, [Mat4.Identity, ankle], 0, .4), 5);
	}

	[Theory]
	[InlineData(0.0, true)]
	[InlineData(0.64, false)]
	public void VerifiesFinalFootPlacementEvenWhenTheVerticesFollowTheirAnkle(double height, bool fitted)
	{
		var ankle = Mat4.FromSource3x4([1,0,0,0, 0,1,0,0, 0,0,1,.10f]);
		var knee = Mat4.FromSource3x4([1,0,0,0, 0,1,0,0, 0,0,1,.52f]);
		var rig = new RegressionRig(new Hd2Rig([
			new(0, "l_foot", 0, ankle), new(1, "l_knee", 1, knee),
			new(2, "r_foot", 2, ankle), new(3, "r_knee", 3, knee)]), UnitTransformInfo.Empty);
		var mesh = new RegressionSurface(0, 0, rig, [new(new(0, 0, height), [])], [], []);
		var metric = RegressionMotion.FootPlacement([new(mesh, 0, "l"), new(mesh, 0, "r")]);
		Assert.Equal(fitted ? RegressionStatus.Pass : RegressionStatus.Fail, metric.Status);
		Assert.Equal(RegressionStatus.Unavailable, RegressionMotion.FootPlacement([]).Status);
	}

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

		var parts = RegressionMetrics.Identify(character.RecognizeRig());

		Assert.Equal(17, parts.Length);
		var pelvis = Assert.Single(parts[0].Bones);
		Assert.Equal("下半身", pelvis.SourceName);
		Assert.Equal(1, pelvis.Vertices);
		Assert.Equal(1, pelvis.IncludingChildren);
		Assert.Equal(0, Assert.Single(parts.Single(part => part.Part == "L_Calf").Bones).Vertices);
		Assert.Empty(parts.Single(part => part.Part == "R_Calf").Bones);
	}

	[Fact]
	public void UsesWeightedHelpersWithoutCountingTheNextRequiredBone()
	{
		var bones = new SourceBone[]
		{
			new(0, "ValveBiped.Bip01_Spine", -1, Mat4.Identity, Mat4.Identity, null),
			new(1, "ValveBiped.Bip01_Spine1", 0, Mat4.Identity, Mat4.Identity, null),
			new(2, "ValveBiped.Bip01_Spine2", 1, Mat4.Identity, Mat4.Identity, null),
			new(3, "ValveBiped.Bip01_L_Clavicle", 2, Mat4.Identity, Mat4.Identity, null)
		};
		SourceVertex[] vertices =
		[
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(1, 0.5f), new(2, 0.5f), default),
			new(Vec3.Zero, Vec3.Zero, 0, 0, new(3, 1), default, default)
		];
		var character = new SourceCharacter(new(0, "model", 0, bones, [], [], []), new(vertices, [], []), 1, false);
		var spine = Assert.Single(RegressionMetrics.Identify(character.RecognizeRig()).Single(part => part.Part == "Spine").Bones);
		Assert.Equal(0, spine.Vertices);
		Assert.Equal(1, spine.IncludingChildren);
		Assert.Equal(2, spine.WeightedChildren!.Length);
	}

	[Fact]
	public void SeparatesMirroredLegUvsByBindSideAndDetectsPelvisCollapse()
	{
		var left = Mat4.FromSource3x4([1, 0, 0, -1, 0, 1, 0, 0, 0, 0, 1, 1]);
		var right = Mat4.FromSource3x4([1, 0, 0, 1, 0, 1, 0, 0, 0, 0, 1, 1]);
		var bones = new SourceBone[]
		{
			new(0, "ValveBiped.Bip01_L_Calf", -1, left.Inverse(), left, null),
			new(1, "ValveBiped.Bip01_R_Calf", -1, right.Inverse(), right, null),
			new(2, "ValveBiped.Bip01_Pelvis", -1, Mat4.Identity, Mat4.Identity, null)
		};
		RegressionUv[] sharedUv = [new(0.25f, 0.25f), new(0.5f, 0.25f), new(0.25f, 0.5f)];
		var vertices = new[] { -1, 1, 0 }.SelectMany((x, bone) => sharedUv.Select(uv =>
			new SourceVertex(new(x, uv.U, uv.V), Vec3.Zero, uv.U, uv.V, new(bone, 1), default, default))).ToArray();
		var model = new SourceCharacter(new(0, "model", 0, bones, [], ["cloth"], []),
			new(vertices, [new(0, 1, 2, 0), new(3, 4, 5, 0), new(6, 7, 8, 0)], []), vertices.Length, false);
		var rig = new RegressionRig(new Hd2Rig([
			new(0, "l_knee", 0, right), new(1, "r_knee", 1, left), new(2, "hips", 2, Mat4.Identity)]),
			UnitTransformInfo.Empty);
		// HD2 and the source have opposite lateral coordinates in this fixture.
		var output = new[] { 1, -1 }.Select((x, side) => new RegressionSurface(0, 0, rig,
			sharedUv.Select(uv => new FinalVertex(new(x, uv.U, uv.V),
				[side == 0 ? new("hips", 1, 2) : new("r_knee", 1, 1)])).ToArray(), sharedUv, [(0, 1, 2)])).ToArray();
		var directory = Directory.CreateTempSubdirectory();
		try
		{
			File.WriteAllText(VpkConversionReport.GetPath(directory.FullName), """{"patches":[]}""");
			var (legs, _) = RegressionLegs.Measure(model, output, directory.FullName, flipSourceV: false);
			Assert.Equal(3, legs[0].SourceVertices);
			Assert.Equal(3, legs[0].Pelvis);
			Assert.Equal(0d, legs[0].Ratio);
			Assert.Equal(1d, legs[1].Ratio);
			Assert.Equal(RegressionStatus.Fail, RegressionMetrics.MeshMetrics(legs, new(0, 0, 0, 0), new(0, 0, false))[0].Status);
		}
		finally { directory.Delete(recursive: true); }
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

		byte[] resizedRgba = [0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 255, 0, 0, 0, 255];
		var box = RegressionMetrics.Alpha("hair", "pixels", 4, 1, resizedRgba, 2, 1, [0, 255], 128, 127, 2);
		Assert.Equal(1d, box.OpaqueRatio);
		Assert.Null(box.TransparentRatio);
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
	public void AlphaReadbackCountsCoveredPixelsAfterTheAuthorFactor()
	{
		byte[] rgba = [0, 0, 0, 255, 0, 0, 0, 255];
		var coverage = new System.Collections.BitArray(new[] { true, false });
		var result = RegressionMetrics.Alpha("hidden", "atlas", 2, 1, rgba, 2, 1, [0, 255], 128, 127,
			covered: coverage, alphaFactor: 0);
		Assert.Null(result.OpaqueRatio);
		Assert.Equal(1L, result.TransparentPixels);
		Assert.Equal(1d, result.TransparentRatio);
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
	public void AcceptsPmxEntryOnlyAsAnArchiveRelativePath()
	{
		var file = Path.GetTempFileName();
		try
		{
			File.WriteAllText(file, """{"version":1,"root":".","samples":[{"id":"a","format":"pmx","files":["a.zip"],"entry":"黑衣/人物.pmx"}]}""");
			Assert.Equal("黑衣/人物.pmx", Assert.Single(RegressionManifest.Read(file, null)).Entry);
			File.WriteAllText(file, """{"version":1,"root":".","samples":[{"id":"a","format":"pmx","files":["a.zip"],"entry":"../人物.pmx"}]}""");
			Assert.Throws<InvalidDataException>(() => RegressionManifest.Read(file, null));
		}
		finally { File.Delete(file); }
	}

	[Fact]
	public void UnsupportedSamplesAreKeptWithoutFormatValidation()
	{
		var file = Path.GetTempFileName();
		try
		{
			File.WriteAllText(file, """{"version":1,"root":".","samples":[{"id":"u","format":"vrchat","files":["a/b.zip"],"unsupported":"VRChat 包"},{"id":"p","format":"pmx","files":["c.zip"]}]}""");
			var samples = RegressionManifest.Read(file, null);
			Assert.Equal("VRChat 包", Assert.Single(samples, sample => sample.Id == "u").Unsupported);
			Assert.Null(Assert.Single(samples, sample => sample.Id == "p").Unsupported);
			File.WriteAllText(file, """{"version":1,"root":".","samples":[{"id":"u","format":"vrchat","files":["a/b.zip"]}]}""");
			Assert.Null(Assert.Single(RegressionManifest.Read(file, null)).Unsupported);
			File.WriteAllText(file, """{"version":1,"root":".","samples":[{"id":"u","format":"unknown","files":["a/b.zip"]}]}""");
			Assert.Throws<InvalidDataException>(() => RegressionManifest.Read(file, null));
		}
		finally { File.Delete(file); }
	}

	[Theory]
	[InlineData("avatar.zip")]
	[InlineData("avatar.UNITYPACKAGE")]
	[InlineData("avatar.fbx")]
	[InlineData("avatar.vrm")]
	public void VrchatManifestAcceptsPackagesAndStandaloneModels(string name)
	{
		var file = Path.GetTempFileName();
		try
		{
			File.WriteAllText(file, $$"""{"version":1,"root":".","samples":[{"id":"avatar","format":"vrchat","files":["{{name}}"]}]}""");
			Assert.Equal(name, Path.GetFileName(Assert.Single(Assert.Single(RegressionManifest.Read(file, null)).Files)));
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
			var unsupported = RegressionManifest.Read(RegressionManifest.DefaultPath, null)
				.Where(sample => !string.IsNullOrWhiteSpace(sample.Unsupported)).Select(sample => sample.Id).ToHashSet();
			Assert.All(report.Samples.Where(sample => !unsupported.Contains(sample.Id)),
				sample => Assert.True(sample.ReadbackUnits > 0 && sample.Error is null, $"{sample.Id}: {sample.Error}"));
		}
		finally
		{
			if (Directory.Exists(output)) Directory.Delete(output, recursive: true);
		}
	}
}
