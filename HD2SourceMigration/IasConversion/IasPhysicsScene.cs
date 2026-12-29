using System.Numerics;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed partial class IasPhysicsScene
{
	internal sealed record Layer(IasPreviewPart Part, IasFitModel Mesh, IasPhysicsClip? Original,
		IasPhysicsClip? Candidate, string? Payload, string? Note, string? Decision = null,
		IasPhysicsClip? Walk = null);
	internal readonly List<Layer> Layers;
	internal IasPhysicsScene(List<Layer> layers)
	{
		Layers = layers;
		Model = IasFitModel.Create("角色", layers.SelectMany(l => l.Mesh.Meshes).ToList());
	}
	public IasFitModel Model { get; }
	public int Count => 121;
	public double Interval => 1.0 / 30;
	public bool HasComparison => Layers.Any(l => l.Candidate != null);
	public bool HasWalkReference => Motion == 3 && Layers.Count > 0 && Layers.All(l => l.Walk != null);
	public string? PreviewOnlyReason { get; internal set; }
	public bool Improved => HasComparison && PreviewOnlyReason == null;
	public int Trials { get; internal set; }
	public int Rounds { get; internal set; }
	public int Reviewed { get; internal set; }
	public int Actions { get; internal set; }
	public bool IsOutfit { get; internal set; }
	public int Motion { get; internal set; }
	public IasPreviewPart? Subject { get; internal set; }
	public bool CanApply => IsOutfit && Improved && Actions == 4 && Reviews.Count == 4 && CandidateSurface?.Complete == true;
	public int Chains => Layers.Sum(l => l.Original?.Chains ?? 0);
	public int Bones => Layers.Sum(l => l.Original?.Bones ?? 0);
	public int Colliders => Layers.Sum(l => l.Original?.Colliders ?? 0);
	public string Details => string.Join("\n", Layers.Where(l => l.Note != null || l.Decision != null)
		.OrderByDescending(l => l.Candidate != null).GroupBy(l => (l.Note,l.Decision))
		.Select(g => $"{(g.Count() > 1 ? $"{g.Count()} 个分件" : g.First().Part.Label)}   {g.Key.Note}{g.Key.Decision}"));

	private IEnumerable<IasPhysicsClip.Evaluation> Measurements(bool candidate) =>
		Layers.Where(l => l.Part.PhysicsEntry != null).Select(l => (candidate ? l.Candidate ?? l.Original : l.Original)?.Metrics)
			.OfType<IasPhysicsClip.Evaluation>();

	internal static IasPhysicsClip.Movement[] DisplayMovement(IasPhysicsClip.Evaluation[] tests)
	{
		var driven = tests.Select(t => t.Driven).OfType<IasPhysicsClip.Movement>().ToArray();
		return driven.Length > 0 ? driven : tests.Select(t =>
			new IasPhysicsClip.Movement(t.Peak, t.Jump, t.Tail, t.JumpFrame)).ToArray();
	}

	private IasPhysicsClip.Evaluation[] Compared => Measurements(false).Concat(HasComparison ? Measurements(true) : []).ToArray();
	public bool HasWeightedMotion => Compared.Any(t => t.Driven != null);
	public int? JumpFrame => DisplayMovement(Compared)
		.Where(m => m.Jump > 0 && m.JumpFrame.HasValue).MaxBy(m => m.Jump)?.JumpFrame;

	private IasMotionReview? CurrentReview => Reviews.FirstOrDefault(r => r.Motion == Motion);
	private IasSurfaceSummary? Before => CurrentReview?.Before ?? OriginalSurface;
	private IasSurfaceSummary? After => CurrentReview?.After ?? CandidateSurface;
	public int? CrossingFrame => After?.PeakMm > Before?.PeakMm ? After.PeakFrame : Before?.PeakFrame;
	public int? StretchFrame => After?.StretchMm > Before?.StretchMm ? After.StretchFrame : Before?.StretchFrame;
	public IasSkinStep? SkinStep => (CandidateSurface?.SkinStep?.Mm ?? 0) > (OriginalSurface?.SkinStep?.Mm ?? 0)
		? CandidateSurface?.SkinStep : OriginalSurface?.SkinStep;

	public string Summary(bool candidate)
	{
		var tests = Measurements(candidate).ToArray();
		if (tests.Length == 0) return "成品没有可读物理定义。可预览外观和步行，补链需要带骨骼与权重的来源。";
		var depth = tests.Max(m => m.Overlap);
		var contact = depth.HasValue ? $"关节重叠 {depth:0.0} mm" : "无可测关节碰撞对";
		var skin = tests.Max(m => m.SkinOverlap);
		var lever = tests.Max(m => m.LeverOverlap);
		if (skin != null || lever != null)
		{
			static string Mm(double? value) => value.HasValue ? $"{value:0.0} mm" : "无检测对";
			contact = $"重叠 · 带权关节 {Mm(skin)}  控制杆 {Mm(lever)}";
			if (depth > Math.Max(skin ?? 0, lever ?? 0)) contact += $"  其他关节 {Mm(depth)}";
		}
		var movement = DisplayMovement(tests);
		var joint = tests.Any(t => t.Driven != null) ? "带权关节" : "全部关节";
		var peak = Motion == 3 ? "相对峰值" : "峰值";
		var tail = Motion == 3 ? "末秒变化" : "末秒残余";
		return $"{joint}{peak} {movement.Max(m => m.Peak):0.0} mm    帧间跳变 {movement.Max(m => m.Jump):0.0} mm    {tail} {movement.Max(m => m.Tail):0.0} mm    {contact}";
	}

	public IasFitModel Frame(int index, CancellationToken ct, bool candidate = true) =>
		Compose(index, ct, candidate, false);

	public IasFitModel WalkFrame(int index, CancellationToken ct)
	{
		if (!HasWalkReference) throw new InvalidOperationException("当前动作没有完整的步行输入。");
		return Compose(index, ct, false, true);
	}

	private IasFitModel Compose(int index, CancellationToken ct, bool candidate, bool walkOnly)
	{
		var surfaces = new List<IasFitMesh>();
		foreach (var layer in Layers)
		{
			ct.ThrowIfCancellationRequested();
			var clip = walkOnly ? layer.Walk : candidate ? layer.Candidate ?? layer.Original : layer.Original;
			var mesh = clip is null ? layer.Mesh : clip.Frame(Math.Min(clip.Count - 1,
				(int)Math.Round(index * Interval / clip.Interval)), ct);
			surfaces.AddRange(mesh.Meshes);
		}
		return Model with { Meshes = surfaces };
	}
}

