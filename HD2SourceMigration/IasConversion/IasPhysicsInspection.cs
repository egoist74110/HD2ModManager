namespace HD2SourceMigration.IasConversion;

public sealed record IasSurfaceSummary(int Samples, double BodyMm, double BetweenMm, double BindMm,
	double PeakMm, double StretchMm, bool Complete)
{
	public int? PeakFrame { get; init; }
	public int? StretchFrame { get; init; }
	public double? SkinTailMm { get; init; }
	public IasSkinStep? SkinStep { get; init; }
	internal static IasSurfaceSummary From(IReadOnlyList<IasContactFrame> frames, int[]? times = null) =>
		new(frames.Count, frames.Average(f => f.BodyMm), frames.Average(f => f.BetweenMm),
			frames.Average(f => f.BindMm), frames.Max(f => f.NewMm), frames.Max(f => f.StretchMm),
			frames.All(f => f.Complete))
		{
			PeakFrame = times != null && frames.Any(f => f.NewMm > 0) && frames.All(f => f.Complete)
				? times[Enumerable.Range(0, frames.Count).MaxBy(i => frames[i].NewMm)] : null,
			StretchFrame = times != null && frames.Any(f => f.StretchMm >= .05)
				? times[Enumerable.Range(0, frames.Count).MaxBy(i => frames[i].StretchMm)] : null
		};
	public string Describe() => Complete
		? $"抽查 {Samples} 帧 · 平均新增交线  身体及服装 {BodyMm:0.0} mm  链间 {BetweenMm:0.0} mm · 最大边长变化 {StretchMm:0.0} mm"
		: "网格相交检查未完成，保留原参数";
}

public sealed record IasMotionReview(int Motion, IasSurfaceSummary Before, IasSurfaceSummary After)
{
	public string Name => ActionName(Motion);
	internal static string ActionName(int motion) => motion switch { 0 => "静止", 1 => "横移急停", 2 => "转身急停", _ => "游戏步行" };
	public string Describe() => $"{Name}  {Before.Samples} 帧 · 平均交线 · 身体及服装 {Before.BodyMm:0.0} → {After.BodyMm:0.0} mm" +
		$"  链间 {Before.BetweenMm:0.0} → {After.BetweenMm:0.0} mm  最大边长变化 {Before.StretchMm:0.0} → {After.StretchMm:0.0} mm";
}

public sealed partial class IasPhysicsScene
{
	private IasMeshContacts? detector;
	public IReadOnlyList<IasMotionReview> Reviews { get; internal set; } = [];
	public IasSurfaceSummary? OriginalSurface { get; private set; }
	public IasSurfaceSummary? CandidateSurface { get; private set; }
	public IasSurfaceSummary? WalkSurface { get; private set; }
	public IasExtraStretch? ExtraStretch { get; private set; }
	public IReadOnlyList<float[]> Weights { get; private set; } = [];
	public IReadOnlyList<float[]> OriginalWeights { get; private set; } = [];
	public int DrivenTriangles => detector?.DrivenTriangles ?? 0;
	public string? InspectionNote { get; private set; }

	public string Assessment()
	{
		int restricted = Layers.Sum(l => l.Original?.Guides?.Restricted ?? 0);
		var message = restricted > 0 ? $"{restricted} 条链角限接近锁定，保留原约束。" : "";
		if (SkinStep is { Mm: >= .05 } peak)
		{
			var value = HasComparison
				? $"{OriginalSurface?.SkinStep?.Mm ?? 0:0.0} → {CandidateSurface?.SkinStep?.Mm ?? 0:0.0}"
				: $"{peak.Mm:0.0}";
			message += $"蒙皮跳变 {value} mm（第 {peak.Frame-2}–{peak.Frame} 帧）。";
		}
		if (WalkSurface is { Complete: true } walk && OriginalSurface is { Complete: true } withPhysics)
			message += $"抽查 {walk.Samples} 帧，步行与叠加物理的形变峰值为 {walk.StretchMm:0.0}、{withPhysics.StretchMm:0.0} mm。";
		if (ExtraStretch is { } extra)
			message += $"同帧额外拉伸最多 {extra.Mm:0.0} mm（第 {extra.Frame} 帧）。";
		return message + InspectResponse();
	}

	private string InspectResponse()
	{
		if (OriginalSurface is not { } original) return InspectionNote ?? "";
		var actual = After ?? Before ?? original;
		if (!actual.Complete) return "交线检查未完成，无法可靠比较。";
		var tail = (CandidateSurface ?? original).SkinTailMm;
		string motion = original.SkinTailMm is not { } before ? "" : CandidateSurface?.SkinTailMm is { } after
			? $"末秒蒙皮残余 {before:0.0} → {after:0.0} mm。" : $"末秒蒙皮残余 {before:0.0} mm。";
		// Inspection hints only. Neither an edge change nor a collision
		// proxy is a measurement of visible penetration depth.
		var data = Measurements(HasComparison).ToArray();
		if (tail > 5) return motion + "建议慢看最后一秒，检查回弹是否停稳。";
		if (actual.StretchMm >= 20 && StretchFrame is { } edge)
			return motion + $"建议查看形变峰值（第 {edge} 帧），检查接缝或折叠。";
		if (data.Length > 0 && data.Max(m => m.LeverOverlap) > Math.Max(1.0, data.Max(m => m.SkinOverlap) ?? 0))
			return motion + "控制杆重叠较大，可结合交线和物理权重检查表面。";
		if (CrossingFrame is { } crossing)
			return motion + $"第 {crossing} 帧新增交线最长，建议旋转查看。";
		return motion + "抽查帧内未发现新增交线。";
	}

