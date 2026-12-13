namespace HD2SourceModel.Tests;

public sealed class SourceRigRecognitionTests
{
	private const string Prefix = "ValveBiped.Bip01_";
	private static readonly string[] Parts = ["Pelvis", "Spine", "Head1",
		"L_Clavicle", "L_UpperArm", "L_Forearm", "L_Hand", "L_Thigh", "L_Calf", "L_Foot",
		"R_Clavicle", "R_UpperArm", "R_Forearm", "R_Hand", "R_Thigh", "R_Calf", "R_Foot"];
	private static readonly string[] Japanese = ["下半身", "上半身", "頭",
		"左肩", "左腕", "左ひじ", "左手首", "左足", "左ひざ", "左足首",
		"右肩", "右腕", "右ひじ", "右手首", "右足", "右ひざ", "右足首"];
	private static readonly string[] English = ["lower_body", "spine", "head",
		"L_shoulder", "arm_L", "elbow_L", "wrist_L", "leg_L", "knee_L", "ankle_L",
		"R_shoulder", "R_arm", "elbow_R", "R_wrist", "R_leg", "knee_R", "ankle_R"];
	private static readonly int[] Parents = [-1, 0, 1, 1, 3, 4, 5, 0, 7, 8, 1, 10, 11, 12, 0, 14, 15];
	private static readonly Vec3[] Positions = [new(0, 0, 6), new(0, 0, 7), new(0, 0, 10),
		.. new[] { 1, -1 }.SelectMany(side => new Vec3[] { new(side, 0, 9), new(2 * side, 0, 9),
			new(4 * side, 0, 9), new(6 * side, 0, 9), new(side, 0, 6), new(side, 0, 3), new(side, 0, 0) })];

	[Fact]
	public void RecognizesStandardValveBiped()
	{
		var (model, geometry) = ValveRig();
		AssertHigh(SourceRigRecognition.Analyze(model, geometry));
	}

	[Theory]
	[InlineData("L_Foot", "R_Foot")]
	[InlineData("FootL", "FootR")]
	[InlineData("footl", "FOOTR")]
	[InlineData("opaque_11", "opaque_22")]
	public void RecognizesWeightedFootAliasesParallelToUnweightedValveFeet(string leftName, string rightName)
	{
		var (model, geometry) = ValveRig();
		int[] valveFeet = [9, 16];
		string[] aliases = [leftName, rightName];
		var deformFeet = valveFeet.Select((index, i) => model.Bones[index] with
		{
			Index = model.Bones.Count + i,
			Name = aliases[i]
		}).ToArray();
		var vertices = geometry.Vertices.ToArray();
		foreach (var (index, i) in valveFeet.Select((index, i) => (index, i)))
			vertices[index] = vertices[index] with { Weight0 = new(deformFeet[i].Index, 1) };
		model = model with { Bones = [.. model.Bones, .. deformFeet] };

		var report = SourceRigRecognition.Analyze(model, geometry with { Vertices = vertices });

		AssertHigh(report);
		var mapped = SourceRigRecognition.ApplySelection(model, report);
		foreach (var (foot, i) in deformFeet.Select((foot, i) => (foot, i)))
		{
			var part = report.Parts.Single(p => p.Part == Parts[valveFeet[i]]);
			Assert.Equal(foot.Index, part.SelectedBone!.Index);
			Assert.Equal(foot.Name, part.SelectedBone.SourceName);
			Assert.Equal(foot.Index, Assert.Single(mapped.Bones, b => b.Name == part.ValveName).Index);
		}
	}

	[Fact]
	public void OnlyUniqueParallelAnklesWithSoleSkinCanReplaceEmptyFeet()
	{
		var (model, geometry) = ValveRig();
		var bind = Mat4.FromBoneDirection(new(1, 0, .3), new(0, 0, 1));
		var ankle = new SourceBone(17, "unknown", 8, bind.Inverse(), bind, null);
		var other = ankle with { Index = 18, Name = "accessory" };
		model = model with { Bones = [.. model.Bones, ankle, other] };
		var vertices = geometry.Vertices.ToArray();
		var sole = vertices[9] with { Weight0 = new(17, 1) };
		vertices[9] = sole;
		var extra = sole with { Weight0 = new(18, 1) };
		var report = SourceRigRecognition.Analyze(model, geometry with
		{
			Vertices = [.. vertices, extra with { Position = new(1, 0, 2) }]
		});
		AssertHigh(report);
		Assert.Equal(17, report.Parts.Single(p => p.Part == "L_Foot").SelectedBone!.Index);
		Assert.False(SourceRigRecognition.Analyze(model, geometry with { Vertices = [.. vertices, extra] }).HighConfidence);
		var toeRig = model with { Bones = [.. model.Bones.Take(18), other with { ParentIndex = 9 }] };
		var toeReport = SourceRigRecognition.Analyze(toeRig, geometry with { Vertices = [.. vertices, extra] });
		AssertHigh(toeReport);
		Assert.Equal(9, toeReport.Parts.Single(p => p.Part == "L_Foot").SelectedBone!.Index);
		vertices[9] = sole with { Position = new(-1, 0, 0) };
		Assert.False(SourceRigRecognition.Analyze(model, geometry with { Vertices = vertices }).HighConfidence);
	}

