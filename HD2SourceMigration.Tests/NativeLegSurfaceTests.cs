using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class NativeLegSurfaceTests
{
	[Fact]
	public async Task PackWithoutUnitsCanSkipLegFitWithoutARetargetedSkeleton()
	{
		var result = await new VpkPatchAssembler().AssembleAsync(
			plans: [], retarget: null, geometry: null, avatarTransformInfo: null,
			headerTemplateTocData: null, outputDirectory: Path.GetTempPath(),
			patchFileName: null, modelKey: "materials");

		Assert.Empty(result.Units);
		Assert.Empty(result.Diagnostics);
	}

	[Fact]
	public void UsesTheShoeCuffAndWaistJoinAsBoundaries()
	{
		Vec3 top = new(0,0,1), knee = new(0,.1,.5), lower = new(0,0,.1);
		var faces = new List<(Vec3,Vec3,Vec3)>
		{
			(top,knee,lower),
			(new(.1,0,.1),new(.1,0,.3),new(.1,.1,.35)),
			(new(.1,0,.84),new(.1,0,.9),new(.1,.1,1))
		};
		var body = NativeLegBody.Find(faces,.44,.62,.1,1);
		Assert.NotNull(body);
		Assert.Equal(.35,body.Low);
		Assert.Equal(.84,body.High);
		Assert.Equal(1,body.FitStrength(knee,.44,.62));
		Assert.Equal(0,body.FitStrength(lower,.44,.62));
		faces.Add((new(.2,0,.3),new(.2,.1,.5),new(.2,0,.8)));
		Assert.Null(NativeLegBody.Find(faces,.44,.62,.1,1));
	}

	[Fact]
	public void KneeSurfaceUsesTheSameTriangleForGeometryAndSkin()
	{
		var surface = NativeLegSurface.Both.Value[0];
		var z = surface.Knee.Z;
		var ring = surface.Sections.At(z)!.Value;
		var center = new Vec3((ring.Left+ring.Right)*.5,(ring.Back+ring.Front)*.5,z);
		var front = surface.SurfaceAt(center,new(0,1,0))!.Value;
		var back = surface.SurfaceAt(center,new(0,-1,0))!.Value;
		Assert.True(front.Point.Y > center.Y && back.Point.Y < center.Y);
		Assert.Equal(z,front.Point.Z);
		Assert.Equal(surface.Sample(front.Point),front.Skin);
		Assert.Equal(surface.Sample(back.Point),back.Skin);
		Assert.InRange(z,surface.BlendLow,surface.BlendHigh);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void OnlyThighWeightedOrnamentsCanFollowAboveTheKnee(bool onThigh)
	{
		Vec3[] points = [new(0,0,0), new(.05,0,.5), new(0,0,1),
			new(.04,0,.70), new(.04,.02,.72), new(.05,0,.74)];
		var groupBone = Hd2NameHash.Of(onThigh ? "l_thigh" : "hips");
		var vertices = points.Select(p => new RetargetedVertex(p, default, 0, 0, [new(groupBone, 1)])).ToArray();
		(int A,int B,int C)[] faces = [(0,1,2), (3,4,5)];
		var triangles = faces.Select(f => (points[f.A], points[f.B], points[f.C])).ToArray();
		var body = NativeLegBody.Find(triangles, .44, .62, .1, .9, [new(vertices,[new(0,faces)])]);
		Assert.NotNull(body);
		Assert.Equal(onThigh ? .9 : .70, body.High);
		Assert.Equal(onThigh ? 1 : 0, body.ThighAttachments.Count);
	}

	[Theory]
	[InlineData(.59, true)]
	[InlineData(.49, false)]
	public void WeightedGarterMayEnterTheTransitionButMustClearTheKnee(double bottom, bool fitted)
	{
		Vec3[] points = [new(0,0,0), new(.05,0,.5), new(0,0,1),
			new(.04,0,bottom), new(.04,.02,.72), new(.05,0,.74)];
		var thigh = Hd2NameHash.Of("l_thigh");
		var vertices = points.Select(p => new RetargetedVertex(p, default, 0, 0, [new(thigh, 1)])).ToArray();
		(int A,int B,int C)[] faces = [(0,1,2), (3,4,5)];
		var body = NativeLegBody.Find(faces.Select(f => (points[f.A],points[f.B],points[f.C])).ToArray(),
			.44, .62, .1, .9, [new(vertices,[new(0,faces)])], knee: .5);
		Assert.Equal(fitted, body?.ThighAttachments.Count == 1);
	}

	[Theory]
	[InlineData(.57, true)]
	[InlineData(.48, false)]
	public void WaistIslandMayOverlapTheBlendOnlyAboveTheKnee(double bottom, bool expected)
	{
		Vec3 ankle = new(0,0,0), knee = new(.05,0,.5), hip = new(0,0,1);
		Vec3 hem = new(.20,0,bottom), middle = new(.21,.02,.82), waist = new(.20,0,.98);
		var body = NativeLegBody.Find([(ankle,knee,hip),(hem,middle,waist)], .44,.62,.1,.94,knee: knee.Z);
		Assert.Equal(expected, body is not null);
		if (body is null) return;
		Assert.True(body.WaistAttachments.SetEquals([hem,middle,waist]));
		Assert.Equal(1, body.FitStrength(knee,.44,.62));
	}

	[Fact]
	public void FallbackAboveTheReferenceKneeKeepsTheHipBlend()
	{
		uint thigh = Hd2NameHash.Of("l_thigh"), calf = Hd2NameHash.Of("l_knee"), hip = Hd2NameHash.Of("hips");
		var source = new RetargetedVertex(new(0,0,.68),default,0,0,[new(thigh,.50f),new(calf,.375f),new(hip,.125f)]);
		var corrected = NativeLegFit.LimitCalf(source,[new(thigh,1f)],thigh,calf,1);
		Assert.Equal([new(thigh,.875f),new(hip,.125f)],corrected.Influences);
		Assert.Same(source,NativeLegFit.LimitCalf(source,source.Influences,thigh,calf,1));
	}

	[Fact]
	public void ALayeredOpenRibbonDoesNotCompeteWithTheClosedLeg()
	{
		Vec3[] ring = [new(-1,-1,0),new(1,-1,0),new(1,1,0),new(-1,1,0)];
		var up = new Vec3(0,0,1);
		var points = ring.Concat(ring.Select(p => p + up))
			.Concat([new Vec3(2,0,.31),new(2,.2,.31),new(2,.2,.71),new(2,0,.71)]).ToArray();
		var skin = new List<(int,int,int)>();
		for (int i = 0; i < 4; i++)
		{
			int next = (i + 1) % 4;
			skin.Add((i,next,next+4));
			skin.Add((i,next+4,i+4));
		}
		(int,int,int)[] strip = [(8,9,10),(8,10,11)];
		// The cut of this two-face strip crosses just two triangles. It has three nodes and two ends.
		RetargetedMesh Mesh(bool paired) => new(
			points.Select(p => new RetargetedVertex(p,default,0,0,[])).ToArray(),
			[new(0,skin),new(1,strip),new(paired ? 2 : 1, strip)]);
		var triangles = skin.Concat(strip).Concat(strip)
			.Select(t => (points[t.Item1],points[t.Item2],points[t.Item3])).ToArray();
		var body = NativeLegBody.Find(triangles,.44,.62,.1,.9,[Mesh(true)],.5);
		Assert.NotNull(body);
		Assert.True(Assert.Single(body.LayeredRibbons).SetEquals(points.Skip(8)));
		Assert.Null(NativeLegBody.Find(triangles,.44,.62,.1,.9,[Mesh(false)],.5));
	}

	[Fact]
	public void StockingAcrossTheKneeFollowsTheContinuousLegWithItsOriginalGap()
	{
		var points = new List<Vec3>();
		var faces = new List<(int A,int B,int C)>();
		void Tube(double radius, double bottom, double top)
		{
			int start = points.Count;
			foreach (double z in new[] { bottom, .5, top })
				foreach (var (x,y) in new[] { (-1,-1), (1,-1), (1,1), (-1,1) }) points.Add(new(x*radius,y*radius,z));
			for (int row = start; row < start+8; row += 4)
				for (int i = 0; i < 4; i++)
				{
					int a = row+i, b = row+(i+1)%4;
					faces.Add((a,b,b+4));
					faces.Add((a,b+4,a+4));
				}
		}
		Tube(.1, 0, 1);
		Tube(.105, .2, .8);
		var triangles = faces.Select(f => (points[f.A],points[f.B],points[f.C])).ToArray();
		var thigh = Hd2NameHash.Of("l_thigh"); var calf = Hd2NameHash.Of("l_knee");
		var mesh = new RetargetedMesh(points.Select(p => new RetargetedVertex(p,default,0,0,
			[new(p.Z >= .5 ? thigh : calf,1)])).ToArray(),[new(0,faces)]);
		var body = NativeLegBody.Find(triangles,.44,.62,.1,.94,[mesh],.5);
		Assert.NotNull(body);
		Assert.Equal(12, body.KneeLayers.Count);
		var moved = body.Points.ToDictionary(p => p, p => p + new Vec3(0,.03,0));
		var weights = body.Points.ToDictionary(p => p, _ => (IReadOnlyList<RetargetedInfluence>)[new(thigh,.6f),new(calf,.4f)]);
		body.ConformKneeLayers(triangles,moved,weights,Vec3.Zero);
		foreach (var p in body.KneeLayers.Where(p => p.Z == .5))
		{
			Assert.Equal(p.Y+.03,moved[p].Y,8);
			Assert.Equal((float)(Half).6f, weights[p].Single(w => w.BoneHash == thigh).Weight);
		}
	}

	[Fact]
	public void ThighBandKeepsItsSkinClearanceAsTheThighGetsWider()
	{
		Vec3[] corners = [new(-1,-1,0), new(1,-1,0), new(1,1,0), new(-1,1,0)];
		var triangles = new List<(Vec3,Vec3,Vec3)>();
		var sections = new LegSections(0,1);
		var up = new Vec3(0,0,1);
		for (int i = 0; i < corners.Length; i++)
		{
			var a = corners[i];
			var b = corners[(i + 1) % corners.Length];
			triangles.Add((a,b,b+up));
			triangles.Add((a,b+up,a+up));
			sections.Add(a,b,b+up);
			sections.Add(a,b+up,a+up);
		}
		var points = corners.Concat(corners.Select(p => p+up)).ToHashSet();
		var body = new NativeLegBody(points,sections,0,1);
		var moved = points.ToDictionary(p => p, p => new Vec3(1.3*p.X,1.3*p.Y,p.Z));
		var band = new HashSet<Vec3> { new(1.02,0,.5), new(0,1.02,.5), new(-1.02,0,.5), new(0,-1.02,.5) };
		Assert.True(body.ConformBand(band,new(0,0,.5),corners[0],triangles,moved));
		foreach (var p in band)
			Assert.Equal(1.32, Math.Max(Math.Abs(moved[p].X), Math.Abs(moved[p].Y)), 8);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void CoincidentFullLegsNeedMatchingKneeUvs(bool sameUvs)
	{
		Vec3[] points = [new(0, 0, 0), new(0, 0, .48), new(.02, .03, .50),
			new(-.02, .03, .52), new(0, 0, 1)];
		(int A, int B, int C)[] faces = [(0,1,2), (1,2,3), (2,3,4)];
		var meshes = Enumerable.Range(0, 2).Select(layer => new RetargetedMesh(
			points.Select((p, i) => new RetargetedVertex(
				p + new Vec3(.0002 * layer,0,0), default,
				i + (sameUvs ? 0 : layer * points.Length), i % 2, [])).ToArray(),
			[new(layer, faces)])).ToArray();
		var triangles = meshes.SelectMany(m => faces.Select(f =>
			(m.Vertices[f.A].Position, m.Vertices[f.B].Position, m.Vertices[f.C].Position))).ToArray();
		var body = NativeLegBody.Find(triangles, .44, .62, .1, .9, meshes);
		Assert.Equal(sameUvs, body is not null);
		if (body is not null) Assert.Equal(points.Length, body.VariantToBody.Count);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void PrefersTheAuthoredWeightsUnlessAnEdgeCollapses(bool collapse)
	{
		uint thigh = Hd2NameHash.Of("l_thigh"), knee = Hd2NameHash.Of("l_knee");
		Vec3[] positions = [new(0,0,0), new(1,0,0), new(0,1,0), new(0,0,1)];
		var vertices = positions.Select(p => new RetargetedVertex(p, default, 0, 0, [new(thigh,1)])).ToArray();
		var proposed = vertices.Select((v,i) => !collapse || i == 0 ? v with { Influences = [new(knee,1)] } : v).ToArray();
		RetargetedSection[] shell = [new(0, [(0,1,2),(0,3,1),(1,3,2),(2,3,0)])];
		var shift = new Mat4(1,0,0,1, 0,1,0,0, 0,0,1,0, 0,0,0,1);
		NativeSkinMotionCheck.Accept(vertices, proposed, shell,
			[new Dictionary<uint,Mat4> { [thigh] = Mat4.Identity, [knee] = shift }], preferReference: true);
		Assert.Equal(positions, vertices.Select(v => v.Position));
		if (collapse)
		{
			var weight = vertices[0].Influences.Single(w => w.BoneHash == knee).Weight;
			Assert.InRange(weight, float.Epsilon, .5f);
		}
		else Assert.All(vertices, v => Assert.Equal(knee, Assert.Single(v.Influences).BoneHash));
	}

	[Fact]
	public void LeftKneeInterpolatesTheThreeAuthoredSkinWeights()
	{
		// Centroid of an AR186220 skin triangle. Its three knee weights read from the
		// unmodified patch are 0.55859375, 0.68359375 and 0.477783203125.
		var reference = NativeLegSurface.Both.Value[0];
		var sampled = reference.Sample(new(-0.12922336, -0.05318442, 0.5047131));
		Assert.NotNull(sampled);
		var knee = Assert.Single(sampled, w => w.BoneHash == Hd2NameHash.Of("l_knee"));
		Assert.InRange(knee.Weight, .5725f, .5742f);
		Assert.Equal(1f, sampled.Sum(w => w.Weight));
		Assert.All(sampled, w => Assert.Contains(w.BoneHash, new[] { Hd2NameHash.Of("l_knee"), Hd2NameHash.Of("l_thigh") }));
	}
}
