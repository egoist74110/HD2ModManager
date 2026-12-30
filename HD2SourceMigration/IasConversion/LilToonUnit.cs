using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

/// <summary>
/// 给使用 lilToon 材质的网格补上切线数据和两层叠加绘制段。
/// 顶点顺序、索引、骨骼权重和原有绘制段都不变，新增段与原段共用同一段索引。
/// </summary>
internal static class LilToonUnit
{
    /// <summary>叠加层重复前面某一段的全部三角面。预览和编辑只认第一段。</summary>
    internal static bool IsOverlay(IReadOnlyList<UnitMeshSectionInfo> sections, int index)
    {
        var s = sections[index];
        if (s.NumIndices == 0) return false;
        for (int i=0;i<index;i++)
            if (sections[i] is var o && o.IndexOffset==s.IndexOffset && o.NumIndices==s.NumIndices &&
                o.VertexOffset==s.VertexOffset && o.GroupIndex==s.GroupIndex) return true;
        return false;
    }

    internal static (byte[] Toc, byte[] Gpu)? Rewrite(byte[] source, byte[] gpu, IReadOnlyDictionary<ulong,ulong[]> layers)
    {
        var model = new UnitMeshReader().Read(source,gpu,options: UnitMeshReadOptions.StructureOnly);
        var bindings = Bindings(model.Materials,out bool ambiguous);
        if (!bindings.Values.Any(layers.ContainsKey)) return null;
        if (ambiguous) throw Unsupported("材质表");
        if (model.StreamInfoOffset == 0 || model.CompositeRef != 0) throw Unsupported("共享网格");
        var toc = source.ToArray();
        bool Uses(UnitMeshSectionInfo s) => bindings.TryGetValue(s.MaterialSlotId,out var id) && layers.ContainsKey(id);
        var streams = model.Meshes.Where(m=>m.Sections.Any(Uses)).Select(m=>(int)m.StreamIndex).ToHashSet();
        var output = new MemoryStream();
        foreach (var stream in model.Streams)
        {
            int at = checked((int)stream.Offset);
            var vertices = gpu.AsSpan(checked((int)stream.VertexBufferOffset),checked((int)stream.VertexBufferSize)).ToArray();
            var indices = gpu.AsSpan(checked((int)stream.IndexBufferOffset),checked((int)stream.IndexBufferSize)).ToArray();
            if (streams.Contains(stream.Index))
            {
                var fields = Expand(stream,vertices,indices,model.Meshes.Where(m=>m.StreamIndex==stream.Index),out vertices,out int stride);
                var table = toc.AsSpan(at+8,320);
                table.Clear();
                for (int i=0;i<fields.Count;i++)
                {
                    Write(table,20*i,fields[i].Type);
                    Write(table,20*i+4,fields[i].Format);
                    Write(table,20*i+8,fields[i].Index);
                    BinaryPrimitives.WriteUInt64LittleEndian(table[(20*i+12)..],fields[i].Unknown);
                }
                BinaryPrimitives.WriteUInt64LittleEndian(toc.AsSpan(at+328),(ulong)fields.Count);
                Write(toc,at+356,(uint)stride);
            }
            Store(vertices,at+416);
            Store(indices,at+424);
        }

        void Store(byte[] data, int field)
        {
            while (output.Length%16 != 0) output.WriteByte(0);
            Write(toc,field,checked((uint)output.Length));
            Write(toc,field+4,checked((uint)data.Length));
            output.Write(data);
        }
        return (Sections(model,toc,bindings,layers),output.ToArray());
    }

    /// <summary>有些模型把同一槽位登记两次。指向同一材质时没有歧义，指向不同时无法确认哪份生效。</summary>
    internal static Dictionary<uint,ulong> Bindings(IEnumerable<UnitMaterialBinding> materials, out bool ambiguous)
    {
        var result = new Dictionary<uint,ulong>();
        ambiguous = false;
        foreach (var m in materials)
            if (!result.TryAdd(m.SectionId,m.MaterialId)) ambiguous |= result[m.SectionId] != m.MaterialId;
        return result;
    }

    private sealed record Field(uint Type, uint Format, uint Index, ulong Unknown, int Size);