	[Fact]
	public void FootSupportUsesTheSelectedSkinAndIgnoresALowHeadAttachment()
	{
		var (model, geometry) = ValveRig();
		var foot = geometry.Vertices[9];
		var skin = new SourceVertex[] {
			foot with { Position = new(1, 0, -.25) },
			geometry.Vertices[2] with { Position = new(1, 0, -20) },
			foot with { Position = new(1, 0, -15) }
		};
		var support = SourceFootSupport.Measure(model.Bones, geometry with { Vertices = skin }, 7, 8, 9);
		Assert.NotNull(support);
		Assert.Equal(1, support.VertexCount);
		Assert.Equal(-.25, support.SoleZ);
	}

	[Fact]
	public void FootNamesAndPositiveWeightsAreInsufficientWhenTheSkinIsAboveTheKnee()
	{
		var (model, geometry) = ValveRig();
		var skin = geometry.Vertices.ToArray();
		skin[9] = skin[9] with { Position = new(1, 0, 5) };
		var report = SourceRigRecognition.Analyze(model, geometry with { Vertices = skin });
		Assert.Contains("足部蒙皮", report.Parts.Single(p => p.Part == "L_Foot").Problem);
		Assert.True(report.Parts.Single(p => p.Part == "R_Foot").HighConfidence);
	}

	[Theory]
	[InlineData("上半身")]
	[InlineData("上半身１")]
	[InlineData("上半身2")]
	[InlineData("上半身３")]
	public void RecognizesJapanesePmxNames(string spine)
	{
		string[] names = [.. Japanese];
		names[1] = spine;
		var report = PmxRig(names, Parents, Positions).RecognizeRig();
		AssertHigh(report);
		Assert.Equal(spine, report.Parts.Single(p => p.Part == "Spine").SelectedBone!.SourceName);
	}

