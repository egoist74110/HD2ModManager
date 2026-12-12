#if WINDOWS
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace HD2ModCore.Tests;

public sealed class IasVertexLayoutRegression(ITestOutputHelper output)
{
	private sealed class LayoutFactAttribute : FactAttribute
	{
		public LayoutFactAttribute()
		{
			if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HD2_IAS_LAYOUT_FIXTURES")))
				Skip = "设置 HD2_IAS_LAYOUT_FIXTURES 后用实际 Worker 回读原版与写出后的 Unit。";
		}
	}

	[LayoutFact]
	public async Task RealWorkerReadsGameAndPublishedStreams()
	{
		var fixtures = Required("HD2_IAS_LAYOUT_FIXTURES").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		Assert.NotEmpty(fixtures);
		var client = Required("HD2_IAS_CLIENT");
		var app = Directory.Exists(Path.Combine(client, "app")) ? Path.Combine(client, "app") : client;
		var work = Directory.CreateTempSubdirectory("ias-layout-");
		try
		{
			var staged = IasLegacyRoleCompatibility.Stage(app, null, work.FullName, output.WriteLine);
			var worker = Path.Combine(work.FullName, "worker");
			ZipFile.ExtractToDirectory(Path.Combine(staged?.Directory ?? app, "Assets", "Patch", "Worker.zip"), worker);
			await CollectStockAsync(work.FullName);
			var probe = Path.Combine(work.FullName, "probe.py");
			await File.WriteAllTextAsync(probe, Probe);
			var start = new ProcessStartInfo(Path.Combine(worker, "runtime", "python.exe"))
			{
				UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = worker,
				RedirectStandardError = true, RedirectStandardOutput = true,
				StandardErrorEncoding = System.Text.Encoding.UTF8, StandardOutputEncoding = System.Text.Encoding.UTF8,
				ArgumentList = { "-B", "-X", "utf8", probe, Required("HD2_IAS_LAYOUT_REPORT") }
			};
			start.Environment["HD2_ADDONS"] = Path.Combine(worker, "addons");
			foreach (var fixture in fixtures) start.ArgumentList.Add(Path.GetFullPath(fixture));
			using var process = Process.Start(start)!;
			var stdout = process.StandardOutput.ReadToEndAsync();
			var stderr = process.StandardError.ReadToEndAsync();
			await process.WaitForExitAsync();
			output.WriteLine(await stdout);
			Assert.True(process.ExitCode == 0, await stderr);
		}
		finally { work.Delete(true); }
	}