    private static List<Field> Expand(UnitStreamInfo stream, byte[] source, byte[] indices, IEnumerable<UnitMeshInfo> meshes,
        out byte[] result, out int stride)
    {
        int count = checked((int)stream.NumVertices), old = checked((int)stream.VertexStride);
        var offsets = new Dictionary<(uint,uint),(UnitStreamComponentInfo Info,int At)>();
        int size = 0;
        foreach (var c in stream.Components)
        {
            if (c.Size == 0 || !offsets.TryAdd((c.Type,c.Index),(c,size))) throw Unsupported("顶点格式");
            size += (int)c.Size;
        }
        // 只重排认识的字段：坐标、法线、贴图坐标、颜色、骨骼索引和权重。
        if (size != old || source.Length < (long)count*old || stream.Components.Any(c=>c.Type is not (0 or 1 or 4 or 5 or 6 or 7)) ||
            !offsets.TryGetValue((0,0),out var position) || position.Info.Format != 2 ||
            !offsets.TryGetValue((1,0),out var normal) || normal.Info.Format != 30 || !offsets.ContainsKey((4,0)))
            throw Unsupported("顶点格式");
        var points = new Vec3[count];
        var normals = new Vec3[count];
        var uv = new (float U,float V)[3][];
        for (uint i=0;i<3;i++)
        {
            uv[i] = new (float,float)[count];
            if (!offsets.TryGetValue((4,i),out var field)) continue;
            if (field.Info.Format is not (1 or 33)) throw Unsupported("贴图坐标格式");
            for (int v=0;v<count;v++)
            {
                var data = source.AsSpan(v*old+field.At);
                uv[i][v] = field.Info.Format == 1 ? (Single(data),Single(data[4..]))
                    : ((float)BinaryPrimitives.ReadHalfLittleEndian(data),(float)BinaryPrimitives.ReadHalfLittleEndian(data[2..]));
            }
        }
        for (int v=0;v<count;v++)
        {
            var data = source.AsSpan(v*old);
            points[v] = new(Single(data[position.At..]),Single(data[(position.At+4)..]),Single(data[(position.At+8)..]));
            var packed = BinaryPrimitives.ReadUInt32LittleEndian(data[normal.At..]);
            normals[v] = Unpack((packed&1023)/1023d,((packed>>10)&1023)/1023d);
        }
        var (tangents,bitangents,signs) = Tangents(stream,indices,meshes,points,normals,uv[0]);

        var kept = stream.Components.Where(c=>c.Type is 6 or 7).ToArray();
        if (kept.Length == 0 || kept[0].Type != 7) throw Unsupported("骨骼权重格式");
        var fields = new List<Field>
        {
            new(5,4,0,0,4), new(0,2,0,position.Info.Unknown,12), new(1,30,0,normal.Info.Unknown,4),
            new(4,3,0,0,16), new(4,3,1,0,16), new(4,3,2,0,16)
        };
        fields.AddRange(kept.Select(c=>new Field(c.Type,c.Format,c.Index,c.Unknown,(int)c.Size)));
        if (fields.Count > 16) throw Unsupported("顶点格式");
        stride = fields.Sum(f=>f.Size);
        result = new byte[checked(count*stride)];
        bool colored = offsets.TryGetValue((5,0),out var color) && color.Info.Format == 4;
        for (int v=0;v<count;v++)
        {
            var from = source.AsSpan(v*old,old);
            var to = result.AsSpan(v*stride,stride);
            if (colored) from.Slice(color.At,4).CopyTo(to); else to[..4].Fill(255);
            from.Slice(position.At,12).CopyTo(to[4..]);
            from.Slice(normal.At,4).CopyTo(to[16..]);
            Put(to[20..],uv[0][v].U,uv[0][v].V,(float)-signs[v],0);
            var t = Pack(tangents[v]);
            Put(to[36..],uv[1][v].U,uv[1][v].V,t.X,t.Y);
            var b = Pack(bitangents[v]);
            Put(to[52..],uv[2][v].U,uv[2][v].V,b.X,b.Y);
            int next = 68;
            foreach (var c in kept)
            {
                from.Slice(offsets[(c.Type,c.Index)].At,(int)c.Size).CopyTo(to[next..]);
                next += (int)c.Size;
            }
        }
        return fields;
    }

