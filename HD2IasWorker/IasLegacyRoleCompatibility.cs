using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

internal static class IasLegacyRoleCompatibility
{
	// Known hashes keep their verified profiles. For unknown hashes, probe all anchors for the
	// selected profile before staging. Airi defaults to color selection without the legacy preview edits.
	private const string Worker200Hash = "09FAC486139D24B81B2916EBD3A33A073F4A4785EDD4D0D68B8654B3EF2C5752";
	private const string Worker202Hash = "77181BC27AEEEF05B301ADB85FA8ECE3D8FAFF36DDEE32ED96F0D534B1BFF126";
	private const string Module = "hd2mm_legacy_roles";
	internal const string ManifestKey = "Hd2mmIasLegacyRole";
	internal const string AiriGroup = "e15613694193441e88898aba85ec4bef";

	internal enum Adaptation { None, Wendy, Milfy, AiriLegacy, AiriColorChoice }

	internal static Adaptation FindAdaptation(string? group, string? workerHash) =>
		group switch
		{
			"f24765287b544ae3bac28f3c302251f1" => Adaptation.Wendy,
			AiriGroup when workerHash == Worker200Hash => Adaptation.AiriLegacy,
			AiriGroup when workerHash == Worker202Hash => Adaptation.AiriColorChoice,
			AiriGroup => Adaptation.AiriColorChoice,
			"deca3070d87752dc9f291677f680b2c7" when workerHash == Worker200Hash => Adaptation.Milfy,
			_ => Adaptation.None,
		};

	internal sealed record StagedWorker(string Directory, Adaptation Role);

	internal static StagedWorker? Stage(string appDirectory, string? companion, string workspace, Action<string> warn,
		bool repairSkin = false)
	{
		var group = ReadManifestValue(companion, "mod_group.json", "id");

		var assets = Path.Combine("Assets", "Patch");
		var workerPath = Path.Combine(appDirectory, assets, "Worker.zip");
		FileStream original;
		try { original = File.OpenRead(workerPath); }
		catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
		{
			warn("IAS 旧角色适配已跳过：找不到 Assets/Patch/Worker.zip，将尝试官方原样转换。");
			return null;
		}
		using var worker = original;
		// Only the historical Airi/Milfy overrides distinguish specific old releases.
		var hash = group is AiriGroup or "deca3070d87752dc9f291677f680b2c7"
			? Convert.ToHexString(SHA256.HashData(worker)) : null;
		var role = FindAdaptation(group, hash);
		worker.Position = 0;
		using var source = new ZipArchive(worker, ZipArchiveMode.Read, leaveOpen: true);
		var scripts = ProbeRole(source, role, warn);
		if (scripts is null)
		{
			role = Adaptation.None;
			scripts = new(StringComparer.Ordinal);
		}
		ApplySharedEdits(source, scripts, repairSkin, Console.Error.WriteLine);
		if (scripts.Count == 0) return null;

		var root = Path.Combine(workspace, "legacy-role");
		Directory.CreateDirectory(Path.Combine(root, assets));
		using (var adapted = ZipFile.Open(Path.Combine(root, assets, "Worker.zip"), ZipArchiveMode.Create))
		{
			foreach (var entry in source.Entries)
			{
				using var output = adapted.CreateEntry(entry.FullName, CompressionLevel.Fastest).Open();
				if (scripts.TryGetValue(entry.FullName, out var script))
				{
					using var writer = new StreamWriter(output);
					writer.Write(script);
				}
				else
				{
					using var input = entry.Open();
					input.CopyTo(output);
				}
			}
			if (role != Adaptation.None)
			{
				using var code = Assembly.GetExecutingAssembly().GetManifestResourceStream(Module + ".py")
					?? throw new InvalidOperationException("IAS 旧角色适配脚本缺失。");
				using var module = adapted.CreateEntry(Module + ".py").Open();
				code.CopyTo(module);
			}
		}
		return new(root, role);
	}

