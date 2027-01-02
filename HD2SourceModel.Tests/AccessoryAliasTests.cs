namespace HD2SourceModel.Tests;

public sealed class AccessoryAliasTests
{
    private const string Prefix = SourceRigRecognition.Prefix;

    [Theory]
    [InlineData("L_Forearm","L_Thigh")]
    [InlineData("R_Hand","R_UpperArm")]
    [InlineData("L_Foot","R_Thigh")]
    [InlineData("Head1","L_Thigh")]
    [InlineData("R_Calf","Head1")]
    public void NestedAliasBeforeMainChainIsExcluded(string anchor,string alias)
    {
        var result = SourceRigRecognition.AccessoryAliases([
            (-1,Prefix+"Pelvis"), (0,Prefix+anchor), (1,null), (2,null),
            (3,Prefix+alias), (0,null), (5,Prefix+alias)
        ]);
        Assert.Equal(new[]{false,false,false,false,true,false,false},result);
    }

    [Fact]
    public void NestedRigDoesNotRestartAtAccessoryPelvis()
    {
        var result = SourceRigRecognition.AccessoryAliases([
            (-1,Prefix+"Pelvis"), (0,Prefix+"L_Hand"), (1,null),
            (2,Prefix+"Pelvis"), (3,Prefix+"L_Thigh"), (4,Prefix+"L_Calf"),
            (0,Prefix+"L_Thigh"), (6,Prefix+"L_Calf")
        ]);
        Assert.Equal(new[]{false,false,false,true,true,true,false,false},result);
    }

    [Fact]
    public void IndependentRigsAndUnmatchedCandidatesKeepNormalValidation()
    {
        var result = SourceRigRecognition.AccessoryAliases([
            (-1,Prefix+"Pelvis"), (0,Prefix+"L_Thigh"), (1,Prefix+"L_Calf"),
            (-1,Prefix+"Pelvis"), (3,Prefix+"L_Thigh"), (4,Prefix+"L_Calf"),
            (5,Prefix+"L_Hand"), (0,Prefix+"L_Thigh")
        ]);
        Assert.DoesNotContain(true,result);
    }
}
