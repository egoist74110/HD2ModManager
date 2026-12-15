using HD2SourceMigration.IasConversion;
using HD2SourceModel;
using System.Numerics;

namespace HD2SourceMigration.Tests;

public sealed class IasMeshContactsTests
{
	[Fact]
	public void ExtraStretchComparesTheSameEdgeAndIgnoresReleasedCompression()
	{
		static IasFitMesh Band(double length, double x = 0) =>
			new([new(x,0,0),new(x+length,0,0),new(x,1,0)], [0,1,2]);
		var probe = new IasMeshContacts([Band(.02), Band(.02)], [[0,0,0],[1,1,1]], default);
		Assert.Null(probe.CompareStretch(0, [Band(.02),Band(.003)], [Band(.8),Band(.02,1)], null, default));
		Assert.Null(probe.CompareStretch(2, [Band(.02),Band(.06)], [Band(.02),Band(.06,1)], null, default));
		var peak = probe.CompareStretch(4, [Band(.02),Band(.04)], [Band(.3),Band(.055,1)], null, default)!;
		Assert.Equal(4, peak.Frame);
		Assert.Equal(1, peak.Edge.Mesh);
		Assert.Equal(0, peak.Edge.VertexA);
		Assert.Equal(1, peak.Edge.VertexB);
		Assert.Equal(20, peak.BeforeMm, 4);
		Assert.Equal(15, peak.Mm, 4);
		Assert.Same(peak, probe.CompareStretch(6, [Band(.02),Band(.09)], [Band(.02),Band(.10)], peak, default));
		var later = probe.CompareStretch(8, [Band(.02),Band(.01)], [Band(.02),Band(.04)], peak, default)!;
		Assert.Equal(8, later.Frame);
		Assert.Equal(20, later.Mm, 4);
		Assert.Throws<OperationCanceledException>(() => probe.CompareStretch(10, [], [], later, new(true)));
	}

	[Theory]
	[InlineData(.010, .012, .032, true)]
	[InlineData(.010, .032, .032, false)]
	[InlineData(.010, .029, .031, false)]
	[InlineData(.010, .030, .030, false)]
	[InlineData(.020, .025, .040, false)]
	[InlineData(.001, .001, .040, false)]
	[InlineData(.005, .008, .020, false)]
	public void NewlySevereStretchMustBePresentAtThisTime(double rest, double old, double next, bool severe) =>
		Assert.Equal(severe, IasExtraStretch.NewSevere(rest, old, next));

	[Fact]
	public void DenseRetryPrefersNearestSurvivorsWithoutCombiningUntriedEdits()
	{
		Assert.Empty(IasStandardConverter.ReviewAlternatives([]));
		Assert.Empty(IasStandardConverter.ReviewAlternatives([[.81],[.93]]));
		var order = IasStandardConverter.ReviewAlternatives([[.5,.75,.875],[.25,.375,.5],[.8]]);
		Assert.Equal([(1,1),(0,1),(1,2),(0,2)], order);
		var bounded = IasStandardConverter.ReviewAlternatives([[1,1,1,1,1,1],[2,2,2,2,2,2]]);
		Assert.Equal([(0,1),(1,1),(0,2),(1,2),(0,3)], bounded);
	}

	private static readonly IasFitMesh Ground = new([new(-1,-1,0), new(1,-1,0), new(0,1,0)], [0,1,2]);
	private static IasFitMesh Sheet(double z) => new([new(0,-1,z-1), new(0,-1,z+1), new(0,1,z)], [0,1,2]);