	private static string Required(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
		? value : throw new InvalidOperationException($"真实顶点布局回归缺少 {name}");

	private static async Task CollectStockAsync(string root)
	{
		using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
		{
			DataSource = Required("HD2_IAS_LAYOUT_INDEX"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
		}.ToString());
		connection.Open();
		using var cmd = connection.CreateCommand();
		cmd.CommandText = """
			SELECT archive_id, unit_file_id, stream_index, vertex_stride, components_json, is_skinned
			FROM game_data_stream_layouts ORDER BY archive_id, unit_file_id, stream_index
			""";
		using var rows = cmd.ExecuteReader();
		var reader = new GameDataUnitMeshReader(new GameDataPackageResolver(Required("HD2_IAS_GAME_DATA")));
		var layouts = new Dictionary<string, int>();
		var units = new HashSet<string>();
		string? last = null;
		while (rows.Read())
		{
			var archive = rows.GetString(0);
			var uid = unchecked((ulong)rows.GetInt64(1));
			using var fields = JsonDocument.Parse(rows.GetString(4));
			var key = JsonSerializer.Serialize(new
			{
				stride = rows.GetInt32(3), skinned = rows.GetBoolean(5),
				fields = fields.RootElement.EnumerateArray().Select(f => new[]
					{ f.GetProperty("Type").GetInt32(), f.GetProperty("Format").GetInt32(), f.GetProperty("Index").GetInt32() })
			});
			layouts[key] = layouts.GetValueOrDefault(key) + 1;
			if (!units.Add($"{archive}-{uid:x16}")) continue;
			if (last != archive) reader.ClearCaches();
			last = archive;
			var unit = await reader.ReadAsync(archive, new AssetKey(PatchUnitMeshReader.UnitTypeId, uid),
				options: UnitMeshReadOptions.StructureOnly);
			var stem = Path.Combine(root, $"{archive}-{uid:x16}");
			await File.WriteAllBytesAsync(stem + ".toc", unit.Payload.TocData);
			await File.WriteAllBytesAsync(stem + ".gpu", unit.Payload.GpuResourceData);
		}
		Assert.NotEmpty(layouts);
		await File.WriteAllTextAsync(Path.Combine(root, "layouts.json"), JsonSerializer.Serialize(layouts));
	}

	private const string Probe = """
		import sys, json, struct, re
		from pathlib import Path
		from zipfile import ZipFile
		root=Path(__file__).parent
		sys.path[:0]=[str(Path.cwd()),str(Path.cwd()/'converter')]
		import native_menu_host as host, fp_usage, ordinary
		from export_appearance import table, UNIT
		from native_menu_host import u, positions, blocks
		report={'stockIndex':[dict(json.loads(k),count=n) for k,n in json.loads((root/'layouts.json').read_text()).items()],
		        'streams':[], 'errors':[], 'rejected':[]}
		def zero_weight_vertex(d,gpu,src,fields,draws):
		    # Independently verify the offending indexed vertex, never accept
		    # the exception text alone as evidence of an invalid weight.
		    if fields[-2:]!=[(7,35,0),(6,28,0)]:return None
		    sizes={0:4,1:8,2:12,3:16,4:4,30:4,28:4,35:8,33:4}
		    stride=u(d,src+356)
		    if sum(sizes[f] for _,f,_ in fields)!=stride:return None
		    v,_,io,isz=struct.unpack_from('<4I',d,src+416)
		    width=isz//u(d,src+392)
		    for _,vo,vc,ind,count,group in draws:
		        for j in range(ind,ind+count):
		            idx=int.from_bytes(gpu[io+j*width:io+(j+1)*width],'little')
		            assert idx<vc and vo+idx<u(d,src+352)
		            at=v+(vo+idx+1)*stride-12
		            if struct.unpack_from('<4e',gpu,at)==(0,0,0,0):
		                return dict(vertex=vo+idx,group=group,offset=at,slots=list(gpu[at+8:at+12]))
		def failure(stage,where,error,evidence):
		    category='rejected' if stage=='stock' and evidence and isinstance(error,ValueError) and '含无有效骨骼权重的顶点' in str(error) else 'errors'
		    report[category].append([stage,*where,str(error)])
		def check(stage,key,d,gpu):
		    meshes=positions(d,u(d,100))
		    referenced={}
		    empty=[]
		    by_stream={}
		    for i,m in enumerate(meshes):
		        draws=[struct.unpack_from('<6I',d,m+u(d,m+124)+24*j) for j in range(u(d,m+120))]
		        if any(row[4] for row in draws):by_stream.setdefault(u(d,m+60),[]).append(i)
		        if any(row[4] for row in draws) and u(d,m+56)!=0xffffffff:
		            referenced.setdefault(u(d,m+60),[]).append((i,m,draws))
		    for idx,src in enumerate(positions(d,u(d,92))):
		        fields=[struct.unpack_from('<3I',d,src+8+j*20) for j in range(u(d,src+328))]
		        row=dict(stage=stage,unit=key,index=idx,stride=u(d,src+356),fields=fields,
		                 meshes=by_stream.get(idx,[]),skinMeshes=[i for i,m,g in referenced.get(idx,[])])
		        report['streams'].append(row)
		        for i,m,draws in referenced.get(idx,[]):
		            try:
		                pal=blocks(d,88,92)[u(d,m+56)]
		                nodes=struct.unpack_from('<%dI'%u(pal,0),pal,u(pal,8))
		                used=host.active_nodes(key,d,gpu,m,draws,nodes,pal)
		                assert used and max(used)<u(d,u(d,52))
		            except Exception as e:
		                evidence=zero_weight_vertex(d,gpu,src,fields,draws)
		                failure(stage,[key,idx,i,'active_nodes'],e,evidence)
		                if evidence:
		                    row['zeroWeight']=evidence
		                    empty.append(evidence)
		                row['rejected']=True
		    if referenced:
		        hashes,_,parents=ordinary.skeleton(d)
		        for path,call in [('fp_usage',lambda:fp_usage.mesh_nodes(key,d,gpu)),
		                          ('ordinary',lambda:ordinary.skin_nodes(key,d,gpu,hashes,parents,set())[0])]:
		            try:
		                nodes=call()
		                assert not empty and all(0<=n<len(hashes) for n in nodes)
		            except Exception as e:
		                failure(stage,[key,path],e,empty)
		for file in sorted(root.glob('*.toc')):
		    check('stock',file.stem,file.read_bytes(),file.with_suffix('.gpu').read_bytes())
		for directory in map(Path,sys.argv[2:]):
		    for name in ['IAS_MainMod.zip','official.zip']:
		        stage=directory.name+'/'+name
		        with ZipFile(directory/name) as z:
		            for member in z.namelist():
		                if not re.search(r'\.patch_\d+$',member):continue
		                toc=z.read(member)
		                gpu=z.read(member+'.gpu_resources') if member+'.gpu_resources' in z.namelist() else b''
		                for row in table(toc)[1]:
		                    if row[1]==UNIT:
		                        check(stage,member+':%016x'%row[0],toc[row[2]:row[2]+row[7]],gpu[row[4]:row[4]+row[9]])
		        assert any(r['stage']==stage and r['meshes'] for r in report['streams']),stage
		from collections import Counter
		def signature(row):return row['stride'],tuple(map(tuple,row['fields']))
		stock=[row for row in report['streams'] if row['stage']=='stock']
		assert Counter(map(signature,stock))==Counter({signature(row):row['count'] for row in report['stockIndex']})
		for item in report['stockIndex']:
		    drawn=[row for row in stock if signature(row)==signature(item) and row['meshes']]
		    item['drawn']=len(drawn)
		    item['accepted']=sum(not r.get('rejected') for r in drawn)
		    item['rejected']=len(drawn)-item['accepted']
		    if item['skinned'] and not drawn:report['errors'].append(['uncovered',item])
		report['layouts']=[]
		for stage in sorted({r['stage'] for r in report['streams']}):
		    subset=[r for r in report['streams'] if r['stage']==stage]
		    for (stride,fields),n in Counter(map(signature,subset)).items():
		        rows=[r for r in subset if signature(r)==(stride,fields)]
		        report['layouts'].append(dict(stage=stage,stride=stride,fields=fields,count=n,
		                                      drawn=sum(bool(r['meshes']) for r in rows),
		                                      skinned=sum(bool(r['skinMeshes']) for r in rows)))
		Path(sys.argv[1]).write_text(json.dumps(report,ensure_ascii=False),encoding='utf8')
		print(len(report['stockIndex']),len(report['streams']),len(report['errors']))
		assert not report['errors'],report['errors'][:3]
		""";
}
#endif
