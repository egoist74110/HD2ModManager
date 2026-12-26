using System.IO.Compression;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;
using HD2SourceMigration.Retarget;
using HD2SourceModel;
using LuaAddonPatchBuilder = HD2ModCore.Infrastructure.LuaAddonPatchBuilder;
using Library = HD2ModCore.Infrastructure;
using HD2GameItemAssets;

if (args is ["--layer-report",var layerZip,var gameDir]) { await LayerReport.Run(layerZip,gameDir); return; }
if (args is ["--world-layer",var dataDir,var archive,var destination])
{
    await WorldPackage.Build(dataDir,archive,destination);
    return;
}
if (args is ["--install-test",var candidate]) { await InstallTest.Run(candidate); return; }
var scout = args.Length==9 && args[8]=="--scout";
if ((!scout && args.Length!=8) || args[5] is not ("Native" or "MRL" or "Anime"))
    throw new ArgumentException("PMX.zip gameData shellArchive shellUnit outputDirectory Native|MRL|Anime bank.json cover.png");
var profile=args[5];
var dependency=profile switch { "Native"=>"游戏原生材质，无渲染前置", "MRL"=>"需 MRL 世界渲染通道", _=>"需自研动漫渲染层或兼容世界通道" };
const string addon = "mods/eous/companion";
const string version = "1.19.0";
var folder = Path.GetFullPath(args[4]);
var stage = Directory.CreateDirectory(Path.Combine(folder, Guid.NewGuid().ToString("N"))).FullName;
var ct = CancellationToken.None;
var faces = new Dictionary<string,string>
{
    ["neutral"]="", ["sleepy"]="じと目", ["dead"]="XX", ["startle"]="><", ["worried"]="困る",
    ["focus"]="真面目", ["angry"]="怒り", ["blink"]="まばたき", ["smile"]="笑い"
};
using var source = PmxAssetArchive.OpenWithVertexMorphs(args[0],faces.Values.ToHashSet());
var model = source.Character.Model;
var geo = source.Character.Geometry;
var game = new GameDataPackageResolver(args[1]);
var donor = await new GameDataUnitMeshReader(game).ReadAsync(args[2],
    new(PatchUnitMeshReader.UnitTypeId,Convert.ToUInt64(args[3],16)));
var shell = donor.Model;
var unit = Hd2AssetId.Derive(Hd2AssetId.UnitPrefix,addon);
var entries = new Dictionary<AssetKey,PatchArchiveAdditionalEntry>();
var materials = new Dictionary<int,ulong>();
var textures = SourceMaterialSource.Open([args[0]]).ScopedTo(args[0]);
var changed = source.VertexMorphs.Values.SelectMany(delta=>delta.Keys).ToHashSet();
var eye = geo.Triangles.Where(t=>changed.Contains(t.A)||changed.Contains(t.B)||changed.Contains(t.C))
    .Select(t=>t.MaterialIndex).Distinct().Single();
var encoder = new Bc7Encoder(Bc7Encoder.Locate(null) ?? throw new FileNotFoundException("texconv"));
var templates = Hd2MaterialTemplateLibrary.Locate();
var converter = new SourceMaterialConverter(textures,encoder,templates,idNamespace:addon);
// Preserve the eye/FX texture and both other profiles. Apply a slight midtone
// curve before BC7 encoding through the common albedo conversion path.
var shellConverter = profile=="Anime"
    ? new SourceMaterialConverter(textures,encoder,templates,idNamespace:addon,
        albedoAdjustment:new AlbedoAdjustment(AlbedoDarkenMode.Gamma,1.085))
    : converter;
