using System.Numerics;

namespace HD2SourceMigration.AutoPhysics;

public static partial class PatchAutoPhysics
{
	// Sample the hair on either side of the skull. Both short locks hand their
	// vertices back to the same central braid as its influence reaches one.
	internal static GeometryChainBuilder.Result FitUpperHair(GeometryChainBuilder.Result topology,
		AnalysisUnit unit, int capacity)
	{
		const int sections = 5;
		if (topology.Chains.Length != 1 || topology.Chains[0].Points.Length + 2 * sections > capacity ||
			!topology.Meshes.Any(p => p.Skin.Values.Any(s => s.GuideTakeover.HasValue))) return topology;
		var frame = PartAnalysis.Frame.Create(unit.Bones, preferBall: true);
		if (frame is not { HasForward: true, Head: >= 0 } || frame.NeckLength <= topology.SeamTolerance) return topology;
		var head = unit.Bones[frame.Head].Origin;
		var size = frame.NeckLength;
		var firstLod = topology.Meshes.Min(plan => plan.Mesh.Lod);
		var points = topology.Meshes.Where(plan => plan.Mesh.Lod == firstLod)
			.SelectMany(plan => plan.Skin.Keys.Select(i => plan.Mesh.Vertices[i].Position)).Distinct()
			.Select(p => (Point: p, Height: Vector3.Dot(p - head, frame.Up) / size,
				Side: Vector3.Dot(p - head, frame.Across) / size, Depth: Vector3.Dot(p - head, frame.Forward) / size))
			.Where(s => s.Depth < 0.3f && Math.Abs(s.Side) < 2.5f).ToArray();
		if (points.Length < sections * 2) return topology;
		var heights = points.Select(s => s.Height).Order().ToArray();
		// The top of the mesh varies with the hairstyle. Ignore isolated flyaways.
		var crown = heights[(int)((heights.Length - 1) * 0.995f)];
		if (crown <= 0) return topology;
		var span = crown + 3.3f;
		float[] fractions = [0f, 0.16f, 0.5f, 0.75f, 1f];
		var sides = new List<GeometryChainBuilder.Chain>(2);
		foreach (var sign in new[] { -1, 1 })
		{
			var centers = new Vector3[sections];
			for (var i = 0; i < sections; i++)
			{
				var height = crown - span * fractions[i];
				var band = points.Where(s => s.Side * sign > 0 && Math.Abs(s.Height - height) < 0.45f).ToArray();
				if (band.Length < 5) return topology;
				// Track the lock over the shoulder, away from the central braid.
				var medianSide = Median(s => s.Side);
				band = band.Where(s => sign * (s.Side - medianSide) >= 0).ToArray();
				var side = Median(s => s.Side);
				if (i == 1 && Math.Abs(side) < 0.30f) return topology;
				centers[i] = head + size * (frame.Up * height + frame.Across * side + frame.Forward * Median(s => s.Depth));
				float Median(Func<(Vector3 Point, float Height, float Side, float Depth), float> get) =>
					band.Select(get).Order().ElementAt(band.Length / 2);
			}
			sides.Add(new(centers, fractions, 0));
		}

		var main = topology.Chains[0].Points;
		var startHeight = crown - span * 0.5f;
		float Height(Vector3 p) => Vector3.Dot((p - head) / size, frame.Up);
		var join = Array.FindIndex(main, p => Height(p) < startHeight - 0.55f);
		if (join < 0 || join >= main.Length - 1 ||
			main.Skip(join).Zip(main.Skip(join + 1)).Any(pair => Height(pair.First) <= Height(pair.Second))) return topology;
		var meshes = topology.Meshes.Select(plan =>
		{
			// Keep a lock on its own side even where it sweeps across the centre.
			// This also leaves two weight slots for the animated body under the lock.
			var lockSides = new Dictionary<int, float>();
			var freeSideLocks = new HashSet<int>();
			foreach (var indices in PartAnalysis.Components(plan.Mesh, plan.Skin.ContainsKey, frame.Scale))
			{
				// A lock ending over the front of the shoulder never enters the
				// braid. Sending its lower vertices to the rear pivot twists it
				// through the armour as soon as the head turns.
				var ends = indices.Select(i => plan.Mesh.Vertices[i].Position)
					.OrderBy(Height).Take(Math.Max(1, indices.Length / 8)).ToArray();
				if (ends.All(p => Vector3.Dot(p - main[join], frame.Forward) > size))
					freeSideLocks.UnionWith(indices);
				var offsets = indices.Select(i => (plan.Mesh.Vertices[i].Position - head) / size)
					.Where(p => Vector3.Dot(p, frame.Up) is > -1.9f and < 0.6f)
					.Select(p => Vector3.Dot(p, frame.Across)).Order().ToArray();
				if (offsets.Length < 5) continue;
				var side = offsets[offsets.Length / 2];
				if (Math.Abs(side) < 0.25f) continue;
				if (side > 0 ? offsets[offsets.Length / 4] < 0 : offsets[3 * offsets.Length / 4] > 0) continue;
				foreach (var i in indices) lockSides[i] = side > 0 ? 1f : 0f;
			}
			var weights = plan.Skin.ToDictionary(row => row.Key, row =>
			{
				var skin = row.Value;
				var p = plan.Mesh.Vertices[row.Key].Position;
				var relative = (p - head) / size;
				var height = Vector3.Dot(relative, frame.Up);
				var t = (crown - height) / span;
				var lateral = Vector3.Dot(relative, frame.Across);
				var rear = -Vector3.Dot(relative, frame.Forward);
				var clearance = Ramp((rear - 0.55f) / 0.78f);
				// Ease away from the fixed root along the scalp. Otherwise a lifted
				// shoulder can pull the cap open even though the root joint itself is fixed.
				var release = Ramp(t / 0.5f);
				release += (1 - release) * clearance * 0.45f;
				var right = lockSides.GetValueOrDefault(row.Key, Ramp(0.5f + lateral / 1.8f));
				var column = right >= 0.5f ? 2 : 1;
				GeometryChainBuilder.HairSpan segment;
				if (freeSideLocks.Contains(row.Key) || height >= startHeight)
				{
					var last = freeSideLocks.Contains(row.Key) ? sections - 2 : 2;
					var along = Math.Clamp(t * (0.65f + 0.35f * release), 0, fractions[last]);
					var next = Array.FindIndex(fractions, 1, last, f => f >= along);
					var first = next - 1;
					segment = new(column, first, column, next, (along - fractions[first]) / (fractions[next] - fractions[first]));
				}
				else if (height >= Height(main[join]))
					segment = new(column, 2, 0, 0, (startHeight - height) / (startHeight - Height(main[join])));
				else
				{
					var last = main.Length - 2;
					var first = join;
					while (first < last && height <= Height(main[first + 1])) first++;
					var next = Math.Min(first + 1, last);
					var mix = next == first ? 0 : (Height(main[first]) - height) / (Height(main[first]) - Height(main[next]));
					segment = new(0, first - join, 0, next - join, Math.Clamp(mix, 0, 1));
				}
				// The source can turn a whole cap rigidly up to one row of
				// vertices. Spread that rotation from crown to nape. Fade back
				// to the authored anchors before reaching the braid.
				var blend = Ramp(t / 0.12f) * Ramp((0.59f - t) / 0.14f);
				return skin with { Span = segment, HeadShare = 1f - Ramp(t / 0.60f), SupportBlend = blend };
			});
			return plan with { Skin = weights };
		}).ToArray();
		// Place the braid carrier at the meeting of the two upper locks. Its
		// rest transform and the first weighted section now share the same pivot.
		var braid = topology.Chains[0];
		var origin = braid.Fractions[join];
		braid = braid with { Points = main[join..], Fractions = braid.Fractions[join..].Select(t => (t - origin) / (1 - origin)).ToArray() };
		return topology with { Chains = [braid, .. sides], Meshes = meshes, HasUpperHair = true };
	}

	private static float Ramp(float value) => AutoSkinWeights.Smooth(Math.Clamp(value, 0, 1));
}
