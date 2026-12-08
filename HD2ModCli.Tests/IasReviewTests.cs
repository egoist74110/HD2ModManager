using System.IO.Compression;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCli.Regression;
using HD2SourceMigration;
using HD2SourceModel;
using Xunit;

namespace HD2ModCli.Tests;

public sealed class IasReviewTests
{
	[Fact]
	public void ParsesReviewArgumentsIncludingCompanionIdAndBlender()
	{
		var arguments = CliIasReview.ParseArguments(CliArgumentParser.Parse(["ias", "review", "pkg/IAS_MainMod.zip",
			"--companion", "pkg/x.hd2irpack.zip", "--out", "out", "--id", "bremerton", "--blender"]));
		Assert.Equal(Path.GetFullPath("pkg/IAS_MainMod.zip"), arguments.MainPackage);
		Assert.Equal(Path.GetFullPath("pkg/x.hd2irpack.zip"), arguments.Companion);
		Assert.Equal(Path.GetFullPath("out"), arguments.Output);
		Assert.Equal("bremerton", arguments.Id);
		Assert.True(arguments.Blender);

		var minimal = CliIasReview.ParseArguments(CliArgumentParser.Parse(["ias", "review", "a/IAS_MainMod.zip", "--out", "o"]));
		Assert.Null(minimal.Companion);
		Assert.False(minimal.Blender);
		Assert.Equal("IAS_MainMod", minimal.Id);
		Assert.Equal("ias-sample", CliIasReview.DefaultId("布莱默顿-模型主包.zip"));
	}

	[Theory]
	[InlineData("ias", "review", "a.zip")]
	[InlineData("ias", "review", "a.zip", "--out", "o", "--id", "../x")]
	[InlineData("ias", "review", "a.zip", "--out", "o", "--id", "中文")]
	public void RejectsMissingOutputAndUnsafeIds(params string[] args)
	{
		Assert.Throws<CliUserException>(() => CliIasReview.ParseArguments(CliArgumentParser.Parse(args)));
	}