	private static Dictionary<string, string>? ProbeRole(ZipArchive archive, Adaptation role, Action<string> warn)
	{
		var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
		var problems = new List<string>();
		var edits = Edits(role);
		if (edits.Length == 0) return scripts;
		foreach (var file in edits.GroupBy(edit => edit.Path))
		{
			var entries = archive.Entries.Where(entry => entry.FullName == file.Key).ToArray();
			if (entries.Length != 1)
			{
				foreach (var edit in file)
					problems.Add($"{file.Key} 的锚点「{edit.Marker.Trim()}」（文件匹配 {entries.Length} 次）");
				continue;
			}

			using var reader = new StreamReader(entries[0].Open());
			var source = reader.ReadToEnd().ReplaceLineEndings("\n");
			var updated = source;
			foreach (var edit in file)
			{
				var offset = source.IndexOf(edit.Marker, StringComparison.Ordinal);
				if (offset < 0 || source.IndexOf(edit.Marker, offset + 1, StringComparison.Ordinal) >= 0)
					problems.Add($"{file.Key} 的锚点「{edit.Marker.Trim()}」（{(offset < 0 ? "缺失" : "重复")}）");
				else
					updated = updated.Replace(edit.Marker, edit.Replacement, StringComparison.Ordinal);
			}
			scripts.Add(file.Key, updated);
		}
		if (archive.GetEntry(Module + ".py") is not null) problems.Add($"压缩包已包含 {Module}.py");
		if (problems.Count == 0) return scripts;
		warn($"IAS 旧角色适配已跳过（{role}）：{string.Join("；", problems)}。");
		return null;
	}

	internal static string? ReadManifestValue(string? path, string member, string property)
	{
		if (path is null || !File.Exists(path)) return null;
		try
		{
			using var archive = ZipFile.OpenRead(path);
			var manifest = archive.GetEntry(member);
			if (manifest is null || manifest.Length > 1024 * 1024) return null;
			using var stream = manifest.Open();
			using var document = JsonDocument.Parse(stream);
			return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty(property, out var value)
				&& value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		}
		catch (Exception exception) when (exception is InvalidDataException or JsonException)
		{
			// Leave invalid source inputs to the official validation and its diagnostic.
			return null;
		}
	}

	private sealed record Edit(string Path, string Marker, string Replacement);

