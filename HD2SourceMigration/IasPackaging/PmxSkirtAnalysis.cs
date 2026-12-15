using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>Skirt bones for damping and closed skirt layers eligible for column reduction.</summary>
internal sealed record PmxSkirtAnalysis(IReadOnlyList<int[][]> Layers, IReadOnlySet<int> BoneIndices)
{
	internal static readonly PmxSkirtAnalysis Empty = new([], new HashSet<int>());

	// A reduction may have removed whole columns and reconnected their
	// neighbours. Validate the joints that actually survived for each row.
	// Do not infer a lateral restraint from proximity or from the waist alone.
	internal Dictionary<int, string[]> Neighbours(PmxPhysicsData? physics, IReadOnlyDictionary<int, string> exported)
	{
		var result = new Dictionary<int, string[]>();
		if (physics == null || Layers.Count == 0) return result;
		var links = new HashSet<(int,int)>();
		var ambiguous = new HashSet<(int,int)>();
		var excluded = physics.UnsupportedJoints.SelectMany(j => new[] { j.A, j.B })
			.Where(i => (uint)i < physics.Bodies.Count).Select(i => physics.Bodies[i].Bone).ToHashSet();
		foreach (var joint in physics.Joints)
		{
			if ((uint)joint.A >= physics.Bodies.Count || (uint)joint.B >= physics.Bodies.Count) continue;
			var a = physics.Bodies[joint.A];
			var b = physics.Bodies[joint.B];
			if (a.Mode == 0 || b.Mode == 0 || a.Bone < 0 || b.Bone < 0) continue;
			var pair = Pair(a.Bone, b.Bone);
			if (joint.Type != 0 || !links.Add(pair)) ambiguous.Add(pair);
		}
		foreach (var layer in Layers)
		{
			var columns = layer.Where(c => exported.ContainsKey(c[0])).ToArray();
			if (columns.Length < 3) continue;
			int depthCount = columns.Min(c => c.Length);
			for (int depth = 0; depth < depthCount; depth++)
			{
				var row = columns.Select(c => c[depth]).ToArray();
				var edges = row.Select((a,i) => Pair(a,row[(i+1) % row.Length]));
				if (row.Any(n => excluded.Contains(n) || !exported.ContainsKey(n)) ||
					edges.Any(e => !links.Contains(e) || ambiguous.Contains(e)))
					break;
				for (int i = 0; i < row.Length; i++)
					result.Add(row[i], [exported[row[(i+row.Length-1) % row.Length]], exported[row[(i+1) % row.Length]]]);
			}
		}
		return result;

		static (int,int) Pair(int a, int b) => a < b ? (a,b) : (b,a);
	}