	[Fact]
	public void KeepsReviewOptionsOutOfOtherCommands()
	{
		Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["source", "regress", "--out", "o", "--companion", "c.zip"]));
		Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "review", "a.zip", "--out", "o", "--ias", "gen"]));
		Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "list", "--id", "x"]));
		Assert.Equal("x", CliArgumentParser.Parse(["ias", "pack", "hd2", "m", "--id", "x"]).Options.IasPack!.ModelId);
	}

	[Fact]
	public void ExtractsOnlyThePrefixAndRejectsEscapingEntries()
	{
		var root = Directory.CreateTempSubdirectory("ias-review-").FullName;
		try
		{
			var good = Path.Combine(root, "good.zip");
			using (var zip = ZipFile.Open(good, ZipArchiveMode.Create))
			{
				Write(zip, "manifest.json", "{}");
				Write(zip, "Files/a.patch_0", "x");
			}
			var target = Path.Combine(root, "out");
			Assert.Equal(1, CliIasReview.ExtractPrefix(good, "Files/", target));
			Assert.True(File.Exists(Path.Combine(target, "Files", "a.patch_0")));
			Assert.False(File.Exists(Path.Combine(target, "manifest.json")));

			var bad = Path.Combine(root, "bad.zip");
			using (var zip = ZipFile.Open(bad, ZipArchiveMode.Create)) Write(zip, "Files/../../escape.txt", "x");
			Assert.Throws<InvalidDataException>(() => CliIasReview.ExtractPrefix(bad, "Files/", Path.Combine(root, "out2")));
			Assert.False(File.Exists(Path.Combine(root, "escape.txt")));
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}

		static void Write(ZipArchive zip, string name, string text)
		{
			using var writer = new StreamWriter(zip.CreateEntry(name).Open());
			writer.Write(text);
		}
	}

	[Fact]
	public void IndependentRigKeepsIasBoneLengthsWhileApplyingStockRotation()
	{
		// root(0,0,1) -> hand(0.3,0,1), IAS arm is longer than a stock one would be.
		var rig = Rig();
		var surface = new RegressionSurface(7, 0, rig, [new(Vec3.Zero, [])], [], []);
		var (fromCompanion, derived) = RegressionIas.AttachProfiles([surface], null);
		Assert.Equal((0, 1), (fromCompanion, derived));
		Assert.NotNull(rig.Independent);
		Assert.Equal([-1, 0], rig.Independent!.Nodes.Select(node => node.Parent));

		var rootDelta = Mat4.FromSource3x4([1, 0, 0, 0.1f, 0, 1, 0, 0, 0, 0, 1, 0]); // root translated by x=0.1
		var handDelta = Mat4.FromSource3x4([0, -1, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0]); // hand rotated 90 degrees about Z
		var palette = rig.CreateSkin().Palette(new Dictionary<uint, Mat4>
		{
			[Hd2NameHash.Of("root")] = rootDelta,
			[Hd2NameHash.Of("l_hand")] = handDelta
		});
		var handBind = rig.Rig.Find("l_hand")!.WorldOrigin;
		var joint = palette[1].TransformPoint(handBind);
		// The joint stays where the IAS parent carries it: 0.3 along from the posed root, not at a stock length.
		Assert.Equal(0.4, joint.X, 5);
		Assert.Equal(0, joint.Y, 5);
		Assert.Equal(1, joint.Z, 5);
		// A point one unit along local X is rotated by the stock delta about that joint.
		var tip = palette[1].TransformPoint(handBind + new Vec3(1, 0, 0));
		Assert.Equal(0.4, tip.X, 5);
		Assert.Equal(1, tip.Y, 5);
	}

	[Fact]
	public void LegIndependenceUsesSkeletonGeometryAndDominantSide()
	{
		var rig = new RegressionRig(new Hd2Rig([
			new(0, "hips", 0, Bone(0, 0, 1.0f)),
			new(1, "l_knee", 0, Bone(0.1f, 0, 0.5f)), new(2, "l_foot", 1, Bone(0.1f, 0, 0.1f)),
			new(3, "r_knee", 0, Bone(-0.1f, 0, 0.5f)), new(4, "r_foot", 3, Bone(-0.1f, 0, 0.1f))]), UnitTransformInfo.Empty);
		FinalVertex V(float x, float z, int slot, string name) => new(new(x, 0, z), [new(name, 1, slot)]);
		var surface = new RegressionSurface(1, 0, rig,
			[V(0.1f, 0.3f, 1, "l_knee"), V(0.1f, 0.05f, 2, "l_foot"), V(-0.1f, 0.3f, 4, "r_foot"), V(-0.1f, 0.3f, 0, "hips"),
				V(0.1f, 0.8f, 0, "hips") /* above the knee: ignored */], [], []);
		var (legs, metric, feet) = RegressionIas.MeasureLegs([surface]);
		Assert.Equal(RegressionStatus.Fail, metric.Status);
		Assert.Equal((2, 2, 0), (legs[0].Vertices, legs[0].SameSide, legs[0].Pelvis));
		Assert.Equal((2, 1, 1), (legs[1].Vertices, legs[1].SameSide, legs[1].Pelvis));
		// The foot vertex of each side is below its ankle.
		Assert.Contains(feet, foot => foot.Side == "l" && foot.Index == 1);
		Assert.DoesNotContain(feet, foot => foot.Index == 4);
	}

	[Fact]
	public void ParsesSourceOptionOnlyForReview()
	{
		var arguments = CliIasReview.ParseArguments(CliArgumentParser.Parse(["ias", "review", "a.zip", "--out", "out", "--source", "s/m.gma"]));
		Assert.Equal(Path.GetFullPath("s/m.gma"), arguments.Source);
		Assert.Throws<CliUserException>(() => CliArgumentParser.Parse(["ias", "list", "--source", "x"]));
	}

	[Fact]
	public void PhysicsDomainsAndSourceComparison()
	{
		Assert.Equal("Head", RegressionIasPhysics.DomainOf("u.0121fd0e8370a1dc.Head.f574e286c96f64a4.hd2phys"));
		Assert.Equal("canonical", RegressionIasPhysics.DomainOf("shared_x.canonical.hd2phys"));
		IasPhysicsDomain[] domains = [new("Head", "h", 2, 3, ["a", "b"], ["tail1", "tail2", "Mane_01"], 3, null)];
		var matched = RegressionIasPhysics.Summarize(domains, ["Tail1", "mane.01"], []);
		Assert.Empty(matched.Missing);
		Assert.Equal(RegressionStatus.Pass, RegressionIasPhysics.Metric(matched).Status);
		var missing = RegressionIasPhysics.Summarize(domains, ["tail1", "ear1"], []);
		Assert.Equal(["ear1"], missing.Missing);
		Assert.Equal(RegressionStatus.Fail, RegressionIasPhysics.Metric(missing).Status);
		var empty = RegressionIasPhysics.Summarize([], ["tail1"], []);
		Assert.Equal(RegressionStatus.Fail, RegressionIasPhysics.Metric(empty).Status);
		Assert.Equal(RegressionStatus.Pass, RegressionIasPhysics.Metric(RegressionIasPhysics.Summarize([], null, [])).Status);
	}

	[Fact]
	public async Task ReadbackRejectsMissingOverwriteDirectoryWithoutLayoutFile()
	{
		var missing = Path.Combine(Path.GetTempPath(), "ias-review-missing-" + Guid.NewGuid().ToString("N"));
		await Assert.ThrowsAsync<InvalidDataException>(() => RegressionPatch.ReadAsync(missing, UnitBoneNames.Empty,
			CancellationToken.None, requireLayout: false));
	}

	private static Mat4 Bone(float x, float y, float z) => Mat4.FromSource3x4([1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z]);

	private static RegressionRig Rig()
	{
		float[] Row(float x, float z) => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, 0, z, 1];
		var info = new UnitTransformInfo(0, 0, 0, [], [new(Row(0, 1)), new(Row(0.3f, 1))],
			[new(0, 0), new(1, 0)], [Hd2NameHash.Of("root"), Hd2NameHash.Of("l_hand")]);
		var rig = new Hd2Rig([new(0, "root", 0, Bone(0, 0, 1)), new(1, "l_hand", 0, Bone(0.3f, 0, 1))]);
		return new RegressionRig(rig, info);
	}
}
