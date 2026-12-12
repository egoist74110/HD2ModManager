using System.IO.Compression;
using System.Text.Json;
using Xunit;
using static IasLegacyRoleCompatibility;

namespace HD2ModCore.Tests;

public sealed class IasLegacyRoleCompatibilityTests : IDisposable
{
	private const string Worker200 = "09FAC486139D24B81B2916EBD3A33A073F4A4785EDD4D0D68B8654B3EF2C5752";
	private const string Worker202 = "77181BC27AEEEF05B301ADB85FA8ECE3D8FAFF36DDEE32ED96F0D534B1BFF126";
	private const string Wendy = "f24765287b544ae3bac28f3c302251f1";
	private const string Milfy = "deca3070d87752dc9f291677f680b2c7";
	private const string ConvertAnchor = "if __name__=='__main__':\n";
	private const string LayersAnchor = "if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):";
	private readonly string _root = Directory.CreateTempSubdirectory("ias-anchors-").FullName;
	private string WorkerPath => Path.Combine(_root, "Assets", "Patch", "Worker.zip");

	private const string HostPath = "converter/native_menu_host.py";
	private const string AllocatorPath = "converter/allocate.py";
	private const string Host = """
		def active_nodes(target,d,gpu,m,groups,pal,palette, *, positive_nodes=None, edit_weights=None):
		    src=positions(d,u(d,92))[u(d,m+60)]
		    off=0;fields={}
		    sizes={0:4,1:8,2:12,3:16,4:4,30:4,28:4,35:8,33:4}
		    for j in range(u(d,src+328)):
		        ty,fmt,idx=st.unpack_from('<3I',d,src+8+j*20)
		        if fmt not in sizes or (ty in (6,7) and (idx or ty in fields)):
		            raise ValueError(f'网格 {target} 不支持的顶点字段 {ty}/{fmt}/{idx}')
		    idx=np.ndarray((nv,4),dtype='u1',buffer=gpu,offset=v+fields[6][1],strides=(stride,1))
		    scalar=fields[7][0]==0
		    wt=np.ndarray((nv,1 if scalar else 4),dtype='<f4' if scalar else '<f2',buffer=gpu,offset=v+fields[7][1],strides=(stride,4 if scalar else 2))
		        mapping=draw_palette(palette,group)
		        used=used.astype('i8')+vo
		        w=wt[used]
		        if not np.isfinite(w).all() or (w<0).any():raise ValueError(f'分组 {group} 含非法权重')
		        if not scalar and not (w>0).any(axis=1).all():
		            raise ValueError(f'分组 {group} 含无有效骨骼权重的顶点')
		            edit_weights(wt,used,w)
		        self.key=key;self.d=d;self.gpu=bytearray(gpu)
		        lod=d[u(d,48):tf];gs=positions(lod,0);newmeshes=list(range(self.oldmesh,len(self.meshes)))
		        if len(gs)==1: raw+=expand_lod(lod,newmeshes)
		        else:
		            chunks=[];draw_groups=0
		            assert draw_groups==1
		""";
	private const string Allocator = """
		            def preview(h,targets):
		                host=Host(namespace,h,*read_stock(arc,h),draw_cache=draw_cache)
		                    try:preview(h,targets);cache[key]=True
		                    except PreviewCapacityError as exc:
		""";
	private const string Ordinary = "        gpu = bytearray(gpu)\n        units[uid] = main,stream,gpu";

