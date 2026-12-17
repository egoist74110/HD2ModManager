namespace HD2SourceModel;

/// <summary>Recover source finger chains from a separated open hand. Target posing is handled by the shared retargeter.</summary>
internal static class StaticHandBinder
{
	private const int FingerCount = 5;
	private const int JointsPerFinger = 3;
	private static readonly double[] JointPositions = [0, .48, .76, 1];

	private readonly record struct Sample(int Vertex, double Along);
	private sealed record Branch(int[] Sites, Vec3 Root, Vec3 Tip);
	private sealed record HandRegion(int Component, int[] Sites, double Reach, Branch[] Branches);

	internal static Vec3[][]? BindWithWristRecovery(
		Vec3[] points, IReadOnlyList<SourceTriangle> triangles, SourceVertex[] skinned,
		int handBone, int firstFingerBone, Vec3 elbow, Vec3 wrist, out Vec3 surfaceWrist, out bool recovered)
	{
		// Sleeves or extended nails can put the silhouette wrist inside the palm.
		// Failed attempts leave skin unchanged. Always prefer the original fit.
		foreach (var retreat in new[] { 0d, .16, .08, .24 })
		{
			var candidate = wrist + (elbow - wrist) * retreat;
			var digits = Bind(points, triangles, skinned, handBone, firstFingerBone, elbow, candidate, out surfaceWrist);
			if (digits is null) continue;
			recovered = retreat > 0;
			return digits;
		}
		surfaceWrist = wrist;
		recovered = false;
		return null;
	}

