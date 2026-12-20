using System.Numerics;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed class IasFitMotion
{
	private readonly UnitTransformInfo avatar;
	private readonly Mat4[] inverseRest;
	private readonly Mat4[] localRest;
	private readonly int[] tracks;
	private readonly Clip[] clips;
	private IasFitMotion(UnitTransformInfo avatar, IReadOnlyList<uint> channelHashes, Clip[] clips)
	{
		this.avatar = avatar;
		this.clips = clips;
		var rest = avatar.Matrices.Select(m => Hd2RigReader.FromHd2RowVector(m.Values)).ToArray();
		inverseRest = rest.Select(m => m.Inverse()).ToArray();
		localRest = rest.Select((m, i) => avatar.Entries[i].ParentIndex < i ? inverseRest[avatar.Entries[i].ParentIndex] * m : m).ToArray();
		var indexes = channelHashes.Select((hash, i) => (hash, i)).ToDictionary(row => row.hash, row => row.i);
		tracks = avatar.NameHashes.Select(hash => indexes.GetValueOrDefault(hash, -1)).ToArray();
	}

	public enum Action { Stand, Walk, Rifle, Bind }
	private static readonly ulong[] ClipIds = [0xc2c16b9f0c49b54a, 0x9994e9a6b1b4714e, 0x2f741aaf34065276];
	public double Duration(Action action) => action == Action.Bind ? 0 : clips[(int)action].Duration;

	public IasFitModel Pose(IasFitModel model, Action action, double phase, CancellationToken ct)
	{
		if (action == Action.Bind) return model;
		var sampled = Sample(action, phase);
		var palettes = new Dictionary<IasFitRig, Mat4[]>();
		return Skin(model, rig =>
		{
			if (!palettes.TryGetValue(rig, out var palette))
				palettes.Add(rig, palette = rig.Palette(sampled));
			return palette;
		}, ct);
	}

	internal static IasFitModel Skin(IasFitModel model, Func<IasFitRig, Mat4[]> getPalette, CancellationToken ct)
	{
		var meshes = new List<IasFitMesh>();
		foreach (var mesh in model.Meshes)
		{
			ct.ThrowIfCancellationRequested();
			var skin = mesh.SkinData ?? throw new InvalidDataException("模型缺少姿势预览所需的蒙皮。");
			var palette = getPalette(skin.Rig);
			var points = new Vec3[mesh.Points.Length];
			for (var i = 0; i < points.Length; i++)
			{
				var sum = 0.0;
				var position = Vec3.Zero;
				foreach (var (slot, weight) in skin.Weights[i])
				{
					position += palette[slot].TransformPoint(mesh.Points[i]) * weight;
					sum += weight;
				}
				points[i] = sum > 0 ? position / sum : mesh.Points[i];
			}
			meshes.Add(mesh with { Points = points });
		}
		return IasFitModel.Create(model.Name, meshes);
	}

	internal static Task<IasFitMotion> ReadAsync(GameDataPackageResolver game, CancellationToken ct) =>
		ReadClipsAsync(game, ClipIds, null, ct);

	internal static Task<IasFitMotion> ReadTravelAsync(GameDataPackageResolver game, CancellationToken ct) =>
		ReadClipsAsync(game, [0xafb70a7c048986b0], null, ct);

	internal static async Task<IReadOnlyList<IReadOnlyDictionary<uint, Mat4>>> ReadSkinReviewAsync(
		GameDataPackageResolver game, UnitTransformInfo avatar, CancellationToken ct)
	{
		var motion = await ReadClipsAsync(game, ClipIds, avatar, ct).ConfigureAwait(false);
		var poses = new List<IReadOnlyDictionary<uint, Mat4>> { motion.Sample(Action.Stand, 0), motion.Sample(Action.Rifle, 0) };
		int steps = Math.Max(1, (int)Math.Ceiling(motion.Duration(Action.Walk) * 60));
		for (int i = 0; i <= steps; i++)
			poses.Add(motion.Sample(Action.Walk, Math.Min(1, i / (60 * motion.Duration(Action.Walk)))));
		return poses;
	}

	internal static async Task<IReadOnlyDictionary<uint, Mat4>?> TryReadStandingAsync(GameDataPackageResolver game,
		UnitTransformInfo avatar, CancellationToken ct)
	{
		try
		{
			var motion = await ReadClipsAsync(game, [ClipIds[(int)Action.Stand]], avatar, ct).ConfigureAwait(false);
			return motion.Sample(Action.Stand, 0);
		}
		catch (Exception error) when (error is InvalidDataException or IOException)
		{
			// Older data can still use the bind-pose shoulder anchor.
			return null;
		}
	}

	private static async Task<IasFitMotion> ReadClipsAsync(GameDataPackageResolver game, IReadOnlyList<ulong> clipIds,
		UnitTransformInfo? existingAvatar, CancellationToken ct)
	{
		const string archive = CanonicalAvatarRigReader.AvatarArchiveName;
		var avatar = existingAvatar ?? await new CanonicalAvatarRigReader(game).ReadTransformInfoAsync(cancellationToken: ct).ConfigureAwait(false);
		var toc = await game.GetPackageTocAsync(archive, ct).ConfigureAwait(false) ?? throw new InvalidDataException("找不到潜兵动作归档。");
		var entries = new PatchTocScanner().ScanEntries(toc.Data, archive, toc.UsesSlimEntryOffset);
		var bones = entries.SingleOrDefault(e => e.AssetKey == new AssetKey(PatchUnitMeshReader.BoneTypeId, CanonicalAvatarRigReader.AvatarUnitFileId))
			?? throw new InvalidDataException("找不到潜兵动作骨名表。");
		var boneData = await game.GetPackageResourceAsync(archive, bones.TocDataOffset, bones.TocDataSize, ct).ConfigureAwait(false);
		var hashes = new UnitBoneNamesReader().Read(boneData ?? throw new InvalidDataException("动作骨名表为空。")).Hashes;
		var clips = new List<Clip>();
		foreach (var id in clipIds)
		{
			var entry = entries.SingleOrDefault(e => e.AssetKey == new AssetKey(0x931e336d7646cc26, id))
				?? throw new InvalidDataException($"找不到潜兵动作 {id:x16}。");
			var bytes = await game.GetPackageResourceAsync(archive, entry.TocDataOffset, entry.TocDataSize, ct).ConfigureAwait(false);
			clips.Add(ReadClip(bytes ?? throw new InvalidDataException("潜兵动作载荷为空。"), hashes.Count));
		}
		return new(avatar, hashes, clips.ToArray());
	}

	// All models in a comparison use these same avatar world-space deltas.
	internal Dictionary<uint, Mat4> Sample(Action action, double phase)
	{
		var clip = clips[(int)action];
		var time = (float)(Math.Clamp(phase, 0, 1) * clip.Duration);
		var world = new Mat4[avatar.Matrices.Count];
		var deltas = new Dictionary<uint, Mat4>();
		for (var i = 0; i < world.Length; i++)
		{
			var local = localRest[i];
			var channel = tracks[i];
			if (channel >= 0 && channel < clip.Positions.Length)
			{
				var p = clip.Positions[channel].At(time, Vector3.Lerp);
				var q = clip.Rotations[channel].At(time, Quaternion.Slerp);
				var r = Matrix4x4.CreateFromQuaternion(q);
				var pose = new Mat4(r.M11, r.M21, r.M31, p.X, r.M12, r.M22, r.M32, p.Y, r.M13, r.M23, r.M33, p.Z, 0, 0, 0, 1);
				local = clip.Additive ? local * pose : pose;
			}
			var parent = avatar.Entries[i].ParentIndex;
			world[i] = parent < i ? world[parent] * local : local;
			deltas[avatar.NameHashes[i]] = world[i] * inverseRest[i];
		}
		return deltas;
	}

	private sealed record Clip(float Duration, Track<Vector3>[] Positions, Track<Quaternion>[] Rotations, bool Additive);
	private sealed class Track<T>(T initial)
	{
		private readonly List<(float Time, T Value)> keys = [(0, initial)];
		internal void Add(float time, T value)
		{
			if (time < keys[^1].Time) throw new InvalidDataException("动作关键帧时间倒序。");
			if (time == keys[^1].Time) keys[^1] = (time, value);
			else keys.Add((time, value));
		}
		internal T At(float time, Func<T, T, float, T> interpolate)
		{
			var i = keys.FindIndex(key => key.Time > time);
			if (i <= 0) return i == 0 ? keys[0].Value : keys[^1].Value;
			var (a, v) = keys[i - 1];
			var (b, w) = keys[i];
			return interpolate(v, w, (time - a) / (b - a));
		}
	}

	private static Clip ReadClip(byte[] bytes, int channelCount)
	{
		using var stream = new MemoryStream(bytes, false);
		using var r = new BinaryReader(stream);
		r.ReadUInt32();
		var count = r.ReadInt32();
		if (count <= 0 || count > channelCount) throw new InvalidDataException($"动作骨数 {count} 超出潜兵骨名表 {channelCount}。");
		var duration = r.ReadSingle();
		if (!float.IsFinite(duration) || duration <= 0) throw new InvalidDataException("无效动作时长。");
		r.ReadUInt32();
		var events = r.ReadUInt32();
		var extras = r.ReadUInt32();
		stream.Seek(8L * (events + (long)extras) + 2, SeekOrigin.Current);
		var flags = r.ReadBytes(((3 * count + 15) / 16) * 2);
		bool Packed(int bit) => (flags[bit / 8] & (1 << (bit % 8))) != 0;
		var positions = new Track<Vector3>[count];
		var rotations = new Track<Quaternion>[count];
		var additive = false;
		for (var i = 0; i < count; i++)
		{
			positions[i] = new(Vector(Packed(3 * i)));
			rotations[i] = new(Rotation(Packed(3 * i + 1)));
			additive |= Vector(Packed(3 * i + 2)).X == 0;
		}
		stream.Seek(4L * events, SeekOrigin.Current);
		while (true)
		{
			var header = r.ReadUInt16();
			if (header == 3) break;
			var kind = header >> 14;
			int bone;
			float time;
			if (kind == 0)
			{
				bone = r.ReadInt32();
				time = r.ReadSingle();
				if (header == 2) continue;
			}
			else
			{
				bone = (header >> 4) & 1023;
				time = (((header & 15) << 16) | r.ReadUInt16()) * .001f;
			}
			if ((uint)bone >= count || !float.IsFinite(time)) throw new InvalidDataException("动作关键帧超出骨架范围。");
			switch (kind == 0 ? header : kind)
			{
				case 1: case 6: _ = Vector(kind != 0); break;
				case 2: case 4: positions[bone].Add(time, Vector(kind != 0)); break;
				case 3: case 5: rotations[bone].Add(time, Rotation(kind != 0)); break;
				default: throw new InvalidDataException($"不支持动作轨道 {header}。");
			}
		}
		return new(duration, positions, rotations, additive);

		Vector3 Vector(bool packed)
		{
			float Component() => packed ? (r.ReadUInt16() - 32767) * (10f / 32767) : r.ReadSingle();
			return new(Component(), Component(), Component());
		}
		Quaternion Rotation(bool packed)
		{
			if (!packed) return Quaternion.Normalize(new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()));
			var raw = r.ReadUInt32();
			Span<float> q = stackalloc float[4];
			var largest = (int)(raw & 3);
			var sum = 0f;
			for (var i = 0; i < 3; i++)
			{
				var v = ((int)((raw >> (2 + 10 * i)) & 1023) - 512) * (.75f / 512);
				q[(largest + 1 + i) % 4] = v;
				sum += v * v;
			}
			q[largest] = MathF.Sqrt(Math.Max(0, 1 - sum));
			return Quaternion.Normalize(new(q[0], q[1], q[2], q[3]));
		}
	}
}