	[Theory]
	[InlineData("unrelated", true, true, true)]
	[InlineData("idx or ty in fields", false, true, true)]
	[InlineData("assert draw_groups==1", true, false, true)]
	[InlineData("含无有效骨骼权重的顶点", true, true, false)]
	[InlineData("gpu = bytearray(gpu)", true, true, false)]
	[InlineData("self.d=d", true, false, true)]
	[InlineData("wt=np.ndarray", true, true, false)]
	[InlineData("except PreviewCapacityError", true, false, true)]
	public void SharedFixesFollowIndependentCodePaths(string change, bool vertex, bool lod, bool skin)
	{
		string Update(string text) => text.Replace(change, "changed").ReplaceLineEndings("\r\n");
		WriteZip(WorkerPath, (HostPath, Update(Host)), (AllocatorPath, Update(Allocator)),
			("ordinary.py", Update(Ordinary)), ("unrelated.txt", Guid.NewGuid().ToString()));
		var original = File.ReadAllBytes(WorkerPath);
		var staged = Assert.IsType<StagedWorker>(Stage(_root, null, _root, Assert.Fail, repairSkin: true));
		Assert.Equal(Adaptation.None, staged.Role);
		using var zip = ZipFile.OpenRead(Path.Combine(staged.Directory, "Assets", "Patch", "Worker.zip"));
		using var menu = new StreamReader(zip.GetEntry(HostPath)!.Open());
		using var allocation = new StreamReader(zip.GetEntry(AllocatorPath)!.Open());
		var script = menu.ReadToEnd();
		var allocator = allocation.ReadToEnd();
		Assert.Equal(vertex, script.Contains("return set(pal)"));
		Assert.Equal(skin, script.Contains("wt[used[empty],0]=1"));
		Assert.Equal(lod, allocator.Contains("read_u32(stock,start)==0"));
		Assert.Equal(lod, allocator.Contains("except EmptyPreviewLod:"));
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	[Fact]
	public void AmbiguousPreviewMarkerAndMissingAllocatorDoNotStageOrEnableRepairOnFirstAttempt()
	{
		WriteZip(WorkerPath, (HostPath, Host + "\n    off=0;fields={}"), ("ordinary.py", Ordinary));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string,string>();
		var messages = new List<string>();
		ApplySharedEdits(archive, scripts, false, messages.Add);
		Assert.Empty(scripts);
		Assert.Equal(2, messages.Count);
		Assert.All(messages, message => Assert.Contains("跳过", message));
	}

	[Theory]
	[InlineData(Worker200, Adaptation.AiriLegacy, Adaptation.Milfy)]
	[InlineData(Worker202, Adaptation.AiriColorChoice, Adaptation.None)]
	[InlineData("unknown", Adaptation.AiriColorChoice, Adaptation.None)]
	public void SelectsProfileFromCompanionAndKnownHashes(string hash, object airi, object milfy)
	{
		Assert.Equal(airi, FindAdaptation(AiriGroup, hash));
		Assert.Equal(milfy, FindAdaptation(Milfy, hash));
		Assert.Equal(Adaptation.Wendy, FindAdaptation(Wendy, hash));
		Assert.Equal(Adaptation.None, FindAdaptation("another role", hash));
	}

	[Theory]
	[InlineData(AiriGroup, "convert.py", ConvertAnchor, "configure_airi")]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, "is_wendy_patch_override")]
	public void UnknownWorkerWithUniqueAnchorStagesOnlyRequiredScript(string group, string file, string anchor, string hook)
	{
		const string menu = "        base=self.oldnodes+len(self.newnodes)\r\n" +
			"        assert not self.used.intersection(names) and len(names)==len(set(names))\r\n" +
			"        self.used.update(names);self.newnodes.extend(names)\r\n";
		WriteZip(WorkerPath, (file, anchor.ReplaceLineEndings("\r\n")), ("converter/native_menu_host.py", menu));
		var original = File.ReadAllBytes(WorkerPath);
		var staged = Assert.IsType<StagedWorker>(Stage(_root, Companion(group), _root, message => Assert.Fail(message)));
		Assert.Equal(group == AiriGroup ? Adaptation.AiriColorChoice : Adaptation.Wendy, staged.Role);
		using var worker = ZipFile.OpenRead(Path.Combine(staged.Directory, "Assets", "Patch", "Worker.zip"));
		using var script = new StreamReader(worker.GetEntry(file)!.Open());
		using var menuScript = new StreamReader(worker.GetEntry("converter/native_menu_host.py")!.Open());
		Assert.Contains(hook, script.ReadToEnd());
		Assert.Equal(menu, menuScript.ReadToEnd());
		Assert.NotNull(worker.GetEntry("hd2mm_legacy_roles.py"));
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	[Theory]
	[InlineData(AiriGroup, "convert.py", ConvertAnchor, 0)]
	[InlineData(AiriGroup, "convert.py", ConvertAnchor, 2)]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, 0)]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, 2)]
	[InlineData(Wendy, "converter/material_layers.py", LayersAnchor, -1)]
	public void MissingOrDuplicateAnchorLeavesTheOfficialConverterUntouched(string group, string file, string anchor, int count)
	{
		if (count < 0) WriteZip(WorkerPath, ("other.py", anchor));
		else WriteZip(WorkerPath, (file, string.Concat(Enumerable.Repeat(anchor + "\n", count))));
		var original = File.ReadAllBytes(WorkerPath);
		var warnings = new List<string>();
		Assert.Null(Stage(_root, Companion(group), _root, warnings.Add));
		var warning = Assert.Single(warnings);
		Assert.Contains(file, warning);
		Assert.Contains(anchor.Trim(), warning);
		Assert.Contains(count < 0 ? "文件匹配 0 次" : count == 0 ? "缺失" : "重复", warning);
		Assert.False(Directory.Exists(Path.Combine(_root, "legacy-role")));
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	[Fact]
	public void MissingWorkerReturnsDiagnosticWithoutStaging()
	{
		var warnings = new List<string>();
		Assert.Null(Stage(_root, Companion(AiriGroup), _root, warnings.Add));
		Assert.Contains("Assets/Patch/Worker.zip", Assert.Single(warnings));
		Assert.False(Directory.Exists(Path.Combine(_root, "legacy-role")));
	}

	private string Companion(string group)
	{
		var path = Path.Combine(_root, "companion.zip");
		WriteZip(path, ("mod_group.json", JsonSerializer.Serialize(new { id = group })));
		return path;
	}

	private static void WriteZip(string path, params (string Name, string Contents)[] entries)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
		foreach (var (name, contents) in entries)
		{
			using var writer = new StreamWriter(zip.CreateEntry(name).Open());
			writer.Write(contents);
		}
	}

	public void Dispose() => Directory.Delete(_root, recursive: true);
}
