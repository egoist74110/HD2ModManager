using System.Buffers.Binary;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record IasModelEdit(double Thigh, double Round, double Chest, int[] Hidden, ChestTuning Tuning = default, IasLocalSculpt? Sculpt = null)
{
    public AnimeTone? Tone { get; init; }
    public HairTone? Hair { get; init; }
    public IReadOnlyDictionary<string,IasSocketFrame?>? Sockets { get; init; }
    public bool HasChanges => Sockets?.Count > 0 || Tone != null || HasBodyChanges || Sculpt is { Strength: not 0 } || Hidden.Length != 0;
    internal bool HasBodyChanges => Thigh != 0 || Round != 0 || Chest != 0 || Tuning != default;

    public Vec3 Transform(Vec3 p, double weight, IasFitMesh mesh, out double coverage)
    {
        coverage = 0;
        var result = HasBodyChanges ? IasBodyPreview.Move(p,Thigh,Round,Chest,mesh.Region,weight,Tuning) : p;
        if (Sculpt is { } field && field.Includes(mesh.UnitId))
            result += field.Offset(p,out coverage);
        return result;
    }
}

public sealed partial class IasStandardConverter
{
    public static async Task<IReadOnlyDictionary<string,string>> WriteEditorAsync(
        IasPreviewPart outfit, IasModelEdit edit, string stage, CancellationToken ct)
    {
        if (edit.Sockets is { Count: > 0 } sockets)
        {
            var other = edit with { Sockets = null };
            var staged = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if (other.HasChanges)
                foreach (var pair in await WriteEditorAsync(outfit, other, stage, ct).ConfigureAwait(false))
                    staged.Add(pair.Key, pair.Value);
            await WriteSocketsAsync(outfit, sockets, staged, stage, ct).ConfigureAwait(false);
            return staged;
        }
        if (!edit.HasChanges || edit.Sculpt is { Valid: false } || !edit.Tuning.Valid || new[]{edit.Thigh,edit.Round,edit.Chest}.Any(v => !double.IsFinite(v) || Math.Abs(v)>1))
            throw new InvalidDataException("请先调整模型。");
        if (edit.Tone != null && !(edit with { Tone = null }).HasChanges)
        {
            var files = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if (AnimeTone.Process(outfit,edit.Tone,files,stage,ct) == null || files.Count == 0)
                throw new InvalidDataException("未找到可调整的渲染材质。");
            await IasMaterialResolver.BakeToneAsync(outfit,edit.Tone,files,ct,edit.Hair ?? outfit.Hair).ConfigureAwait(false);
            return files;
        }
        if (outfit.MaterialOnly) throw new InvalidDataException("当前仅支持材质调整。");
        var original = await ReadEditorModelAsync(outfit, ct).ConfigureAwait(false);
        var hidden = edit.Hidden.SelectMany(original.LinkedPieces).ToHashSet();
        if (hidden.Any(i => i<0 || i>=original.Meshes.Count) || hidden.Count == original.Meshes.Count)
            throw new InvalidDataException("至少保留一个可见分区。");
        var visibleUnits = original.Meshes.Where((_,i)=>!hidden.Contains(i)).Select(m=>m.UnitId).ToHashSet();
        if (outfit.Appearances.Any(a=>!a.Units.Any(visibleUnits.Contains)))
            throw new InvalidDataException("每种 F4 外观至少保留一个可见小件。");
        if (edit.Sculpt is { Strength: not 0 } brush && !original.Meshes.Where((_,i)=>!hidden.Contains(i))
            .Any(m=>brush.Includes(m.UnitId) && m.Points.Any(p=>brush.Offset(p,out _).Length>1e-7)))
            throw new InvalidDataException("局部塑形没有影响可见顶点，请重新选点或扩大半径。");
        if ((edit.Chest != 0 || edit.Tuning != default) && !original.Meshes.Any(m=>m.Region.Depth>0)) throw new InvalidDataException("没有识别到独立的左右胸部权重。");
        var outputs = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var reader = new PatchUnitMeshReader();

        foreach (var part in outfit.Ensemble!)
        {
            ct.ThrowIfCancellationRequested();
            var d = part.Data;
            var unit = await reader.ReadPreviewAsync(d.Unit,d.Entries,ct).ConfigureAwait(false);
            if (UnitSourceVisibilityClassifier.Classify(unit).IsHidden) continue;
            var model = unit.Model;
            var pieces = original.Meshes.Select((Mesh, Index) => (Mesh, Index)).Where(x => x.Mesh.UnitId == part.Id).ToArray();
            if (pieces.Length == 0) continue;
            var hide = new Dictionary<(int Mesh, int Section), HashSet<int>?>();
            foreach (var group in pieces.GroupBy(x => (x.Mesh.MeshIndex, x.Mesh.SectionIndex)))
            {
                var removed = group.Where(x => hidden.Contains(x.Index)).ToArray();
                if (removed.Length == 0) continue;
                hide[group.Key] = removed.Length == group.Count() ? null :
                    removed.SelectMany(x => x.Mesh.Faces).ToHashSet();
            }
            if (hide.Count == 0 && !edit.HasBodyChanges &&
                !(edit.Sculpt is { Strength: not 0 } local && local.Includes(part.Id) &&
                  pieces.Any(x=>x.Mesh.Points.Any(p=>local.Offset(p,out _).Length>0)))) continue;
            if (model.StreamInfoOffset == 0) throw new InvalidDataException("共享 Composite 网格暂不支持保存。");
            var toc = d.Unit.SourceFilePath;
            var gpu = toc + ".gpu_resources";
            if (!outputs.TryGetValue(toc,out var staged))
            {
                var folder = Directory.CreateDirectory(Path.Combine(stage,Guid.NewGuid().ToString("N"))).FullName;
                staged = Path.Combine(folder,Path.GetFileName(toc));
                File.Copy(toc,staged);
                File.Copy(gpu,staged+".gpu_resources");
                // These are private copies, never links into the installed library.
                File.SetAttributes(staged,FileAttributes.Normal);
                File.SetAttributes(staged+".gpu_resources",FileAttributes.Normal);
                outputs.Add(toc,staged);
                outputs.Add(gpu,staged+".gpu_resources");
            }
            using var data = File.Open(staged+".gpu_resources",FileMode.Open,FileAccess.ReadWrite);
            using var header = File.OpenWrite(staged);
            var buffer = new byte[checked((int)d.Unit.GpuResourceSize)];
            data.Position = checked((long)d.Unit.GpuResourceOffset);
            data.ReadExactly(buffer);
            EditUnit(model,buffer,header,checked((long)d.Unit.TocDataOffset),hide,(v,w)=>edit.Transform(v,w,pieces[0].Mesh,out _),pieces[0].Mesh.Pair,ct);
            data.Position = checked((long)d.Unit.GpuResourceOffset);
            data.Write(buffer);
        }

        // Rebind the same selected units to staged files; offsets and asset keys never change.
        var reread = new IasPreviewPart(outfit.Data) { Appearances = outfit.Appearances, Ensemble = outfit.Ensemble.Select(p =>
        {
            var d = p.Data;
            return outputs.TryGetValue(d.Unit.SourceFilePath,out var path)
                ? new IasPreviewPart(d with { Unit = d.Unit with { SourceFilePath = path },
                    Entries = d.Entries.Select(e=>e with { SourceFilePath = path }).ToArray() }) : p;
        }).ToArray() };
        var actual = await ReadEditorModelAsync(reread,ct).ConfigureAwait(false);
        var expected = original.Meshes.Where((_,i)=>!hidden.Contains(i)).ToArray();
        if (actual.Meshes.Count != expected.Length) throw new InvalidDataException("成品可见分区数量与预览不符。");
        for (int i=0;i<expected.Length;i++)
        {
            var a = actual.Meshes[i];
            var b = expected[i];
            if (!a.Indices.SequenceEqual(b.Indices) || a.Points.Length != b.Points.Length ||
                a.Points.Where((v,j)=>(v-edit.Transform(b.Points[j], b.ChestInfluence(j),b,out _)).Length > .00001).Any())
                throw new InvalidDataException($"成品分区 {i+1} 与预览不符。");
        }
        if (edit.Tone != null && AnimeTone.Process(outfit, edit.Tone, outputs, stage, ct) == null)
            throw new InvalidDataException("未找到匹配的渲染材质，请重新打开角色。");
        if (edit.Tone != null)
            await IasMaterialResolver.BakeToneAsync(outfit,edit.Tone,outputs,ct,edit.Hair ?? outfit.Hair).ConfigureAwait(false);
        return outputs;
    }

