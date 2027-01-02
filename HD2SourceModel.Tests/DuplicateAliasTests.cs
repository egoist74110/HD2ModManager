namespace HD2SourceModel.Tests;

public sealed class DuplicateAliasTests
{
    private const string P = SourceRigRecognition.Prefix;

    [Fact]
    public void TrunkFollowsSkinnedHeadEvenWhenAccessoryHasWeights()
    {
        var excluded = SourceRigRecognition.DuplicateAliases([
            (-1, P+"Pelvis", false), (0, P+"Spine", false),
            (1, P+"Spine2", true), (2, P+"Neck1", true), (3, P+"Head1", false),
            (1, P+"Spine2", false), (5, P+"Spine4", false),
            (6, P+"Neck1", false), (7, null, true), (7, P+"Head1", false), (9, null, true)
        ]);
        Assert.Equal(new[] { 2, 3, 4 }, excluded.Order());
    }

    [Theory]
    [InlineData("L_Hand", "L_Finger11", "R_Hand")]
    [InlineData("R_Hand", "R_Finger42", "L_Hand")]
    [InlineData("L_Foot", "L_Toe0", "R_Foot")]
    [InlineData("R_Foot", "R_Toe0", "L_Foot")]
    public void DigitsStayOnCorrespondingLimb(string parent, string role, string other)
    {
        var excluded = SourceRigRecognition.DuplicateAliases([
            (-1, P+other, true), (0, P+role, true),
            (-1, P+parent, true), (2, null, false), (3, P+role, true)
        ]);
        Assert.Equal(1, Assert.Single(excluded));
    }

    [Theory]
    [InlineData("Pelvis")]
    [InlineData("Spine4")]
    [InlineData("Neck1")]
    [InlineData("Head1")]
    [InlineData("L_Thigh")]
    [InlineData("R_UpperArm")]
    [InlineData("R_Forearm")]
    [InlineData("L_Calf")]
    public void EmptyCopyCannotWinInEitherOrder(string role)
    {
        foreach (bool first in new[] { true, false })
        {
            var excluded = SourceRigRecognition.DuplicateAliases([
                (-1, P+role, false), (0, null, first),
                (-1, P+role, false), (2, null, !first)
            ]);
            Assert.Equal(first ? 2 : 0, Assert.Single(excluded));
        }
    }

    [Fact]
    public void AmbiguousNecksCannotFallBackToEnumerationOrder()
    {
        Assert.Throws<InvalidDataException>(() => SourceRigRecognition.DuplicateAliases([
            (-1, P+"Neck1", true), (-1, P+"Neck1", true)
        ]));
        Assert.Empty(SourceRigRecognition.DuplicateAliases([(-1, P+"Neck1", false)]));
    }
}
