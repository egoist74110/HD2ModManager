using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration.AutoPhysics;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static partial class PatchExtractor
{
	// Stage every variant before replacing anything. An incompatible sleeve must not
	// leave the other arm, gloves and compiled shared skeleton in different poses.
	internal static UnitTransformInfo FitOrdinaryBody(UnitTransformInfo avatar, UnitBoneNames names,
		IReadOnlySet<ulong> owned, Dictionary<ulong, RawPatchEntry> units, List<Look> looks,
		List<string> warnings, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		try
		{
			if (avatar.NameHashes.Distinct().Count() != avatar.NameHashes.Count)
				throw new InvalidDataException("骨架含重复骨骼标识。");
			var rig = Hd2RigReader.FromTransformInfo(avatar, names);
			var sources = looks.Select(l => l.Units).Prepend(units).ToArray();
			var edits = new Dictionary<RawPatchEntry, RawPatchEntry>();
			var slots = avatar.NameHashes.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i);
			var rest = rig.Bones.ToDictionary(b => b.Index, b => b.WorldBind);
			var pose = CustomProportionRetarget.FitStance(rig, rest, new([], [], []), [], new Dictionary<int, int>(), prebound: true);
			VpkExtractor.SolveGripBones(rig, pose.World);
			var fitted = VpkExtractor.BuildCustomTransformInfo(avatar, pose.World);
			bool moved = false;
			foreach (var entry in sources.SelectMany(d => d.Values).Where(e => owned.Contains(e.FileId)).Distinct())
			{
				ct.ThrowIfCancellationRequested();
				var toc = IasAssets.FixSelfParentedTransformEntries(entry.TocData);
				var model = new UnitMeshReader().Read(toc, entry.GpuData);
				if (!HasRealGeometry(model)) continue;
				var result = PoseUnit(model, toc, slots, rest, pose, ref moved, ct);
				if (result != null) edits.Add(entry, entry with { TocData = result.TocData, GpuData = result.GpuData });
			}
			if (!moved) return avatar;
			foreach (var source in sources)
				foreach (var id in source.Keys.ToArray())
					if (edits.TryGetValue(source[id], out var next)) source[id] = next;
			return fitted;
		}
		catch (Exception e) when (e is InvalidDataException or InvalidOperationException or KeyNotFoundException or NotSupportedException)
		{
			ct.ThrowIfCancellationRequested();
			warnings.Add($"普通护甲无法安全应用 IAS 体态，保留原绑定。{e.Message}");
			return avatar;
		}
	}

	private static UnitMeshWriteResult? PoseUnit(UnitMeshModel model, byte[] toc, Dictionary<uint, int> slots,
		Dictionary<int, Mat4> rest, CustomProportionRetarget.Stance pose, ref bool moved, CancellationToken ct)
	{
		var info = model.TransformInfo;
		var old = info.Matrices.Select(m => Hd2RigReader.FromHd2RowVector(m.Values)).ToArray();
		var world = new Dictionary<int, Mat4>();
		var moves = new Func<Vec3, Vec3>?[old.Length];
		bool changed = false;
		for (int i = 0; i < old.Length; i++)
		{
			world[i] = old[i];
			if (slots.TryGetValue(info.NameHashes[i], out var slot))
			{
				var delta = pose.World[slot].Origin - rest[slot].Origin;
				if (delta.Length < 1e-6 && pose.Limbs[slot].Equals(Mat4.Identity))
				{
					var hash = info.NameHashes[i];
					if (hash == Hd2NameHash.Of("chest") || hash == Hd2NameHash.Of("l_clavicle") || hash == Hd2NameHash.Of("r_clavicle"))
						moves[i] = pose.Move[slot];
					continue;
				}
				// 体型变体的手指可能略偏离共享掌骨，随手掌保留小偏移。
				var offset = old[i].Origin - rest[slot].Origin;
				if (offset.Length > .008)
					throw new InvalidDataException("角色已有自定义关节位置。");
				if (offset.Length > 1e-6)
					delta += pose.Move[slot](old[i].Origin) - pose.Move[slot](rest[slot].Origin) - offset;
				world[i] = RetargetMath.Trans(delta) * old[i];
				moves[i] = pose.Move[slot];
				changed = true;
			}
			else if (info.Entries[i].Increment != 0 && info.Entries[i].ParentIndex < i &&
				moves[info.Entries[i].ParentIndex] is { } move)
			{
				moves[i] = move;
				world[i] = RetargetMath.Trans(move(old[i].Origin) - old[i].Origin) * old[i];
			}
		}
		if (!changed) return null;
		if (model.CompositeRef != 0) throw new InvalidDataException("骨架由外部复合网格提供。");
		var bind = VpkExtractor.BuildCustomTransformInfo(info, world);
		// 仅改变位置，保留作者的局部缩放、轴和填充字段。
		bind = bind with { LocalTransforms = info.LocalTransforms.Select((t, i) =>
			t with { Position = bind.LocalTransforms[i].Position }).ToArray() };
		var palettes = model.BoneInfos.Select(p => p with
		{
			BoneMatrices = p.BoneMatrices.Select((bytes,i) =>
			{
				int index = checked((int)p.RealIndices[i]);
				if (moves[index] == null) return bytes;
				var matrix = PatchAutoPhysics.NewInverseBind(MemoryMarshal.Read<Matrix4x4>(bytes),
					PatchAutoPhysics.Matrix(info.Matrices[index].Values), PatchAutoPhysics.Matrix(bind.Matrices[index].Values));
				return MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref matrix, 1)).ToArray();
			}).ToArray()
		}).ToArray();

		foreach (var raw in model.RawMeshData.Where(r => r.LodIndex >= 0 && r.Triangles.Count > 0))
		{
			var header = model.Meshes.Single(h => h.Index == raw.MeshInfoIndex);
			var transform = (int)header.TransformIndex;
			if (raw.Vertices[0].Components.All(c => c.Type != 7)) continue;
			var palette = model.BoneInfos.Single(p => p.Index == raw.LodIndex);
			var stream = model.Streams.Single(s => s.Index == header.StreamIndex);
			var position = stream.Components.Single(c => c.Type == 0 && c.Index == 0);
			if (position.FormatName != "vec3_float" || stream.Components.Sum(c => (long)c.Size) != stream.VertexStride ||
				header.Sections.Count != raw.Sections.Count)
				throw new InvalidDataException("不支持的顶点布局。");
			int Offset(UnitStreamComponentInfo field) => stream.Components.TakeWhile(c => c != field).Sum(c => (int)c.Size);
			int pos = Offset(position);
			var normal = stream.Components.FirstOrDefault(c => c.FormatName == "unk_normal");
			int norm = normal == null ? -1 : Offset(normal);
			var inverse = world[transform].Inverse();
			var visited = new Dictionary<uint,IReadOnlyList<(int Slot,float Weight)>>();
			foreach (var group in raw.Sections.Zip(header.Sections).GroupBy(x => x.Second.GroupIndex))
			{
				var faces = group.SelectMany(x => x.First.Triangles).ToArray();
				if (faces.Length == 0) continue;
				var weights = IasNativeMesh.ReadGroupWeights(raw, palette, group.Key, faces, old.Length);
				foreach (var (index, influences) in weights)
				{
					if ((index & 4095) == 0) ct.ThrowIfCancellationRequested();
					if (!visited.TryAdd(index, influences))
					{
						if (!visited[index].SequenceEqual(influences)) throw new InvalidDataException("共享顶点的权重不一致。");
						continue;
					}
					if (moves[transform] == null && !influences.Any(x => moves[x.Slot] != null)) continue;
					var vertex = raw.Vertices[(int)index];
					var xyz = IasNativeMesh.Component(vertex,0).FloatValues;
					var point = new Vec3(xyz[0],xyz[1],xyz[2]);
					var total = influences.Sum(w => (double)w.Weight);
					if (total <= 1e-8) continue;
					Vec3 Local(Vec3 input)
					{
						var v = old[transform].TransformPoint(input);
						var result = v;
						foreach (var (bone, weight) in influences)
							if (moves[bone] is { } move) result += (move(v) - v) * (weight / total);
						return inverse.TransformPoint(result);
					}
					var value = Local(point);
					if (!double.IsFinite(value.Length)) throw new InvalidDataException("肢体坐标无效。");
					if ((value-point).Length < 1e-8) continue;
					moved = true;
					xyz[0]=(float)value.X; xyz[1]=(float)value.Y; xyz[2]=(float)value.Z;
					for (int k=0;k<3;k++) BinaryPrimitives.WriteSingleLittleEndian(vertex.Data.AsSpan(pos+4*k),xyz[k]);
					if (normal == null) continue;
					var n = vertex.Components.Single(c => c.Type == normal.Type && c.Index == normal.Index).FloatValues;
					const double h = .00001;
					var a = Local(point + new Vec3(h,0,0)) - value;
					var b = Local(point + new Vec3(0,h,0)) - value;
					var c = Local(point + new Vec3(0,0,h)) - value;
					var dir = (Vec3.Cross(b,c)*n[0]+Vec3.Cross(c,a)*n[1]+Vec3.Cross(a,b)*n[2]).Normalized();
					var packed = CanonicalMeshPreparation.PackOctNormal([(float)dir.X,(float)dir.Y,(float)dir.Z]);
					var bytes = vertex.Data.AsSpan(norm,4);
					BinaryPrimitives.WriteUInt32LittleEndian(bytes,(BinaryPrimitives.ReadUInt32LittleEndian(bytes)&0xfff00000u)|packed);
				}
			}
		}
		var next = CanonicalCullingBounds.Apply(model with { TransformInfo = bind, BoneInfos = palettes },
			model.RawMeshData, CanonicalCullingBoundsMode.UnionWithComputed);
		return new UnitMeshWriter(allowTransformInfoRelocation:true).Write(next,toc);
	}
}