public sealed partial class IasStandardConverter
{
	private static double[] PreviewPose(Mat4 m)
	{
		var q = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(new(
			(float)m.M11,(float)m.M21,(float)m.M31,0, (float)m.M12,(float)m.M22,(float)m.M32,0,
			(float)m.M13,(float)m.M23,(float)m.M33,0, 0,0,0,1)));
		return [m.M14,m.M24,m.M34,q.X,q.Y,q.Z,q.W];
	}

	private static double[][][] WalkPoses(IasFitMotion walk, IasFitRig rig, Mat4[] bind, CancellationToken ct)
	{
		var poses = new double[241][][];
		for (int t = 0; t < poses.Length; t++)
		{
			ct.ThrowIfCancellationRequested();
			var phase = t / (60 * walk.Duration(IasFitMotion.Action.Walk)) % 1;
			var palette = rig.Palette(walk.Sample(IasFitMotion.Action.Walk, phase), preserveLengths: true);
			poses[t] = bind.Select((b, s) => PreviewPose(palette[s] * b)).ToArray();
		}
		return poses;
	}

	public static Task<IasPhysicsScene> TestPhysicsAsync(IasPreviewPart part, int motion, string game,
		CancellationToken ct, bool optimize = false, bool fill = false, string? gameData = null,
		IProgress<string>? progress = null, IasPhysicsScene? compare = null)
		=> SolveLookAsync(part, motion, game, ct, optimize, fill, gameData, progress, compare, null);

	private static async Task<IasPhysicsScene> SolveLookAsync(IasPreviewPart part, int motion, string game,
		CancellationToken ct, bool optimize, bool fill, string? gameData, IProgress<string>? progress,
		IasPhysicsScene? compare, Dictionary<IasPreviewPart, IasPhysicsScene.Layer?>? replayCache)
	{
		if (motion is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(motion));
		if (compare != null && (optimize || fill || !ReferenceEquals(part, compare.Subject) || !compare.HasComparison))
			throw new InvalidOperationException("请先选择对应的候选角色。");
		var layers = new List<IasPhysicsScene.Layer>();
		var probes = new List<ProbeLayer>();
		optimize |= fill;
		var walk = motion == 3 || (optimize && gameData != null) ? await IasFitMotion.ReadAsync(new GameDataPackageResolver(gameData
			?? throw new InvalidOperationException("请先设置游戏 data 目录。")), ct).ConfigureAwait(false) : null;
		var parts = part.Ensemble ?? [part];
		var samples = ReviewFrames(walk != null);
		var checkTimes = samples.Select(frames => frames.Select(t => t / 30d).ToArray()).ToArray();
		// A source joint may be exported into several units with different palette
		// indices. Only some of the consumers can carry an explicit shareKey.
		var active = parts.Where(p => p.PhysicsEntry != null).ToArray();
		var profiles = part.IsOutfit ? active.Select(p => p.Data.Profile).ToArray() : part.Profiles;
		var linked = optimize && profiles.Count > 1
			? await RunPhysicsWorkerAsync<int[][]>(new { profiles }, ct).ConfigureAwait(false) : null;
		for (int i = 0; i < parts.Count; i++)
		{
			ct.ThrowIfCancellationRequested();
			var member = parts[i];
			progress?.Report($"{(optimize ? "比较候选" : "读取成品")}  {i + 1} / {parts.Count}    {member.Label}");
			if (replayCache != null)
			{
				if (replayCache.TryGetValue(member, out var cached))
				{
					if (cached != null) layers.Add(cached);
					continue;
				}
				replayCache.Add(member, null); // an invisible member stays absent
			}
			var data = member.Data;
			var unit = await new PatchUnitMeshReader().ReadPreviewAsync(data.Unit, data.Entries, ct).ConfigureAwait(false);
			if (UnitSourceVisibilityClassifier.Classify(unit).IsHidden) continue;
			var surfaces = new List<IasFitMesh>();
			AddSurface(unit.Model, surfaces, ct, previewMaterials: true);
			// Editor hides faces with degenerate triangles. A profile can remain
			// in the archive after every renderable face has been hidden.
			if (surfaces.Count == 0) continue;
			var mesh = IasFitModel.Create(member.Label, surfaces);
			var bind = unit.Model.TransformInfo.Matrices.Select(m => Hd2RigReader.FromHd2RowVector(m.Values)).ToArray();
			var rest = bind.Select(PreviewPose).ToArray();
			double[][][]? poses = null;
			if (walk != null)
			{
				poses = WalkPoses(walk, surfaces[0].SkinData!.Rig, bind, ct);
			}
			// Keep the same pre-solver input, including per-layer bind lengths.
			// Re-sampling a generic rig would introduce pose differences of its own.
			var animated = motion == 3 || member.PhysicsEntry is null
				? poses?.Where((_, t) => t % 2 == 0).Select(p => p.Select((row, s) =>
					(s, values: row.Select(v => (float)v).ToArray())).ToDictionary(r => r.s, r => r.values)).ToArray()
				: null;
			var preview = animated == null ? null : new IasPhysicsClip(mesh, bind,
				new(animated, 1.0 / 30, 0, 0, 0, new(0, 0, 0, 0, 0, 0)));
			if (member.PhysicsEntry is null)
			{
				layers.Add(new(member, mesh, motion == 3 ? preview : null, null, null, null, Walk: preview));
				if (optimize)
				{
					var bodySamples = checkTimes.SelectMany((times, action) => times.Select(t => action == 3
						? animated![(int)Math.Round(t * 30)] : new Dictionary<int, float[]>())).ToArray();
					probes.Add(new(preview?.WithFrames(bodySamples), []));
				}
				continue;
			}
			var weighted = surfaces.SelectMany(s => s.SkinData!.Weights).SelectMany(w => w)
				.Where(w => w.Weight > 0.001).Select(w => w.Slot + 1).Distinct().ToArray();
			var output = await RunPhysicsWorkerAsync<IasPhysicsClip.Analysis>(new
			{
				game, motion, rest, profile = data.Profile, unit = member.Id, poses, optimize, fill, weighted, checkTimes,
				linked = linked?[part.IsOutfit ? Array.IndexOf(active, member) : member.ProfileIndex]
			}, ct, progress, physics: true).ConfigureAwait(false);
			var original = new IasPhysicsClip(mesh, bind, output.Base);
			var chosen = compare?.Layers.SingleOrDefault(l => l.Part == member && l.Payload != null);
			if (chosen != null)
			{
				var replay = await RunPhysicsWorkerAsync<IasPhysicsClip.Analysis>(new
				{
					game, motion, rest, profile = chosen.Payload, unit = member.Id, poses, weighted
				}, ct, physics: true).ConfigureAwait(false);
				layers.Add(new(member, mesh, original, new(mesh, bind, replay.Base), chosen.Payload,
					$"{replay.Note} · ", chosen.Decision, preview));
			}
			else layers.Add(new(member, mesh, original, null, null, output.Note, Walk: preview));
			if (optimize)
			{
				var checks = output.Checks ?? throw new InvalidDataException("物理回放缺少对照动作。");
				probes.Add(new(original.WithFrames(checks), (output.Options ?? []).Select(option =>
					new ProbeOption(new(mesh, bind, option.Candidate), option)).ToArray(), output.Attempts, output.Rounds));
			}
		}
		if (replayCache != null)
			foreach (var layer in layers) replayCache[layer.Part] = layer;
		if (layers.Count == 0) throw new InvalidDataException("当前外观没有可见网格，请切换外观或恢复隐藏部件。");
		var scene = new IasPhysicsScene(layers)
		{
			Subject = part, Motion = motion, IsOutfit = part.IsOutfit,
			Actions = optimize ? checkTimes.Length : compare?.Actions ?? 1,
			Trials = compare?.Trials ?? 0, Rounds = compare?.Rounds ?? 0, Reviewed = compare?.Reviewed ?? 0,
			Reviews = compare?.Reviews ?? [], PreviewOnlyReason = compare?.PreviewOnlyReason
		};
		if (optimize)
			ReviewOutfit(scene, probes, samples, ct, progress);
		scene.InspectMotion(ct, progress);
		if (scene.Improved && (scene.OriginalSurface == null || scene.CandidateSurface == null ||
			!SurfaceSafe(scene.OriginalSurface, scene.CandidateSurface)))
		{
			DiscardChanges(scene, "当前动作复检未通过，保留原版");
			scene.InspectMotion(ct, progress);
		}
		if (optimize && scene.CanApply && part.PhysicsLooks.Count > 1)
		{
			// Only check looks consuming a changed profile. Reuse its exact payload;
			// never optimize another look independently or merge incompatible choices.
			var changed = layers.Where(l => l.Payload != null).Select(l => l.Part).ToHashSet();
			var affected = part.PhysicsLooks.Where(l => l != part && l.Ensemble!.Any(changed.Contains)).ToArray();
			for (int action = 0; action < scene.Actions && scene.Improved; action++)
			{
				// Per-action and per-candidate only. The solver inputs of a shared Unit
				// are identical; contacts must still be measured for each outfit.
				var cache = new Dictionary<IasPreviewPart, IasPhysicsScene.Layer?>();
				if (action == motion)
					foreach (var layer in layers) cache.Add(layer.Part, layer);
				foreach (var look in affected)
				{
					ct.ThrowIfCancellationRequested();
					progress?.Report($"差分复检 · {look.Label} · {IasMotionReview.ActionName(action)}");
					try
					{
						var comparison = new IasPhysicsScene(layers) { Subject = look };
						var replay = await SolveLookAsync(look, action, game, ct, false, false, gameData,
							null, comparison, cache).ConfigureAwait(false);
						if (!replay.Improved || replay.CandidateSurface?.Complete != true)
							throw new InvalidDataException($"{IasMotionReview.ActionName(action)}未通过网格检查");
					}
					catch (InvalidDataException error)
					{
						DiscardChanges(scene, $"{look.Label}复检失败，保留原版 · {error.Message}");
						scene.InspectMotion(ct, progress);
						break;
					}
				}
			}
		}
		return scene;
	}

	private static string? SurfaceFailure(IasPhysicsClip original, IasPhysicsClip candidate, int[][] samples, CancellationToken ct)
	{
		double change = 0;
		var (owners, _) = IasPhysicsScene.Regions([(original.Model, original.Guides)]);
		int action = 0, start = 0;
		IasSkinResponse? before = null, after = null;
		IasSkinSteps? steps = null, proposed = null;
		// Peak deformation per edge and action. Phase shifts must not compare a peak to a trough.
		var peaks = original.Model.Meshes.Select(m => new (double Old, double Next)[m.Indices.Length]).ToArray();
		for (int sample = 0; sample < original.Count; sample++)
		{
			bool reset = sample+1 == start+samples[action].Length;
			var a = original.Frame(sample, ct);
			var b = candidate.Frame(sample, ct);
			var time = samples[action][sample-start];
			if (action != 0 && time % 2 == 0)
			{
				// Existing owners only. A newly driven side cannot be held to
				// the zero movement of the missing chain it replaces.
				(steps ??= new(owners)).Include(time, a.Meshes);
				(proposed ??= new(owners)).Include(time, b.Meshes);
				if (reset && steps.Failure(proposed) is { } problem)
					return (action switch { 1 => "横移", 2 => "转身", _ => "步行" }) + problem;
			}
			if (action is 1 or 2 && time >= 30)
			{
				// The camera has factored out the imposed rigid motion. Compare
				// the actual skinned vertices to each trial's own settled pose.
				var last = start + samples[action].Length-1;
				before ??= new(owners, original.Frame(last, ct).Meshes);
				after ??= new(owners, candidate.Frame(last, ct).Meshes);
				before.IncludePair(a.Meshes, after, b.Meshes, time >= 90);
				if (reset && before.Failure(after) is { } reason)
					return (action == 1 ? "横移" : "转身") + reason;
			}
			for (var m = 0; m < a.Meshes.Count; m++)
			{
				var source = original.Model.Meshes[m];
				var old = a.Meshes[m].Points;
				var next = b.Meshes[m].Points;
				var ids = source.Indices;
				for (int j = 0; j < ids.Length; j++)
				{
					var u = ids[j];
					var v = ids[j % 3 == 2 ? j - 2 : j + 1];
					if (change <= .0001) change = Math.Max(change, Vec3.Distance(old[u], next[u]));
					var rest = Vec3.Distance(source.Points[u], source.Points[v]);
					ref var edge = ref peaks[m][j];
					var previous = Vec3.Distance(old[u], old[v]);
					var proposedLength = Vec3.Distance(next[u], next[v]);
					if (IasExtraStretch.NewSevere(rest, previous, proposedLength))
						return $"{IasMotionReview.ActionName(action)}第 {time} 帧同一条边从 {previous * 1000:0.0} 拉长到 {proposedLength * 1000:0.0} mm";
					edge.Old = Math.Max(edge.Old, Math.Abs(previous - rest));
					edge.Next = Math.Max(edge.Next, Math.Abs(proposedLength - rest));
					if (!reset) continue;
					if (!double.IsFinite(edge.Next) || edge.Next > edge.Old + 0.003 + rest * 0.25)
						return $"边长 {rest * 1000:0.0} mm，最大形变从 {edge.Old * 1000:0.0} 增至 {edge.Next * 1000:0.0} mm";
					edge = default;
				}
			}
			if (reset)
			{
				before = after = null;
				steps = proposed = null;
				start = sample+1;
				action++;
			}
		}
		return change > 0.0001 ? null : "网格未产生有效变化";
	}
}