    private static (Vec3[] Tangent,Vec3[] Bitangent,double[] Sign) Tangents(UnitStreamInfo stream, byte[] indices,
        IEnumerable<UnitMeshInfo> meshes, Vec3[] points, Vec3[] normals, (float U,float V)[] uv)
    {
        var tangent = new Vec3[points.Length];
        var bitangent = new Vec3[points.Length];
        var sign = new double[points.Length];
        var seen = new HashSet<(uint,uint,uint)>();
        bool wide = stream.NumIndices > 0 && indices.Length/stream.NumIndices >= 4;
        foreach (var s in meshes.SelectMany(m=>m.Sections))
        {
            if (!seen.Add((s.VertexOffset,s.IndexOffset,s.NumIndices))) continue;
            for (uint i=0;i+2<s.NumIndices;i+=3)
            {
                int A = Index(i), B = Index(i+1), C = Index(i+2);
                Vec3 e1 = points[B]-points[A], e2 = points[C]-points[A];
                double u1 = uv[B].U-uv[A].U, v1 = uv[B].V-uv[A].V, u2 = uv[C].U-uv[A].U, v2 = uv[C].V-uv[A].V;
                var facing = Math.Sign(u1*v2-u2*v1);
                var weight = Vec3.Cross(e1,e2).Length*facing;
                if (weight == 0) continue;
                var t = Unit(e1*v2-e2*v1)*weight;
                var b = Unit(e2*u1-e1*u2)*weight;
                foreach (var v in new[]{A,B,C})
                {
                    tangent[v] += t;
                    bitangent[v] += b;
                }
            }

            int Index(uint i)
            {
                long at = s.IndexOffset+i;
                long value = s.VertexOffset+(wide ? BinaryPrimitives.ReadUInt32LittleEndian(indices.AsSpan(checked((int)(4*at))))
                    : BinaryPrimitives.ReadUInt16LittleEndian(indices.AsSpan(checked((int)(2*at)))));
                return value < points.Length ? (int)value : throw new InvalidDataException("模型索引越界，已保留原渲染。");
            }
        }
        for (int v=0;v<points.Length;v++)
        {
            var n = normals[v];
            var t = tangent[v]-n*Vec3.Dot(tangent[v],n);
            if (t.Length < 1e-12) t = Vec3.Cross(n,Math.Abs(n.Y) < .9 ? new(0,1,0) : new(1,0,0));
            t = Unit(t);
            var side = Vec3.Cross(n,t);
            sign[v] = Vec3.Dot(side,bitangent[v]) < 0 ? -1 : 1;
            tangent[v] = t;
            bitangent[v] = side*sign[v];
        }
        return (tangent,bitangent,sign);
    }