foreach (var i in geo.Triangles.Select(t=>t.MaterialIndex).Distinct())
{
    var result = (i==eye ? converter : shellConverter).Convert(model.MaterialPaths[i]);
    if (!result.IsValid || result.Material is not { } mat)
        throw new InvalidDataException(string.Join("; ",result.Diagnostics)+result.SkipReason);
    materials.Add(i,mat.Id);
    var key = new AssetKey(MaterialDependencyResolver.MaterialTypeId,mat.Id);
    entries.Add(key,new(key,mat.TocData,[],[]));
    Console.WriteLine($"{mat.BaseTexture} {mat.TemplateName} {mat.TocData.Length}");
    foreach (var tex in result.Textures)
    {
        var k = new AssetKey(MaterialDependencyResolver.TextureTypeId,tex.Id);
        entries.TryAdd(k,new(k,tex.TocData,[],tex.GpuData));
    }
}

// Keep the model's hierarchy, with the two independent PMX roots attached to the movable Unit root.
var floor = geo.Vertices.Min(v=>v.Position.Z);
var scale = .72/(geo.Vertices.Max(v=>v.Position.Z)-floor);
Vec3 Fit(Vec3 p) => new(p.X*scale,p.Y*scale,(p.Z-floor)*scale);
var root = shell.TransformInfo.NameHashes[0];
var origin = new UnitTransformInfo(0,0,0,[new([1,0,0,0,1,0,0,0,1],[0,0,0],[1,1,1],0)],
    [new([1,0,0,0,0,1,0,0,0,0,1,0,0,0,0,1])],[new(0,0)],[root]);
var bones = model.Bones.Select(b=>new RetargetExtraBone(b.OriginalName ?? b.Name!,
    (uint)(StingrayHash.Murmur64A($"{addon}/bone/{b.Index}")>>32),b.ParentIndex+1,Fit(b.WorldBind.Origin))).ToArray();
var head = Array.FindIndex(bones,b=>b.Name=="頭");
if (head<0 || faces.Values.Skip(1).Any(n=>!source.VertexMorphs.TryGetValue(n,out var delta) || delta.Count==0))
    throw new InvalidDataException("Missing head or expression");
var faceBones = faces.Keys.Select(key=>new RetargetExtraBone("face_"+key,
    (uint)(StingrayHash.Murmur64A($"{addon}/expression/{key}")>>32),head+1,bones[head].WorldOrigin)).ToArray();
var effects = EffectMesh.Bones(addon);
bones=[..bones,..faceBones,..effects];
var rig = UnitTransformInfoAppender.Append(origin,bones)!;
// Only duplicate the material containing the authored eye morphs. Each version
// is rigidly attached to the head. Hidden versions shrink inside the head.
var vertices = new List<RetargetedVertex>();
var sections = new List<RetargetedSection>();
foreach (var group in geo.Triangles.GroupBy(t=>t.MaterialIndex))
{
    var triangles = new List<(int,int,int)>();
    foreach (var layer in group.Key==eye ? faceBones : new RetargetExtraBone?[]{null})
    {
        var name = layer==null ? "" : faces[layer.Name["face_".Length..]];
        var offsets = name.Length==0 ? null : source.VertexMorphs[name];
        var indices = new Dictionary<int,int>();
        int Add(int index)
        {
            if (indices.TryGetValue(index,out var mapped)) return mapped;
            var v=geo.Vertices[index];
            var point=v.Position+(offsets?.GetValueOrDefault(index) ?? Vec3.Zero);
            indices[index]=mapped=vertices.Count;
            vertices.Add(new(Fit(point),v.Normal,v.U,1-v.V,layer==null ?
                v.Influences().Select(w=>new RetargetedInfluence(bones[w.BoneIndex].NameHash,w.Weight)).ToArray()
                : [new(layer.NameHash,1f)]));
            return mapped;
        }
        foreach(var t in group) triangles.Add((Add(t.A),Add(t.C),Add(t.B)));
    }
    if (group.Key==eye) EffectMesh.Append(vertices,triangles,effects);
    sections.Add(new(group.Key,triangles));
}
var authored = new UnitAuthor().Author(new(shell,donor.Payload.TocData,rig,new(vertices,sections),
    shell.CustomizationInfo,unit,materials){AttachMeshesToRoot=true});