	// Match the failing branches in the original scripts. Apply each fix atomically
	// to the staged text so two independent edits can share native_menu_host.py.
	internal static void ApplySharedEdits(ZipArchive archive, Dictionary<string, string> scripts,
		bool repairSkin, Action<string> log)
	{
		string Read(string path)
		{
			var entries = archive.Entries.Where(e => e.FullName == path).Take(2).ToArray();
			if (entries.Length != 1) return "";
			using var reader = new StreamReader(entries[0].Open());
			return reader.ReadToEnd().ReplaceLineEndings("\n");
		}

		static bool Unique(string text, string block)
		{
			var needle = "\n" + block + "\n";
			var lines = "\n" + text + "\n";
			var start = lines.IndexOf(needle, StringComparison.Ordinal);
			return start >= 0 && lines.IndexOf(needle, start + 1, StringComparison.Ordinal) < 0;
		}

		void Apply(string name, string original, bool matches, params Edit[] edits)
		{
			var path = edits[0].Path;
			var text = scripts.GetValueOrDefault(path, original);
			if (!matches || edits.Any(e => !Unique(text, e.Marker)))
			{
				log($"IAS 跳过{name}适配：官方脚本结构已变化或无法唯一匹配，保留官方逻辑。");
				return;
			}
			text = "\n" + text + "\n";
			foreach (var edit in edits)
				text = text.Replace("\n" + edit.Marker + "\n", "\n" + edit.Replacement + "\n", StringComparison.Ordinal);
			scripts[path] = text[1..^1];
			log($"IAS 已启用{name}适配。");
		}

		var host = Read(MenuHost);
		var allocator = Read(Allocate);
		Apply("重复索引流", host, Unique(host, """
			def read_skin(target,d,gpu,m,groups,pal,palette, *, positive_nodes=None, edit_weights=None, helper=False):
			""") && Unique(host, """
			        if ty==6:indices[idx]=off
			        if ty==7:weights=fmt,off
			        off+=sizes[fmt]
			""") && Unique(host, """
			        banks=[np.ndarray((nv,4),dtype='u1',buffer=gpu,offset=v+indices[i],strides=(stride,1))
			               for i in (0,1) if i in indices]
			"""), DuplicateIndexBanks);
		var active = Unique(host, "def active_nodes(target,d,gpu,m,groups,pal,palette, *, positive_nodes=None, edit_weights=None):");
		var rejectsExtended = active && Unique(host, """
			    src=positions(d,u(d,92))[u(d,m+60)]
			    off=0;fields={}
			    sizes={0:4,1:8,2:12,3:16,4:4,30:4,28:4,35:8,33:4}
			    for j in range(u(d,src+328)):
			        ty,fmt,idx=st.unpack_from('<3I',d,src+8+j*20)
			        if fmt not in sizes or (ty in (6,7) and (idx or ty in fields)):
			            raise ValueError(f'网格 {target} 不支持的顶点字段 {ty}/{fmt}/{idx}')
			""");
		Apply("扩展顶点预览", host, rejectsExtended, ExtendedPreview);
		// Single-index streams with packed weights fail at a separate format check.
		Apply("压缩权重预览", host, rejectsExtended && Unique(host, """
			        fields[ty]=fmt,off;off+=sizes[fmt]
			    if fields.get(6,(None,))[0]!=28 or fields.get(7,(None,))[0] not in (0,35):
			        raise ValueError(f'网格 {target} 无法识别骨骼索引与权重格式 {fields.get(6)} / {fields.get(7)}')
			"""), PackedPreview);
		Apply("空 LOD ", allocator, Unique(host, "        self.key=key;self.d=d;self.gpu=bytearray(gpu)") &&
			Unique(host, """
			        lod=d[u(d,48):tf];gs=positions(lod,0);newmeshes=list(range(self.oldmesh,len(self.meshes)))
			        if len(gs)==1: raw+=expand_lod(lod,newmeshes)
			        else:
			            chunks=[];draw_groups=0
			""") && Unique(host, "            assert draw_groups==1") &&
			Unique(allocator, "                    try:preview(h,targets);cache[key]=True\n" + RejectEmptyLod.Marker),
			CheckLod, RejectEmptyLod);
		// The candidate allocator must also know how to reject this host.
		// The exclusive host fast path runs before allocate. Only route to the
		// fallback when the official exporter still catches this exception.
		var direct = Read(DirectHost);
		var exporter = Read("converter/export_appearance.py");
		Apply("独占宿主空 LOD ", direct,
			scripts.TryGetValue(Allocate, out var edited) && edited.Contains(CheckLod.Replacement, StringComparison.Ordinal) &&
			edited.Contains(RejectEmptyLod.Replacement, StringComparison.Ordinal) &&
			Unique(direct, "class PreviewHostsUnavailable(ValueError):") &&
			Unique(direct, "                unit, gpu, info = host.finish()") &&
			Unique(exporter, """
			        try:
			            out,native=build_hosts(job['namespace'],model,routes,archives,stock_catalog,original,donor)
			        except (PreviewHostsUnavailable,PreviewCapacityError):
			""") &&
			Unique(exporter, """
			            from allocate import allocate
			            out,native=allocate(job['namespace'],model,routes,archives,stock_catalog,original,donor,verify_shared)
			"""), CheckDirectLod);
		if (!repairSkin) return;
		Apply("重复骨骼索引权重", host, active &&
			Unique(Read("ordinary.py"), "        gpu = bytearray(gpu)\n        units[uid] = main,stream,gpu") &&
			Unique(host, """
			    idx=np.ndarray((nv,4),dtype='u1',buffer=gpu,offset=v+fields[6][1],strides=(stride,1))
			    scalar=fields[7][0]==0
			    wt=np.ndarray((nv,1 if scalar else 4),dtype='<f4' if scalar else '<f2',buffer=gpu,offset=v+fields[7][1],strides=(stride,4 if scalar else 2))
			""") &&
			Unique(host, "        mapping=draw_palette(palette,group)") &&
			Unique(host, "            edit_weights(wt,used,w)") && Unique(host, """
			        used=used.astype('i8')+vo
			        w=wt[used]
			        if not np.isfinite(w).all() or (w<0).any():raise ValueError(f'分组 {group} 含非法权重')
			        if not scalar and not (w>0).any(axis=1).all():
			            raise ValueError(f'分组 {group} 含无有效骨骼权重的顶点')
			"""), RepeatedSkinIndex);
	}

