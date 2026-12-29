using HD2SourceMigration.IasConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IasPhysicsSelectionTests
{
	// Seen from the front: x to the right, z up, a hundred pixels each way.
	private static (double, double, double) Project(Vec3 p) => (p.X * 10 + 50, 100 - p.Z * 10, p.Y);

	private static IasFitMesh Square(double x, double z, double y, double size = 2) =>
		new([new(x, y, z), new(x + size, y, z), new(x + size, y, z + size), new(x, y, z + size)], [0, 1, 2, 0, 2, 3]);

	[Fact]
	public void PiecesSplitAcrossMeshesAreOneAndTheNearestSurfaceIsPicked()
	{
		var model = IasFitModel.Create("test", [Square(0, 0, 0), Square(2, 0, 0), Square(0, 0, 5, 4)]);
		var cloth = new IasPhysicsSelection(model, default);
		Assert.Equal(2, cloth.Pieces);
		Assert.Equal(cloth.PieceOf(0), cloth.PieceOf(2));

		var view = cloth.Rasterize(model, 100, 100, Project, default);
		int Pick(int x, int y) => view[y * 100 + x];
		Assert.Equal(-1, Pick(10, 10));
		Assert.Equal(cloth.PieceOf(0), cloth.PieceOf(Pick(60, 90)));
		Assert.Equal(cloth.PieceOf(4), cloth.PieceOf(Pick(60, 70)));
		Assert.Equal(4, cloth.Faces(cloth.PieceOf(0)).Count);
	}

	[Fact]
	public void BoxTakesWhatShowsInsideItAndLeavesTheHiddenLayer()
	{
		var model = IasFitModel.Create("test", [Square(0, 0, 0, 4), Square(1, 1, 5, 1), Square(-4, 6, 0)]);
		var cloth = new IasPhysicsSelection(model, default);
		var view = cloth.Rasterize(model, 100, 100, Project, default);
		var picked = cloth.Box(model, view, 100, 100, Project, (45, 55, 95, 100), out bool body);
		Assert.False(body);
		Assert.Equal([0, 1], picked.Order());
		Assert.Equal([0, 1, 2, 0, 2, 3], Assert.Single(cloth.Group(picked)).Indices);
	}
}