    // Slot ids can be regenerated independently for each LOD, including shadows.
    // Identical per-section face order and bind-space positions preserve face numbers.
    internal static int MatchEditorLod(UnitRawMeshData source, IReadOnlyList<UnitRawMeshData> candidates,
        Func<UnitRawMeshData, int, Vec3> point)
    {
        bool SameGeometry(UnitRawMeshData other)
        {
            if (source.Vertices.Count == 0 || source.Vertices.Count != other.Vertices.Count ||
                source.Sections.Count != other.Sections.Count ||
                !source.Sections.Zip(other.Sections).All(pair => pair.First.Triangles.SequenceEqual(pair.Second.Triangles)))
                return false;
            for (var i = 0; i < source.Vertices.Count; i++)
                if (!((point(source, i) - point(other, i)).Length <= 1e-6)) return false;
            return true;
        }

        var exact = candidates.Where(SameGeometry).ToArray();
        if (exact.Length == 1) return exact[0].MeshInfoIndex;
        // Preserve material-based matching for simplified LODs. For duplicate
        // geometry, only allow the original slots to disambiguate those copies.
        var matches = (exact.Length == 0 ? candidates : exact).Where(other =>
            other.Sections.Select(s => s.MaterialSlotId).SequenceEqual(source.Sections.Select(s => s.MaterialSlotId))).ToArray();
        if (matches.Length != 1)
            throw new InvalidDataException("无法唯一确定对应的远景或阴影网格，已取消隐藏以免影响其他部件。");
        return matches[0].MeshInfoIndex;
    }