	private static readonly Edit AiriColors = new("convert.py", "if __name__=='__main__':\n", """
				if __name__=='__main__':
				    from hd2mm_legacy_roles import configure_airi
				    configure_airi(globals())

				""");
	private static readonly Edit WendyLayers = new("converter/material_layers.py", "if slot(previous) >= slot(stem) or not is_material_overlay(units[key], data, materials):", """
				from hd2mm_legacy_roles import is_wendy_patch_override
				                if slot(previous) >= slot(stem) or not (is_material_overlay(units[key], data, materials) or is_wendy_patch_override(previous, stem)):
				""");
	private const string MenuHost = "converter/native_menu_host.py";
	// Only on an explicit retry, in ordinary.py's private writable GPU copy.
	// The fourth slot is unused padding. Never infer a joint from conflicting indices.
	// Rebuilt streams may repeat the second byte4 bank as the third. The first
	// can differ. Keep both official banks and verify the entire redundant copy.
	private static readonly Edit DuplicateIndexBanks = new(MenuHost, """
			        if (fmt not in sizes or
			                (ty==6 and (idx in indices or fmt!={0:28,1:28,2:24}.get(idx))) or
			                (ty==7 and (weights is not None or idx or fmt not in (0,29,33,35)))):
			            raise ValueError(f'网格 {target} 不支持的顶点字段 {ty}/{fmt}/{idx}')
			""", """
			        if (fmt not in sizes or
			                (ty==6 and (idx in indices or fmt!={0:28,1:28,2:24}.get(idx))) or
			                (ty==7 and (weights is not None or idx or fmt not in (0,29,33,35)))):
			            duplicate=False
			            if ((ty,fmt,idx)==(6,28,2) and j+1==u(d,src+328) and sizes.get(28)==4
			                    and indices=={0:off-8,1:off-4} and weights is not None):
			                start,size=st.unpack_from('<2I',d,src+416)
			                count,step=u(d,src+352),u(d,src+356)
			                if count and step==off+4 and count*step<=size and start+size<=len(gpu):
			                    triple=np.ndarray((count,3),dtype='<u4',buffer=gpu,offset=start+off-8,strides=(step,4))
			                    duplicate=np.array_equal(triple[:,1],triple[:,2])
			            if not duplicate:
			                raise ValueError(f'网格 {target} 不支持的顶点字段 {ty}/{fmt}/{idx}')
			""");
	private static readonly Edit RepeatedSkinIndex = new(MenuHost, "        w=wt[used]", """
			        w=wt[used]
			        if edit_weights is not None and stride==56 and fields.get(7)==(35,44) and fields.get(6)==(28,52):
			            empty=(w==0).all(axis=1)
			            if empty.any():
			                slots0=idx[used[empty]]
			                if (slots0[:,:3]==slots0[:,:1]).all() and (slots0[:,3]==0).all() and (slots0[:,0]<len(mapping)).all():
			                    wt[used[empty],0]=1
			                    w=wt[used]
			""");
	// Reject only this candidate. The official allocator retries other hosts and
	// restores stock equipment if the complete preview cannot be assigned.
	private const string Allocate = "converter/allocate.py";
	private const string DirectHost = "converter/rc64_model.py";
	private static readonly Edit CheckDirectLod = new(DirectHost, """
			                host = Host(namespace, host_id, *read_stock(archive,host_id))
			                for target in sorted(variants[key]):
			""", """
			                host = Host(namespace, host_id, *read_stock(archive,host_id))
			                from native_menu_host import u as read_u32
			                stock=host.d
			                start=read_u32(stock,48)
			                if 0 < start and start+4 <= read_u32(stock,52) and read_u32(stock,start)==0:
			                    print(f'IAS 预览宿主 {archive}/{host_id} 的 LOD 为空，改用候选分配。',flush=True)
			                    raise PreviewHostsUnavailable('empty preview LOD')
			                for target in sorted(variants[key]):
			""");
	private static readonly Edit CheckLod = new(Allocate, """
			            def preview(h,targets):
			                host=Host(namespace,h,*read_stock(arc,h),draw_cache=draw_cache)
			""", """
			            from native_menu_host import u as read_u32
			            class EmptyPreviewLod(Exception): pass
			            def preview(h,targets):
			                host=Host(namespace,h,*read_stock(arc,h),draw_cache=draw_cache)
			                stock=host.d
			                start=read_u32(stock,48)
			                if 0 < start and start+4 <= read_u32(stock,52) <= len(stock) and read_u32(stock,start)==0:
			                    raise EmptyPreviewLod()
			""");
	private static readonly Edit RejectEmptyLod = new(Allocate, "                    except PreviewCapacityError as exc:", """
			                    except EmptyPreviewLod:
			                        cache[key]=False
			                    except PreviewCapacityError as exc:
			""");
	// Menu and first-person node collection can retain the entire palette. Never
	// use it as evidence of positive weights or skip the official weight editor.
	// Only preview node collection may conservatively keep the entire draw palette.
	// Stock UVs use 4 bytes with a 24-byte index tail. Rebuilt float2 UVs
	// use 8 bytes with a 12-byte tail. Never treat either as ordinary skin data.
	private static readonly Edit ExtendedPreview = new(MenuHost, "    off=0;fields={}", """
			    if edit_weights is None and positive_nodes is None and 7 <= u(d,src+328) <= 11:
			        layout=[st.unpack_from('<3I',d,src+8+j*20) for j in range(u(d,src+328))]
			        color=layout[:1] if layout[0]==(5,4,0) else []
			        uv_count=len(layout)-len(color)-6
			        weight=layout[-4]
			        weight_bytes={(7,0,0):4,(7,29,0):4,(7,33,0):4,(7,35,0):8}.get(weight)
			        if 1 <= uv_count <= 4 and weight_bytes is not None:
			            uv_fmt,uv_bytes,last_fmt,tail_bytes= (1,8,28,12) if layout[-1]==(6,28,2) else (33,4,24,24)
			            prefix=color+[(0,2,0),(1,30,0)]+[(4,uv_fmt,i) for i in range(uv_count)]
			            if (layout==prefix+[weight,(6,28,0),(6,28,1),(6,last_fmt,2)]
			                    and u(d,src+356)==16+4*len(color)+uv_bytes*uv_count+weight_bytes+tail_bytes):
			                return set(pal)
			    off=0;fields={}
			""");
	private static readonly Edit PackedPreview = new(MenuHost, "    off=0;fields={}", """
			    if edit_weights is None and positive_nodes is None and 5 <= u(d,src+328) <= 9:
			        layout=[st.unpack_from('<3I',d,src+8+j*20) for j in range(u(d,src+328))]
			        color=layout[:1] if layout[0]==(5,4,0) else []
			        uv_count=len(layout)-len(color)-4
			        prefix=color+[(0,2,0),(1,30,0)]+[(4,33,i) for i in range(uv_count)]
			        if (1 <= uv_count <= 4 and layout[-2] in ((7,29,0),(7,33,0))
			                and layout==prefix+[layout[-2],(6,28,0)]
			                and u(d,src+356)==24+4*(len(color)+uv_count)):
			            return set(pal)
			    off=0;fields={}
			""");
	private static readonly Edit MilfyPreview = new(MenuHost, "        donor_count=u(d,u(d,52))", """
				        from hd2mm_legacy_roles import milfy_preview_nodes
				        nodes=milfy_preview_nodes(self,target,d,m,palette,pal,nodes)
				        donor_count=u(d,u(d,52))
				""");
	private static readonly Edit AiriPreviewBase = new(MenuHost, "        base=self.oldnodes+len(self.newnodes)", """
			        from hd2mm_legacy_roles import airi_preview_base
			        base=airi_preview_base(self,target)
			""");
	private static readonly Edit AiriPreviewNames = new(MenuHost, """
			        assert not self.used.intersection(names) and len(names)==len(set(names))
			        self.used.update(names);self.newnodes.extend(names)
			""", """
			        new_names=names[max(0,self.oldnodes+len(self.newnodes)-base):]
			        assert not self.used.intersection(new_names) and len(new_names)==len(set(new_names))
			        self.used.update(new_names);self.newnodes.extend(new_names)
			""");

	private static Edit[] Edits(Adaptation role) => role switch
	{
		Adaptation.Wendy => [WendyLayers],
		Adaptation.Milfy => [MilfyPreview],
		Adaptation.AiriLegacy => [AiriColors, AiriPreviewBase, AiriPreviewNames],
		Adaptation.AiriColorChoice => [AiriColors],
		_ => [],
	};
}