if (!authored.IsValid) throw new InvalidDataException(string.Join("; ",authored.Diagnostics));
var keyUnit = new AssetKey(PatchUnitMeshReader.UnitTypeId,unit);
entries.Add(keyUnit,new(keyUnit,authored.TocData!,[],authored.GpuData!));
var hashes = authored.Model!.TransformNameHashes.ToList();
int Node(string name)
{
    var index = hashes.IndexOf(bones.Single(b=>b.Name==name).NameHash);
    if (index<1) throw new InvalidDataException(name);
    return index+1;
}
var nodes = new Dictionary<string,int>{{"head",Node("頭")},{"waist",Node("腰")}};
foreach (var layer in faceBones) nodes[layer.Name]=Node(layer.Name);
foreach (var fx in effects) nodes[fx.Name]=Node(fx.Name);
foreach (var (side,jp,suffix) in new[]{("left","左","L"),("right","右","R")})
{
    nodes[side+"Hip"]=Node(jp+"足D");
    nodes[side+"Knee"]=Node(jp+"ひざD");
    nodes[side+"Foot"]=Node(jp+"足首D");
    nodes[side+"Arm"]=Node(jp+"腕");
    for (int i=1;i<=5;i++) nodes[side+"Ear"+i]=Node("erduol."+suffix+i);
}
for (int i=1;i<=5;i++) nodes["scarf"+i]=Node("weijin"+i);
string Script(string file)=>File.ReadAllText(Path.Combine(AppContext.BaseDirectory,file));
using var bank=JsonDocument.Parse(File.ReadAllBytes(args[6]));
var fmt=bank.RootElement.GetProperty("format").GetBytesFromBase64();
if (fmt.Length!=50 || BitConverter.ToUInt16(fmt)!=2 || BitConverter.ToUInt16(fmt,2)!=1 ||
    BitConverter.ToUInt32(fmt,4)!=48000 || BitConverter.ToUInt16(fmt,12)!=262 ||
    BitConverter.ToUInt16(fmt,18)!=512 || BitConverter.ToUInt16(fmt,20)!=7)
    throw new InvalidDataException("Expected mono 48 kHz, 512-sample MS-ADPCM blocks");
var clips=bank.RootElement.GetProperty("sounds").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetBytesFromBase64());
var voiceScript=Script("voice.lua");
var expectedKeys=System.Text.RegularExpressions.Regex.Matches(voiceScript,"\\\"(v[0-9]{2}|giggle|q)\\\"")
    .Select(m=>m.Groups[1].Value).ToHashSet();
if (expectedKeys.Count!=22 || !expectedKeys.SetEquals(clips.Keys) ||
    clips.Values.Any(c=>c.Length is 0 or >65500 || c.Length%262!=0))
    throw new InvalidDataException("Invalid voice bank");
var bankLua="local voiceFormat='"+Convert.ToBase64String(fmt)+"'\nlocal voiceData={"+
    string.Join(",",clips.Select(c=>$"{c.Key}='{Convert.ToBase64String(c.Value)}'"))+"}\n";
var meshNode = authored.Model.Meshes.First(m=>m.LodIndex==0).TransformIndex+1;
var lua = $"-- HD2-Addon: {addon}\nlocal unitHex='{unit:x16}'\nlocal nodeCount={hashes.Count}\nlocal meshNode={meshNode}\n"+
    $"local buildVersion='{version}'\nlocal nodes={{"+string.Join(",",nodes.Select(n=>$"{n.Key}={n.Value}"))+"}\n"+
    Script("motion.lua")+"\n"+bankLua+voiceScript+"\n"+
    HuddlePort.Build(Script("huddle.lua"))+"\n"+Script("guide_targets.lua")+"\nscout.diagnostic="+(scout ? "true" : "false")+"\n"+Script("runtime.lua")+"\n";
