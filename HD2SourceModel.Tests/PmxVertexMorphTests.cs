using System.Text;

namespace HD2SourceModel.Tests;

public sealed class PmxVertexMorphTests
{
    private static BinaryReader Fixture(params byte[] indices)
    {
        var stream = new MemoryStream();
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen:true);
        PmxAssetArchiveTests.WriteModel(w);
        w.Write(1);
        w.Write(3); w.Write("eye"u8); w.Write(0);
        w.Write((byte)2); w.Write((byte)1); w.Write(indices.Length);
        foreach (var index in indices)
        {
            w.Write(index); w.Write(1f); w.Write(-2f); w.Write(3f);
        }
        w.Write(0); w.Write(0); w.Write(0);
        stream.Position=0;
        return new BinaryReader(stream);
    }

    [Fact]
    public void OnlyRequestedMorphsAreReadAndConvertedToBindSpace()
    {
        using var reader = Fixture(2);
        var ordinary = new PmxReader(reader);
        var original = ordinary.Read();
        Assert.Empty(ordinary.VertexMorphs);
        reader.BaseStream.Position=0;
        var selected = new PmxReader(reader, new HashSet<string>{"eye"});
        var withMorph=selected.Read();
        Assert.Equal(original.Geometry.Vertices.ToArray(),withMorph.Geometry.Vertices.ToArray());
        Assert.Equal(new Vec3(1,3,-2)*PmxReader.InchesPerUnit,selected.VertexMorphs["eye"][2]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void RejectsDuplicateAndOutOfRangeIndices(int other)
    {
        using var reader=Fixture(1,(byte)other);
        Assert.Throws<InvalidDataException>(()=>new PmxReader(reader,new HashSet<string>{"eye"}).Read());
    }
}