	public IReadOnlyList<IasPhysicsLine> Lines(int index, bool candidate)
	{
		var lines = new List<IasPhysicsLine>();
		foreach (var layer in Layers)
		{
			var clip = candidate ? layer.Candidate ?? layer.Original : layer.Original;
			if (clip != null) lines.AddRange(clip.Lines(Math.Clamp((int)Math.Round(index * Interval / clip.Interval), 0, clip.Count-1)));
		}
		return lines;
	}

	public IasContactFrame? Contacts(IasFitModel pose, CancellationToken ct)
		=> detector?.Inspect(pose.Meshes, ct, true);

	internal static (int[][] Owners, float[][] Weights) Regions(IEnumerable<(IasFitModel Mesh, IasPhysicsClip.Guide? Guides)> layers)
	{
		var owners = new List<int[]>();
		var weights = new List<float[]>();
		var group = 0;
		foreach (var (mesh, guide) in layers)
		{
			var map = new Dictionary<int,int>();
			foreach (var path in guide?.Paths ?? [])
			{
				group++;
				foreach (var slot in path.Skip(1)) map.TryAdd(slot, group);
			}
			foreach (var surface in mesh.Meshes)
			{
				var ids = new int[surface.Points.Length];
				var influence = new float[ids.Length];
				owners.Add(ids);
				weights.Add(influence);
				if (surface.SkinData == null || map.Count == 0) continue;
				for (int i = 0; i < ids.Length; i++)
				{
					float best = 0, total = 0;
					foreach (var (slot, weight) in surface.SkinData.Weights[i])
					{
						total += weight;
						if (!map.TryGetValue(slot, out var id)) continue;
						influence[i] += weight;
						if (weight <= best) continue;
						best = weight;
						ids[i] = id;
					}
					influence[i] = total > 0 ? Math.Clamp(influence[i]/total, 0, 1) : 0;
					if (influence[i] < 0.1) ids[i] = 0;
				}
			}
		}
		return (owners.ToArray(), weights.ToArray());
	}

	internal void InspectMotion(CancellationToken ct, IProgress<string>? progress)
	{
		OriginalSurface = CandidateSurface = WalkSurface = null;
		ExtraStretch = null;
		detector = null;
		InspectionNote = null;
		var (owners, influence) = Regions(Layers.Select(l => (l.Mesh, (l.Candidate ?? l.Original)?.Guides)));
		Weights = influence;
		OriginalWeights = HasComparison ? Regions(Layers.Select(l => (l.Mesh, l.Original?.Guides))).Weights : influence;
		if (!owners.Any(w => w.Any(id => id > 0)))
		{
			InspectionNote = "未找到有明确物理权重的区域，无法检测动态网格。";
			return;
		}
		progress?.Report("检查绑定接缝与动作中的网格交线…");
		detector = new(Model.Meshes, owners, ct);
		if (DrivenTriangles == 0)
		{
			InspectionNote = "动态区域未覆盖完整三角形，无法评估交线。";
			return;
		}
		var samples = IasStandardConverter.InspectionFrames(Motion);
		bool compare = HasComparison, walkOnly = HasWalkReference && !compare;
		var original = new MotionSamples(owners, samples, Motion == 3 ? null : Frame(Count-1, ct, false).Meshes);
		var other = compare || walkOnly
			? new MotionSamples(owners, samples, Motion == 3 ? null : Frame(Count-1, ct, true).Meshes) : null;
		for (int t = 0; t < Count; t++)
		{
			bool inspect = Array.BinarySearch(samples, t) >= 0;
			if (!inspect && (Motion == 3 || t < 90) && t % 2 != 0) continue;
			var a = Frame(t, ct, false).Meshes;
			original.Include(t, a, inspect ? detector.Inspect(a, ct) : null);
			if (other == null) continue;
			var b = walkOnly ? WalkFrame(t, ct).Meshes : Frame(t, ct, true).Meshes;
			other.Include(t, b, inspect ? detector.Inspect(b, ct) : null);
			ExtraStretch = detector.CompareStretch(t, walkOnly ? b : a, walkOnly ? a : b, ExtraStretch, ct);
		}
		OriginalSurface = original.Summary();
		if (compare) CandidateSurface = other!.Summary();
		if (walkOnly) WalkSurface = other!.Summary();
	}

	private sealed class MotionSamples(int[][] owners, int[] samples, IReadOnlyList<IasFitMesh>? settled)
	{
		private readonly List<IasContactFrame> contacts = new(samples.Length);
		// An active walk never settles. Do not count the stride as residual swing.
		private readonly IasSkinResponse? response = settled == null ? null : new(owners, settled);
		private readonly IasSkinSteps steps = new(owners);

		internal void Include(int frame, IReadOnlyList<IasFitMesh> pose, IasContactFrame? contact)
		{
			if (contact != null) contacts.Add(contact);
			if (frame % 2 == 0) steps.Include(frame, pose);
			if (frame >= 90) response?.IncludeTail(pose);
		}

		internal IasSurfaceSummary Summary() => IasSurfaceSummary.From(contacts, samples) with
			{ SkinTailMm = response?.TailMm, SkinStep = steps.Peak };
	}
}
