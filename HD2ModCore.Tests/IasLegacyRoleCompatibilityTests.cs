using System.IO.Compression;
using System.Text.Json;
using HD2ModCore.Ias;
using Xunit;
using static IasLegacyRoleCompatibility;

namespace HD2ModCore.Tests;

public sealed class IasLegacyRoleCompatibilityTests : IDisposable
{
	private readonly string _root = Directory.CreateTempSubdirectory("ias-anchors-").FullName;
	private string WorkerPath => Path.Combine(_root, "Assets", "Patch", "Worker.zip");

	[Theory]
	[InlineData("unrelated", true)]
	[InlineData("duplicate", false)]
	[InlineData("layout", false)]
	[InlineData("compiler", false)]
	public void BlinkShaderAndPackedNormalMustChangeTogether(string variant, bool expected)
	{
		const string sdk = "converter/sdk_morph.py", native = "converter/native_morph_companion.py";
		const string caller = """
			                control = dict(zip(sorted(active), names))
			                    material, _ = native._native_material(original, mid, alias, path, device, cache, names)
			                result, _ = native._extend_unit(uid, unit, source, bindings, sorted(active), private, len(names))
			""";
		const string shader = """
			def helper_source(slot, offsets):
			 float4 uv0:TEXCOORD0;float4 uv1:TEXCOORD1;float4 uv2:TEXCOORD2;
			    return (source.replace('SLOT', str(slot)).replace('DECLS', declarations)
			def inject(code, offsets, validator):
			    texcoords = range(3 + payload_vectors(len(offsets)))
			    helper = compile_hlsl(helper_source(slot, offsets), target='vs_5_0')
			def _native_material(source, original_id, private_id, namespace, validator, shader_cache, controls=CONTROL_NAMES):
			            key = sha(stage['code']), tuple(configuration['weight_offsets'])
			                shader_cache[key] = inject(stage['code'], configuration['weight_offsets'], validator)
			def _extend_unit(uid, source, target, bindings, channel_ids, material_map, capacity, *, view_slots=None):
			    normal_offset = capacity * 12
			                struct.pack_into('<I', local, vertex * payload_size + normal_offset + slot * 4, packed)
			                merged[dst+28+uv*16:dst+36+uv*16] = payload[p+uv*8:p+8+uv*8]
			            merged[dst+80:dst + stride] = payload[p+24:p + payload_size]
			""";
		var source = variant switch
		{
			"duplicate" => shader + "\ndef inject(code, offsets, validator):",
			"layout" => shader.Replace("capacity * 12", "capacity * 16"),
			_ => "# unrelated change\n" + shader,
		};
		WriteZip(WorkerPath, (sdk, variant == "compiler" ? caller.Replace("private,", "other,") : caller), (native, source));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string, string>();
		StageBlinkInputs(archive, scripts, _ => { });
		Assert.Equal(expected, scripts.ContainsKey(sdk));
		Assert.Equal(expected, scripts.ContainsKey(native));
		if (!expected) return;
		Assert.Contains("compact = set(active) == {'75ac7d3ba2096ebcf0d0be8be60c2d3a'}", scripts[sdk]);
		Assert.Equal(2, scripts[sdk].Split("compact_blink=compact)").Length - 1);
		Assert.Contains("merged[dst+48:dst+52]", scripts[native]);
		Assert.Contains("delta(i.uv1.w,base)", scripts[native]);
		Assert.Contains("tuple(configuration['weight_offsets']), compact_blink", scripts[native]);
	}