	internal static PmxSkirtAnalysis Analyze(SourceModelDocument model, SourceGeometry geometry)
	{
		if (model.PmxPhysics is not { } physics)
			return Empty;
		var bones = model.Bones;
		// These are body roles assigned by the source rig recognizer.
		var left = bones.FirstOrDefault(bone => bone.Name == "ValveBiped.Bip01_L_Thigh");
		var right = bones.FirstOrDefault(bone => bone.Name == "ValveBiped.Bip01_R_Thigh");
		var leftKnee = bones.FirstOrDefault(bone => bone.Name == "ValveBiped.Bip01_L_Calf");
		var rightKnee = bones.FirstOrDefault(bone => bone.Name == "ValveBiped.Bip01_R_Calf");
		if (left is null || right is null || leftKnee is null || rightKnee is null)
			return Empty;
		var hip = (left.WorldOrigin + right.WorldOrigin) * .5;
		var rise = hip - (leftKnee.WorldOrigin + rightKnee.WorldOrigin) * .5;
		var lateral = left.WorldOrigin - right.WorldOrigin;
		var up = rise.Normalized();
		var across = lateral - up * Vec3.Dot(lateral, up);
		if (rise.Length < 1e-5 || across.Length < 1e-5)
			return Empty;
		var side = across.Normalized();
		var forward = Vec3.Cross(side, up);

		var bound = physics.Bodies.Where(body => body.Bone >= 0).ToArray();
		var rigidBones = bound.Select(body => body.Bone).ToHashSet();
		var dynamicBones = bound.Where(body => body.Mode != 0).Select(body => body.Bone).ToHashSet();
		var neighbors = new Dictionary<int, HashSet<int>>();
		foreach (var joint in physics.Joints)
		{
			int a = physics.Bodies[joint.A].Bone;
			int b = physics.Bodies[joint.B].Bone;
			if (a < 0 || b < 0 || a == b)
				continue;
			if (!neighbors.TryGetValue(a, out var from)) neighbors.Add(a, from = []);
			if (!neighbors.TryGetValue(b, out var to)) neighbors.Add(b, to = []);
			from.Add(b);
			to.Add(a);
		}

		var roots = dynamicBones.Where(index => bones[index].ParentIndex >= 0 &&
			!dynamicBones.Contains(bones[index].ParentIndex)).ToHashSet();
		var lateralJoints = roots.ToDictionary(index => index, index =>
			neighbors.TryGetValue(index, out var linked)
				? linked.Where(other => roots.Contains(other) && bones[index].ParentIndex == bones[other].ParentIndex)
					.Order().ToArray()
				: []);
		var children = bones.ToLookup(bone => bone.ParentIndex, bone => bone.Index);
		var layers = new List<int[][]>();
		var skirtBones = new HashSet<int>();
		double[]? garmentTop = null;
		foreach (var (rootsInLayer, closed) in LateralRows(lateralJoints))
		{
			var offsets = rootsInLayer.Select(index => bones[index].WorldOrigin - hip).ToArray();
			if (offsets.Any(offset => Vec3.Dot(offset, up) < -.25 * rise.Length ||
				Vec3.Dot(offset, up) > .8 * rise.Length) || closed && !SurroundsHips(offsets, side, forward))
				continue;
			var columns = rootsInLayer.Select(ReadColumn).ToArray();
			if (columns.Any(column => column.Length < 2 ||
				Vec3.Dot(bones[column[0]].WorldOrigin - bones[column[^1]].WorldOrigin, up) < .1 * rise.Length))
				continue;
			if (!closed && !HasOpenRows(columns))
				continue;
			var layerBones = columns.SelectMany(column => column).ToHashSet();
			// Open panels need real cloth over both thighs. The existing closed case can also be high-waisted.
			double clothTop = closed ? .35 * rise.Length : 0;
			var cloth = Enumerable.Range(0, geometry.Vertices.Count).Where(index =>
				Vec3.Dot(geometry.Vertices[index].Position - hip, up) <= clothTop &&
				geometry.Vertices[index].Influences()
					.Where(weight => layerBones.Contains(weight.BoneIndex)).Sum(weight => weight.Weight) >= .25f).ToArray();
			double halfWidth = across.Length * .2;
			if (!cloth.Any(index => Vec3.Dot(geometry.Vertices[index].Position - hip, side) > halfWidth) ||
				!cloth.Any(index => Vec3.Dot(geometry.Vertices[index].Position - hip, side) < -halfWidth))
				continue;
			if (closed)
				layers.Add(columns);
			else
			{
				// A coat can have the same open joint grid below the waist and continue up the torso.
				garmentTop ??= ConnectedMeshTop(geometry, up);
				double torso = Vec3.Dot(hip, up) + offsets.Max(offset => Vec3.Dot(offset, up)) + .5 * rise.Length;
				if (cloth.Any(index => garmentTop[index] > torso))
					continue;
			}
			skirtBones.UnionWith(layerBones);
		}
		return new(layers, skirtBones);

		int[] ReadColumn(int root)
		{
			var indices = new List<int> { root };
			int current = root;
			while (neighbors.TryGetValue(current, out var linked))
			{
				var next = children[current].Where(child => dynamicBones.Contains(child) && linked.Contains(child)).ToArray();
				if (next.Length != 1)
					break;
				current = next[0];
				indices.Add(current);
			}
			var tips = children[current].Where(child => !rigidBones.Contains(child) && !children.Contains(child)).ToArray();
			if (tips.Length == 1)
				indices.Add(tips[0]);
			return indices.ToArray();
		}

		bool HasOpenRows(int[][] columns)
		{
			bool repeated = false;
			int sharedDepth = columns.Min(column => column.Length);
			for (int depth = 1; depth < sharedDepth; depth++)
			{
				var row = columns.Select(column => column[depth]).ToArray();
				if (row.Any(index => !dynamicBones.Contains(index)))
					break;
				// A closed lower row indicates a missing joint higher up on a closed garment.
				if (neighbors[row[0]].Contains(row[^1]))
					return false;
				repeated |= row.Zip(row.Skip(1), (a, b) => neighbors[a].Contains(b)).All(linked => linked);
			}
			return repeated;
		}
	}

	private static IEnumerable<(int[] Nodes, bool Closed)> LateralRows(IReadOnlyDictionary<int, int[]> links)
	{
		var visited = new HashSet<int>();
		foreach (int start in links.Keys.Order())
		{
			if (!visited.Add(start))
				continue;
			var connected = new List<int> { start };
			for (int i = 0; i < connected.Count; i++)
				foreach (int neighbor in links[connected[i]])
					if (visited.Add(neighbor))
						connected.Add(neighbor);
			var ends = connected.Where(index => links[index].Length == 1).Order().ToArray();
			bool closed = ends.Length == 0;
			if (connected.Count < 3 || connected.Any(index => links[index].Length is < 1 or > 2) ||
				!closed && ends.Length != 2)
				continue;

			// Keep the authored adjacency and start closed rows at the same index as before.
			var ordered = new int[connected.Count];
			int previous = -1;
			int current = closed ? start : ends[0];
			for (int i = 0; i < ordered.Length; i++)
			{
				ordered[i] = current;
				if (i == ordered.Length - 1)
					break;
				int next = links[current][0] == previous ? links[current][1] : links[current][0];
				previous = current;
				current = next;
			}
			yield return (ordered, closed);
		}
	}

	private static double[] ConnectedMeshTop(SourceGeometry geometry, Vec3 up)
	{
		var component = PmxMeshComponents.FindByVertex(geometry);
		var top = Enumerable.Repeat(double.NegativeInfinity, component.Length).ToArray();
		for (int i = 0; i < component.Length; i++)
			top[component[i]] = Math.Max(top[component[i]], Vec3.Dot(geometry.Vertices[i].Position, up));
		return component.Select(id => top[id]).ToArray();
	}

	private static bool SurroundsHips(Vec3[] offsets, Vec3 side, Vec3 forward)
	{
		var points = offsets.Select(offset => (X: Vec3.Dot(offset, side), Y: Vec3.Dot(offset, forward))).ToArray();
		bool inside = false;
		for (int i = 0; i < points.Length; i++)
		{
			var a = points[i];
			var b = points[(i + 1) % points.Length];
			if ((a.Y > 0) != (b.Y > 0) && a.X - a.Y * (b.X - a.X) / (b.Y - a.Y) > 0)
				inside = !inside;
		}
		return inside;
	}
}
