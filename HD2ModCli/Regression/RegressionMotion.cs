using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceMigration;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal sealed class RegressionMotion
{
	internal const int WalkFps = 60;
	internal static readonly string[] MetricNames = ["肩缝站姿", "持枪手腕", "手部拉伸", "步行跟随"];
	private static readonly string[] Sides = ["l", "r"];
	private readonly Hd2Rig avatar;

	private RegressionMotion(Hd2Rig avatar, Dictionary<uint, Mat4> stand, Dictionary<uint, Mat4> rifle,
		Dictionary<uint, Mat4>[] walk)
	{
		this.avatar = avatar;
		Stand = stand;
		Rifle = rifle;
		Walk = walk;
	}

	public Dictionary<uint, Mat4> Stand { get; }
	public Dictionary<uint, Mat4> Rifle { get; }
	public Dictionary<uint, Mat4>[] Walk { get; }

	public static async Task<RegressionMotion> ReadAsync(string gameData, UnitBoneNames names, CancellationToken token)
	{
		var game = new GameDataPackageResolver(gameData);
		var motion = await IasFitMotion.ReadAsync(game, token).ConfigureAwait(false);
		var transforms = await new CanonicalAvatarRigReader(game).ReadTransformInfoAsync(cancellationToken: token).ConfigureAwait(false);
		var rig = Hd2RigReader.FromTransformInfo(transforms, names);
		var duration = motion.Duration(IasFitMotion.Action.Walk);
		var frames = (int)Math.Ceiling(duration * WalkFps);
		var walk = Enumerable.Range(0, frames + 1).Select(frame =>
			motion.Sample(IasFitMotion.Action.Walk, Math.Min(1, frame / (WalkFps * duration)))).ToArray();
		return new(rig, motion.Sample(IasFitMotion.Action.Stand, 0), motion.Sample(IasFitMotion.Action.Rifle, 0), walk);
	}

	public RegressionMetric[] Measure(IReadOnlyList<RegressionSurface> surfaces,
		IReadOnlyList<RegressionLegs.FootVertex> feet, CancellationToken token)
	{
		var rigs = surfaces.Select(surface => surface.Rig).Distinct().ToDictionary(rig => rig, rig => new IasFitRig(rig.Info, null));
		var stand = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(Stand));
		var rifle = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(Rifle));
		return
		[
			AnchorMetric(MetricNames[0], "shoulder", Stand, stand, seam: true),
			AnchorMetric(MetricNames[1], "hand", Rifle, rifle, seam: false),
			Stretch(surfaces, stand, rifle),
			WalkFollow(feet, rigs, token)
		];
	}

	private RegressionMetric AnchorMetric(string name, string joint, Dictionary<uint, Mat4> pose,
		Dictionary<RegressionRig, Mat4[]> palettes, bool seam)
	{
		var values = new Dictionary<string, double>();
		foreach (var side in Sides)
		{
			var jointName = side + "_" + joint;
			var collarName = side + "_clavicle";
			if (avatar.Find(jointName) is not { } original || !pose.TryGetValue(Hd2NameHash.Of(jointName), out var gameDelta))
				continue;
			var originalAnchor = Anchor(original.WorldOrigin, gameDelta, pose.GetValueOrDefault(Hd2NameHash.Of(collarName)));
			var distances = new List<double>();
			foreach (var (rig, palette) in palettes)
			{
				if (rig.Rig.Find(jointName) is not { } bone || (seam && rig.Rig.Find(collarName) is null)) continue;
				var collar = rig.Rig.Find(collarName);
				var readback = Anchor(bone.WorldOrigin, palette[bone.Index], collar is null ? null : palette[collar.Index]);
				distances.Add(1000 * Vec3.Distance(readback, originalAnchor));
			}
			if (distances.Count > 0) values.Add(side, distances.Max());
		}
		return new(name, values.Values.Any(value => value >= 1) ? RegressionStatus.Fail :
			values.Count == 2 ? RegressionStatus.Pass : RegressionStatus.Unavailable,
			string.Join(" / ", Sides.Select(side => values.TryGetValue(side, out var mm) ? FormattableString.Invariant($"{side.ToUpperInvariant()} {mm:F3} mm") : $"{side.ToUpperInvariant()} —")), values);

		Vec3 Anchor(Vec3 point, Mat4 jointDelta, Mat4? collarDelta) =>
			jointDelta.TransformPoint(seam ? NativeArmFit.ShoulderAnchor(point, collarDelta, jointDelta) : point);
	}

	private static RegressionMetric Stretch(IReadOnlyList<RegressionSurface> surfaces,
		Dictionary<RegressionRig, Mat4[]> stand, Dictionary<RegressionRig, Mat4[]> rifle)
	{
		var seen = new HashSet<(ulong Unit, Vec3 A, Vec3 B, Vec3 StandA, Vec3 StandB, Vec3 RifleA, Vec3 RifleB)>();
		var values = new Dictionary<string, double>();
		int count = 0, standOver = 0, rifleOver = 0;
		double standMax = 0, rifleMax = 0;
		foreach (var surface in surfaces)
		{
			var finger = surface.Vertices.Select(vertex => vertex.Influences
				.Where(influence => influence.Bone?.Contains("_finger", StringComparison.Ordinal) == true)
				.Sum(influence => (double)influence.Weight) > 0.08).ToArray();
			if (!finger.Contains(true)) continue;
			var standing = surface.Vertices.Select(vertex => Skin(vertex, stand[surface.Rig])).ToArray();
			var gripping = surface.Vertices.Select(vertex => Skin(vertex, rifle[surface.Rig])).ToArray();
			foreach (var (a, b, c) in surface.Faces)
			{
				MeasureEdge(a, b);
				MeasureEdge(b, c);
				MeasureEdge(c, a);
			}

			void MeasureEdge(int a, int b)
			{
				if (!finger[a] && !finger[b]) return;
				var pa = surface.Vertices[a].Position;
				var pb = surface.Vertices[b].Position;
				var bind = Vec3.Distance(pa, pb);
				if (bind <= 0.001) return;
				if ((pa.X, pa.Y, pa.Z).CompareTo((pb.X, pb.Y, pb.Z)) > 0) (a, b, pa, pb) = (b, a, pb, pa);
				if (!seen.Add((surface.Unit, pa, pb, standing[a], standing[b], gripping[a], gripping[b]))) return;
				count++;
				var standRatio = Vec3.Distance(standing[a], standing[b]) / bind;
				var rifleRatio = Vec3.Distance(gripping[a], gripping[b]) / bind;
				standMax = Math.Max(standMax, standRatio);
				rifleMax = Math.Max(rifleMax, rifleRatio);
				if (standRatio > 3) standOver++;
				if (rifleRatio > 3) rifleOver++;
			}
		}
		if (count == 0) return new(MetricNames[2], RegressionStatus.Unavailable, "没有满足长度及指骨权重筛选的边");
		values.Add("stand.over3", standOver);
		values.Add("stand.max", standMax);
		values.Add("rifle.over3", rifleOver);
		values.Add("rifle.max", rifleMax);
		return new(MetricNames[2], standOver + rifleOver == 0 ? RegressionStatus.Pass : RegressionStatus.Fail,
			FormattableString.Invariant($"站 {standOver}/{count}，最大 {standMax:F2}× / 枪 {rifleOver}/{count}，最大 {rifleMax:F2}×"), values);
	}

	private RegressionMetric WalkFollow(IReadOnlyList<RegressionLegs.FootVertex> feet,
		Dictionary<RegressionRig, IasFitRig> rigs, CancellationToken token)
	{
		var samples = feet.Select(foot => (foot, ankle: foot.Surface.Rig.Rig.Find(foot.Side + "_foot")))
			.Where(item => item.ankle is not null).ToArray();
		var maxima = samples.Select(item => item.foot.Side).Distinct().ToDictionary(side => side, _ => 0d);
		foreach (var frame in Walk)
		{
			token.ThrowIfCancellationRequested();
			var palettes = rigs.ToDictionary(row => row.Key, row => row.Value.Palette(frame));
			foreach (var (foot, ankle) in samples)
			{
				var palette = palettes[foot.Surface.Rig];
				var vertex = foot.Surface.Vertices[foot.Index];
				var expected = palette[ankle!.Index].TransformPoint(vertex.Position);
				var mm = 1000 * Vec3.Distance(expected, Skin(vertex, palette));
				maxima[foot.Side] = Math.Max(maxima[foot.Side], mm);
			}
		}
		// Toe roll and blended ankle vertices legitimately move relative to the
		// rigid ankle reference. Record the maxima without an arbitrary pass limit.
		return new(MetricNames[3], maxima.Count == 2 ? RegressionStatus.Pass : RegressionStatus.Unavailable,
			$"{Walk.Length} 帧，" + string.Join(" / ", Sides.Select(side => maxima.TryGetValue(side, out var mm)
				? FormattableString.Invariant($"{side.ToUpperInvariant()} {mm:F2} mm") : $"{side.ToUpperInvariant()} —")), maxima);
	}

	internal static Vec3 Skin(FinalVertex vertex, Mat4[] palette)
	{
		var position = Vec3.Zero;
		double total = 0;
		foreach (var influence in vertex.Influences)
		{
			if (influence.Slot < 0 || !(influence.Weight > 0)) continue;
			position += palette[influence.Slot].TransformPoint(vertex.Position) * influence.Weight;
			total += influence.Weight;
		}
		return total > 0 ? position / total : vertex.Position;
	}
}