	internal static Vec3[][]? Bind(
		Vec3[] points, IReadOnlyList<SourceTriangle> triangles, SourceVertex[] skinned,
		int handBone, int firstFingerBone, Vec3 elbow, Vec3 wrist, out Vec3 surfaceWrist)
	{
		surfaceWrist = wrist;
		var forearmLength = Vec3.Distance(elbow, wrist);
		if (forearmLength <= 1e-6) return null;
		var forward = (wrist - elbow) / forearmLength;
		var samples = new List<Sample>();
		var localIndices = new int[points.Length];
		Array.Fill(localIndices, -1);
		for (var i = 0; i < points.Length; i++)
		{
			var relative = points[i] - wrist;
			var along = Vec3.Dot(relative, forward);
			if (along <= 0 || along > 1.55 * forearmLength || (relative - forward * along).Length > .85 * forearmLength)
				continue;
			var v = skinned[i];
			var weight = HandWeight(v.Weight0) + HandWeight(v.Weight1) + HandWeight(v.Weight2);
			if (weight < .32) continue;
			localIndices[i] = samples.Count;
			samples.Add(new(i, along));
		}

		if (samples.Count < 60) return null;
		var localPoints = samples.Select(sample => points[sample.Vertex]).ToArray();
		var localTriangles = new List<SourceTriangle>();
		foreach (var triangle in triangles)
		{
			var a = localIndices[triangle.A];
			var b = localIndices[triangle.B];
			var c = localIndices[triangle.C];
			if (a >= 0 && b >= 0 && c >= 0)
				localTriangles.Add(new(a, b, c, triangle.MaterialIndex));
		}

		var (ids, sites, representatives, count) = SurfaceSkinWeights.Weld(localPoints);
		var (offsets, neighbors) = SurfaceSkinWeights.BuildGraph(localTriangles, ids, sites, count);
		var (component, sizes) = SurfaceSkinWeights.FindComponents(offsets, neighbors);
		// The densest connected surface can belong to a cuff. Require an actual palm and five shafts.
		HandRegion? FindHand()
		{
			var regions = Enumerable.Range(0, count).Where(i => component[i] >= 0 && sizes[component[i]] >= 60)
				.GroupBy(i => component[i]).OrderByDescending(group => sizes[group.Key]);
			foreach (var region in regions)
			{
				var indices = region.ToArray();
				double Along(int i) => samples[representatives[i]].Along;
				var ordered = indices.Select(Along).Order().ToArray();
				var extent = ordered[(int)(.99 * (ordered.Length - 1))];
				if (extent < forearmLength * .35) continue;
				var pad = indices.Where(i => Along(i) >= .46 * extent && Along(i) <= .60 * extent).ToArray();
				if (pad.Length < 4) continue;
				var palm = Centre(pad, sites);
				var radius = new double[count];
				foreach (var i in indices) radius[i] = Vec3.Distance(sites[i], palm);
				var fingers = FindFingers(sites, indices, radius, extent, wrist, palm, forward, offsets, neighbors);
				if (fingers is not null) return new(region.Key, indices, extent, fingers);
			}
			return null;
		}
		if (FindHand() is not { } hand) return null;
		var (handComponent, handSites, reach, branches) = hand;

		// The initial wrist comes from the full arm silhouette and can lie inside a
		// flared sleeve. Locate the constriction on the same surface as the fingers.
		var narrowest = double.PositiveInfinity;
		for (var section = 2; section <= 8; section++)
		{
			var cut = section * .035 * reach;
			var band = handSites.Where(site => Math.Abs(samples[representatives[site]].Along - cut) < .025 * reach).ToArray();
			if (band.Length < 8) continue;
			var center = Centre(band, sites);
			var radii = band.Select(site => Vec3.Distance(sites[site], center)).Order().ToArray();
			var width = radii[(int)(.85 * (radii.Length - 1))];
			if (width >= narrowest) continue;
			narrowest = width;
			surfaceWrist = center;
		}
		var wristCenter = surfaceWrist;
		var assignments = Propagate(branches, component, handComponent, offsets, neighbors);
		var chains = branches.Select(branch =>
		{
			// The gaps between the fingers open distal to the knuckles.
			var root = wristCenter + (branch.Root - wristCenter) * .80;
			return JointPositions.Select(t => root + (branch.Tip - root) * t).ToArray();
		}).ToArray();
		// The thumb's first joint is the basal joint at the heel of the palm.
		// Extrapolating the exposed thumb shaft back to it puts the pivot outside the hand.
		var thumb = branches[0];
		var thumbKnuckle = thumb.Root + (thumb.Tip - thumb.Root) * .23;
		var palmAxis = (chains[2][0] - wristCenter).Normalized();
		var knuckleSpan = chains[1][0] - chains[4][0];
		var radialWrist = wristCenter + (knuckleSpan - palmAxis * Vec3.Dot(knuckleSpan, palmAxis)) * .22;
		var heel = radialWrist + (thumbKnuckle - radialWrist) * .28;
		chains[0] = [heel, thumbKnuckle, thumbKnuckle + (thumb.Tip - thumbKnuckle) * .54, thumb.Tip];
		for (var i = 0; i < samples.Count; i++)
		{
			var (finger, margin) = assignments[ids[i]];
			if (finger < 0) continue;
			var point = localPoints[i];
			var progress = FingerProgress(point, chains[finger], out var shaftDistance);
			var vertex = samples[i].Vertex;
			var start = firstFingerBone + finger * JointsPerFinger;
			var boundary = SmoothStep(margin / (.11 * reach));
			// A geodesic Voronoi region covers the palm all the way back to the wrist.
			// Its winner identifies the finger, but skin far from that digit stays on the palm.
			var shaftBlend = SmoothStep((.16 * reach - shaftDistance) / (.10 * reach));
			var wristBlend = SmoothStep((samples[i].Along - .16 * reach) / (.13 * reach));
			var old = skinned[vertex];
			var existingHand = HandWeight(old.Weight0) + HandWeight(old.Weight1) + HandWeight(old.Weight2);
			var cuffBlend = SmoothStep((existingHand - .32) / .20);
			// Once on the connected palm, finish the forearm-to-hand transition
			// before fitting the finger chains. Keep the cuff's original weights at the wrist.
			var palmBlend = SmoothStep(samples[i].Along / (.34 * reach)) * cuffBlend;
			var palmVertex = MixWeights(old, handBone, handBone, 1, palmBlend);
			skinned[vertex] = Blend(palmVertex, progress, handBone, start, boundary * wristBlend * cuffBlend * shaftBlend);
		}
		// Separate nail shells cannot be reached along edges of the palm. Only
		// transfer small, unambiguous islands attached to a single distal segment.
		foreach (var island in Enumerable.Range(0, count)
			.Where(i => component[i] >= 0 && component[i] != handComponent)
			.GroupBy(i => component[i]))
		{
			var region = island.ToArray();
			var center = Centre(region, sites);
			var nearest = chains.Select((chain, finger) => (finger, gap: Vec3.Distance(center, chain[^1])))
				.OrderBy(pair => pair.gap).ToArray();
			var (digit, gap) = nearest[0];
			if (gap > .14 * reach || nearest[1].gap < gap * 1.15 ||
				region.Any(i => Vec3.Distance(sites[i], center) > .15 * reach)) continue;
			var chain = chains[digit];
			// A long nail can extend beyond the tip. Require contact at its base,
			// then test the overhang against the distal axis, not the endpoint.
			var axis = (chain[^1] - chain[^2]).Normalized();
			if (!region.Any(i => Vec3.Distance(sites[i], chain[^1]) < .08 * reach) ||
				region.Any(i => FingerProgress(sites[i], chain, out _) < .55 ||
					Vec3.Cross(sites[i] - chain[^1], axis).Length > .105 * reach))
				continue;
			foreach (var i in region) assignments[i] = (digit, double.PositiveInfinity);
		}
		for (var i = 0; i < samples.Count; i++)
		{
			var site = ids[i];
			if (component[site] == handComponent || assignments[site].Finger < 0) continue;
			var digit = assignments[site].Finger;
			var index = samples[i].Vertex;
			var distal = firstFingerBone + digit * JointsPerFinger + 2;
			skinned[index] = skinned[index] with { Weight0 = new(distal, 1), Weight1 = default, Weight2 = default };
		}
		return chains;

		double HandWeight(SourceVertexWeight weight) => weight.BoneIndex == handBone ? weight.Weight : 0;
	}

