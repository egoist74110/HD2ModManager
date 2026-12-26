using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using HD2ModAdaptation.PatchReconstruction;
internal static class LayerReport
{
    public static async Task Run(string zipName,string gameData)
    {
        using var zip=ZipFile.OpenRead(zipName);
        var patch=zip.Entries.Single(e=>e.Name.EndsWith(".patch_0"));
        using var stream=patch.Open();
        var bytes=new byte[patch.Length];
        stream.ReadExactly(bytes);
        var item=new PatchTocScanner().ScanEntries(bytes,patch.Name,true).Single();
        var lookup=new GameAssetLookup(new GameDataPackageResolver(gameData),new HashSet<ulong>{item.AssetKey.TypeId});
        var original=await lookup.ReadLocatedAsync(item.AssetKey,default,[patch.Name.Split('.')[0]]) ?? throw new InvalidDataException();
        var layer=bytes.AsSpan((int)item.TocDataOffset,(int)item.TocDataSize).ToArray();
        string[] Strings(byte[] b)=>Regex.Matches(Encoding.ASCII.GetString(b),@"[a-zA-Z_][a-zA-Z_0-9./]{3,}").Select(m=>m.Value).ToArray();
        var a=Strings(original.Data); var b=Strings(layer);
        Console.WriteLine($"{original.Entry.SourceFileName} {original.Data.Length} -> {layer.Length}");
        Console.WriteLine("Added "+string.Join(", ",b.Except(a).Take(40)));
        Console.WriteLine("Removed "+string.Join(", ",a.Except(b).Take(40)));
        using var src=typeof(HD2SourceMigration.IasConversion.AnimeTone).Assembly.GetManifestResourceStream("HD2.AnimeV3")!;
        using var gz=new GZipStream(src,CompressionMode.Decompress);
        using var mem=new MemoryStream();
        gz.CopyTo(mem);
        var program=mem.ToArray();
        foreach(var key in b.Except(a).Concat(new[]{"current_exposure","hdr_transparent","shadow_caster"}))
            Console.WriteLine($"{key} V3 offset {program.AsSpan().IndexOf(BitConverter.GetBytes((uint)(HD2GameItemAssets.StingrayHash.Murmur64A(key)>>32)))}");
        foreach(var g in b.GroupBy(x=>x).Where(g=>g.Count()>a.Count(x=>x==g.Key)).Take(18))
            Console.WriteLine($"{g.Key} {a.Count(x=>x==g.Key)} -> {g.Count()}");
    }
}
