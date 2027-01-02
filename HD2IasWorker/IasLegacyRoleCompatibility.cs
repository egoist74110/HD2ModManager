using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HD2ModCore.Ias;

internal static class IasLegacyRoleCompatibility
{
	private const string Module = "hd2mm_legacy_roles";
	internal sealed record StagedWorker(string Directory);

	internal static StagedWorker? Stage(string appDirectory, string? companion, string workspace, Action<string> warn,
		bool repairSkin = false, string? ordinaryVariants = null)
	{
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
		using var source = new ZipArchive(worker, ZipArchiveMode.Read, leaveOpen: true);
		var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
		if (ordinaryVariants is not null && companion is null)
		{
			var patched = ExtendOrdinary(ReadScript(source, "ordinary.py"), ordinaryVariants);
			if (patched is null || source.GetEntry("hd2mm_ordinary.py") is not null)
				warn("IAS 跳过普通护甲差分：官方转换逻辑变化或无法唯一匹配，仅转换所选默认外观。");
			else
			{
				using var code = Assembly.GetExecutingAssembly().GetManifestResourceStream("hd2mm_ordinary.py")
					?? throw new InvalidOperationException("缺少普通护甲差分模块。");
				using var reader = new StreamReader(code);
				scripts["hd2mm_ordinary.py"] = reader.ReadToEnd();
				scripts["ordinary.py"] = patched;
			}
		}
		var layers = companion is not null && ProbeLayers(source, scripts, Console.Error.WriteLine);
		ApplySharedEdits(source, scripts, repairSkin, Console.Error.WriteLine);
		if (companion is not null)
			StageGait(source, scripts, Path.Combine(appDirectory, assets, "Game.zip"), Console.Error.WriteLine);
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
			if (scripts.TryGetValue("hd2mm_ordinary.py", out var ordinary))
			{
				using var writer = new StreamWriter(adapted.CreateEntry("hd2mm_ordinary.py").Open());
				writer.Write(ordinary);
			}
			if (layers)
			{
				using var code = Assembly.GetExecutingAssembly().GetManifestResourceStream(Module + ".py")
					?? throw new InvalidOperationException("IAS 旧角色适配脚本缺失。");
				using var module = adapted.CreateEntry(Module + ".py").Open();
				code.CopyTo(module);
			}
		}
		return new(root);
	}

	internal static string? ExtendOrdinary(string source, string spec)
	{
		const string identity = "    guid = uuid.uuid5(uuid.NAMESPACE_URL,'hd2/ordinary/'+archive.selected_identity(identity))";
		const string route = "                routes[k] = [private[k],domain]";
		const string write = "    manifest = dict(Version=1,Guid=str(guid),Name=patch_title(name),Author=author,";
		if (source.Contains("hd2mm_ordinary", StringComparison.Ordinal) ||
			source.Contains("model['domains'][domain].append", StringComparison.Ordinal) ||
			!Unique(source, "            dependencies[arc].update(((UNIT,alias),(BONES,bid)))") ||
			!Unique(source, "            put(records,(BONES,bid),(make_bones(main,known,[],uid),b'',b''))") ||
			!Unique(source, "            model['replacementCells'][domain] = outfit['slots']") ||
			!Unique(source, identity) || !Unique(source, route) || !Unique(source, write) ||
			!Unique(source, "            model['domains'][domain] = []") ||
			!Unique(source, "        corrected += normalize_half_weights(buffer, used, weights)") ||
			!Unique(source, "        deps = supplied | dependencies[arc]") ||
			!Unique(source, "        operations, op_ids, profiles, routes = [], {}, {}, {}") ||
			!Unique(source, "        mesh_cache[key], attachment_nodes[key] = skin_nodes(key, main, gpu, hashes, parents,\n                                                            helpers, correct_draw)") ||
			!Unique(source, "                profiles[private[k]] = profile(units[int(k,16)][0], reference(arc,k), known, operations, op_ids,\n                                               alternatives, earlier_references(arc, [k, *alts]), extension)") ||
			!Unique(source, "                              operations=operations,profiles=profiles,native_menu={'hosts':{},'owner':{}}).encode()"))
			return null;
		return source.Replace(identity, "    import hd2mm_ordinary\n    hd2mm_groups, hd2mm_hash = hd2mm_ordinary.load(" +
			JsonSerializer.Serialize(Path.GetFullPath(spec)) + ")\n" + identity + "\n    guid = uuid.uuid5(guid, hd2mm_hash)", StringComparison.Ordinal)
			.Replace(route, route + "\n" + """
				        hd2mm_ordinary.append(hd2mm_groups, model, routes, parts, operations, op_ids, profiles,
				                              namespace, records, dependencies, known, helpers, attachment_rest,
				                              supplied, index, reference, earlier_references, extensions, correct_draw)
				""", StringComparison.Ordinal)
			.Replace(write, "    if not all(g.get('used') for g in hd2mm_groups):\n        raise ValueError('存在未匹配到原生护甲的差分分组')\n" + write, StringComparison.Ordinal);
	}

	private static bool ProbeLayers(ZipArchive archive, Dictionary<string, string> scripts, Action<string> log)
	{
		const string path = "converter/material_layers.py";
		const string equivalent = "not same_unit(units[key], data)";
		const string check = "                if priority(previous) >= priority(stem) or not is_material_overlay(units[key], data, materials):";
		var source = ReadScript(archive, path);
		// Only change the overlay fallback. Local slot labels may differ on equivalent Units.
		var comparison = Unique(source, "            if key in units and " + equivalent + ":")
			? equivalent : "units[key] != data";
		if (archive.GetEntry(Module + ".py") is not null ||
			!Unique(source, """
				def armor_groups(model, stems, armor, read_group):
				    assigned = getattr(model, 'assigned_slots', {})
				    ordered = bool(stems) and stems[0] in assigned
				    if not armor or len(stems) == 1 or (not ordered and len({PurePosixPath(s).parent for s in stems}) != 1):
				""") ||
			!Unique(source, $$"""
				    priority = assigned.__getitem__ if ordered else slot
				    for stem in sorted(stems, key=priority):
				        resources = read_group(model, stem)
				        materials = {uid for kind, uid in resources if kind == MATERIAL}
				        for key in list(resources):
				            if key[0] != UNIT:
				                continue
				            data = resources.pop(key)
				            if key in units and {{comparison}}:
				                previous = owners[key]
				                if priority(previous) >= priority(stem) or not is_material_overlay(units[key], data, materials):
				                    raise ValueError(f'模型部件 {key[1]:016x} 在 {previous} 和 {stem} 中有不同版本，请分别选择所需模型。')
				            owners[key] = stem
				            units[key] = data
				        yield resources
				    yield units
				""") || !Unique(source, check))
		{
			log($"IAS 跳过有序 Unit 叠层适配：{path} 冲突分支变化、重复或模块冲突。");
			return false;
		}
		scripts[path] = source.Replace(check, """
			                from hd2mm_legacy_roles import ordered_override
			                if priority(previous) >= priority(stem) or not (is_material_overlay(units[key], data, materials)
			                        or ordered_override(stems, assigned, previous, stem)):
			""", StringComparison.Ordinal);
		return true;
	}

	private sealed record Edit(string Path, string Marker, string Replacement);

	private static void StageGait(ZipArchive worker, Dictionary<string, string> scripts, string gamePath, Action<string> log)
	{
		const string path = "converter/rc64_model.py";
		try
		{
			using var game = ZipFile.OpenRead(gamePath);
			var patches = IasBootstrapLayout.Read(game).Native.Values
				.Where(entry => IasBootstrapLayout.IsPatch(entry.Name)).ToArray();
			if (patches.Sum(entry => entry.Length) > 32 * 1024 * 1024)
				throw new InvalidDataException("引导补丁过大。");
			var runtime = string.Join("\n", patches
				.Select(entry => ReadScript(game, entry.FullName)));
			if (GuardGait(ReadScript(worker, path), runtime) is { } patched)
				scripts[path] = patched;
			else
				log("IAS 跳过步态适配：未唯一匹配已知的骨盆坐标系求解和标准关节回退逻辑。");
		}
		catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
		{
			log($"IAS 跳过步态适配：{e.Message}");
		}
	}

	internal static string? GuardGait(string source, string runtime)
	{
		const string marker = """
			    if gait and not {'hips','r_thigh','l_thigh','r_knee','l_knee','r_foot','l_foot'} <= set(gait):
			        raise ValueError('incomplete authored gait rig')
			    descriptor = dict(schema=1, rig='legacy' if pose_rest is None else 'pose164',
			                      model=model, routes=routes, operations=operations, profiles=profiles,
			                      nativeMenu=native_menu, GAIT_RIG=gait or {}, authorGrips=author_grips or {})
			""";
		if (!Unique(source, marker) || source.Contains("needs_parent_mapping", StringComparison.Ordinal) ||
			!Unique(runtime, "        if not binding or not rest.right then return {} end") ||
			!Unique(runtime, "    if #p.links>0 and calibratedGait.hips then") ||
			!Unique(runtime, "            out[thigh]=toQ(mul(inv(hip),qt));out[knee]=toQ(mul(inv(qt),qk));out[foot]=toQ(mul(inv(qk),qf))") ||
			!Unique(runtime, "        local q=gait[b.name] or cache.relative[key]") ||
			!Unique(runtime, "        U.set_local_rotation(u,b.node,q)")) return null;

		// gaitPose writes hip-relative rotations straight to local nodes. For
		// nonstandard parents the ordinary per-link mapping already has the right basis.
		const string guard = """
			    if gait and isinstance(pose_rest,dict) and pose_rest.get('right') and not unit_pose:
			        expected={s+bone:parent for s in ('l_','r_') for bone,parent in (
			            ('thigh','hips'),('knee',s+'thigh'),('foot',s+'knee'))}
			        def needs_parent_mapping():
			            links={}
			            for chain in profiles.values():
			                for row in chain:
			                    name=row[1]
			                    if name not in expected: continue
			                    index=row[2]
			                    if not isinstance(index,int) or not 1 <= index <= len(operations): return None
			                    parent=operations[index-1][0]
			                    ref=pose_rest.get(name)
			                    if not isinstance(ref,(list,tuple)) or len(ref)!=7 or ref[6]!=parent: return None
			                    links[name]=parent
			            if links.keys()!=expected.keys(): return None
			            return links!=expected
			        mismatch=needs_parent_mapping()
			        if mismatch:
			            print('IAS: using authored parent rotations for nonstandard leg hierarchy')
			            gait={}
			        elif mismatch is None:
			            print('IAS: ambiguous leg hierarchy, keeping official gait')
			""";
		return source.Replace(marker, guard + "\n" + marker, StringComparison.Ordinal);
	}

	private static string ReadScript(ZipArchive archive, string path)
	{
		var entries = archive.Entries.Where(e => e.FullName == path).Take(2).ToArray();
		if (entries.Length != 1) return "";
		using var reader = new StreamReader(entries[0].Open());
		return reader.ReadToEnd().ReplaceLineEndings("\n");
	}

	private static bool Unique(string text, string block)
	{
		var needle = "\n" + block + "\n";
		var lines = "\n" + text + "\n";
		var start = lines.IndexOf(needle, StringComparison.Ordinal);
		return start >= 0 && lines.IndexOf(needle, start + 1, StringComparison.Ordinal) < 0;
	}

	// A single KK blink needs three position lanes and one packed normal.
	// Keep IAS's v3 stream and control layout, but consume only the two UV
	// inputs already present in AQ draws. Never mix this shader cache with
	// regular six/nine-channel shaders, or edit only one side of the ABI.
	internal static void StageBlinkInputs(ZipArchive archive, Dictionary<string, string> scripts, Action<string> log)
	{
		const string compiler = "converter/sdk_morph.py", native = "converter/native_morph_companion.py";
		const string channel = "75ac7d3ba2096ebcf0d0be8be60c2d3a";
		const string call = "                    material, _ = native._native_material(original, mid, alias, path, device, cache, names)";
		const string pack = "            merged[dst+80:dst + stride] = payload[p+24:p + payload_size]";
		const string hlsl = "    return (source.replace('SLOT', str(slot)).replace('DECLS', declarations)";
		const string key = "            key = sha(stage['code']), tuple(configuration['weight_offsets'])";
		const string compile = "                shader_cache[key] = inject(stage['code'], configuration['weight_offsets'], validator)";
		const string helper = "    helper = compile_hlsl(helper_source(slot, offsets), target='vs_5_0')";
		const string material = "def _native_material(source, original_id, private_id, namespace, validator, shader_cache, controls=CONTROL_NAMES):";
		const string extend = "def _extend_unit(uid, source, target, bindings, channel_ids, material_map, capacity, *, view_slots=None):";
		const string write = "                result, _ = native._extend_unit(uid, unit, source, bindings, sorted(active), private, len(names))";
		const string control = "                control = dict(zip(sorted(active), names))";
		var src = ReadScript(archive, native);
		var sdk = scripts.GetValueOrDefault(compiler) ?? ReadScript(archive, compiler);
		if (!sdk.Contains("_native_material(", StringComparison.Ordinal)) return;
		Edit[] edits = [
			new(compiler, control, control + $"\n                compact = set(active) == {{'{channel}'}}"),
			new(native, extend, extend.Replace("view_slots=None", "view_slots=None, compact_blink=False")),
			new(compiler, write, write.Replace("len(names))", "len(names), compact_blink=compact)")),
			new(compiler, call,
				call.Replace("cache, names)", "cache, names, compact_blink=compact)")),
			new(native, material, material.Replace("CONTROL_NAMES):", "CONTROL_NAMES, *, compact_blink=False):")),
			new(native, key, key + ", compact_blink"),
			new(native, compile, compile.Replace(", validator)", ", validator, compact_blink=compact_blink)")),
			new(native, "def inject(code, offsets, validator):", "def inject(code, offsets, validator, *, compact_blink=False):"),
			new(native, helper, """
				    if compact_blink:
				        uv = {(s['index'], s['mask']) for s in original_inputs if s['semantic'] == 'TEXCOORD'}
				        require({(0, 3), (1, 3)} <= uv, 'Blink needs two float2 UV inputs')
				        texcoords = range(2)
				""".ReplaceLineEndings("\n") + "\n" + helper.Replace("slot, offsets)", "slot, offsets, compact_blink=compact_blink)")),
			new(native, "def helper_source(slot, offsets):", "def helper_source(slot, offsets, *, compact_blink=False):"),
			new(native, hlsl, """
				    if compact_blink:
				        source = source.replace('float4 uv2:TEXCOORD2;', '')
				        semantics = ''
				        nonzero = 'w0!=0'
				        positions = 'o.p.xyz+=w0*float3(i.uv0.zw,i.uv1.z);'
				        normals = 'w0*delta(i.uv1.w,base)'
				""".ReplaceLineEndings("\n") + "\n" + hlsl),
			new(native, pack, pack + "\n            if compact_blink:\n" +
				"                merged[dst+48:dst+52] = payload[p+normal_offset:p+normal_offset+4]"),
		];
		string[] anchors = [
			" float4 uv0:TEXCOORD0;float4 uv1:TEXCOORD1;float4 uv2:TEXCOORD2;",
			"    normal_offset = capacity * 12",
			"                struct.pack_into('<I', local, vertex * payload_size + normal_offset + slot * 4, packed)",
			"                merged[dst+28+uv*16:dst+36+uv*16] = payload[p+uv*8:p+8+uv*8]",
			"    texcoords = range(3 + payload_vectors(len(offsets)))",
		];
		if (anchors.Any(a => !Unique(src, a)) || edits.Any(e => !Unique(e.Path == native ? src : sdk, e.Marker)))
		{
			log("IAS 跳过单通道眨眼输入适配，官方编译或顶点布局已改变。");
			return;
		}
		foreach (var e in edits)
		{
			var text = scripts.GetValueOrDefault(e.Path) ?? (e.Path == native ? src : sdk);
			scripts[e.Path] = ("\n" + text + "\n").Replace("\n" + e.Marker + "\n", "\n" + e.Replacement + "\n", StringComparison.Ordinal)[1..^1];
		}
		log("IAS 已启用单通道眨眼输入适配。");
	}

	// Match the failing branches in the original scripts. Apply each fix atomically
	// to the staged text so two independent edits can share native_menu_host.py.
	internal static void ApplySharedEdits(ZipArchive archive, Dictionary<string, string> scripts,
		bool repairSkin, Action<string> log)
	{
		string Read(string path) => ReadScript(archive, path);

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

		const string morphPath = "converter/sdk_morph.py";
		var morph = Read(morphPath);
		const string defaults = "                       automatic_default=False, idle_automatic_default=False)";
		if (morph.Length > 0 && !morph.Contains("automatic_default=True, idle_automatic_default=True)", StringComparison.Ordinal))
		{
			const string enable = "len(eyes) == 1 and eyes[0] == '75ac7d3ba2096ebcf0d0be8be60c2d3a'";
			Apply("恋活原生眨眼", morph, Unique(morph, """
				    declaration = dict(version=3, backend='native_vertex_morph_v1', native_face_preserved=True,
				                       profiles=profiles, channels=list(channels.values()),
				                       blink=eyes[0] if len(eyes) == 1 else False,
				                       automatic_default=False, idle_automatic_default=False)
				""".ReplaceLineEndings("\n")), new Edit(morphPath, defaults,
				$"                       automatic_default={enable}, idle_automatic_default={enable})"));
		}

		StageBlinkInputs(archive, scripts, log);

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

	private const ulong Unit = 0xe0a48d0be9a7453f;
	private const ulong Material = 0xeac0b497876adedf;
	private const ulong Texture = 0xcd4238c6a0c69e32;
	private const string OverlayKey = "Hd2mmTextureOptions";
	private static readonly Regex Patch = new(@"^([0-9a-fA-F]{16})\.patch_([0-9]{1,4})$");

	internal sealed record Color(string Key, string Name, string Stem);
	internal sealed record Palette(string Model, Color Base, Color[] Overlays);

	// The inspector must still report exactly one conflict group and one independent
	// branch. Confirm that the conflicting alternatives are replacements of textures
	// supplied by one material patch, never independent models or arbitrary options.
	internal static Palette? ProbePalette(string appDirectory, string model, IasConversionOption[] options, Action<string> log)
	{
		if (options.Length < 3 || !options.Any(o => o.Conflicts is { Length: > 0 })) return null;
		try
		{
			using var worker = ZipFile.OpenRead(Path.Combine(appDirectory, "Assets", "Patch", "Worker.zip"));
			var exporter = ReadScript(worker, "converter/export_appearance.py");
			if (!Unique(exporter, """
				def update_manifest(manifest,job):
				    if 'paired_model_stem' in job:
				        from archives import patch_title
				        manifest.clear()
				""") ||
				!Unique(exporter, "                        Options=[dict(Name='启用', Include=['Addon'])], Author=job['author'],") ||
				!Unique(exporter, """
				        update_manifest(manifest,job)
				        changes[manifest_path]=json.dumps(manifest,ensure_ascii=False).encode()
				"""))
			{
				log("IAS 跳过配色适配：无法确认官方导出仍会清除作者选项，保留官方选择。");
				return null;
			}
			using var zip = ZipFile.OpenRead(model);
			var plan = InspectPalette(zip, options);
			if (plan is null) log("IAS 跳过配色适配：选项冲突组或资源覆盖关系不明确，保留官方选择。");
			return plan;
		}
		catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or InvalidOperationException or FormatException)
		{
			log($"IAS 跳过配色适配，保留官方选择：{ex.Message}");
			return null;
		}
	}

	private static Palette? InspectPalette(ZipArchive zip, IasConversionOption[] options)
	{
		var root = ReadManifest(zip);
		if (root?["Options"] is not JsonArray branches || branches.Count != options.Length ||
			root["Exclude"] is not null || root["Include"] is not null) return null;
		var patches = zip.Entries.Where(e => Patch.IsMatch(e.Name)).ToArray();
		var unclaimed = patches.ToHashSet();
		string? model = null, archive = null;
		Color? basis = null;
		var overlays = new List<Color>();
		var baseTextures = new HashSet<ulong>();
		var replacements = new HashSet<ulong>();
		var conflicts = options.Where(o => o.Conflicts is { Length: > 0 }).Select(o => o.Key).ToHashSet();
		for (var i = 0; i < branches.Count; i++)
		{
			var key = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
			var option = options.SingleOrDefault(o => o.Key == key);
			if (option is null || branches[i] is not JsonObject branch || branch["Include"] is not JsonArray paths ||
				branch["SubOptions"] is JsonArray { Count: > 0 } || branch["Exclude"] is not null) return null;
			var prefixes = paths.Select(p => (p?.GetValue<string>() ?? throw new InvalidDataException("选项路径为空")).TrimEnd('/') + "/").ToArray();
			var members = patches.Where(e => prefixes.Any(p => e.FullName.StartsWith(p, StringComparison.OrdinalIgnoreCase))).ToArray();
			if (members.Length == 0 || !members.All(unclaimed.Remove)) return null;
			if (!conflicts.Contains(key))
			{
				if (model is not null || !members.Any(e => Resources(e).Any(r => r.Type == Unit))) return null;
				model = key;
				continue;
			}
			if (members.Length != 1 || !conflicts.SetEquals(option.Conflicts!.Append(key))) return null;
			var entry = members[0];
			archive ??= entry.Name;
			if (!archive.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)) return null;
			var rows = Resources(entry).ToArray();
			if (rows.Length == 0 || rows.Any(r => r.Type is not (Material or Texture))) return null;
			var color = new Color(key, option.Name, entry.FullName);
			if (rows.Any(r => r.Type == Material))
			{
				if (basis is not null) return null;
				basis = color;
				baseTextures.UnionWith(rows.Where(r => r.Type == Texture).Select(r => r.Id));
			}
			else
			{
				overlays.Add(color);
				replacements.UnionWith(rows.Select(r => r.Id));
			}
		}
		return model is not null && basis is not null && overlays.Count > 0 && unclaimed.Count == 0 &&
			replacements.IsSubsetOf(baseTextures) ? new(model, basis, [.. overlays]) : null;
	}

	private static IEnumerable<(ulong Id, ulong Type)> Resources(ZipArchiveEntry entry)
	{
		using var reader = new BinaryReader(entry.Open());
		if (reader.ReadUInt32() != 0xf0000011) throw new InvalidDataException("Patch 标识错误");
		var types = reader.ReadUInt32();
		var rows = reader.ReadUInt32();
		var start = 72L + types * 32L;
		if (start + 80L * rows > entry.Length || start > 1024 * 1024 || rows > 100000)
			throw new InvalidDataException("Patch 目录超出范围");
		var buffer = new byte[80];
		reader.BaseStream.ReadExactly(new byte[(int)start - 12]);
		for (var i = 0; i < rows; i++)
		{
			reader.BaseStream.ReadExactly(buffer);
			yield return (BitConverter.ToUInt64(buffer, 0), BitConverter.ToUInt64(buffer, 8));
		}
	}

	private static JsonObject? ReadManifest(ZipArchive zip)
	{
		var entry = zip.Entries.SingleOrDefault(e => e.FullName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
		if (entry is null || entry.Length > 1024 * 1024) return null;
		using var input = entry.Open();
		return JsonNode.Parse(input) as JsonObject;
	}

	// A finished role can put its prerequisite before the actual model.
	// Require official confirmation of the model alone and the full selection.
	internal static async Task<bool> IsReadySelectionAsync(string path, IasConversionOption[] options,
		Func<string[], Task<string?>> inspect, Action<string> log)
	{
		if (options.Length == 0 || options.Any(o => string.IsNullOrWhiteSpace(o.Key)) ||
			options.Select(o => o.Key).Distinct().Count() != options.Length) return false;
		try
		{
			if (IsPaletteOutput(path)) return await inspect([options[0].Key]) == "ready";
			if (options.Length < 2 || options.Any(o => o.Conflicts is not { Length: 0 })) return false;
			var first = await inspect([options[0].Key]);
			if (first == "unsupported" && options.Length == 2)
			{
				if (await inspect([options[1].Key]) != "ready") return false;
			}
			else if (first != "ready") return false;
			return await inspect(options.Select(o => o.Key).ToArray()) == "ready";
		}
		catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
		{
			log($"IAS 跳过成品选项复核，保留官方分类：{ex.GetBaseException().Message}");
			return false;
		}
	}

	internal static bool IsPaletteOutput(string path)
	{
		try
		{
			JsonObject? root;
			if (Directory.Exists(path))
			{
				var file = new FileInfo(Path.Combine(path, "manifest.json"));
				if (!file.Exists || file.Length > 1024 * 1024) return false;
				using var stream = file.OpenRead();
				root = JsonNode.Parse(stream) as JsonObject;
			}
			else
			{
				using var zip = ZipFile.OpenRead(path);
				root = ReadManifest(zip);
			}
			return root?[OverlayKey]?.GetValue<bool>() == true && root["Options"] is JsonArray { Count: 1 } options &&
				options[0]?["SubOptions"] is JsonArray { Count: > 1 };
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or JsonException)
		{
			return false;
		}
	}

	// The official batch writer owns all model and base material data. Only add
	// alternatives to its single, flat activation option if it still discards them.
	internal static void RestorePalette(string model, string output, Palette plan, string selected, Action<string> warn)
	{
		using var source = ZipFile.OpenRead(model);
		using var target = ZipFile.Open(output, ZipArchiveMode.Update);
		var manifest = ReadManifest(target);
		var archive = Path.GetFileName(plan.Base.Stem)[..16];
		var slots = target.Entries.Select(e => Patch.Match(e.Name))
			.Where(m => m.Success && archive.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
			.Select(m => int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
		if (manifest?["Options"] is not JsonArray { Count: 1 } options || options[0] is not JsonObject host ||
			host["SubOptions"] is not null || host["Include"] is not JsonArray { Count: 1 } include ||
			include[0]?.GetValue<string>() != "Addon" || target.Entries.Any(e => e.FullName.StartsWith("Colors/", StringComparison.OrdinalIgnoreCase)) ||
			slots.Length == 0 || slots.Max() >= 4095)
		{
			warn("IAS 配色输出结构已变化，保留官方成品，未写入配色子选项。");
			return;
		}
		var choices = new JsonArray(new JsonObject { ["Name"] = plan.Base.Name, ["Include"] = new JsonArray() });
		for (var i = 0; i < plan.Overlays.Length; i++)
		{
			var color = plan.Overlays[i];
			var folder = $"Colors/{i + 1:00}";
			foreach (var suffix in new[] { "", ".stream", ".gpu_resources" })
			{
				var entry = source.Entries.SingleOrDefault(e => e.FullName.Equals(color.Stem + suffix, StringComparison.OrdinalIgnoreCase));
				if (entry is null && suffix.Length != 0) continue;
				using var input = (entry ?? throw new InvalidDataException("配色源补丁已变化。")).Open();
				using var destination = target.CreateEntry($"{folder}/{archive}.patch_{slots.Max() + 1}{suffix}").Open();
				input.CopyTo(destination);
			}
			var option = new JsonObject { ["Name"] = color.Name, ["Include"] = new JsonArray(folder) };
			choices.Insert(selected == color.Key ? 0 : choices.Count, option);
		}
		manifest[OverlayKey] = true;
		host["SubOptions"] = choices;
		using var stream = target.Entries.Single(e => e.FullName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)).Open();
		stream.SetLength(0);
		JsonSerializer.Serialize(stream, manifest);
	}
}