    // 网格表后面紧跟材质表。两张表变长后整体重写，保留其后的原始字节。
    private static byte[] Sections(UnitMeshModel model, byte[] toc, Dictionary<uint,ulong> bindings, IReadOnlyDictionary<ulong,ulong[]> layers)
    {
        int table = checked((int)model.MeshInfoOffset), count = model.Meshes.Count;
        int materials = checked((int)model.MaterialsOffset), end = checked((int)model.EndingOffset);
        var slots = model.Materials.Select(m=>(m.SectionId,m.MaterialId)).ToList();
        var used = slots.Select(s=>s.SectionId).ToHashSet();
        var added = new Dictionary<ulong,uint>();
        uint Slot(ulong material)
        {
            if (added.TryGetValue(material,out var id)) return id;
            id = Hd2NameHash.Of($"liltoon_{material:x16}");
            while (!used.Add(id)) id++;
            slots.Add((id,material));
            return added[material] = id;
        }
        int expected = table+4+8*count;
        var bodies = new List<byte[]>();
        foreach (var mesh in model.Meshes)
        {
            // 只在布局与已验证的写法一致时改写。网格之间允许有对齐留空。
            if (!Follows((int)mesh.Offset) || mesh.MaterialOffset != 128 || mesh.SectionsOffset != 128+4*mesh.NumMaterials) throw Unsupported("网格表");
            expected = checked((int)(mesh.Offset+mesh.SectionsOffset+24*mesh.NumSections));
            var ids = mesh.MaterialSlotIds.ToList();
            var sections = mesh.Sections.Select(s=>(s.MaterialIndex,s)).ToList();
            for (int layer=0;layer<2;layer++)
                foreach (var s in mesh.Sections)
                {
                    if (s.NumIndices == 0 || !bindings.TryGetValue(s.MaterialSlotId,out var material) ||
                        !layers.TryGetValue(material,out var extra) || extra.Length <= layer) continue;
                    var slot = Slot(extra[layer]);
                    if (!ids.Contains(slot)) ids.Add(slot);
                    sections.Add(((uint)ids.IndexOf(slot),s));
                }
            var body = new byte[128+4*ids.Count+24*sections.Count];
            toc.AsSpan((int)mesh.Offset,128).CopyTo(body);
            Write(body,104,(uint)ids.Count);
            Write(body,108,128);
            Write(body,120,(uint)sections.Count);
            Write(body,124,(uint)(128+4*ids.Count));
            for (int i=0;i<ids.Count;i++) Write(body,128+4*i,ids[i]);
            for (int i=0;i<sections.Count;i++)
            {
                var (index,s) = sections[i];
                int at = 128+4*ids.Count+24*i;
                Write(body,at,index);
                Write(body,at+4,s.VertexOffset);
                Write(body,at+8,s.NumVertices);
                Write(body,at+12,s.IndexOffset);
                Write(body,at+16,s.NumIndices);
                Write(body,at+20,s.GroupIndex);
            }
            bodies.Add(body);
        }
        if (!Follows(materials) || end < materials+4+12*model.Materials.Count || end > toc.Length) throw Unsupported("材质表");
        bool Follows(int next) => next >= expected && next-expected < 16 && toc.AsSpan(expected,next-expected).IndexOfAnyExcept((byte)0) < 0;
        bool aligned = end%16 == 0 && end != materials+4+12*model.Materials.Count;
        var result = new MemoryStream();
        result.Write(toc.AsSpan(0,table+4));
        int offset = 4+8*count;
        foreach (var body in bodies) { result.Write(BitConverter.GetBytes(offset)); offset += body.Length; }
        result.Write(toc.AsSpan(table+4+4*count,4*count));
        foreach (var body in bodies) result.Write(body);
        uint start = checked((uint)result.Length);
        result.Write(BitConverter.GetBytes(slots.Count));
        foreach (var (id,_) in slots) result.Write(BitConverter.GetBytes(id));
        foreach (var (_,id) in slots) result.Write(BitConverter.GetBytes(id));
        while (aligned && result.Length%16 != 0) result.WriteByte(0);
        uint stop = checked((uint)result.Length);
        result.Write(toc.AsSpan(end));
        var bytes = result.ToArray();
        Write(bytes,0x70,start);
        Write(bytes,0x60,stop);
        return bytes;
    }

    private static InvalidDataException Unsupported(string what) => new($"这个模型的{what}暂不支持 lilToon，已保留原渲染。");
    private static float Single(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadSingleLittleEndian(data);
    private static void Write(Span<byte> data, int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(data[at..],value);
    private static void Put(Span<byte> data, float a, float b, float c, float d) =>
        MemoryMarshal.AsBytes<float>([a,b,c,d]).CopyTo(data);
    private static Vec3 Unit(Vec3 v) => v.Length > 1e-20 ? v*(1/v.Length) : default;

    private static Vec3 Unpack(double x, double y)
    {
        x = 2*x-1;
        y = 2*y-1;
        double z = 1-Math.Abs(x)-Math.Abs(y);
        return Unit(z >= 0 ? new(x,y,z) : new((1-Math.Abs(y))*(x >= 0 ? 1 : -1),(1-Math.Abs(x))*(y >= 0 ? 1 : -1),z));
    }

    private static (float X,float Y) Pack(Vec3 n)
    {
        double sum = Math.Abs(n.X)+Math.Abs(n.Y)+Math.Abs(n.Z), x = n.X/sum, y = n.Y/sum;
        if (n.Z < 0) (x,y) = ((1-Math.Abs(y))*(x >= 0 ? 1 : -1),(1-Math.Abs(x))*(y >= 0 ? 1 : -1));
        return ((float)Math.Clamp(x*.5+.5,0,1),(float)Math.Clamp(y*.5+.5,0,1));
    }
}
