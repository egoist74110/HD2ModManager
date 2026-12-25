using System.IO.Compression;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

public class AnimeCelTests
{
    [Fact]
    public void CelAndFlatPreserveToneAndExposureRoundTrips()
    {
        using var stream=typeof(AnimeTone).Assembly.GetManifestResourceStream("HD2.AnimeV3")!;
        using var gzip=new GZipStream(stream,CompressionMode.Decompress);
        using var bytes=new MemoryStream();
        gzip.CopyTo(bytes);
        var flat=bytes.ToArray()[2372..];
        var cel=flat.ToArray();
        AnimeTone.UseCelProgram(cel);
        Assert.False(flat.AsSpan().SequenceEqual(cel));
        Assert.Equal(flat.Length,cel.Length);
        foreach (var gpu in new[]{flat,cel})
        {
            var original=gpu.ToArray();
            Assert.Equal(new AnimeTone(),AnimeTone.Adjust(gpu,null));
            var edited=new AnimeTone(.52f,1.05f,false);
            AnimeTone.Adjust(gpu,edited);
            Assert.Equal(edited,AnimeTone.Adjust(gpu,null));
            AnimeTone.Adjust(gpu,new AnimeTone());
            Assert.Equal(original,gpu);
        }
        Assert.Throws<InvalidDataException>(()=>AnimeTone.UseCelProgram(cel));
    }

    [Fact]
    public void SurfaceInputsAreConstantAndSelectOnlyTheirOwnBranch()
    {
        if (Bc7Encoder.Locate() is not { } path) return;
        var codec=new Bc7Encoder(path);
        foreach (int i in new[]{0,2})
        {
            var dds=Hd2TextureAsset.BuildDds(4,4,98,[Convert.FromHexString(IasMaterialResolver.SurfaceBlocks[i])]);
            var pixels=codec.DecodeToRgba(dds);
            Assert.Equal(64,pixels.Length);
            for (int p=1;p<64;p+=4) Assert.Equal(i==0 ? 255 : 0,pixels[p]);
        }
    }

    [Fact]
    public void WorldLayerRejectsMalformedData()
    {
        Assert.Throws<InvalidDataException>(()=>AnimeWorldLayer.Create([]));
        Assert.Throws<InvalidDataException>(()=>AnimeWorldLayer.Create(new byte[64]));
    }
}