	[Theory]
	[InlineData(0,1)]
	[InlineData(1,2)]
	public void ReportsNewCrossingsAndIgnoresExistingSeams(int a, int b)
	{
		int[][] groups = [[a,a,a], [b,b,b]];
		var probe = new IasMeshContacts([Ground, Sheet(2)], groups, default);
		var hit = probe.Inspect([Ground, Sheet(0)], default, true);
		Assert.True(hit.Complete);
		Assert.Equal(2000, hit.NewMm, 3);
		Assert.Equal(a != 0, Assert.Single(hit.Lines).BetweenChains);
		Assert.Equal(a == 0 ? 2000 : 0, hit.BodyMm, 3);
		Assert.Equal(0, hit.StretchMm, 3);
		Assert.Equal(0, probe.Inspect([Ground, Sheet(1)], default).Crossings);
		Assert.Equal(0, probe.Inspect([Ground, Sheet(1.001)], default).Crossings);
		var seam = new IasMeshContacts([Ground, Sheet(0)], groups, default).Inspect([Ground, Sheet(0)], default, true);
		Assert.True(Assert.Single(seam.Lines).AtBind);
		Assert.Equal(0, seam.Crossings);
		Assert.Equal(2000, seam.BindMm, 3);
	}

	[Fact]
	public void LocatesTheActualMovingEdgeAtTheSampledPeakEvenWhenItShortens()
	{
		static IasFitMesh Pose(double x) => new([new(0,0,0), new(x,0,0), new(0,1,0)], [0,1,2]);
		var detector = new IasMeshContacts([Pose(1), Ground], [[1,1,1],[0,0,0]], default);
		var stretched = detector.Inspect([Pose(1.03), Ground], default, true);
		var shortEdge = detector.Inspect([Pose(.8), Pose(10)], default, true);
		Assert.Equal(30, stretched.WorstEdge!.ChangeMm, 3);
		Assert.Equal(-200, shortEdge.WorstEdge!.ChangeMm, 3);
		Assert.Equal(Vec3.Zero, shortEdge.WorstEdge.BindA);
		Assert.Equal(1, shortEdge.WorstEdge.BindB.X);
		Assert.Equal(20, shortEdge.WorstEdge.At([Pose(1.02), Ground]).ChangeMm, 3);
		var other = new IasMeshContacts([Ground, Pose(1)], [[0,0,0],[1,1,1]], default)
			.Inspect([Ground, Pose(.9)], default, true).WorstEdge!;
		Assert.Equal(1, other.Mesh);
		Assert.Equal(-50, other.At([Ground, Pose(.95)]).ChangeMm, 3);
		Assert.Equal(27, IasSurfaceSummary.From([stretched, shortEdge], [5,27]).StretchFrame);
		Assert.Null(IasSurfaceSummary.From([shortEdge with { StretchMm = .001 }], [42]).StretchFrame);
		Assert.Null(detector.Inspect([Pose(.8), Ground], default).WorstEdge);
	}

	[Fact]
	public void SkinStepsCoverStartUpAndLocateTheMovingVertexWithoutCancellation()
	{
		static IasFitMesh Frame(double a, double b, double passive)
			=> new([new(a,0,0),new(b,0,0),new(0,passive,0)],[0,1,2]);
		var steps = new IasSkinSteps([[0,0,0],[2,2,0]]);
		steps.Include(0, [Ground,Frame(.4,-.3,0)]);
		Assert.Null(steps.Peak);
		steps.Include(2, [Ground,Frame(.43,-.34,12)]);
		steps.Include(4, [Ground,Frame(.431,-.339,50)]);
		Assert.NotNull(steps.Peak);
		Assert.Equal(2,steps.Peak.Frame);
		Assert.Equal(2,steps.Peak.Region);
		Assert.Equal(1,steps.Peak.Mesh);
		Assert.Equal(1,steps.Peak.Vertex);
		Assert.Equal(Math.Sqrt((900+1600)/2d), steps.Peak.Mm, 6);
		Assert.Throws<InvalidDataException>(() => steps.Include(7, [Ground,Frame(0,0,0)]));
		Assert.Throws<InvalidDataException>(() => steps.Include(6, [Ground,Frame(double.NaN,0,0)]));
	}

