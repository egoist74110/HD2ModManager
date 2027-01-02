using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class PmxGarmentRigTests
{
	private const int Pelvis = 0, Head = 2, UpperArm = 7;

	[Theory]
	[InlineData("dyn_hair1_01_m", "Hair")]
	[InlineData("後髪_3", "Hair")]
	[InlineData("dyn_backskirt_02_l", "Cloth")]
	[InlineData("スカート_0_1", "Cloth")]
	[InlineData("dyn_chest1_01_l", "None")]
	[InlineData("tongue_01", "None")]
	[InlineData("elbow", "None")] // Contains "bow".
	[InlineData("bow_l", "Ornament")]
	public void NamesTellClothFromBody(string name, string kind) => Assert.Equal(kind, PmxGarmentRig.Classify(name).ToString());

	[Fact]
	public void BonesWithoutPhysicsGetIt()
	{
		var input = Person();
		var hair = AddChain(input, "dyn_hair", Head, new(0, -4, 70), 4);
		var tongue = AddChain(input, "tongue", Head, new(0, 4, 66), 2);
		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default);
		Assert.Equal(1, report.Chains);
		Assert.Equal(0, report.Columns);
		Assert.All(hair, i => Assert.NotNull(result.Model.Bones[i].PmxMotion));
		Assert.All(tongue, i => Assert.Null(result.Model.Bones[i].PmxMotion));
		var physics = result.Model.PmxPhysics!;
		Assert.Equal(hair.Count, physics.Bodies.Count(b => b.Mode == 1));
		// The body the hair hangs on has to be there to collide with.
		Assert.Contains(physics.Bodies, b => b is { Mode: 0, Mask: not 0 });
		Assert.Same(input.Inputs.Geometry.Triangles, result.Geometry.Triangles);
	}

	[Fact]
	public void AuthoredChainsAreLeftAlone()
	{
		var input = Person();
		var hair = AddChain(input, "dyn_hair", Head, new(0, -4, 70), 4);
		foreach (int i in hair)
			input.Bones[i] = input.Bones[i] with { PmxMotion = PmxRigidJoint.At(default, 0, 0, .1).MotionFor(0, input.Bodies[0], 1) };
		Assert.Same(input.Inputs, PmxGarmentRig.Apply(input.Inputs, out _, default));
	}

	// VRChat style dynamic bones: a root the chain starts at and no rigid bodies of their own.
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void DynamicBonesOfTheAuthorBecomeThePhysics(bool excludeTail)
	{
		var input = Person();
		var tail = AddChain(input, "tail", Pelvis, new(0, -4, 40), 4);
		int[] excluded = excludeTail ? [tail[3]] : [];
		var model = input.Inputs.Model with
		{
			SpringChains = [new(tail[0], excluded, true, .2, .1, .5, .5, 1, null, Math.PI / 3)],
			SpringColliders = [new(Pelvis, new(0, 0, 40), new(0, 0, 44), 4)]
		};
		var result = PmxGarmentRig.Apply(input.Inputs with { Model = model }, out var report, default);
		Assert.Equal((1, 0), (report.Authored, report.Chains));
		int links = excludeTail ? 3 : 4;
		Assert.All(tail.Take(links), i => Assert.InRange(result.Model.Bones[i].PmxMotion!.Gravity, .1, .2));
		Assert.All(tail.Skip(links), i => Assert.Null(result.Model.Bones[i].PmxMotion));
		// The author's collider is there and the chain collides with it.
		Assert.Contains(result.Model.PmxPhysics!.Bodies, c => c is { Mode: 0, Mask: not 0 } && c.Dimensions.X == 4);
	}

	[Theory]
	[InlineData("L", 5, -1, 3)]
	[InlineData("R", 6, 1, 3)]
	[InlineData("R", 6, 1, 22)]
	public void HemGenerationPreservesWideFootAndToeComponents(string side, int calf, int sign, int top)
	{
		var input = Person();
		int foot = input.Bones.Count, toe = foot + 1;
		input.Bones.Add(TestRig.SourceBone(foot, "foot", sign * 3, 0, 3) with
			{ Name = $"ValveBiped.Bip01_{side}_Foot", ParentIndex = calf, IsPmxHumanoid = true });
		input.Bones.Add(TestRig.SourceBone(toe, "toe", sign * 3, -3, 1) with
			{ Name = $"ValveBiped.Bip01_{side}_Toe0", ParentIndex = foot, IsPmxHumanoid = true });
		var hem = AddTube(input, default, 42, 24, z => 6 + (42-z)*.15, Pelvis);
		var sole = AddTube(input, new(sign * 6,0,0), top, 0, _ => 3.5, toe);
		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default);
		Assert.True(report.Columns > 0);
		Assert.All(hem[^1], i => Assert.NotEqual(Pelvis, result.Geometry.Vertices[i].Weight0.BoneIndex));
		Assert.All(sole.SelectMany(row => row), i => Assert.Equal(input.Vertices[i], result.Geometry.Vertices[i]));
	}

	[Fact]
	public void WeldedSkirtGetsColumnsThatCarryTheHem()
	{
		var input = Person();
		var rows = AddTube(input, new(0, 0, 0), top: 42, bottom: 24, radius: z => 6 + (42 - z) * .15, Pelvis);
		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default);
		Assert.Equal(12, report.Columns);
		// A closed skirt has a seam on every side, on every level.
		Assert.Equal(0, result.Model.PmxPhysics!.ClothSeams.Count % 12);
		Assert.NotEmpty(result.Model.PmxPhysics.ClothSeams);
		foreach (int v in rows.SelectMany(r => r))
			Assert.Equal(1, result.Geometry.Vertices[v].Influences().Sum(w => w.Weight), 3);
		Assert.All(rows[0], v => Assert.Equal(Pelvis, result.Geometry.Vertices[v].Weight0.BoneIndex));
		Assert.All(rows[^1], v => Assert.All(result.Geometry.Vertices[v].Influences(),
			w => Assert.NotNull(result.Model.Bones[w.BoneIndex].PmxMotion!.ClothTip)));
	}

	[Fact]
	public void RoomIsMeasuredToTheSkinBehindTheSkirt()
	{
		var input = Person();
		AddTube(input, default, 42, 22, _ => 8, Pelvis);
		// The legs reach out to six inches on either side, two short of the cloth.
		for (int i = 0; i < 4; i++)
			foreach (int side in new[] { -1, 1 }) AddTube(input, new(3 * side, 0, 0), 41 - i, 8 - i, _ => 3, side < 0 ? 3 : 4);
		var result = PmxGarmentRig.MeasureRoom(PmxGarmentRig.Apply(input.Inputs, out var report, default));
		Assert.Equal(12, report.Columns);
		var beside = result.Model.Bones.Where(b => b.PmxMotion?.ClothTip is { } tip && Math.Abs(tip.Y) < 1).ToArray();
		Assert.NotEmpty(beside);
		Assert.All(beside, b => Assert.InRange(b.PmxMotion!.ClothRoom!.Value, 1.6, 2.4));
	}

	[Fact]
	public void TrouserLegsAndCuffsDoNotSwing()
	{
		var input = Person();
		AddTube(input, new(-3, 0, 0), 38, 8, _ => 2.5, 3);
		AddTube(input, new(3, 0, 0), 38, 8, _ => 2.5, 4);
		AddTube(input, new(14, 0, 0), 40, 30, _ => 2, UpperArm);
		Assert.Same(input.Inputs, PmxGarmentRig.Apply(input.Inputs, out _, default));

		// The same cuffs on a dress stay on the arm while its hem moves.
		var dress = Person();
		var skirt = AddTube(dress, default, 42, 24, _ => 7, Pelvis);
		var cuff = AddTube(dress, new(14, 0, 0), 40, 30, _ => 2, UpperArm).SelectMany(r => r).ToArray();
		dress.Triangles.Add(new(skirt[0][0], skirt[0][1], cuff[0], 0));
		var result = PmxGarmentRig.Apply(dress.Inputs, out var report, default);
		Assert.True(report.Columns > 0);
		Assert.All(cuff, v => Assert.Equal(dress.Vertices[v], result.Geometry.Vertices[v]));
	}

	// The rules leave a cuff alone. A person who points at it knows better.
	[Theory]
	[InlineData(IasPhysicsFirmness.Softer, .5, false)]
	[InlineData(IasPhysicsFirmness.Stiffer, 2, true)]
	public void PickedClothGetsTheChosenPhysics(IasPhysicsFirmness firmness, double scale, bool flipped)
	{
		var input = Person();
		var strip = AddTube(input, new(0, 6, 0), 50, 24, _ => .5, 1).SelectMany(r => r).ToArray();
		Unwrap(input);
		Assert.Same(input.Inputs, PmxGarmentRig.Apply(input.Inputs, out _, default));

		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default, [Pick(input, strip, IasPhysicsKind.Ribbon, firmness, flipped)]);
		Assert.Equal(1, report.Regions);
		Assert.Empty(report.Missed);
		var moving = result.Model.Bones.Where(b => b.PmxMotion is not null).ToArray();
		Assert.InRange(moving.Length, 2, 12);
		Assert.All(moving, b => Assert.Equal(scale, b.PmxMotion!.Firmness));
		var lowest = strip.MinBy(v => input.Vertices[v].Position.Z);
		Assert.Contains(result.Geometry.Vertices[lowest].Influences(), w => result.Model.Bones[w.BoneIndex].PmxMotion is not null);
		Assert.All(strip, v => Assert.Equal(1, result.Geometry.Vertices[v].Influences().Sum(w => w.Weight), 3));
		foreach (int v in Enumerable.Range(0, input.Vertices.Count).Except(strip))
			Assert.Equal(input.Vertices[v], result.Geometry.Vertices[v]);
	}

	[Fact]
	public void RemovedPhysicsStaysOffEvenWhereTheRulesWouldAddIt()
	{
		var input = Person();
		var skirt = AddTube(input, default, 42, 24, z => 6 + (42 - z) * .15, Pelvis).SelectMany(r => r).ToArray();
		Unwrap(input);
		PmxGarmentRig.Apply(input.Inputs, out var automatic, default);
		Assert.True(automatic.Columns > 0);
		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default, [Pick(input, skirt, IasPhysicsKind.Remove)]);
		Assert.Equal(0, report.Columns);
		Assert.Empty(report.Missed);
		Assert.All(skirt, v => Assert.All(result.Geometry.Vertices[v].Influences(), w => Assert.Null(result.Model.Bones[w.BoneIndex].PmxMotion)));
	}

	[Fact]
	public void LostSelectionIsReportedAndChangesNothingElse()
	{
		var input = Person();
		var strip = AddTube(input, new(0, 6, 0), 50, 24, _ => .5, 1).SelectMany(r => r).ToArray();
		Unwrap(input);
		var region = Pick(input, strip, IasPhysicsKind.Ribbon);
		// Same picture coordinates, on another part of the body.
		var elsewhere = region with { Pieces = region.Pieces.Select(p => p.Select((x, i) => i % IasPhysicsRegion.Stride == 8 ? x + 3 : x).ToArray()).ToArray() };
		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default, [elsewhere]);
		Assert.Single(report.Missed);
		Assert.All(result.Model.Bones, b => Assert.Null(b.PmxMotion));
	}

	[Fact]
	public void RepeatedPreviewFacesCountAsMatchesWithoutDuplicatingChains()
	{
		var input = Person();
		var strip = AddTube(input, new(0, 6, 0), 50, 24, _ => .5, 1).SelectMany(r => r).ToArray();
		Unwrap(input);
		var region = Pick(input, strip, IasPhysicsKind.Ribbon);
		var once = PmxGarmentRig.Apply(input.Inputs, out _, default, [region]);
		var copies = region with { Pieces = [.. region.Pieces, .. region.Pieces, .. region.Pieces] };
		var repeated = PmxGarmentRig.Apply(input.Inputs, out var report, default, [copies]);
		Assert.Empty(report.Missed);
		Assert.Equal(1, report.Regions);
		Assert.Equal(once.Model.Bones.Count, repeated.Model.Bones.Count);
	}

	[Fact]
	public void PickingTheSameClothAgainReplacesIt()
	{
		var input = Person();
		var strip = AddTube(input, new(0, 6, 0), 50, 24, _ => .5, 1).SelectMany(r => r).ToArray();
		var other = AddTube(input, new(0, -6, 0), 50, 24, _ => .5, 1).SelectMany(r => r).ToArray();
		Unwrap(input);
		var first = Pick(input, strip, IasPhysicsKind.Ribbon);
		Assert.True(Pick(input, strip, IasPhysicsKind.Skirt).Covers(first));
		Assert.True(Pick(input, [.. strip, .. other], IasPhysicsKind.Remove).Covers(first));
		Assert.False(Pick(input, other, IasPhysicsKind.Ribbon).Covers(first));
	}

	// Two arms held out to the side, inside a sleeve that hangs below them or fits closely.
	[Theory]
	[InlineData(8, true)]
	[InlineData(0, false)]
	public void OnlyAWideSleeveSwingsAndTheBlouseItBelongsToStays(double hang, bool swings)
	{
		var input = Person();
		var blouse = AddTube(input, default, 58, 44, _ => 5, 1);
		var sleeves = new List<int>();
		foreach (int side in new[] { -1, 1 })
		{
			string name = side < 0 ? "R_" : "L_";
			int Bone(string role, int parent, double x)
			{
				input.Bones.Add(TestRig.SourceBone(input.Bones.Count, role, x, 0, 56) with
					{ Name = "ValveBiped.Bip01_" + name + role, OriginalName = name + role, ParentIndex = parent, IsPmxHumanoid = true });
				return input.Bones.Count - 1;
			}
			int upper = side > 0 ? UpperArm : Bone("UpperArm", 1, 8 * side), lower = Bone("Forearm", upper, 18 * side);
			Bone("Hand", lower, 28 * side);
			var tube = AddTube(input, default, 26, 10, _ => 2, lower).SelectMany(r => r).ToArray();
			foreach (int v in tube)
			{
				var p = input.Vertices[v].Position;
				double low = p.Y < 0 ? p.Y * (1 + hang / 2 * Math.Clamp((p.Z - 14) / 12, 0, 1)) : p.Y;
				input.Vertices[v] = input.Vertices[v] with { Position = new(p.Z * side, p.X, 56 + low) };
			}
			input.Triangles.Add(new(blouse[0][0], blouse[0][1], tube[^1], 0));
			sleeves.AddRange(tube);
		}
		Unwrap(input);
		var body = blouse.SelectMany(r => r).ToArray();
		var result = PmxGarmentRig.Apply(input.Inputs, out var report, default, [Pick(input, [.. body, .. sleeves], IasPhysicsKind.Sleeve)]);
		Assert.Equal(swings ? 0 : 1, report.Missed.Count);
		bool Moves(int v) => result.Geometry.Vertices[v].Influences().Any(w => w.Weight > 0 && result.Model.Bones[w.BoneIndex].PmxMotion is not null);
		Assert.DoesNotContain(body, Moves);
		foreach (int side in new[] { -1, 1 })
			Assert.Equal(swings, sleeves.Where(v => input.Vertices[v].Position.X * side > 0).Any(Moves));
	}

	// Ten columns of cloth links around the hips, as a rigged skirt has them.
	private static List<int> AddSkirt(Model input, string name, double radius, double from, double to)
	{
		var roots = new List<int>();
		var rows = AddTube(input, default, 40, 24, _ => radius, Pelvis);
		foreach (int c in Enumerable.Range(0, 10).Where(c => c >= from * 10 && c < to * 10))
		{
			double turn = 2 * Math.PI * (c + .5) / 10;
			for (int i = 0; i < 4; i++)
			{
				var at = new Vec3(radius * Math.Sin(turn), radius * Math.Cos(turn), 40 - 4 * i);
				int bone = input.Bones.Count;
				input.Bones.Add(TestRig.SourceBone(bone, name, at.X, at.Y, at.Z) with
				{
					Name = $"{name}_{c}_{i}", ParentIndex = i == 0 ? Pelvis : bone - 1,
					PmxMotion = PmxRigidJoint.At(default, 0, 0, .1).MotionFor(0, input.Bodies[0], 1) with { ClothTip = at - new Vec3(0, 0, 4) },
				});
				if (i == 0) roots.Add(bone);
			}
		}
		foreach (int v in rows.Skip(1).SelectMany(r => r))
		{
			var p = input.Vertices[v].Position;
			int c = (int)((Math.Atan2(p.X, p.Y) / (2 * Math.PI) + 1) % 1 * 10);
			if (c < from * 10 || c >= to * 10) continue;
			input.Vertices[v] = input.Vertices[v] with { Weight0 = new(roots[c - (int)(from * 10)] + Math.Min(3, (int)((40 - p.Z) / 4)), 1) };
		}
		return roots;
	}

	[Fact]
	public void LiningUnderACoatMovesWithTheCoatAndTheOpenFrontKeepsItsOwnSwing()
	{
		var input = Person();
		var lining = AddSkirt(input, "lining", 7, 0, 1);
		var coat = AddSkirt(input, "coat", 8, .3, 1);
		var result = PmxClothLayers.Apply(input.Inputs, out int layered, default);
		Assert.Equal(7, layered);
		Assert.All(coat, b => Assert.NotNull(result.Model.Bones[b].PmxMotion));
		Assert.All(lining.Take(3), b => Assert.NotNull(result.Model.Bones[b].PmxMotion));
		Assert.All(lining.Skip(3), b => Assert.Null(result.Model.Bones[b].PmxMotion));
		for (int v = 0; v < input.Vertices.Count; v++)
		{
			var before = input.Vertices[v].Weight0.BoneIndex;
			var after = result.Geometry.Vertices[v];
			Assert.Equal(1, after.Influences().Sum(w => w.Weight), 3);
			if (before < lining[3] || before >= lining[^1] + 4) Assert.Equal(input.Vertices[v], after);
			else Assert.All(after.Influences(), w => Assert.True(w.BoneIndex >= coat[0] || w.BoneIndex == Pelvis));
		}
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void NarrowTrimOutsideACoatIsCarriedByItAndHangsWholeOverTheSlit(bool slit)
	{
		var input = Person();
		var coat = AddSkirt(input, "coat", 7, 0, 1);
		if (slit) // The coat is open below the trim over its lower half.
			input.Triangles.RemoveAll(t => new[] { t.A, t.B, t.C }.Any(v => v >= input.Vertices.Count - 24 * 41 && input.Vertices[v].Position is { X: > -1, Y: > 0 } p && p.X < 5 && p.Z < 30));
		int first = input.Vertices.Count;
		var trim = AddSkirt(input, "trim", 7.4, 0, .1);
		// Only the skin of the trim itself is there.
		input.Triangles.RemoveAll(t => new[] { t.A, t.B, t.C }.Any(v => v >= first && input.Vertices[v].Weight0.BoneIndex < trim[0]));
		var result = PmxClothLayers.Apply(input.Inputs, out int layered, default);
		Assert.Equal(1, layered);
		Assert.Null(result.Model.Bones[trim[0]].PmxMotion);
		Assert.All(coat, b => Assert.NotNull(result.Model.Bones[b].PmxMotion));
		for (int v = 0; v < input.Vertices.Count; v++)
		{
			var after = result.Geometry.Vertices[v];
			if (input.Vertices[v].Weight0.BoneIndex < trim[0]) { Assert.Equal(input.Vertices[v], after); continue; }
			Assert.Equal(1, after.Influences().Sum(w => w.Weight), 3);
			Assert.All(after.Influences(), w => Assert.InRange(w.BoneIndex, coat[0], trim[0] - 1));
		}
		if (!slit) return;
		// Over the slit both edges at one height move alike.
		foreach (var row in Enumerable.Range(first, input.Vertices.Count - first).Where(v => input.Vertices[v].Weight0.BoneIndex >= trim[0] && input.Vertices[v].Position.Z < 27)
			.GroupBy(v => Math.Round(input.Vertices[v].Position.Z, 3)))
			Assert.Single(row.Select(v => string.Join(",", result.Geometry.Vertices[v].Influences().OrderBy(w => w.BoneIndex).Select(w => $"{w.BoneIndex}:{w.Weight:0.000}"))).Distinct());
	}

	[Fact]
	public void OneSkirtStaysAsItIs()
	{
		var input = Person();
		AddSkirt(input, "skirt", 7, 0, 1);
		Assert.Same(input.Inputs, PmxClothLayers.Apply(input.Inputs, out int layered, default));
		Assert.Equal(0, layered);
	}

	private static void Unwrap(Model model)
	{
		// Every vertex gets its own place on the picture, like an unwrapped model.
		for (int i = 0; i < model.Vertices.Count; i++)
			model.Vertices[i] = model.Vertices[i] with { U = (i % 48 + .5f) / 50, V = (i / 48 + .5f) / 60 };
	}

	private static IasPhysicsRegion Pick(Model model, int[] vertices, IasPhysicsKind kind,
		IasPhysicsFirmness firmness = IasPhysicsFirmness.Standard, bool flipped = false)
	{
		Vec3 Bone(int i) => model.Bones[i].WorldOrigin;
		var frame = IasBodyFrame.Create(Bone(3), Bone(4), Bone(Head))!.Value;
		var chosen = vertices.ToHashSet();
		var values = new List<float>();
		foreach (var t in model.Triangles.Where(t => chosen.Contains(t.A) && chosen.Contains(t.B) && chosen.Contains(t.C)))
		{
			var corners = new[] { t.A, t.B, t.C }.Select(v => model.Vertices[v]).ToArray();
			foreach (var c in corners) values.AddRange([c.U, flipped ? 1 - c.V : c.V]);
			var middle = frame.Map((corners[0].Position + corners[1].Position + corners[2].Position) * (1 / 3d));
			values.AddRange([(float)middle.X, (float)middle.Y, (float)middle.Z]);
		}
		return new(kind, firmness, [[.. values]]);
	}

	private sealed record Model(List<SourceBone> Bones, List<PmxRigidBody> Bodies, List<SourceVertex> Vertices, List<SourceTriangle> Triangles)
	{
		private RetargetInputs? inputs;
		public RetargetInputs Inputs => inputs ??= new("", "", "", TestRig.SourceModel(Bones) with { PmxPhysics = new(Bodies, []) },
			new(Vertices, Triangles, []), Hd2Rig.Empty);
	}

	private static Model Person()
	{
		var bones = new List<SourceBone>();
		void Role(string role, int parent, double x, double z) => bones.Add(TestRig.SourceBone(bones.Count, role, x, 0, z) with
			{ Name = "ValveBiped.Bip01_" + role, OriginalName = role, ParentIndex = parent, IsPmxHumanoid = true });
		Role("Pelvis", -1, 0, 40);
		Role("Spine4", 0, 0, 54);
		Role("Head1", 1, 0, 66);
		Role("L_Thigh", 0, -3, 38);
		Role("R_Thigh", 0, 3, 38);
		Role("L_Calf", 3, -3, 20);
		Role("R_Calf", 4, 3, 20);
		Role("L_UpperArm", 1, 8, 56);
		var model = new Model(bones, [new(0, 0, 0, 0, 0, new(1, 1, 1), new(0, 0, 40), default, 0)], [], []);
		// Skin around the head, so that a collider can be measured there.
		AddTube(model, new(0, 0, 0), 72, 64, _ => 3, Head);
		return model;
	}

	private static List<int> AddChain(Model model, string name, int parent, Vec3 at, int count)
	{
		var chain = new List<int>();
		for (int i = 0; i < count; i++)
		{
			int bone = model.Bones.Count;
			var p = at - new Vec3(0, 0, 3 * i);
			model.Bones.Add(TestRig.SourceBone(bone, name, p.X, p.Y, p.Z) with
				{ Name = $"{name}_{i}", OriginalName = $"{name}_{i}", ParentIndex = i == 0 ? parent : bone - 1 });
			model.Vertices.Add(new SourceVertex { Position = p, Weight0 = new(bone, 1) });
			chain.Add(bone);
		}
		return chain;
	}

	private static List<int[]> AddTube(Model model, Vec3 at, double top, double bottom, Func<double, double> radius, int bone)
	{
		const int Around = 48, Rows = 10;
		int start = model.Vertices.Count;
		for (int r = 0; r < Rows; r++)
			for (int a = 0; a < Around; a++)
			{
				double z = top + (bottom - top) * r / (Rows - 1), turn = 2 * Math.PI * a / Around;
				model.Vertices.Add(new SourceVertex
				{
					Position = new(at.X + radius(z) * Math.Sin(turn), at.Y + radius(z) * Math.Cos(turn), z), Weight0 = new(bone, 1),
				});
				if (r == 0) continue;
				int here = start + r * Around + a, next = start + r * Around + (a + 1) % Around;
				model.Triangles.Add(new(here, next, here - Around, 0));
				model.Triangles.Add(new(next, next - Around, here - Around, 0));
			}
		return Enumerable.Range(0, Rows).Select(r => Enumerable.Range(start + r * Around, Around).ToArray()).ToList();
	}
}
