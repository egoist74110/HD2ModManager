using System.IO.Compression;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using Library=HD2ModCore.Infrastructure;
using HD2SourceMigration.IasConversion;

internal static class WorldPackage
{
    public static async Task Build(string data,string archive,string destination)
    {
        var game=new GameDataPackageResolver(data);
        var scanner=new PatchTocScanner();
        var toc=await game.GetPackageTocAsync(archive) ?? throw new InvalidDataException("World archive not found");
        var source=scanner.ScanEntries(toc.Data,archive,toc.UsesSlimEntryOffset)
            .Single(e=>e.AssetKey.FileId==Convert.ToUInt64(archive,16) && e.AssetKey.TypeId==0x27862fe24795319c);
        var lookup=new GameAssetLookup(game,new HashSet<ulong>{source.AssetKey.TypeId});
        var original=await lookup.ReadLocatedAsync(source.AssetKey,default,[archive]);
        if (original==null || original.Value.Entry.SourceFileName!=archive || source.GpuResourceSize!=0 || source.StreamSize!=0)
            throw new InvalidDataException("Expected a standalone vanilla render config");
        var layer=AnimeWorldLayer.Create(original.Value.Data);
        var stage=Directory.CreateDirectory(Path.Combine(destination,Guid.NewGuid().ToString("N"))).FullName;
        // Use the common writer with a disposable seed. Only the config survives.
        var seed=Library.LuaAddonPatchBuilder.Write(stage,"mods/anime/seed","-- HD2-Addon: mods/anime/seed\n",true);
        var entries=await scanner.ScanEntriesAsync(seed,default);
        var addition=new PatchArchiveAdditionalEntry(source.AssetKey,layer,[],[],
            source.Unknown1,source.Unknown2,source.Unknown3,source.Unknown4);
        var header=await File.ReadAllBytesAsync(seed);
        // Do not carry the disposable Lua archive length into a config patch.
        header.AsSpan(32,8).Clear();
        var result=await new PatchArchiveWriter().WriteAsync(seed,Path.Combine(stage,"layer"),[],
            [addition],entries,headerTemplateTocData:header);
        var path=result.TocFilePath;
        var read=(await scanner.ScanEntriesAsync(path,default)).Single();
        var payload=await new PatchEntryPayloadReader().ReadPayloadAsync(read,default);
        if (read.AssetKey!=source.AssetKey || !payload.TocData.SequenceEqual(layer))
            throw new InvalidDataException("World layer readback mismatch");
        var output=Path.Combine(stage,"Anime-World-Layer.zip");
        using (var zip=ZipFile.Open(output,ZipArchiveMode.Create))
        {
            using (var stream=zip.CreateEntry("manifest.json").Open())
                JsonSerializer.Serialize(stream,new { Version=1, Guid="f1cc4f72-4d99-48eb-82d6-9d005c3f4a66",
                    Name="动漫渲染 · 世界通道",ModVersion="1.0.0",
                    Description="独立渲染前置。与 MRL 及其他 render_config 补丁互斥。游戏更新后需重新生成。" });
            foreach (string suffix in new[]{"",".gpu_resources",".stream"})
            {
                var name=archive+".patch_0"+suffix;
                if (File.Exists(path+suffix)) zip.CreateEntryFromFile(path+suffix,name);
                else zip.CreateEntry(name);
            }
        }
        var importer=new Library.ArchiveObjectTreeImporter(new Library.ObjectTreeImporter(new Library.PatchFileNameParser()));
        var tree=await importer.ImportArchiveAsync(output,default);
        if (tree.Nodes.Values.Sum(n=>n.PatchGroups.Count)!=1) throw new InvalidDataException("World archive import failed");
        Console.WriteLine($"Original {original.Value.Data.Length} -> {layer.Length}, {output}");
    }
}
