using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

public sealed class IasTwoSidedMaterialsTests
{
    [Fact]
    public void HemFollowScalesAndBlendsThroughCentreWithoutMovingWaist()
    {
        (double Blend, double RightShare) Follow(double x, double z, double scale = 1) =>
            IasHemClearance.Follow(new(x * scale, 0, z * scale), new(0, 0, scale), .5 * scale, .2 * scale);
        Assert.Equal(.5, Follow(0, .8).RightShare);
        Assert.Equal(0, Follow(.12, 1.1).Blend);
        Assert.Equal(Follow(.05, .8), Follow(.05, .8, 2));
        Assert.Equal(0, Follow(-.1, .8).RightShare);
        Assert.Equal(1, Follow(.1, .8).RightShare);
        Assert.InRange(Follow(.1, .8).Blend, .7, .9);
        Assert.Equal(Follow(.1, .8).Blend, Follow(0, .8).Blend);
    }

    [Fact]
    public void HemClearanceMovesBothSidesTogetherWithoutMovingDistantClothOrWaist()
    {
        Vec3[] points = [new(.2, -.19, .6), new(.2, -.19, .6), new(.2, .18, .6),
            new(.2, .42, .6), new(.2, -.18, 1.2), new(.2, -.19, .6)];
        var before = points.ToArray();
        IasHemClearance.Separate(points, [0, 1, 2, 3, 4], [new(.2, -.2, .6), new(.2, .2, .6)],
            new(0, 0, 1), 1, CancellationToken.None);
        Assert.True(points[0].Y < -.2 && points[2].Y > .2);
        Assert.Equal(points[0], points[1]);
        Assert.Equal(before[3..], points[3..]);
    }

    private static SourceVertex Vertex(int x, int y) =>
        new(new(x, y, 0), new(0, 0, 1), x, y, new(3, 1), default, default);

    [Fact]
    public void PreservesFourthWeightOnBackAndRemappedNextPart()
    {
        var mesh = new SourceGeometry(
            [Vertex(0, 0), Vertex(1, 0), Vertex(0, 1), Vertex(3, 0), Vertex(4, 0), Vertex(3, 1)],
            [new(0, 1, 2, 0), new(3, 4, 5, 1)], [new("a", "", 0, 3, 0, 1), new("b", "", 3, 3, 1, 1)])
        {
            FourthWeights = new Dictionary<int, (SourceVertex, SourceVertexWeight)>
            {
                [0] = (Vertex(0, 0), new(4, .1f)), [3] = (Vertex(3, 0), new(5, .2f))
            }
        };
        var result = IasTwoSidedMaterials.Apply(mesh, ["cloth", "leg"], null, [0]);
        Assert.Equal(3, result.FourthWeights!.Count);
        Assert.Equal(4, result.FourthWeights[3].Fourth.BoneIndex);
        Assert.Equal(5, result.FourthWeights[6].Fourth.BoneIndex);
        foreach (var (index, row) in result.FourthWeights)
            Assert.Equal(result.Vertices[index], row.Original);
    }

    [Theory]
    [InlineData("cloth")]
    [InlineData("veil")]
    public void AutomaticAndExplicitSelectionShareOneBackAndPreserveSkin(string name)
    {
        var mesh = new SourceGeometry(
            [Vertex(0, 0), Vertex(1, 0), Vertex(0, 1), Vertex(1, 1)],
            [new(0, 1, 2, 0), new(1, 3, 2, 1)], [new("outfit", "", 0, 4, 0, 2)]);
        var result = IasTwoSidedMaterials.Apply(mesh, [name, "skin"], null, [0]);
        Assert.Equal(3, result.Triangles.Count);
        Assert.Equal(7, result.Parts.Single().VertexCount);
        var back = result.Triangles[1];
        Assert.Equal(new Vec3(0, 0, -1), result.Vertices[back.A].Normal);
        Assert.Equal(mesh.Vertices[2], result.Vertices[back.B] with { Normal = new(0, 0, 1) });
        Assert.Equal(mesh.Triangles[1], result.Triangles[2]);
        Assert.Same(result, IasTwoSidedMaterials.Apply(result, [name, "skin"], name, [0]));
        Assert.Throws<InvalidDataException>(() => IasTwoSidedMaterials.Apply(mesh, [name], "missing", [0]));
    }

    [Fact]
    public void SeparateVerticesAndRotatedStartStillRepresentAnExistingBack()
    {
        var mesh = new SourceGeometry(
            [Vertex(0, 0), Vertex(1, 0), Vertex(0, 1), Vertex(1, 0), Vertex(0, 0), Vertex(0, 1)],
            [new(0, 1, 2, 0), new(3, 4, 5, 0)], [new("outfit", "", 0, 6, 0, 2)]);
        Assert.Same(mesh, IasTwoSidedMaterials.Apply(mesh, ["fabric"], null, [0]));
    }
}
