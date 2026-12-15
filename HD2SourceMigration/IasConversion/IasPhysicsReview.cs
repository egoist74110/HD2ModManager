namespace HD2SourceMigration.IasConversion;

public sealed partial class IasStandardConverter
{
	private sealed record ProbeOption(IasPhysicsClip Clip, IasPhysicsClip.Trial Trial);
	private sealed record ProbeLayer(IasPhysicsClip? Original, ProbeOption[] Options, int Attempts = 0, int Rounds = 0);
	private sealed record RankedOption(ProbeOption Option, double Rank);

	// Retry one change at a time, starting with the smallest penalty to
	// the quick-pass score. Bound whole-outfit work even with many layers.
	internal static (int Layer, int Choice)[] ReviewAlternatives(IReadOnlyList<double[]> ranks) =>
		ranks.SelectMany((scores,layer) => scores.Skip(1).Select((score,j) =>
			(Layer: layer, Choice: j+1, Loss: score - scores[0])))
			.OrderBy(p => p.Loss).ThenBy(p => p.Choice).Take(5)
			.Select(p => (p.Layer, p.Choice)).ToArray();

	internal static int[] InspectionFrames(int motion) => motion switch
	{
		0 => [0, 15, 45, 90, 120],
		3 => [0, 7, 15, 22, 29, 36, 41, 45, 48, 54, 63, 70, 75, 83, 90, 98, 105, 112, 120],
		_ => [0, 15, 29, 36, 41, 45, 48, 54, 63, 75, 90, 105, 120]
	};

	// Include every second display frame in the final check, plus the exact
	// samples from the quick pass (especially the stop at frame 45).
	internal static int[][] ReviewFrames(bool walk) =>
		Enumerable.Range(0, walk ? 4 : 3).Select(m => m == 0 ? InspectionFrames(m) :
			Enumerable.Range(0, 61).Select(i => 2*i).Union(InspectionFrames(m)).Order().ToArray()).ToArray();

	// Compared on identical samples. Keep small clipping/phase noise from dominating
	// the selection, but never let a garment hide an increase between strands.
	internal static bool SurfaceSafe(IasSurfaceSummary before, IasSurfaceSummary after) =>
		FailureReason(before,after) == null;

	internal static bool SurfaceGain(IasSurfaceSummary[] before, IasSurfaceSummary[] after)
	{
		static double Sum(IasSurfaceSummary[] report) => report.Sum(r => r.BodyMm + r.BetweenMm);
		return before.Length > 0 && before.Length == after.Length &&
			before.Zip(after, SurfaceSafe).All(ok => ok) && Sum(after) + 2 < Sum(before) * .95;
	}

	private static void DiscardChanges(IasPhysicsScene scene, string note)
	{
		scene.Reviews = [];
		scene.PreviewOnlyReason = null;
		for (int i = 0; i < scene.Layers.Count; i++)
			if (scene.Layers[i].Candidate != null)
				scene.Layers[i] = scene.Layers[i] with { Candidate = null, Payload = null, Note = note, Decision = null };
	}

