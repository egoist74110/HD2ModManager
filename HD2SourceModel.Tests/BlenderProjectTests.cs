namespace HD2SourceModel.Tests;

public sealed class BlenderProjectTests
{
    [Fact]
    public void ExternalDependencyContentInvalidatesEvenWithMatchingTimestamp()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "old");
            var stamp = File.GetLastWriteTimeUtc(path);
            var inputs = new[] { (path, BlenderProject.Fingerprint(path)) };
            Assert.True(BlenderProject.Unchanged(inputs));
            File.WriteAllText(path, "new");
            File.SetLastWriteTimeUtc(path, stamp);
            Assert.False(BlenderProject.Unchanged(inputs));
            File.Delete(path);
            Assert.False(BlenderProject.Unchanged(inputs));
            Assert.True(BlenderProject.Unchanged([(path, "")]));
            File.WriteAllText(path, "added");
            Assert.False(BlenderProject.Unchanged([(path, "")]));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("cf_j_hips", "Pelvis")]
    [InlineData("cf_j_arm00_L", "L_UpperArm")]
    [InlineData("cf_j_leg01_R", "R_Calf")]
    [InlineData("cf_j_index02_L", "L_Finger11")]
    public void MapsDeformBones(string name, string role) =>
        Assert.Equal(SourceRigRecognition.Prefix + role, AvatarHumanoid.Canonical(name));

    [Fact]
    public void IgnoresAuxiliaryBonesAndStalePaths()
    {
        Assert.Null(AvatarHumanoid.Canonical("cf_j_leg03_L"));
        Assert.False(BlenderLocator.IsCompatible("blender.exe"));
        Assert.False(BlenderLocator.IsCompatible(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString(), "blender.exe")));
        Assert.True(SourceAssetArchive.IsEmbeddedCharacterPath("工程.BLEND"));
        Assert.NotEqual(BlenderProject.IndexPath("a/角色.blend"), BlenderProject.IndexPath("b/角色.blend"));
    }
}