    private static Dictionary<(int Mesh, int Section), HashSet<int>?> ExpandEditorLods(
        UnitMeshModel model, Dictionary<(int Mesh, int Section), HashSet<int>?> hide, CancellationToken ct)
    {
        if (hide.Count == 0) return hide;
        var result = new Dictionary<(int, int), HashSet<int>?>(hide);
        var meshes = model.Meshes.Where(m => m.LodIndex >= 0 && !m.SemanticInfo.IsCullingBody && m.Sections.Count > 0)
            .ToDictionary(m => m.Index);
        var worlds = meshes.Values.ToDictionary(m => m.Index, m =>
            Hd2RigReader.FromHd2RowVector(model.TransformInfo.Matrices[(int)m.TransformIndex].Values));
        Vec3 Point(UnitRawMeshData mesh, int index)
        {
            var pos = IasNativeMesh.Component(mesh.Vertices[index], 0).FloatValues;
            if (pos.Length < 3) throw new InvalidDataException("网格坐标解码失败，无法核对远景部件。");
            return worlds[mesh.MeshInfoIndex].TransformPoint(new(pos[0], pos[1], pos[2]));
        }

        var levels = model.RawMeshData.Where(m => meshes.ContainsKey(m.MeshInfoIndex))
            .GroupBy(m => m.LodIndex).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var group in hide.GroupBy(entry => entry.Key.Mesh))
        {
            var source = levels[0].Single(m => m.MeshInfoIndex == group.Key);
            foreach (var (level, candidates) in levels)
            {
                if (level == 0) continue;
                ct.ThrowIfCancellationRequested();
                var target = MatchEditorLod(source, candidates, Point);
                var far = candidates.Single(m => m.MeshInfoIndex == target);
                if (MatchEditorLod(far, levels[0], Point) != group.Key)
                    throw new InvalidDataException("多个近景网格共用远景，无法安全隐藏。");
                foreach (var entry in group)
                {
                    var section = entry.Key.Section;
                    if (entry.Value != null && !source.Sections[section].Triangles.SequenceEqual(far.Sections[section].Triangles))
                        throw new InvalidDataException("远景分区拓扑不同，无法安全隐藏小件。");
                    result.Add((target, section), entry.Value);
                }
            }
        }
        return result;
    }

    private static void EditUnit(UnitMeshModel model, byte[] buffer, FileStream header, long toc,
        Dictionary<(int Mesh,int Section), HashSet<int>?> hide, Func<Vec3,double,Vec3> move, ChestPair pair, CancellationToken ct)
    {
        var writes = new Dictionary<int,Vec3>();
        var hiddenIndices = new HashSet<int>();
        var visibleIndices = new HashSet<int>();
        var targets = ExpandEditorLods(model, hide, ct);
        foreach (var raw in model.RawMeshData.Where(m=>m.LodIndex>=0))
        {
            ct.ThrowIfCancellationRequested();
            var info = model.Meshes.Single(m=>m.Index==raw.MeshInfoIndex);
            if (info.SemanticInfo.IsCullingBody || info.Sections.Count==0) continue;
            var stream = model.Streams.Single(s=>s.Index==info.StreamIndex);
            var world = Hd2RigReader.FromHd2RowVector(model.TransformInfo.Matrices[(int)info.TransformIndex].Values);
            var inverse = world.Inverse();
            var start = info.Sections.Min(s=>s.VertexOffset);
            var size = stream.IndexBufferType == 1 ? 4 : 2;
            for (int i=0;hide.Count>0 && i<info.Sections.Count;i++)
            {
                if (LilToonUnit.IsOverlay(info.Sections,i)) continue; // 与原段共用索引，随原段一起隐藏。
                var s = info.Sections[i];
                var offset = checked((int)(stream.IndexBufferOffset+s.IndexOffset*size));
                bool target = targets.TryGetValue((info.Index, i), out var subset);
                var indices = buffer.AsSpan(offset,checked((int)s.NumIndices*size));
                for (int j=0;j+3*size<=indices.Length;j+=3*size)
                {
                    bool remove = target && (subset == null || subset.Contains(j/(3*size)));
                    var range = remove ? hiddenIndices : visibleIndices;
                    for (int k=0;k<3;k++) range.Add(checked(offset+j+k*size));
                    if (!remove) continue;
                    indices.Slice(j,size).CopyTo(indices.Slice(j+size,size));
                    indices.Slice(j,size).CopyTo(indices.Slice(j+2*size,size));
                }
            }
            if (stream.Components.Any(c=>c.Size==0) || stream.Components.Sum(c=>(long)c.Size)!=stream.VertexStride)
                throw new InvalidDataException("无法验证顶点步长。");
            var position = stream.Components.Single(c=>c.Type==0 && c.Index==0);
            if (position.FormatName!="vec3_float") throw new InvalidDataException("暂不支持该坐标格式。");
            int Offset(UnitStreamComponentInfo field) => stream.Components.TakeWhile(c=>c!=field).Sum(c=>(int)c.Size);
            int posOffset = Offset(position);
            var normal = stream.Components.FirstOrDefault(c=>c.FormatName=="unk_normal");
            int normalOffset = normal==null ? -1 : Offset(normal);
            bool changed = false;
            var mask = new double[raw.Vertices.Count];
            if (pair.Slots.Count>0 && raw.Vertices.FirstOrDefault()?.Components.Any(c=>c.Type==7)==true)
            {
                var bones = model.BoneInfos.Single(b=>b.Index==raw.LodIndex);
                foreach (var group in raw.Sections.Zip(info.Sections).GroupBy(g=>g.Second.GroupIndex))
                {
                    var faces=group.SelectMany(g=>g.First.Triangles).Where(f=>f.A!=f.B && f.B!=f.C && f.C!=f.A).ToArray();
                    if (faces.Length==0) continue;
                    var weights=IasNativeMesh.ReadGroupWeights(raw,bones,group.Key,faces,model.TransformInfo.Matrices.Count);
                    foreach(var (index,influences) in weights) mask[index]=pair.Influence(influences);
                }
            }
            foreach (var vertex in raw.Vertices)
            {
                if ((vertex.Index & 4095)==0) ct.ThrowIfCancellationRequested();
                var xyz = IasNativeMesh.Component(vertex,0).FloatValues;
                var point = new Vec3(xyz[0],xyz[1],xyz[2]);
                var v = world.TransformPoint(point);
                var influence = pair.Surface?.Sample(v) ?? mask[vertex.Index];
                Vec3 Local(Vec3 p) => inverse.TransformPoint(move(world.TransformPoint(p),influence));
                var moved = move(v,influence);
                if (v == moved) continue;
                var local = inverse.TransformPoint(moved);
                if (!float.IsFinite((float)local.X) || !float.IsFinite((float)local.Y) || !float.IsFinite((float)local.Z))
                    throw new InvalidDataException("变形后的坐标无效。");
                var offset = checked((int)(stream.VertexBufferOffset+(start+vertex.Index)*stream.VertexStride));
                if (offset+stream.VertexStride>buffer.Length || start+vertex.Index>=stream.NumVertices)
                    throw new InvalidDataException("顶点超出原始缓冲区。");
                xyz[0]=(float)local.X; xyz[1]=(float)local.Y; xyz[2]=(float)local.Z;
                changed = true;
                if (writes.TryGetValue(offset,out var prior))
                {
                    if ((prior-local).Length>.000001) throw new InvalidDataException("共享顶点变形冲突。");
                    continue;
                }
                writes.Add(offset,local);
                for (int k=0;k<3;k++) BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(offset+posOffset+4*k),xyz[k]);
                if (normal == null) continue;
                var n = vertex.Components.Single(c=>c.Type==normal.Type && c.Index==normal.Index).FloatValues;
                // Cofactor of the local deformation gradient transports the authored normal.
                const double h=.00001;
                var a=Local(point+new Vec3(h,0,0))-local;
                var b=Local(point+new Vec3(0,h,0))-local;
                var c=Local(point+new Vec3(0,0,h))-local;
                var result=(Vec3.Cross(b,c)*n[0]+Vec3.Cross(c,a)*n[1]+Vec3.Cross(a,b)*n[2])*(1/(h*h));
                var bytes=buffer.AsSpan(offset+normalOffset,4);
                var packed=CanonicalMeshPreparation.PackOctNormal([(float)result.X,(float)result.Y,(float)result.Z]);
                BinaryPrimitives.WriteUInt32LittleEndian(bytes,(BinaryPrimitives.ReadUInt32LittleEndian(bytes)&0xfff00000u)|packed);
            }
            if (changed && CanonicalCullingBounds.TryCompute(raw) is { } bounds)
            {
                var union=CanonicalCullingBounds.Union(info.CullingBounds.Values,bounds);
                header.Position=checked(toc+info.Offset+8);
                foreach (var value in union) header.Write(BitConverter.GetBytes(value));
            }
        }
        if (hiddenIndices.Overlaps(visibleIndices)) throw new InvalidDataException("隐藏分区与可见分区共用索引。");
    }
}