var seed = LuaAddonPatchBuilder.Write(Path.Combine(stage,"seed"),addon,lua,withGpuResources:true);
var written = await new PatchArchiveWriter().WriteAsync(seed,Path.Combine(stage,"base"),[],entries.Values);
var toc=written.TocFilePath;
if (profile!="Native")
{
    var options=profile=="Anime" ? new AnimeCelSettings(new HashSet<ulong>{materials[eye]}) : null;
    var outputs=await IasStandardConverter.ApplyAnimeRenderingAsync([toc],args[1],stage,ct,options);
    toc=outputs[toc];
}
var scanner = new PatchTocScanner();
var payloads = new PatchEntryPayloadReader();
var files = await scanner.ScanEntriesAsync(toc,ct);
var script = await payloads.ReadPayloadAsync(files.Single(e=>e.AssetKey.FileId==StingrayHash.Murmur64A(addon)),ct);
if (!script.TocData.AsSpan(8).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(lua)))
    throw new InvalidDataException("Lua round trip");
var payload = await payloads.ReadPayloadAsync(files.Single(e=>e.AssetKey==keyUnit),ct);
var read = new UnitMeshReader().Read(payload.TocData,payload.GpuResourceData,unitFileId:unit);
if (read.TransformInfo.Entries[0]!=new UnitTransformEntry(0,0) ||
    read.TransformInfo.Entries.Where((e,i)=>i>0 && e.ParentIndex>=i).Any() ||
    read.Meshes.Any(m=>read.TransformInfo.Entries[(int)m.TransformIndex].ParentIndex!=0))
    throw new InvalidDataException("Scene mesh detached from the moving root");
var outfit = await AnimeTone.BindPreviewAsync([toc],ct,requireTone:profile!="Native") ?? throw new InvalidDataException("Preview");
if ((AnimeTone.Read(outfit,ct)==null)!=(profile=="Native")) throw new InvalidDataException("Unexpected shader");
var preview = await IasStandardConverter.ReadEditorModelAsync(outfit,ct);
var images = await IasStandardConverter.ReadPreviewTexturesAsync(outfit,preview,args[1],ct);
await IasStandardConverter.VerifyPublishedMaterialsAsync(files,args[1],ct);
var used = new HashSet<int>();
var export = new
{
    nodes = nodes.ToDictionary(n=>n.Key,n=>n.Value-1),
    bones = read.TransformInfo.Entries.Select((e,i)=>new {
        parent=(int)e.ParentIndex,position=read.TransformInfo.Matrices[i].Values.Skip(12).Take(3)
    }),
    meshes = preview.Meshes.Select(mesh=>new {
        mat=mesh.MaterialId.ToString("x16"),
        points=mesh.Points.Select(v=>new[]{v.X,v.Y,v.Z}),indices=mesh.Indices,
        uv=mesh.TextureCoordinates.Select(p=>new[]{p.U,p.V}),
        weights=Enumerable.Range(0,mesh.Points.Length).Select(i=>
        {
            var w=IasStandardConverter.ReadPreviewWeights(mesh,i);
            if (Math.Abs(w.Sum(p=>p.Weight)-1)>.01) throw new InvalidDataException("Bad weight sum");
            foreach (var (slot,weight) in w) if (weight>0) used.Add(slot);
            return w.Select(p=>new {slot=p.Slot,weight=p.Weight});
        })
    })
};
File.WriteAllText(Path.Combine(stage,"mesh.json"),JsonSerializer.Serialize(export));
foreach (var id in materials.Values)
{
    var image=images[id];
    File.WriteAllBytes(Path.Combine(stage,$"{id:x16}-{image.Width}-{image.Height}.bgra"),image.Bgra);
    Console.WriteLine($"{id:x16} {image.Width}x{image.Height}");
    if (image.Width<4 || image.Bgra.Length!=image.Width*image.Height*4 || image.ColorId==0)
        throw new InvalidDataException("Missing albedo");
}
foreach (var name in nodes.Keys)
{
    var slot = nodes[name]-1;
    if (name.StartsWith("fx_",StringComparison.Ordinal) &&
        (read.TransformInfo.Entries[slot].ParentIndex!=0 || !used.Contains(slot)))
        throw new InvalidDataException("Detached effect: "+name);
    if (read.TransformInfo.Entries[slot].ParentIndex>=slot) throw new InvalidDataException("bad parent: "+name);
    if (name.StartsWith("face_",StringComparison.Ordinal) && read.TransformInfo.Entries[slot].ParentIndex!=nodes["head"]-1)
        throw new InvalidDataException("Detached expression: "+name);
    if (name.StartsWith("face_",StringComparison.Ordinal) || name.EndsWith("Hip") || name.EndsWith("Knee") || name.EndsWith("Foot") || name.EndsWith("Arm"))
        if (!used.Contains(slot)) throw new InvalidDataException("Unweighted limb: "+name);
}
var outward = sections.SelectMany(s=>s.Triangles).Count(t=>Vec3.Dot(
    Vec3.Cross(vertices[t.B].Position-vertices[t.A].Position,vertices[t.C].Position-vertices[t.A].Position),
    vertices[t.A].Normal)>0);