	[Fact]
	public void IncreasedStepInOneRegionCannotHideBehindABiggerUnchangedRegion()
	{
		static IasSkinSteps Movement(double delta)
		{
			var steps = new IasSkinSteps([[1,2,0]]);
			steps.Include(0,[new([new(0,0,0),new(0,0,0),new(0,0,0)], [0,1,2])]);
			steps.Include(2,[new([new(.15,0,0),new(delta,0,0),new(50,0,0)], [0,1,2])]);
			return steps;
		}
		var reference = Movement(.020);
		Assert.Null(reference.Failure(Movement(.024)));
		Assert.Contains("第 2 条链蒙皮跳变", reference.Failure(Movement(.03)));
		Assert.Contains("范围不一致", reference.Failure(new([[1,2,0]])));
	}

	[Fact]
	public void SettlingIsMeasuredOnIndividualSkinnedRegionsAndCannotHideBehindAnEarlierPeak()
	{
		static IasFitMesh Pose(double x, double y) => new([new(x,0,0), new(0,0,0), new(0,y,0)], [0,1,2]);
		var original = new IasSkinResponse([[1,1,0]],[Pose(0,0)]);
		var proposed = new IasSkinResponse([[1,1,0]],[Pose(.4,0)]);
		original.IncludePair([Pose(.2,0)], proposed, [Pose(.6,0)]);
		original.IncludePair([Pose(.001,4)], proposed, [Pose(.42,0)], finalSecond:true);
		Assert.Equal(1/Math.Sqrt(2), original.TailMm, 6);
		Assert.Contains("末秒蒙皮残余", original.Failure(proposed));
		original.IncludeTail([Pose(-.003,40)]);
		Assert.Equal(3/Math.Sqrt(2), original.TailMm, 6);
	}

	[Fact]
	public void ExcludesSharedVerticesCoplanarAndSameChain()
	{
		var same = new IasMeshContacts([Ground, Sheet(2)], [[1,1,1],[1,1,1]], default);
		Assert.Empty(same.Inspect([Ground, Sheet(0)], default, true).Lines);
		var mesh = new IasFitMesh([..Ground.Points, ..Sheet(0).Points[..2]], [0,1,2,3,4,2]);
		var joined = new IasMeshContacts([mesh], [[0,0,0,1,1]], default);
		Assert.Empty(joined.Inspect([mesh], default, true).Lines);
		Assert.False(IasMeshContacts.Cross(Vector3.Zero,Vector3.UnitX,Vector3.UnitY,
			Vector3.Zero,Vector3.UnitX,Vector3.UnitY, out _, out _));
		Assert.False(IasMeshContacts.Cross(Vector3.Zero,Vector3.UnitX,Vector3.UnitY,
			Vector3.Zero,Vector3.Zero,Vector3.UnitZ, out _, out _));
	}

	[Fact]
	public void RefittingFindsOnlyTheMovedRegionAndRejectsNonFinitePoses()
	{
		var rest = Enumerable.Repeat(Sheet(2), 10).Prepend(Ground).ToArray();
		var owner = rest.Select((_,i) => new[] { Math.Sign(i),Math.Sign(i),Math.Sign(i) }).ToArray();
		var probe = new IasMeshContacts(rest, owner, default);
		rest[6] = Sheet(0);
		Assert.Equal(6, Assert.Single(probe.Inspect(rest,default,true).Lines).MeshB);
		Assert.Throws<OperationCanceledException>(() => probe.Inspect(rest,new(true)));
		rest[6] = Sheet(double.NaN);
		Assert.Throws<InvalidDataException>(() => probe.Inspect(rest, default));
	}

	[Fact]
	public void ChecksVisibleMotionPerRegionAgainstItsOwnRestAndIgnoresStaticGeometry()
	{
		static IasFitMesh Pose(double a, double b, double c = 0)
			=> new([new(a,0,0),new(b,0,0),new(c,0,0)], [0,1,2]);
		var original = new IasSkinResponse([[1,2,0]],[Pose(.3,.4)]);
		var next = new IasSkinResponse([[1,2,0]],[Pose(.2,.7)]);
		original.IncludePair([Pose(.34,.6)], next, [Pose(.2,.9,2)]);
		Assert.Contains("第 1 条链", original.Failure(next));
		original = new([[1,2,0]], [Pose(.3,.4)]);
		next = new([[1,2,0]], [Pose(.2,.7)]);
		original.IncludePair([Pose(.34,.6)], next, [Pose(.237,.9,2)]);
		Assert.Null(original.Failure(next));
		original.IncludePair([Pose(.34,.4)], next, [Pose(.25,.7)]);
		Assert.NotNull(original.Failure(next));
	}