	[Theory]
	[InlineData("unrelated", true)]
	[InlineData("duplicate", false)]
	[InlineData("changed", false)]
	[InlineData("fixed", false)]
	public void BlinkDefaultsOnlyChangeForRecognizedCompiler(string variant, bool expected)
	{
		const string path = "converter/sdk_morph.py";
		const string declaration = """
			    declaration = dict(version=3, backend='native_vertex_morph_v1', native_face_preserved=True,
			                       profiles=profiles, channels=list(channels.values()),
			                       blink=eyes[0] if len(eyes) == 1 else False,
			                       automatic_default=False, idle_automatic_default=False)
			""";
		var source = variant switch
		{
			"duplicate" => declaration + "\n" + declaration,
			"changed" => declaration.Replace("eyes[0]", "other"),
			"fixed" => declaration.Replace("default=False", "default=True"),
			_ => "# new feature\n" + declaration,
		};
		WriteZip(WorkerPath, (path, source));
		using var archive = ZipFile.OpenRead(WorkerPath);
		var scripts = new Dictionary<string, string>();
		ApplySharedEdits(archive, scripts, false, _ => { });
		Assert.Equal(expected, scripts.ContainsKey(path));
		if (expected)
		{
			var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
				"HD2ModManager/KKBP/Eye Closed"u8))[..32].ToLowerInvariant();
			Assert.Contains($"automatic_default=len(eyes) == 1 and eyes[0] == '{id}'", scripts[path]);
		}
	}

	[Fact]
	public void GaitGuardRequiresUniqueHipRelativeWriteAndFallback()
	{
		const string source = """
			    if gait and not {'hips','r_thigh','l_thigh','r_knee','l_knee','r_foot','l_foot'} <= set(gait):
			        raise ValueError('incomplete authored gait rig')
			    descriptor = dict(schema=1, rig='legacy' if pose_rest is None else 'pose164',
			                      model=model, routes=routes, operations=operations, profiles=profiles,
			                      nativeMenu=native_menu, GAIT_RIG=gait or {}, authorGrips=author_grips or {})
			""";
		const string runtime = """
			        if not binding or not rest.right then return {} end
			    if #p.links>0 and calibratedGait.hips then
			            out[thigh]=toQ(mul(inv(hip),qt));out[knee]=toQ(mul(inv(qt),qk));out[foot]=toQ(mul(inv(qk),qf))
			        local q=gait[b.name] or cache.relative[key]
			        U.set_local_rotation(u,b.node,q)
			""";
		var result = GuardGait("# unrelated\n" + source, runtime + "\n-- unrelated");
		Assert.NotNull(result);
		Assert.Contains("needs_parent_mapping", result);
		Assert.Null(GuardGait(result, runtime));
		Assert.Null(GuardGait(source, runtime.Replace("inv(hip)", "inv(parent)")));
		Assert.Null(GuardGait(source, runtime.Replace("calibratedGait.hips", "true")));
		Assert.Null(GuardGait(source, runtime + "\n" + runtime));
		Assert.Null(GuardGait(source + "\n" + source, runtime));
	}

	[Theory]
	[InlineData("model", "overlay", true, true, true)]
	[InlineData("1", "2", true, true, true)]
	[InlineData("0", "1", false, true, false)]
	[InlineData("0", "1", true, false, false)]
	[InlineData("0", "0", true, true, false)]
	public async Task ReadyOptionsRequireOfficialConfirmation(string first, string second, bool host, bool combined, bool expected)
	{
		File.WriteAllText(Path.Combine(_root, "manifest.json"), """{"Options":[{},{}],"other":1}""");
		IasConversionOption[] options = [new(first, "A", []), new(second, "B", [])];
		var calls = new List<string[]>();
		Assert.Equal(expected, await IsReadySelectionAsync(_root, options, keys =>
		{
			calls.Add(keys);
			return Task.FromResult<string?>((keys.Length == 1 ? host : combined) ? "ready" : "ordinary");
		}, Assert.Fail));
		Assert.Equal(first == second ? 0 : host ? 2 : 1, calls.Count);
		if (calls.Count == 2) Assert.Equal(new[] { first, second }, calls[1]);
	}

	[Theory]
	[InlineData("0", "1", "ready", "ready", true)]
	[InlineData("shared", "body", "ready", "ready", true)]
	[InlineData("a", "b", "ordinary", "ready", false)]
	[InlineData("a", "b", "ready", "unsupported", false)]
	[InlineData("a", "b", null, "ready", false)]
	public async Task PrerequisiteBeforeModelRequiresBothConfirmations(string first, string second,
		string? model, string combined, bool expected)
	{
		IasConversionOption[] options = [new(first, "A", []), new(second, "B", [])];
		Assert.Equal(expected, await IsReadySelectionAsync(_root, options, keys =>
			Task.FromResult<string?>(keys.SequenceEqual([first, second]) ? combined :
				keys.SequenceEqual([second]) ? model : "unsupported"), Assert.Fail));
	}

	[Fact]
	public async Task ProbePreservesConflictsAndInspectorFailures()
	{
		IasConversionOption[] options = [new("0", "A", []), new("1", "B", [])];
		var warnings = new List<string>();
		Assert.False(await IsReadySelectionAsync(_root, options, _ => throw new MissingMethodException(), warnings.Add));
		Assert.Single(warnings);
		options[1] = new("1", "B", ["0"]);
		Assert.False(await IsReadySelectionAsync(_root, options, _ => throw new InvalidOperationException(), Assert.Fail));
	}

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
	[Fact]
	public void OrdinaryVariantsRequireUniqueNativeBindingAndRouteLogic()
	{
		var source = """
			    guid = uuid.uuid5(uuid.NAMESPACE_URL,'hd2/ordinary/'+archive.selected_identity(identity))
			        corrected += normalize_half_weights(buffer, used, weights)
			        mesh_cache[key], attachment_nodes[key] = skin_nodes(key, main, gpu, hashes, parents,
			                                                            helpers, correct_draw)
			            put(records,(BONES,bid),(make_bones(main,known,[],uid),b'',b''))
			            dependencies[arc].update(((UNIT,alias),(BONES,bid)))
			        operations, op_ids, profiles, routes = [], {}, {}, {}
			            model['domains'][domain] = []
			            model['replacementCells'][domain] = outfit['slots']
			                profiles[private[k]] = profile(units[int(k,16)][0], reference(arc,k), known, operations, op_ids,
			                                               alternatives, earlier_references(arc, [k, *alts]), extension)
			                routes[k] = [private[k],domain]
			                              operations=operations,profiles=profiles,native_menu={'hosts':{},'owner':{}}).encode()
			        deps = supplied | dependencies[arc]
			    manifest = dict(Version=1,Guid=str(guid),Name=patch_title(name),Author=author,
			""".ReplaceLineEndings("\n");
		var spec = Path.Combine(_root, "groups.json");
		var modified = ExtendOrdinary("# other changes\n" + source, spec);
		Assert.NotNull(modified);
		Assert.Contains("hd2mm_ordinary.append(", modified);
		Assert.Null(ExtendOrdinary(modified, spec));
		Assert.Null(ExtendOrdinary(source + "\n                routes[k] = [private[k],domain]", spec));
		Assert.Null(ExtendOrdinary(source.Replace("normalize_half_weights", "new_weights"), spec));
		Assert.Null(ExtendOrdinary(source.Replace("profile(", "profile_v2("), spec));
		Assert.Null(ExtendOrdinary(source + "\n            model['domains'][domain].append(part)", spec));
		Assert.Null(ExtendOrdinary(Ordinary, spec));
	}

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

	private const string LayerPath = "converter/material_layers.py";
	private const string Layers = """
		def armor_groups(model, stems, armor, read_group):
		    assigned = getattr(model, 'assigned_slots', {})
		    ordered = bool(stems) and stems[0] in assigned
		    if not armor or len(stems) == 1 or (not ordered and len({PurePosixPath(s).parent for s in stems}) != 1):
		        for stem in sorted(stems):
		            yield read_group(model, stem)
		        return
		    units = {}
		    owners = {}
		    priority = assigned.__getitem__ if ordered else slot
		    for stem in sorted(stems, key=priority):
		        resources = read_group(model, stem)
		        materials = {uid for kind, uid in resources if kind == MATERIAL}
		        for key in list(resources):
		            if key[0] != UNIT:
		                continue
		            data = resources.pop(key)
		            if key in units and units[key] != data:
		                previous = owners[key]
		                if priority(previous) >= priority(stem) or not is_material_overlay(units[key], data, materials):
		                    raise ValueError(f'模型部件 {key[1]:016x} 在 {previous} 和 {stem} 中有不同版本，请分别选择所需模型。')
		            owners[key] = stem
		            units[key] = data
		        yield resources
		    yield units
		""";

	private static readonly string EquivalentLayers = Layers.Replace("units[key] != data", "not same_unit(units[key], data)");

	[Theory]
	[InlineData("unrelated", true)]
	[InlineData("same-unit", true)]
	[InlineData("changed-comparison", false)]
	[InlineData("mixed", false)]
	[InlineData("duplicate", false)]
	[InlineData("priority(previous)", false)]
	[InlineData("owners[key] = stem", false)]
	[InlineData("upstream-fixed", false)]
	public void OrderedLayersRequireIntactConflictBranchOnly(string change, bool matches)
	{
		var source = change switch
		{
			"duplicate" => Layers + "\n" + Layers,
			"same-unit" => EquivalentLayers,
			"changed-comparison" => EquivalentLayers.Replace("not same_unit", "same_unit"),
			"mixed" => Layers + "\n" + EquivalentLayers,
			"upstream-fixed" => Layers.Replace("                if priority", "                if ordered: continue\n                if priority"),
			_ => Layers.Replace(change, "changed")
		};
		WriteZip(WorkerPath, (LayerPath, (source + "\n# unrelated change").ReplaceLineEndings("\r\n")), (HostPath, Host));
		var original = File.ReadAllBytes(WorkerPath);
		var staged = Assert.IsType<StagedWorker>(Stage(_root, Companion(Guid.NewGuid().ToString()), _root, Assert.Fail));
		using var worker = ZipFile.OpenRead(Path.Combine(staged.Directory, "Assets", "Patch", "Worker.zip"));
		using var script = new StreamReader(worker.GetEntry(LayerPath)!.Open());
		using var host = new StreamReader(worker.GetEntry(HostPath)!.Open());
		Assert.Equal(matches, script.ReadToEnd().Contains("ordered_override"));
		Assert.Equal(matches, worker.GetEntry("hd2mm_legacy_roles.py") is not null);
		Assert.Contains("return set(pal)", host.ReadToEnd());
		Assert.Equal(original, File.ReadAllBytes(WorkerPath));
	}

	[PythonFact]
	public async Task PhysicalUnitOverridesRequireContiguousUnassignedSlotsInOneDirectory()
	{
		WriteZip(WorkerPath, (LayerPath, EquivalentLayers));
		var staged = Assert.IsType<StagedWorker>(Stage(_root, Companion("other"), _root, Assert.Fail));
		using var worker = ZipFile.OpenRead(Path.Combine(staged.Directory, "Assets", "Patch", "Worker.zip"));
		using var script = new StreamReader(worker.GetEntry(LayerPath)!.Open());
		using var module = new StreamReader(worker.GetEntry("hd2mm_legacy_roles.py")!.Open());
		var file = Path.Combine(_root, "layers.py");
		File.WriteAllText(file, module.ReadToEnd() + "\n" + script.ReadToEnd() + "\n" + """
			import sys
			sys.modules['hd2mm_legacy_roles'] = sys.modules[__name__]
			MATERIAL, UNIT = 1, 2
			def same_unit(left, right): return False
			def is_material_overlay(*args): return False
			def slot(stem): return int(stem.rsplit('_',1)[1])
			def read_group(model,stem): return {(UNIT,7):stem, (MATERIAL,slot(stem)):stem}
			class Model: pass
			for name in ('abc1234567890def','a9876543210fedcb'):
			    a,b,c = ['root/'+name+'.patch_'+str(i) for i in range(3)]
			    result = list(armor_groups(Model(),[b,c,a],True,read_group))
			    assert result == [{(MATERIAL,0):a},{(MATERIAL,1):b},{(MATERIAL,2):c},{(UNIT,7):c}]
			    assert len(list(armor_groups(Model(),[a,b],False,read_group)))==2
			    assert not ordered_override([a,'other/'+b],{},a,'other/'+b)
			    assert not ordered_override([a,b],{a:0,b:1},a,b)
			    assert not ordered_override([a,b+'0'],{},a,b+'0')
			    assert not ordered_override([a,b],{},b,a)
			    try: list(armor_groups(Model(),[a,c],True,read_group))
			    except ValueError: pass
			    else: raise AssertionError('ambiguous gap accepted')
			    def same_unit(left, right): return True
			    assert list(armor_groups(Model(),[a,c],True,read_group))[-1] == {(UNIT,7):c}
			    def same_unit(left, right): return False
			""");
		using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Python!)
		{
			UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, ArgumentList = { "-I", file }
		})!;
		var errors = await process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();
		Assert.True(process.ExitCode == 0, errors);
	}

	[Theory]
	[InlineData("abc1234567890def", "original", true)]
	[InlineData("1234567890abcdef", "renamed", true)]
	[InlineData("1234567890abcdef", "new-texture", false)]
	[InlineData("1234567890abcdef", "independent", false)]
	[InlineData("1234567890abcdef", "other-model", false)]
	[InlineData("1234567890abcdef", "preserved", false)]
	[InlineData("1234567890abcdef", "duplicate", false)]
	public void PaletteRequiresConflictingReplacementsOfExistingTextures(string archive, string change, bool expected)
	{
		const string exporter = """
			def update_manifest(manifest,job):
			    if 'paired_model_stem' in job:
			        from archives import patch_title
			        manifest.clear()
			        manifest.update(Version=1,
			                        Options=[dict(Name='启用', Include=['Addon'])], Author=job['author'],
			                        Description='any')
			def build():
			    if True:
			        update_manifest(manifest,job)
			        changes[manifest_path]=json.dumps(manifest,ensure_ascii=False).encode()
			""";
		WriteZip(WorkerPath, ("converter/export_appearance.py", change switch
		{
			"preserved" => exporter.Replace("manifest.clear()", "preserve_options(manifest)"),
			"duplicate" => exporter + "\n" + exporter,
			_ => exporter + "\n# " + change
		}));
		const ulong unit = 0xe0a48d0be9a7453f, material = 0xeac0b497876adedf, texture = 0xcd4238c6a0c69e32;
		var model = Path.Combine(_root, "source.zip");
		var names = new[] { "body", "base", "color" };
		var manifest = JsonSerializer.Serialize(new { Guid = Guid.NewGuid(), Name = change,
			Options = names.Select(name => new { Name = name, Include = new[] { name } }) });
		WriteZip(model, ("manifest.json", manifest), ($"color/{archive}.patch_0.stream", "sidecar"));
		using (var zip = ZipFile.Open(model, ZipArchiveMode.Update))
		{
			void Add(string name, params (ulong Id, ulong Type)[] rows)
			{
				using var writer = new BinaryWriter(zip.CreateEntry(name).Open());
				writer.Write(0xf0000011u);
				writer.Write(rows.Length);
				writer.Write(rows.Length);
				writer.Write(new byte[60 + rows.Length * 32]);
				foreach (var row in rows)
				{
					writer.Write(row.Id);
					writer.Write(row.Type);
					writer.Write(new byte[64]);
				}
			}
			Add("body/1111111111111111.patch_0", (7, unit));
			Add($"base/{archive}.patch_0", (1, material), (2, texture));
			Add($"color/{archive}.patch_0", (change == "new-texture" ? 3UL : 2UL, change == "other-model" ? unit : texture));
		}
		IasConversionOption[] options = [new("0", "body"), new("1", "base", ["2"]),
			new("2", "color", change == "independent" ? null : ["1"])];
		var palette = ProbePalette(_root, model, options, _ => { });
		Assert.Equal(expected, palette is not null);
		if (palette is null) return;
		Assert.Equal("0", palette.Model);
		Assert.Equal("1", palette.Base.Key);
		var output = Path.Combine(_root, "official.zip");
		WriteZip(output, ("manifest.json", """{"Options":[{"Name":"host","Include":["Addon"]}]}"""),
			($"Addon/{archive}.patch_3", "base"));
		RestorePalette(model, output, palette, "2", Assert.Fail);
		Assert.True(IsPaletteOutput(output));
		var unpacked = Path.Combine(_root, "unpacked");
		ZipFile.ExtractToDirectory(output, unpacked);
		Assert.True(IsPaletteOutput(unpacked));
		using var result = ZipFile.OpenRead(output);
		using var content = new StreamReader(result.GetEntry($"Colors/01/{archive}.patch_4.stream")!.Open());
		Assert.Equal("sidecar", content.ReadToEnd());
		using var doc = JsonDocument.Parse(result.GetEntry("manifest.json")!.Open());
		Assert.Equal("color", doc.RootElement.GetProperty("Options")[0].GetProperty("SubOptions")[0].GetProperty("Name").GetString());
	}

	[Fact]
	public void MissingWorkerReturnsDiagnosticWithoutStaging()
	{
		var warnings = new List<string>();
		Assert.Null(Stage(_root, Companion("another"), _root, warnings.Add));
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