	private static double FingerProgress(Vec3 point, Vec3[] chain, out double bestDistance)
	{
		bestDistance = double.PositiveInfinity;
		Span<double> signed = stackalloc double[JointsPerFinger + 1];
		var previous = Vec3.Zero;
		for (var i = 0; i < JointsPerFinger; i++)
		{
			var segment = chain[i + 1] - chain[i];
			var axis = segment.Normalized();
			var plane = (axis + previous).Normalized();
			signed[i] = Vec3.Dot(point - chain[i], plane);
			var t = Vec3.Dot(point - chain[i], segment) / Math.Max(Vec3.Dot(segment, segment), 1e-12);
			var distance = Vec3.Distance(point, chain[i] + segment * Math.Clamp(t, 0, 1));
			bestDistance = Math.Min(bestDistance, distance);
			previous = axis;
		}
		signed[^1] = Vec3.Dot(point - chain[^1], previous);
		// The shared bisector is the same boundary on both sides of a bent thumb.
		// Independent projections onto the two shafts jump when the nearest shaft changes.
		for (var i = 0; i < JointsPerFinger; i++)
		{
			if (signed[i + 1] > 0) continue;
			var fraction = signed[i] / Math.Max(1e-8, signed[i] - signed[i + 1]);
			return JointPositions[i] + fraction * (JointPositions[i + 1] - JointPositions[i]);
		}
		return 1;
	}

	private static Branch[]? FindFingers(
		Vec3[] sites, int[] handSites, double[] radius, double reach, Vec3 wrist, Vec3 palm, Vec3 forward,
		int[] offsets, SurfaceSkinWeights.Neighbor[] neighbors)
	{
		// Keep the cuff out of the radial cuts: it can project farther from the palm than the thumb.
		var distalSites = handSites.Where(site => Vec3.Dot(sites[site] - wrist, forward) >= .28 * reach).ToArray();
		var outside = new bool[offsets.Length - 1];
		foreach (var fraction in CutFractions())
		{
			var cut = fraction * reach;
			foreach (var site in distalSites)
				outside[site] = radius[site] >= cut;
			var (labels, sizes) = SurfaceSkinWeights.FindComponents(offsets, neighbors, outside);
			var minimum = Math.Max(8, outside.Count(value => value) * .018);
			var parts = handSites.Where(site => labels[site] >= 0 && sizes[labels[site]] >= minimum)
				.GroupBy(site => labels[site]).Select(group => group.ToArray()).ToArray();
			if (parts.Length != FingerCount) continue;

			var branches = new List<Branch>(FingerCount);
			foreach (var part in parts)
			{
				var furthest = part.Max(site => radius[site]);
				if (furthest - cut < .065 * reach) break;
				var tip = Centre(part.Where(site => radius[site] >= furthest - .04 * reach).ToArray(), sites);
				var boundary = part.Where(site => radius[site] <= cut + .055 * reach).ToArray();
				if (boundary.Length == 0) break;
				var edge = Centre(boundary, sites);
				var direction = (tip - edge).Normalized();
				if (direction == Vec3.Zero) break;
				var root = edge - direction * (.17 * reach);
				branches.Add(new(part, root, tip));
			}
			if (branches.Count != FingerCount) continue;

			var ordered = branches.OrderBy(branch => Vec3.Dot((branch.Tip - palm).Normalized(), forward)).ToArray();
			var thumb = ordered[0];
			var thumbDirection = (thumb.Tip - palm).Normalized();
			var thumbAlong = Vec3.Dot(thumbDirection, forward);
			if (Vec3.Dot(thumb.Tip - wrist, forward) < .28 * reach || thumbAlong > .58 ||
				Vec3.Dot((ordered[1].Tip - palm).Normalized(), forward) - thumbAlong < .16)
				continue;
			var across = (thumbDirection - forward * thumbAlong).Normalized();
			var fingers = ordered.Skip(1).OrderByDescending(branch =>
				Vec3.Dot((branch.Tip - palm).Normalized(), across)).ToArray();
			if (fingers.Zip(fingers.Skip(1)).Any(pair =>
				Vec3.Distance(pair.First.Tip, pair.Second.Tip) < .10 * reach))
				continue;

			return [thumb, .. fingers];
		}
		return null;

		static IEnumerable<double> CutFractions()
		{
			for (var fraction = .33; fraction <= .59; fraction += .015) yield return fraction;
			// A short opposed thumb ends earlier. Move inward only if the outer cuts found no valid five-way split.
			for (var fraction = .315; fraction >= .22; fraction -= .015) yield return fraction;
		}
	}