Console.WriteLine($"outward={outward} height={preview.Height} root={root:x8}");
Console.WriteLine($"Unit {unit:x16}, nodes {hashes.Count}, materials {string.Join(",",read.Materials.Select(m=>m.MaterialId.ToString("x16")))}");
if (!hashes.SequenceEqual(read.TransformNameHashes) || !materials.Values.All(id=>read.Materials.Any(m=>m.MaterialId==id))
    || !read.RawMeshData.Any(m=>m.LodIndex==0 && m.Triangles.Count==sections.Sum(s=>s.Triangles.Count)))
    throw new InvalidDataException("Unit round trip");
var manifest = new {Version=1,Guid="f59e4ca0-820f-4f2f-9307-528d51e94b39",Name="伊埃斯 · Eous Companion · "+profile,
    ModVersion=version,Description=$"HUDdle 0.9.3 (rosensterner) 本地移植测试版。默认 F8 召唤，F9 切换带路。自动寻路时释放 F9。寻路需要 Data Hub。ESC → MDL3.6 设置可实时调整，另附 INI。{dependency}。三版只装一个。模型来自德福的 MMD 邦布。含原声片段及合成拟声，仅供本地测试。",
    IconPath="icon.png"};
var path = Path.Combine(stage,$"Eous-v{manifest.ModVersion}-{profile}.zip");
using (var zip=ZipFile.Open(path,ZipArchiveMode.Create))
{
    using (var stream=zip.CreateEntry("manifest.json").Open()) JsonSerializer.Serialize(stream,manifest);
    zip.CreateEntryFromFile(args[7],"icon.png");
    foreach(var file in new[]{"EousSettings.ini","使用说明.txt"})
        zip.CreateEntryFromFile(Path.Combine(AppContext.BaseDirectory,file),file);
    foreach(var suffix in new[]{"",".gpu_resources",".stream"})
    {
        var name=Path.GetFileName(toc)+suffix;
        if (suffix==".stream" && !File.Exists(toc+suffix)) zip.CreateEntry(name);
        else zip.CreateEntryFromFile(toc+suffix,name);
    }
}
var importer = new Library.ArchiveObjectTreeImporter(new Library.ObjectTreeImporter(new Library.PatchFileNameParser()));
var tree = await importer.ImportArchiveAsync(path,ct);
if (tree.Nodes.Values.Sum(n=>n.PatchGroups.Count)!=1)
    throw new InvalidDataException("Unexpected imported patch group count");
Console.WriteLine($"Archive import: {tree.Nodes.Count} nodes, 1 patch group");
Console.WriteLine(path);