	[Theory]
	[InlineData(-.04, .0)] // wrong direction
	[InlineData(.0, .04)]  // identical peak one sample late
	public void EqualPeakDoesNotHideReversedOrDelayedSkin(double first, double second)
	{
		static IasFitMesh Pose(double x) => new([new(x,0,0),new(-x,0,0),new(0,0,0)], [0,1,2]);
		var original = new IasSkinResponse([[1,1,0]], [Pose(0)]);
		var next = new IasSkinResponse([[1,1,0]], [Pose(0)]);
		original.IncludePair([Pose(.04)], next, [Pose(first)]);
		original.IncludePair([Pose(0)], next, [Pose(second)]);
		Assert.Contains("运动方向", original.Failure(next));
	}

	[Fact]
	public void ALeverOnlyLayerCannotOverrideTheJumpOfAWeightedJointInAnotherLayer()
	{
		var a = new IasPhysicsClip.Evaluation(100, 65, 1, 0, 0, 0, JumpFrame:62);
		var b = a with { JumpFrame = 63, Driven = new(30, 19, .4, 55) };
		Assert.Equal(55, Assert.Single(IasPhysicsScene.DisplayMovement([a,b])).JumpFrame);
		Assert.Equal(62, Assert.Single(IasPhysicsScene.DisplayMovement([a])).JumpFrame);
		Assert.Empty(IasPhysicsScene.DisplayMovement([]));
	}

	[Fact]
	public void FinalReviewIncludesQuickFramesAndCoversTheWholeReplay()
	{
		var rows = IasStandardConverter.ReviewFrames(true);
		Assert.Equal(4, rows.Length);
		Assert.Equal(3, IasStandardConverter.ReviewFrames(false).Length);
		for (int i = 0; i < rows.Length; i++)
		{
			Assert.Equal(rows[i].Distinct().Order(), rows[i]);
			Assert.Empty(IasStandardConverter.InspectionFrames(i).Except(rows[i]));
			if (i > 0) Assert.Empty(Enumerable.Range(0,61).Select(t => t*2).Except(rows[i]));
		}
		var frame = new IasContactFrame(4,5,0,1,1,true,[]);
		Assert.Equal(17, IasSurfaceSummary.From([frame,frame with { BetweenMm = 10 }],[4,17]).PeakFrame);
		Assert.Null(IasSurfaceSummary.From([frame with { Complete = false }],[9]).PeakFrame);
	}

	[Fact]
	public void NeitherAnImprovedBodyScoreNorLowerAverageHidesNewStrandCrossingsOrPeak()
	{
		var a = new IasSurfaceSummary(50,100,10,0,130,8,true);
		var b = a with { BodyMm = 60 };
		Assert.True(IasStandardConverter.SurfaceSafe(a,b));
		Assert.False(IasStandardConverter.SurfaceSafe(a,b with { BetweenMm = 14 }));
		Assert.False(IasStandardConverter.SurfaceSafe(a,b with { StretchMm = 12 }));
		Assert.False(IasStandardConverter.SurfaceSafe(a,b with { PeakMm = 150 }));
		Assert.False(IasStandardConverter.SurfaceSafe(a,b with { Complete = false }));
		Assert.False(IasStandardConverter.SurfaceSafe(a,b with { Samples = 49 }));
		Assert.True(IasStandardConverter.SurfaceGain([a], [b]));
		Assert.False(IasStandardConverter.SurfaceGain([a], [a with { BodyMm = 95 }]));
		Assert.False(IasStandardConverter.SurfaceGain([a,a], [b,a with { BetweenMm = 20 }]));
		Assert.False(IasStandardConverter.SurfaceGain([a,a], [b]));
		Assert.False(IasStandardConverter.SurfaceGain([a], [b with { Complete = false }]));
	}
}
