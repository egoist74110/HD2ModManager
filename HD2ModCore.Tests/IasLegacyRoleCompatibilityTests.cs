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
	private const string BankReader = """
		def read_skin(target,d,gpu,m,groups,pal,palette, *, positive_nodes=None, edit_weights=None, helper=False):
		    src=0
		    off=0;indices={};weights=None;position=None
		    sizes={24:16,28:4,35:8}
		    for j in range(u(d,src+328)):
		        ty,fmt,idx=st.unpack_from('<3I',d,src+8+j*20)
		        if (fmt not in sizes or
		                (ty==6 and (idx in indices or fmt!={0:28,1:28,2:24}.get(idx))) or
		                (ty==7 and (weights is not None or idx or fmt not in (0,29,33,35)))):
		            raise ValueError(f'网格 {target} 不支持的顶点字段 {ty}/{fmt}/{idx}')
		        if ty==6:indices[idx]=off
		        if ty==7:weights=fmt,off
		        off+=sizes[fmt]
		    return indices
		    if True:
		        banks=[np.ndarray((nv,4),dtype='u1',buffer=gpu,offset=v+indices[i],strides=(stride,1))
		               for i in (0,1) if i in indices]
		""";

	[Theory]
	[InlineData("unrelated", true)]
	[InlineData("2:24", false)]
	[InlineData("for i in (0,1)", false)]
	[InlineData("duplicate", false)]
	public void BankReaderRequiresUniqueRejectionAndUnchangedConsumer(string change, bool expected)
	{
		var source = change == "duplicate" ? BankReader + "\n" + BankReader : BankReader.Replace(change, "changed");
		WriteZip(WorkerPath, (HostPath, source), ("unrelated", "new content"));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string, string>();
		ApplySharedEdits(archive, scripts, false, _ => { });
		Assert.Equal(expected, scripts.ContainsKey(HostPath));
	}

	[PythonFact]
	public async Task OnlyExactCopiesOfSecondBankAreAccepted()
	{
		WriteZip(WorkerPath, (HostPath, BankReader));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string, string>();
		ApplySharedEdits(archive, scripts, false, _ => { });
		var file = Path.Combine(_root, "banks.py");
		File.WriteAllText(file, scripts[HostPath] + "\n" + """
			import struct as st
			def u(d,p):return st.unpack_from('<I',d,p)[0]
			class np:
			    def array_equal(a,b):return a==b
			    class ndarray:
			        def __init__(self,shape,dtype,buffer,offset,strides):
			            self.rows=[st.unpack_from('<3I',buffer,offset+i*strides[0]) for i in range(shape[0])]
			        def __getitem__(self,key):return [row[key[1]] for row in self.rows[key[0]]]
			def check(last,fmt=28,step=20):
			    d=bytearray(448)
			    for i,f in enumerate([(7,35,0),(6,28,0),(6,28,1),(6,fmt,2)]):
			        st.pack_into('<3I',d,8+20*i,*f)
			    st.pack_into('<I',d,328,4)
			    st.pack_into('<2I',d,352,2,step)
			    st.pack_into('<2I',d,416,0,40)
			    gpu=st.pack('<10I',0,0,1,2,2,0,0,3,4,last)
			    try:return read_skin('test',d,gpu,None,None,None,None)
			    except ValueError:return None
			assert check(4)=={0:8,1:12,2:16}
			assert check(5) is None and check(4,step=21) is None
			assert check(5,fmt=24)=={0:8,1:12,2:16}
			""");
		using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Python!)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, ArgumentList = { "-I", file }
		})!;
		var errors = await process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();
		Assert.True(process.ExitCode == 0, errors);
	}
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
		        fields[ty]=fmt,off;off+=sizes[fmt]
		    if fields.get(6,(None,))[0]!=28 or fields.get(7,(None,))[0] not in (0,35):
		        raise ValueError(f'网格 {target} 无法识别骨骼索引与权重格式 {fields.get(6)} / {fields.get(7)}')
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

	private const string FastPath = """
		class PreviewHostsUnavailable(ValueError):
		    pass
		def build_hosts(stock,host_id):
		    namespace,archive,key='ns','arc','key'
		    variants={key:['first','second']}
		    def read_stock(a,h):return stock,None
		    if True:
		        if True:
		            if True:
		                host = Host(namespace, host_id, *read_stock(archive,host_id))
		                for target in sorted(variants[key]):
		                    host.append(target)
		                unit, gpu, info = host.finish()
		                return info
		""";
	private const string Exporter = """
		        try:
		            out,native=build_hosts(job['namespace'],model,routes,archives,stock_catalog,original,donor)
		        except (PreviewHostsUnavailable,PreviewCapacityError):
		            from allocate import allocate
		            out,native=allocate(job['namespace'],model,routes,archives,stock_catalog,original,donor,verify_shared)
		""";
	private const string FastPathName = "converter/rc64_model.py";

	[Theory]
	[InlineData("unrelated", true)]
	[InlineData("duplicate", false)]
	[InlineData("upstream-fixed", false)]
	[InlineData("assert draw_groups==1", false)]
	[InlineData("except PreviewCapacityError", false)]
	[InlineData("except (PreviewHostsUnavailable,PreviewCapacityError)", false)]
	[InlineData("host.finish()", false)]
	[InlineData("out,native=allocate", false)]
	public void ExclusiveHostRequiresIntactFallbackAndUniqueAnchors(string change, bool expected)
	{
		string Update(string source) => source.Replace(change, "changed").ReplaceLineEndings("\r\n");
		var direct = change switch
		{
			"duplicate" => FastPath + "\n" + FastPath,
			"upstream-fixed" => FastPath.Replace("                for target",
				"                if not host.has_lod(): raise PreviewHostsUnavailable()\n                for target"),
			_ => FastPath + "\n# unrelated"
		};
		WriteZip(WorkerPath, (HostPath, Update(Host)), (AllocatorPath, Update(Allocator)),
			(FastPathName, Update(direct)), ("converter/export_appearance.py", Update(Exporter)));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string, string>();
		ApplySharedEdits(archive, scripts, false, _ => { });
		Assert.Equal(expected, scripts.ContainsKey(FastPathName));
		Assert.Contains("return set(pal)", scripts[HostPath]);
	}

	[PythonFact]
	public async Task EmptyExclusiveHostReturnsToAllocatorWithoutChangingValidHosts()
	{
		WriteZip(WorkerPath, (HostPath, Host), (AllocatorPath, Allocator), (FastPathName, FastPath),
			("converter/export_appearance.py", Exporter));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string, string>();
		ApplySharedEdits(archive, scripts, false, _ => { });
		var file = Path.Combine(_root, "exclusive.py");
		File.WriteAllText(file, scripts[FastPathName] + "\n" + """
			import sys, struct
			sys.modules['native_menu_host']=sys.modules[__name__]
			def u(data,offset):return struct.unpack_from('<I',data,offset)[0]
			class Host:
			    def __init__(self,namespace,host_id,stock,gpu):
			        self.d=stock
			        self.parts=[]
			    def append(self,part):self.parts.append(part)
			    def finish(self):return None,None,self.parts
			for offset in (64,128):
			    stock=bytearray(200)
			    struct.pack_into('<II',stock,48,offset,192)
			    try:build_hosts(stock,str(offset))
			    except PreviewHostsUnavailable:pass
			    else:raise AssertionError('empty LOD accepted')
			    for count in (1,2):
			        struct.pack_into('<I',stock,offset,count)
			        assert build_hosts(stock,'normal')==['first','second']
			""");
		using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Python!)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, ArgumentList = { "-I", "-X", "utf8", file }
		})!;
		var errors = await process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();
		Assert.True(process.ExitCode == 0, errors);
	}

	[Theory]
	[InlineData("unrelated", true, true, true)]
	[InlineData("idx or ty in fields", false, true, true)]
	[InlineData("not in (0,35)", true, true, true)]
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
		Assert.Equal(vertex && change != "not in (0,35)", script.Contains("layout[-2] in ((7,29,0),(7,33,0))"));
		Assert.Equal(skin, script.Contains("wt[used[empty],0]=1"));
		Assert.Equal(lod, allocator.Contains("read_u32(stock,start)==0"));
		Assert.Equal(lod, allocator.Contains("except EmptyPreviewLod:"));
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	private static string? Python => Environment.GetEnvironmentVariable("HD2_IAS_TEST_PYTHON") ??
		(Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
			.Where(dir => Path.IsPathFullyQualified(dir) && !dir.EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase))
			.Select(dir => Path.Combine(dir, OperatingSystem.IsWindows() ? "python.exe" : "python3"))
			.FirstOrDefault(File.Exists);

	private sealed class PythonFactAttribute : FactAttribute
	{
		public PythonFactAttribute()
		{
			if (Python is null) Skip = "需要 Python 3，可设置 HD2_IAS_TEST_PYTHON。";
		}
	}

	[PythonFact]
	public async Task ExtendedPreviewChecksLayoutStrideAndReadOnlyContext()
	{
		// Run the actual staged branch without importing the game runtime or numpy.
		WriteZip(WorkerPath, (HostPath, Host));
		var staged = Assert.IsType<StagedWorker>(Stage(_root, null, _root, Assert.Fail));
		using var zip = ZipFile.OpenRead(Path.Combine(staged.Directory, "Assets", "Patch", "Worker.zip"));
		using var menu = new StreamReader(zip.GetEntry(HostPath)!.Open());
		var script = menu.ReadToEnd().Split("    off=0;fields={}")[0];
		var file = Path.Combine(_root, "preview.py");
		File.WriteAllText(file, script + """
			    return None

			import struct as st
			def positions(data, offset): return [128]
			def u(data, offset): return st.unpack_from('<I',data,offset)[0]
			def preview(fields, stride, **kwargs):
			    data=bytearray(512)
			    st.pack_into('<I',data,128+328,len(fields))
			    st.pack_into('<I',data,128+356,stride)
			    for j,field in enumerate(fields):
			        st.pack_into('<3I',data,128+8+j*20,*field)
			    return active_nodes(None,data,None,0,None,[2,5,2],None,**kwargs)

			base=[(0,2,0),(1,30,0),(4,33,0)]
			tail=[(6,28,0),(6,28,1),(6,24,2)]
			import itertools
			for color,uv,weight in itertools.product([False,True],range(1,5),[0,29,33,35]):
			    prefix=([(5,4,0)] if color else [])+base+[(4,33,i) for i in range(1,uv)]
			    stride=44+4*(color+uv+(weight==35))
			    fields=prefix+[(7,weight,0)]+tail
			    assert preview(fields,stride)=={2,5}
			    assert preview(fields,stride+4) is None
			    assert preview(fields,stride,edit_weights=True) is None
			    assert preview(fields,stride,positive_nodes=set()) is None
			    assert preview(fields[:-1]+[(6,24,3)],stride) is None
			    assert preview(prefix+[(7,99,0)]+tail,stride) is None
			    rebuilt=[(ty,1 if ty==4 else fmt,idx) for ty,fmt,idx in fields[:-1]]+[(6,28,2)]
			    rebuilt_stride=stride+4*uv-12
			    assert preview(rebuilt,rebuilt_stride)=={2,5}
			    assert preview(rebuilt,rebuilt_stride+4) is None
			    assert preview(rebuilt,rebuilt_stride,edit_weights=True) is None
			    assert preview(fields[:-1]+[(6,28,2)],stride) is None
			    single=fields[:-2]
			    expected={2,5} if weight in (29,33) else None
			    assert preview(single,stride-20)==expected
			    assert preview(single,stride-16) is None
			    assert preview(single,stride-20,edit_weights=True) is None
			    assert preview(single,stride-20,positive_nodes=set()) is None
			    assert preview(single[:-1]+[(6,28,1)],stride-20) is None

			# Optional local coverage against every indexed game layout, including future additions.
			import json,os,pathlib,sqlite3
			if os.getenv('HD2_IAS_LAYOUT_INDEX'):
			    uri=pathlib.Path(os.environ['HD2_IAS_LAYOUT_INDEX']).resolve().as_uri()+'?mode=ro'
			    db=sqlite3.connect(uri,uri=True)
			    rows=db.execute('select distinct vertex_stride,components_json from game_data_stream_layouts where is_skinned=1').fetchall()
			    assert rows
			    for stride,raw in rows:
			        fields=[(f['Type'],f['Format'],f['Index']) for f in json.loads(raw)]
			        native=fields[-2:] in ([(7,0,0),(6,28,0)],[(7,35,0),(6,28,0)])
			        assert preview(fields,stride)==(None if native else {2,5}), (stride,fields)
			    db.close()
			""");
		using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Python!)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, ArgumentList = { "-I", file }
		})!;
		var errors = await process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();
		Assert.True(process.ExitCode == 0, errors);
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
		Assert.Equal(5, messages.Count);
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