	private static Vec3 Centre(int[] region, Vec3[] sites)
	{
		var total = Vec3.Zero;
		foreach (var site in region)
			total += sites[site];
		return region.Length == 0 ? total : total / region.Length;
	}

	private static (int Finger, double Margin)[] Propagate(
		Branch[] branches, int[] component, int hand, int[] offsets, SurfaceSkinWeights.Neighbor[] neighbors)
	{
		var distances = new double[branches.Length][];
		for (var finger = 0; finger < branches.Length; finger++)
		{
			var costs = new double[component.Length];
			Array.Fill(costs, double.PositiveInfinity);
			var queue = new PriorityQueue<int, double>();
			foreach (var site in branches[finger].Sites)
			{
				costs[site] = 0;
				queue.Enqueue(site, 0);
			}
			while (queue.TryDequeue(out var site, out var distance))
			{
				if (distance != costs[site]) continue;
				for (var edge = offsets[site]; edge < offsets[site + 1]; edge++)
				{
					var neighbor = neighbors[edge];
					var next = neighbor.Vertex;
					var total = distance + neighbor.Length;
					if (component[next] != hand || total >= costs[next]) continue;
					costs[next] = total;
					queue.Enqueue(next, total);
				}
			}
			distances[finger] = costs;
		}

		var assignments = new (int Finger, double Margin)[component.Length];
		for (var site = 0; site < assignments.Length; site++)
		{
			var closest = -1;
			var best = double.PositiveInfinity;
			var second = double.PositiveInfinity;
			for (var finger = 0; finger < branches.Length; finger++)
			{
				var distance = distances[finger][site];
				if (distance < best)
				{
					second = best;
					best = distance;
					closest = finger;
				}
				else if (distance < second)
				{
					second = distance;
				}
			}
			assignments[site] = (closest, second - best);
		}
		return assignments;
	}

	private static SourceVertex Blend(SourceVertex vertex, double progress, int hand, int firstFinger, double confidence)
	{
		const double halfWidth = .12;
		if (progress <= -halfWidth || confidence <= 0) return vertex;
		var next = firstFinger + 2;
		var previous = next;
		var amount = 1.0;
		for (var joint = 0; joint < JointsPerFinger; joint++)
		{
			var pivot = JointPositions[joint];
			if (progress > pivot + halfWidth) continue;
			amount = SmoothStep((progress - pivot + halfWidth) / (2 * halfWidth));
			next = firstFinger + joint;
			previous = joint == 0 ? hand : next - 1;
			break;
		}

		return MixWeights(vertex, next, previous, amount, confidence);
	}

	private static SourceVertex MixWeights(SourceVertex vertex, int next, int previous, double amount, double confidence)
	{
		if (confidence <= 0) return vertex;
		if (confidence >= 1)
			return vertex with { Weight0 = new(next, (float)amount), Weight1 = new(previous, (float)(1 - amount)), Weight2 = default };

		var weights = new Dictionary<int, double>(5);
		Add(vertex.Weight0.BoneIndex, vertex.Weight0.Weight * (1 - confidence));
		Add(vertex.Weight1.BoneIndex, vertex.Weight1.Weight * (1 - confidence));
		Add(vertex.Weight2.BoneIndex, vertex.Weight2.Weight * (1 - confidence));
		Add(next, amount * confidence);
		Add(previous, (1 - amount) * confidence);
		var kept = weights.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key).Take(3).ToArray();
		var sum = kept.Sum(entry => entry.Value);
		return vertex with { Weight0 = Weight(0), Weight1 = Weight(1), Weight2 = Weight(2) };

		void Add(int bone, double weight)
		{
			if (weight > 0) weights[bone] = weights.GetValueOrDefault(bone) + weight;
		}

		SourceVertexWeight Weight(int index) => index < kept.Length
			? new(kept[index].Key, (float)(kept[index].Value / sum)) : default;
	}

	private static double SmoothStep(double value)
	{
		var t = Math.Clamp(value, 0, 1);
		return t * t * (3 - 2 * t);
	}
}
