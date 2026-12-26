using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.VpkConversion;
using HD2SourceMigration.AutoPhysics;
using HD2SourceModel;
using System.Text;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Numerics;
using static HD2SourceMigration.AutoPhysics.PatchAutoPhysics;

var file = Path.GetFullPath(args[0]);
var ct = CancellationToken.None;
var parts = IasStandardConverter.PreviewParts([file], ct);
// Export only declarative profiles from the input supplied by the caller.
if (args.Length == 2 && args[1] == "profiles")
{
    File.WriteAllText("profiles.json", JsonSerializer.Serialize(parts.ToDictionary(x => x.Id, x => x.Data.Profile)));
    return;
}
var plan = JsonSerializer.Deserialize<Dictionary<string, Plan>>(File.ReadAllText("plan.json"))!;
var edits = new List<PatchUnitMeshEditResult>();
var reader = new PatchUnitMeshReader();
void Check(bool ok, string why) { if (!ok) throw new Exception(why); }
foreach (var (id, p) in plan)
{
    var part = parts.Single(x => x.Id == id);
    var d = part.Data;
    Check(d.Profile == p.Source, "source");
    var unit = await reader.ReadAsync(d.Unit, d.Entries);
    var a = unit.Model;
    var tr = a.TransformInfo;
    var bone = d.Entries.Single(x => x.AssetKey.TypeId == PatchUnitMeshReader.BoneTypeId && x.AssetKey.FileId == a.BonesRef);
    var bp = await new PatchEntryPayloadReader().ReadPayloadAsync(bone, ct);
    var table = new UnitBoneNamesReader().Read(bp.TocData);
    var names = table.Names.ToList();
    Check(table.Hashes.SequenceEqual(tr.NameHashes), "hash table");
    var n = names.Count;
    foreach (var x in p.Rows)
    {
        Check(names[x.M] == x.Tip && tr.Entries[x.M].ParentIndex == x.R && !tr.Entries.Any(y => y.ParentIndex == x.M) && x.T == names.Count, "tip");
        Check(a.BoneInfos.All(b => !b.RealIndices.Contains((uint)x.M)), "used tip");
        var m = tr.Matrices[x.R].Values;
        Check(Enumerable.Range(0, 3).All(i => Math.Abs(x.A[i] - m[i + 12]) < .0001), "bind");
        RetargetExtraBone Extra(string name, int parent, double[] o) => new(name, Hd2NameHash.Of(name), parent, new(o[0], o[1], o[2]));
        // Reuse the unweighted tip slot for the middle joint so parents precede children.
        var tmp = UnitTransformInfoAppender.Append(tr, [Extra(x.Mid, x.R, x.B)])!;
        var locals = tr.LocalTransforms.ToArray();
        var mats = tr.Matrices.ToArray();
        var hashes = tr.NameHashes.ToArray();
        locals[x.M] = tmp.LocalTransforms.Last();
        mats[x.M] = tmp.Matrices.Last();
        hashes[x.M] = tmp.NameHashes.Last();
        tr = UnitTransformInfoAppender.Append(tr with { LocalTransforms = locals, Matrices = mats, NameHashes = hashes }, [Extra(x.Tip, x.M, x.C)])!;
        names[x.M] = x.Mid;
        names.Add(x.Tip);
    }
    UnitTransformInfoAppender.AssertLocalAndWorldAgree(tr, p.Rows.Min(x => x.M));
    var lodCount = BitConverter.ToInt32(bp.TocData, 4);
    using var bs = new MemoryStream();
    using var writer = new BinaryWriter(bs);
    writer.Write(names.Count);
    writer.Write(bp.TocData, 4, 4 + lodCount * 4);
    foreach (var h in tr.NameHashes) writer.Write(h);
    for (int j = 0; j < lodCount; j++)
    {
        Check(BitConverter.ToInt32(bp.TocData, 8 + 4 * (lodCount + n + j)) == n, "lod");
        writer.Write(names.Count);
    }
    foreach (var name in names) writer.Write(Encoding.UTF8.GetBytes(name + "\0"));
    edits.Add(new(bone, bp, bs.ToArray(), bp.GpuResourceData));
    var palettes = a.BoneInfos.ToArray();
    var raws = a.RawMeshData.ToArray();
    foreach (var b in a.BoneInfos)
    {
        var active = p.Rows.Where(x => b.RealIndices.Contains((uint)x.R)).ToArray();
        if (active.Length == 0) continue;
        var inverses = active.Select(x =>
        {
            var old = MemoryMarshal.Read<Matrix4x4>(b.BoneMatrices[Array.IndexOf(b.RealIndices.ToArray(), (uint)x.R)]);
            var mat = NewInverseBind(old, Matrix(tr.Matrices[x.R].Values), Matrix(tr.Matrices[x.M].Values));
            return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref mat, 1)).ToArray();
        }).ToArray();
        // Extend each material remap at the same fake index without changing old slots.
        var start = b.Remaps.Max(z => z.FakeIndices.Count);
        palettes[b.Index] = b with
        {
            NumBones = b.NumBones + (uint)active.Length,
            RealIndices = [.. b.RealIndices, .. active.Select(x => (uint)x.M)],
            BoneMatrices = [.. b.BoneMatrices, .. inverses],
            Remaps = b.Remaps.Select(z => z with { FakeIndices = [.. z.FakeIndices, .. Enumerable.Repeat(0u, start - z.FakeIndices.Count), .. active.Select((x, i) => b.NumBones + (uint)i)] }).ToArray()
        };
        int count = 0;
        foreach (var raw in a.RawMeshData.Where(r => r.LodIndex == b.Index))
        {
            var info = a.Meshes.Single(x => x.Index == raw.MeshInfoIndex);
            var world = Hd2RigReader.FromHd2RowVector(tr.Matrices[(int)info.TransformIndex].Values);
            var enc = AutoSkinWeights.Layout.Read(a.Streams[(int)raw.StreamIndex]);
            var vs = raw.Vertices.ToArray();
            foreach (var section in raw.Sections.Zip(info.Sections))
            {
                var map = b.Remaps.Single(z => z.MaterialIndex == section.Second.GroupIndex);
                foreach (var k in section.First.Triangles.SelectMany(t => new[] { (int)t.A, (int)t.B, (int)t.C }).Distinct())
                {
                    var v = raw.Vertices[k];
                    var w = IasNativeMesh.Component(v, 6).UIntValues.Zip(IasNativeMesh.Component(v, 7).FloatValues, (slot, wt) => new AutoSkinWeights.Influence(slot, wt)).Where(z => z.Weight > 0).ToList();
                    var f = IasNativeMesh.Component(v, 0).FloatValues;
                    var pt = world.TransformPoint(new(f[0], f[1], f[2]));
                    bool changed = false;
                    for (int j = 0; j < active.Length; j++)
                    {
                        var x = active[j];
                        var wi = w.FindIndex(z => z.Index < map.FakeIndices.Count && b.RealIndices[(int)map.FakeIndices[(int)z.Index]] == x.R);
                        if (wi < 0) continue;
                        // Blend from 25% to 75% of the projected length, leaving the knot fixed.
                        var delta = new Vec3(x.C[0] - x.A[0], x.C[1] - x.A[1], x.C[2] - x.A[2]);
                        var offset = pt - new Vec3(x.A[0], x.A[1], x.A[2]);
                        var t = AutoSkinWeights.Smooth((float)Math.Clamp(((offset.X * delta.X + offset.Y * delta.Y + offset.Z * delta.Z) / (delta.Length * delta.Length) - .25) * 2, 0, 1));
                        if (t <= 0) continue;
                        var before = w[wi];
                        w[wi] = before with { Weight = before.Weight * (1 - t) };
                        w.Add(new((uint)(start + j), before.Weight * t));
                        changed = true;
                    }
                    if (!changed) continue;
                    w = w.Where(z => z.Weight > 0).OrderByDescending(z => z.Weight).Take(4).ToList();
                    float total = w.Sum(z => z.Weight);
                    var bytes = v.Data;
                    var normalized = w.Select(z => z with { Weight = z.Weight / total }).ToArray();
                    // The same four indices occur in multiple vertex channels with different widths.
                    int off = 0;
                    foreach (var comp in a.Streams[(int)raw.StreamIndex].Components)
                    {
                        if (comp.Type == 6) bytes = (enc with { IndexOffset = off, IndexSize = (int)comp.Size / 4 }).Write(bytes, normalized);
                        off += (int)comp.Size;
                    }
                    Check(vs[k] == v || vs[k].Data.SequenceEqual(bytes), "remap");
                    vs[k] = v with { Data = bytes };
                    count++;
                }
            }
            raws[Array.IndexOf(raws, raw)] = raw with { Vertices = vs };
        }
        Console.Write($" {b.Index}:{count}");
    }
    var next = a with { TransformInfo = tr, TransformNameHashes = tr.NameHashes, BoneInfos = palettes, RawMeshData = raws };
    var written = new UnitMeshWriter(allowBoneInfoRelocation: true, allowTransformInfoRelocation: true).Write(next, unit.Payload.TocData);
    var read = new UnitMeshReader().Read(written.TocData, written.GpuData);
    Check(read.TransformInfo.NameHashes.SequenceEqual(tr.NameHashes), "roundtrip");
    edits.Add(new(d.Unit, unit.Payload, written.TocData, written.GpuData));
    var pe = part.PhysicsEntry!;
    var pp = await new PatchEntryPayloadReader().ReadPayloadAsync(pe, ct);
    var txt = Encoding.UTF8.GetBytes(p.Profile);
    var lua = new byte[txt.Length + 8];
    Array.Copy(pp.TocData, lua, 8);
    BitConverter.GetBytes(txt.Length).CopyTo(lua, 0);
    txt.CopyTo(lua, 8);
    edits.Add(new(pe, pp, lua, pp.GpuResourceData));
    Console.WriteLine(" " + id);
}
var result = await new PatchArchiveWriter().WriteAsync(file, Path.GetFullPath("stage"), edits, cancellationToken: ct);
Console.WriteLine(result.TocFilePath);
record Plan(string Source, string Profile, Row[] Rows);
record Row(int R, int M, int T, string Mid, string Tip, double[] A, double[] B, double[] C);
