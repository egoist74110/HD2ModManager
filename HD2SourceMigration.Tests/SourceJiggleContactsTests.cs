using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasPackaging;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public sealed class SourceJiggleContactsTests
{
	private static readonly UnitTransformInfo Bind = UnitTransformInfo.Empty with
	{
		NameHashes = [Hd2NameHash.Of("l_thigh"), Hd2NameHash.Of("l_knee")],
		Matrices = [Matrix(0), Matrix(.4f)],
		Entries = [new(0, 0), new(1, 0)]
	};

	private static UnitTransformMatrix Matrix(float z) => new([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 2, z, 1]);

	private static RetargetedMesh Tube(double sweep = Math.Tau, float weight = 1f, bool hidden = false)
	{
		var vertices = Enumerable.Range(0, 24).Select(i =>
		{
			var angle = sweep * i / 24;
			var radius = i == 0 ? .30 : .06;
			return new RetargetedVertex(new(1 + radius * Math.Cos(angle), 2 + radius * Math.Sin(angle), .2),
				default, 0, 0, [new(Bind.NameHashes[0], weight), new(Hd2NameHash.Of("cloth"), 1 - weight)]);
		}).ToArray();
		return new(vertices, [new(0, Enumerable.Range(1, 22).Select(i => (0, i, i + 1)).ToArray(), hidden)]);
	}

	[Fact]
	public void UsesOnlyVisibleRigidSurfaceInModelSpace()
	{
		var sample = Assert.Single(SourceJiggleContacts.Fit(Tube(), Bind));
		Assert.Equal("l_thigh", sample.Start);
		Assert.Equal("l_knee", sample.End);
		Assert.Equal(.048f, sample.Radius, 5);
		Assert.Empty(SourceJiggleContacts.Fit(Tube(weight: .2f), Bind));
		Assert.Empty(SourceJiggleContacts.Fit(Tube(sweep: Math.PI), Bind));
		Assert.Empty(SourceJiggleContacts.Fit(Tube(hidden: true), Bind));
	}

	[Fact]
	public void RequiresDistinctConnectedAnchors()
	{
		Assert.Empty(SourceJiggleContacts.Fit(Tube(), UnitTransformInfo.Empty));
		Assert.Empty(SourceJiggleContacts.Fit(Tube(), Bind with { Entries = [new(0, 0), new(0, 1)] }));
		Assert.Empty(SourceJiggleContacts.Fit(Tube(), Bind with { Matrices = [Matrix(0), Matrix(0)] }));
		Assert.Empty(SourceJiggleContacts.Fit(Tube(), Bind with { NameHashes = [.. Bind.NameHashes, Bind.NameHashes[1]] }));
	}
}