	[Fact]
	public void RecognizesEnglishMmdPrefixesAndSuffixes()
	{
		var report = PmxRig(English, Parents, Positions).RecognizeRig();
		AssertHigh(report);
		Assert.Equal("arm_L", report.Parts.Single(p => p.Part == "L_UpperArm").SelectedBone!.SourceName);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ResolvesOnlyUniqueWeightedMirroredLimbJoints(bool ambiguous)
	{
		var names = Japanese.ToList();
		names[5] = "piece_05";
		names[15] = "piece_15";
		var parents = Parents.ToList();
		var positions = Positions.ToList();
		if (ambiguous)
		{
			names.Add("second_elbow");
			parents.Add(Parents[5]);
			positions.Add(Positions[5]);
		}
		var report = PmxRig(names.ToArray(), parents.ToArray(), positions.ToArray()).RecognizeRig();
		Assert.Equal(15, report.Parts.Single(part => part.Part == "R_Calf").SelectedBone!.Index);
		var elbow = report.Parts.Single(part => part.Part == "L_Forearm");
		if (ambiguous)
		{
			Assert.Null(elbow.SelectedBone);
			Assert.Contains("缺少候选骨", elbow.Problem);
		}
		else
		{
			AssertHigh(report);
			Assert.Equal(5, elbow.SelectedBone!.Index);
		}
	}

	[Fact]
	public void SelectsParallelDeformChainsWithoutDependingOnRotationGrants()
	{
		int[] replaced = [4, 5, 6, 7, 8, 9];
		int first = Japanese.Length;
		var names = Japanese.Concat(replaced.Select(i => Japanese[i] + "Ｄ")).ToArray();
		var parents = Parents.Concat(new[] { 3, first, first + 1, 0, first + 3, first + 4 }).ToArray();
		var positions = Positions.Concat(replaced.Select(i => Positions[i])).ToArray();
		byte[] weights = [.. Enumerable.Range(0, names.Length).Except(replaced).Select(i => (byte)i)];
		var character = PmxRig(names, parents, positions, weights);
		var report = character.RecognizeRig();
		AssertHigh(report);
		foreach (var (part, i) in replaced.Select((part, i) => (part, i)))
		{
			var selected = report.Parts.Single(p => p.Part == Parts[part]);
			Assert.Equal(first + i, selected.SelectedBone!.Index);
			Assert.Equal(names[first + i], selected.SelectedBone.SourceName);
			Assert.Contains(character.Geometry.Vertices, vertex => vertex.Weight0.BoneIndex == first + i);
		}
	}

	[Fact]
	public void RejectsSwappedSidesAndCrossedParentChains()
	{
		var (model, geometry) = ValveRig();
		var swapped = model.Bones.Select((bone, i) => i < 3 ? bone : bone with { Name = Prefix + Parts[(i - 3 + 7) % 14 + 3] }).ToArray();
		var crossed = model.Bones.Select((bone, i) => i == 5 ? bone with { ParentIndex = 11 } : bone).ToArray();
		var swappedReport = SourceRigRecognition.Analyze(model with { Bones = swapped }, geometry);
		var crossedReport = SourceRigRecognition.Analyze(model with { Bones = crossed }, geometry);
		Assert.False(swappedReport.HighConfidence);
		Assert.Contains("错误一侧", swappedReport.Parts.Single(p => p.Part == "L_UpperArm").Problem);
		Assert.Contains("对侧必需骨", crossedReport.Parts.Single(p => p.Part == "L_Forearm").Problem);
	}

	[Fact]
	public void RefusesMissingJointWithItsLabelAndReason()
	{
		var (model, geometry) = ValveRig();
		var bones = model.Bones.Select(bone => bone.Name == Prefix + "R_Hand" ? bone with { Name = "helper" } : bone).ToArray();
		var report = SourceRigRecognition.Analyze(model with { Bones = bones }, geometry);
		var error = Assert.Throws<InvalidDataException>(() => report.ThrowIfLowConfidence("synthetic.mdl"));
		Assert.Contains("右手：缺少候选骨 ValveBiped.Bip01_R_Hand", error.Message);
	}

	[Fact]
	public void RefusesTwoEquallyPlausibleWeightedFootBones()
	{
		var (model, geometry) = ValveRig();
		var foot = model.Bones.Single(b => b.Name == Prefix + "R_Foot");
		var second = foot with { Index = model.Bones.Count };
		var vertex = geometry.Vertices.First(v => v.Weight0.BoneIndex == foot.Index);
		var result = SourceRigRecognition.Analyze(model with { Bones = [.. model.Bones, second] },
			geometry with { Vertices = [.. geometry.Vertices, vertex with { Weight0 = new(second.Index, 1) }] });
		Assert.False(result.HighConfidence);
		Assert.Equal(new[] { foot.Index, second.Index }, result.Parts.Single(p => p.Part == "R_Foot").CompetingBones);
	}

	[Fact]
	public void RejectsAnAcuteElbowAndUnequalLimbSegments()
	{
		Vec3[] positions = [.. Positions];
		positions[6] = new(3, 0, 9);
		var (model, geometry) = ValveRig(positions);
		var report = SourceRigRecognition.Analyze(model, geometry);
		var forearm = report.Parts.Single(p => p.Part == "L_Forearm");
		Assert.Contains("小于 90°", forearm.Problem);
		Assert.Contains("超过 15%", forearm.Problem);
	}

	private static void AssertHigh(SourceRigReport report)
	{
		Assert.Equal(17, report.Parts.Count);
		Assert.True(report.HighConfidence, report.Problem);
		Assert.All(report.Parts, part => Assert.True(part.WeightedVertices > 0));
	}

	private static (SourceModelDocument Model, SourceGeometry Geometry) ValveRig(Vec3[]? positions = null)
	{
		var bones = Parts.Select((part, i) =>
		{
			var bind = Mat4.FromBoneDirection((positions ?? Positions)[i], new(0, 0, 1));
			return new SourceBone(i, Prefix + part, Parents[i], bind.Inverse(), bind, null);
		}).ToArray();
		return (new(49, "synthetic", 0, bones, [], [], []),
			new(bones.Select(b => new SourceVertex(b.WorldOrigin, Vec3.Zero, 0, 0, new(b.Index, 1), default, default)).ToArray(), [], []));
	}

	private static SourceCharacter PmxRig(string[] names, int[] parents, Vec3[] positions, byte[]? weights = null)
	{
		using var bytes = new MemoryStream();
		using var writer = new BinaryWriter(bytes);
		PmxAssetArchiveTests.WriteModel(writer, bonesOverride: names, parents: parents, positions: positions,
			vertexBones: weights ?? Enumerable.Range(0, names.Length).Select(i => (byte)i).ToArray());
		bytes.Position = 0;
		using var reader = new BinaryReader(bytes);
		var pmx = new PmxReader(reader).Read();
		return new(new(0, pmx.Name, 0, pmx.Bones, [], [], []), pmx.Geometry, pmx.Geometry.Vertices.Count, false);
	}
}