	private static void ReviewOutfit(IasPhysicsScene scene, List<ProbeLayer> probes, int[][] frames,
		CancellationToken ct, IProgress<string>? progress)
	{
		var layers = scene.Layers;
		var counts = frames.Select(t => t.Length).ToArray();
		var quick = frames.Select((row,m) => InspectionFrames(m).Select(t => Array.IndexOf(row, t)).ToArray()).ToArray();
		var quickCount = quick.Sum(row => row.Length);
		int total = counts.Sum();
		scene.Trials = probes.Sum(p => p.Attempts);
		scene.Rounds = probes.Max(p => p.Rounds);
		var finalists = probes.Sum(p => p.Options.Length);
		if (finalists == 0) return;
		if (probes.Any(p => p.Original != null && p.Original.Count != total || p.Options.Any(o => o.Trial.Checks.Length != total)))
			throw new InvalidDataException("物理候选和对照动作采样数量不一致。");
		var original = probes.Select(p => p.Original).ToArray();
		var selected = original.ToArray();
		var ranked = new List<(int Index, RankedOption[] Choices)>();
		(int Index, ProbeOption Option, string Reason)? diagnostic = null;
		// Keep the same geometry/owners on both sides, including newly driven vertices when filling.
		IasMeshContacts Detector(IasPhysicsClip?[] clips)
		{
			var (owners, _) = IasPhysicsScene.Regions(layers.Select((l,i) => (l.Mesh, clips[i]?.Guides)));
			return new(scene.Model.Meshes, owners, ct);
		}
		IasSurfaceSummary[] Measure(IasMeshContacts detector, IasPhysicsClip?[] clips, IasSurfaceSummary[]? subset = null)
		{
			var dense = subset != null;
			var report = new List<IasSurfaceSummary>();
			int offset = 0;
			for (int action = 0; action < counts.Length; action++)
			{
				int[] indices = dense ? Enumerable.Range(0, counts[action]).ToArray() : quick[action];
				var contacts = new List<IasContactFrame>(indices.Length);
				foreach (var j in indices)
				{
					ct.ThrowIfCancellationRequested();
					var meshes = new List<IasFitMesh>(scene.Model.Meshes.Count);
					for (int i = 0; i < layers.Count; i++)
						meshes.AddRange((clips[i]?.Frame(offset+j, ct) ?? layers[i].Mesh).Meshes);
					contacts.Add(detector.Inspect(meshes, ct));
				}
				report.Add(IasSurfaceSummary.From(contacts, dense ? frames[action] : InspectionFrames(action)));
				if (subset != null)
					subset[action] = IasSurfaceSummary.From(quick[action].Select(j => contacts[j]).ToArray(), InspectionFrames(action));
				offset += counts[action];
			}
			return report.ToArray();
		}
		static double Sum(IasSurfaceSummary[] report) => report.Sum(r => r.BodyMm + r.BetweenMm);
		static bool Safe(IasSurfaceSummary[] a, IasSurfaceSummary[] b) => a.Zip(b, SurfaceSafe).All(ok => ok);
		static bool SamePaths(int[][]? a, int[][] b) => a != null && a.Length == b.Length &&
			a.Zip(b, (x,y) => x.SequenceEqual(y)).All(same => same);
		void Select(int i, ProbeOption option)
		{
			layers[i] = layers[i] with { Candidate = option.Clip, Payload = option.Trial.Payload, Note = option.Trial.MotionNote,
				Decision = option.Trial.Note.Replace("须通过网格改善检查", "动作交线改善超过 5%", StringComparison.Ordinal) };
			selected[i] = option.Clip.WithFrames(option.Trial.Checks);
		}
		for (int i = 0; i < layers.Count; i++)
		{
			var probe = probes[i];
			if (probe.Options.Length == 0 || probe.Original == null) continue;
			var layer = layers[i];
			var passed = new List<RankedOption>();
			string? reason = null;
			IasMeshContacts? detector = null;
			int[][]? paths = null;
			IasSurfaceSummary[]? reference = null;
			foreach (var option in probe.Options)
			{
				ct.ThrowIfCancellationRequested();
				progress?.Report($"全身网格复检 {++scene.Reviewed} / {finalists} · {quickCount} 帧 · {layer.Part.Label}");
				var trial = option.Trial;
				var clip = option.Clip.WithFrames(trial.Checks);
				reason = SurfaceFailure(probe.Original, clip, frames, ct);
				if (reason != null)
				{
					progress?.Report($"淘汰 {scene.Reviewed} / {finalists} · {reason}");
					continue;
				}
				var proposed = selected.ToArray();
				proposed[i] = clip;
				var currentPaths = clip.Guides?.Paths ?? [];
				if (detector == null || !SamePaths(paths, currentPaths))
				{
					paths = currentPaths;
					detector = Detector(proposed);
					reference = Measure(detector, selected);
				}
				var after = Measure(detector, proposed);
				if (detector.DrivenTriangles == 0 || !Safe(reference!, after))
				{
					reason = "全身交线、拉伸或检查完整性未通过";
					var failed = Enumerable.Range(0, after.Length).FirstOrDefault(j => !SurfaceSafe(reference![j], after[j]), -1);
					if (failed >= 0)
					{
						var a = reference![failed];
						var b = after[failed];
						string[] names = ["静止", "平移", "转身", "步行"];
						reason = $"{names[failed]} · {FailureReason(a,b)}";
						progress?.Report($"淘汰 {scene.Reviewed} / {finalists} · {reason}");
						// Show one unchanged mirror for diagnosis only. A frozen side
						// can have fewer intersections than a correctly restored one.
						// Never relax the apply/export gate on that account.
						if (trial.ExactMirror && ranked.Count == 0 && detector.DrivenTriangles > 0 &&
							reference!.All(r => r.Complete) && after.All(r => r.Complete))
							diagnostic ??= (i, option, reason);
					}
					continue;
				}
				var baseline = Sum(reference!);
				var next = Sum(after);
				if (trial.NeedsSurface && !SurfaceGain(reference!, after))
				{
					reason = "未达到网格改善条件";
					continue;
				}
				double rank = trial.Ratio + (next - baseline) / Math.Max(50, baseline);
				if (double.IsFinite(rank)) passed.Add(new(option, rank));
			}
			if (passed.Count == 0)
			{
				layers[i] = layer with { Note = $"{reason}，保留原版" };
				continue;
			}
			var choices = passed.OrderBy(p => p.Rank).ToArray();
			ranked.Add((i, choices));
			Select(i, choices[0].Option);
		}
		if (ranked.Count == 0 && diagnostic is { } rejected)
		{
			var option = rejected.Option;
			scene.PreviewOnlyReason = $"镜像补链仅供对照 · {rejected.Reason}，未通过复检";
			layers[rejected.Index] = layers[rejected.Index] with { Candidate = option.Clip, Payload = option.Trial.Payload,
				Note = option.Trial.MotionNote, Decision = option.Trial.Note };
			selected[rejected.Index] = option.Clip.WithFrames(option.Trial.Checks);
		}
		if (scene.HasComparison)
		{
			progress?.Report($"复核最终组合 · {total} 帧原版动作…");
			var detector = Detector(selected);
			var quickBefore = new IasSurfaceSummary[counts.Length];
			var before = Measure(detector, original, quickBefore);
			var preferred = selected.ToArray();
			string? Verify(int alternative = -1, int choice = 0)
			{
				var quickAfter = new IasSurfaceSummary[counts.Length];
				var after = Measure(detector, selected, quickAfter);
				var reports = before.Select((r,i) => new IasMotionReview(i,r,after[i])).ToArray();
				var failed = reports.FirstOrDefault(r => !SurfaceSafe(r.Before, r.After));
				if (failed != null && (scene.PreviewOnlyReason == null || reports.Any(r => !r.Before.Complete || !r.After.Complete)))
					return $"{failed.Name}加密复检 · {FailureReason(failed.Before,failed.After)}";
				// Recheck the complete combination at both densities, including
				// all unchanged layers and any other accepted candidates.
				if (scene.PreviewOnlyReason == null && !Safe(quickBefore, quickAfter))
					return "组合后有动作未通过抽查";
				if (ranked.Where((r,j) => r.Choices[j == alternative ? choice : 0].Option.Trial.NeedsSurface).Any()
					&& !SurfaceGain(before, after))
					return "加密复检未确认交线改善";
				scene.Reviews = reports;
				return null;
			}
			progress?.Report($"复核最终组合 · {total} 帧候选动作…");
			string? failure = Verify();
			if (failure == null) return;
			var alternatives = ReviewAlternatives(ranked.Select(r => r.Choices.Select(c => c.Rank).ToArray()).ToArray());
			int attempt = 0;
			foreach (var (layer,choice) in alternatives)
			{
				ct.ThrowIfCancellationRequested();
				var (index,choices) = ranked[layer];
				progress?.Report($"{failure} · 复核备选 {++attempt} / {alternatives.Length} · {total} 帧");
				Select(index, choices[choice].Option);
				// A different fill topology changes surface ownership. Rebuild
				// the original with those exact regions as the comparison base.
				bool topology = !SamePaths(preferred[index]?.Guides?.Paths ?? [], selected[index]?.Guides?.Paths ?? []);
				var saved = (detector, before, quickBefore);
				if (topology)
				{
					detector = Detector(selected);
					quickBefore = new IasSurfaceSummary[counts.Length];
					before = Measure(detector, original, quickBefore);
				}
				failure = Verify(layer, choice);
				if (failure == null) return;
				(detector, before, quickBefore) = saved;
				Select(index, choices[0].Option);
			}
			DiscardChanges(scene, $"{failure}，保留原版");
		}
	}

	private static string? FailureReason(IasSurfaceSummary a, IasSurfaceSummary b)
	{
		if (!a.Complete || !b.Complete || a.Samples <= 0 || a.Samples != b.Samples ||
			!double.IsFinite(a.BodyMm+a.BetweenMm+a.PeakMm+a.StretchMm+b.BodyMm+b.BetweenMm+b.PeakMm+b.StretchMm))
			return "交线检查不完整";
		if (b.BodyMm > a.BodyMm * 1.02 + 3) return $"身体及服装交线 {a.BodyMm:0.0} → {b.BodyMm:0.0} mm";
		if (b.BetweenMm > a.BetweenMm * 1.02 + 3) return $"链间交线 {a.BetweenMm:0.0} → {b.BetweenMm:0.0} mm";
		if (b.PeakMm > a.PeakMm * 1.05 + 10) return $"交线峰值 {a.PeakMm:0.0} → {b.PeakMm:0.0} mm";
		if (b.StretchMm > a.StretchMm * 1.1 + 3) return $"最大边长变化 {a.StretchMm:0.0} → {b.StretchMm:0.0} mm";
		return null;
	}
}
