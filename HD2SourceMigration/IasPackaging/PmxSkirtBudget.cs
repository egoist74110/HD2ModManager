using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed class PmxSkirtBudget
{
	private readonly IReadOnlyDictionary<(int Row, int Column), SourceBone> grid;
	private readonly IReadOnlyDictionary<(int Row, int Column), int> bodyByCell;
	private readonly IReadOnlyDictionary<(int, int), PmxRigidJoint> jointByPair;
	private readonly PmxPhysicsData source;
	private readonly HashSet<int> skirtBones;
	private readonly int rows;
	public int SourceColumns { get; }

	private PmxSkirtBudget(int rows, int columns, IReadOnlyDictionary<(int Row, int Column), SourceBone> grid,
		IReadOnlyDictionary<(int Row, int Column), int> bodyByCell,
		IReadOnlyDictionary<(int, int), PmxRigidJoint> jointByPair, PmxPhysicsData source)
	{
		this.rows = rows;
		SourceColumns = columns;
		this.grid = grid;
		this.bodyByCell = bodyByCell;
		this.jointByPair = jointByPair;
		this.source = source;
		skirtBones = grid.Values.Select(bone => bone.Index).ToHashSet();
	}

	internal static IReadOnlyList<PmxSkirtBudget> Recognize(SourceModelDocument model, PmxSkirtAnalysis analysis)
	{
		if (model.PmxPhysics is not { } source)
			return [];
		return analysis.Layers.Select(layer => Create(model, source, layer)).OfType<PmxSkirtBudget>().ToArray();
	}

	private static PmxSkirtBudget? Create(SourceModelDocument model, PmxPhysicsData source, int[][] layer)
	{
		int columns = layer.Length;
		int rows = layer[0].Length;
		if (rows < 3 || layer.Any(column => column.Length != rows))
			return null;
		var grid = new Dictionary<(int Row, int Column), SourceBone>();
		for (int row = 0; row < rows; row++)
			for (int column = 0; column < columns; column++)
				grid.Add((row, column), model.Bones[layer[column][row]]);

		var cellByBone = grid.ToDictionary(entry => entry.Value.Index, entry => entry.Key);
		if (model.Bones.Any(bone => !cellByBone.ContainsKey(bone.Index) && cellByBone.ContainsKey(bone.ParentIndex)))
			return null;

		var bodyByCell = new Dictionary<(int Row, int Column), int>();
		for (int i = 0; i < source.Bodies.Count; i++)
		{
			var body = source.Bodies[i];
			if (!cellByBone.TryGetValue(body.Bone, out var cell))
				continue;
			if (body.Mode == 0 || cell.Row == rows - 1 || !bodyByCell.TryAdd(cell, i))
				return null;
		}
		if (bodyByCell.Count != (rows - 1) * columns)
			return null;

		var jointByPair = new Dictionary<(int, int), PmxRigidJoint>();
		foreach (var joint in source.Joints)
		{
			var a = source.Bodies[joint.A];
			var b = source.Bodies[joint.B];
			bool aOnSkirt = cellByBone.TryGetValue(a.Bone, out var cellA);
			bool bOnSkirt = cellByBone.TryGetValue(b.Bone, out var cellB);
			if (aOnSkirt != bOnSkirt && (aOnSkirt ? cellA.Row != 0 || b.Mode != 0 : cellB.Row != 0 || a.Mode != 0))
				return null;
			if (aOnSkirt && bOnSkirt)
			{
				int rowDistance = Math.Abs(cellA.Row - cellB.Row);
				int colDistance = Math.Abs(cellA.Column - cellB.Column);
				if (!(rowDistance == 1 && colDistance == 0 || rowDistance == 0 && (colDistance == 1 || colDistance == columns - 1)))
					return null;
				jointByPair.TryAdd(Pair(joint.A, joint.B), joint);
			}
		}
		foreach (var (cell, body) in bodyByCell)
		{
			if (cell.Row > 0 && !jointByPair.ContainsKey(Pair(body, bodyByCell[(cell.Row - 1, cell.Column)])))
				return null;
		}

		return new(rows, columns, grid, bodyByCell, jointByPair, source);
	}

	internal (int Skirt, int Other) CountWeightedMerges(SourceGeometry geometry, RetargetResult full,
		RetargetResult fitted, int nativeCount)
	{
		if (ReferenceEquals(full, fitted))
			return (0, 0);
		var remaining = fitted.ExtraBones.Select(bone => bone.NameHash).ToHashSet();
		var merged = full.JiggleWeightTargets.Where(pair => pair.Value >= nativeCount
			&& !remaining.Contains(full.ExtraBones[pair.Value - nativeCount].NameHash)).Select(pair => pair.Key).ToHashSet();
		if (merged.Count == 0)
			return (0, 0);
		var weighted = geometry.Vertices.SelectMany(vertex => vertex.Influences()).Select(weight => weight.BoneIndex)
			.Where(merged.Contains).ToHashSet();
		int skirtCount = weighted.Count(skirtBones.Contains);
		return (skirtCount, weighted.Count - skirtCount);
	}

	public RetargetInputs Apply(RetargetInputs inputs, int keptColumnCount, bool interpolate = false)
	{
		ArgumentOutOfRangeException.ThrowIfLessThan(keptColumnCount, 2);
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(keptColumnCount, SourceColumns);
		var keep = Enumerable.Range(0, keptColumnCount)
			.Select(i => (int)Math.Round(i * (double)SourceColumns / keptColumnCount)).ToArray();
		var keptColumns = keep.ToHashSet();
		var replacements = new Dictionary<int, int>();
		foreach (var (cell, bone) in grid)
		{
			if (keptColumns.Contains(cell.Column))
				continue;
			var nearest = keep.Select(column => grid[(cell.Row, column)])
				.MinBy(candidate => Vec3.Distance(candidate.WorldOrigin, bone.WorldOrigin))!;
			replacements.Add(bone.Index, nearest.Index);
		}

		var bodies = source.Bodies.ToArray();
		var detached = new HashSet<int>();
		foreach (var (cell, body) in bodyByCell)
		{
			if (keptColumns.Contains(cell.Column))
				continue;
			detached.Add(body);
			bodies[body] = bodies[body] with { Bone = -1, Mask = 0 };
		}
		var blends = new Dictionary<int, (int Left, int Right, float Fraction)>();
		// An ambiguous or unsupported link cannot be compressed into a
		// synthetic constraint between the two remaining columns.
		var excluded = source.UnsupportedJoints.SelectMany(j => new[] { j.A, j.B }).ToHashSet();
		var ambiguous = source.Joints.GroupBy(j => Pair(j.A, j.B))
			.Where(g => g.Count() != 1 || g.First().Type != 0).Select(g => g.Key).ToHashSet();
		var joints = source.Joints.Where(joint => !detached.Contains(joint.A) && !detached.Contains(joint.B)).ToList();
		for (int row = 0; row < rows - 1; row++)
		{
			for (int i = 0; i < keep.Length; i++)
			{
				int first = keep[i];
				int last = i + 1 < keep.Length ? keep[i + 1] : SourceColumns + keep[0];
				int a = bodyByCell[(row, first)];
				int b = bodyByCell[(row, last % SourceColumns)];
				if (last == first + 1 || jointByPair.ContainsKey(Pair(a, b)))
					continue;
				PmxRigidJoint? firstLink = null;
				for (int col = first; col < last; col++)
				{
					var edge = Pair(bodyByCell[(row, col % SourceColumns)], bodyByCell[(row, (col + 1) % SourceColumns)]);
					if (!jointByPair.TryGetValue(edge, out var link) || (interpolate &&
						(ambiguous.Contains(edge) || excluded.Contains(link.A) || excluded.Contains(link.B))))
					{
						firstLink = null;
						break;
					}
					firstLink ??= link;
				}
				if (firstLink is null) continue;
				joints.Add(firstLink.A == a ? firstLink with { B = b } : firstLink with { A = b });
				if (interpolate && keep.Length >= 3)
					InterpolateRow(row, first, last);
			}
		}
		var bones = inputs.Model.Bones.Select(bone => replacements.ContainsKey(bone.Index)
			? bone with { Jiggle = null, PmxMotion = null } : bone).ToArray();
		var vertices = inputs.Geometry.Vertices.Select(vertex =>
		{
			var w0 = Remap(vertex.Weight0);
			var w1 = Remap(vertex.Weight1);
			var w2 = Remap(vertex.Weight2);
			if (w0 == vertex.Weight0 && w1 == vertex.Weight1 && w2 == vertex.Weight2)
				return vertex;
			// A column removed for the palette budget still lies between
			// two animated strips. Split only the mass of removed influences.
			// Do not trim existing channels to make room for the second side.
			if (blends.Count > 0)
			{
				var mixed = new Dictionary<int, float>();
				bool used = false;
				foreach (var weight in vertex.Influences())
				{
					if (blends.TryGetValue(weight.BoneIndex, out var blend))
					{
						var right = weight.Weight * blend.Fraction;
						Add(blend.Left, weight.Weight-right);
						Add(blend.Right, right);
						used = true;
					}
					else Add(Remap(weight).BoneIndex, weight.Weight);
				}
				if (used && mixed.Count <= 3)
				{
					var result = mixed.Select(p => new SourceVertexWeight(p.Key,p.Value)).ToArray();
					return vertex with { Weight0 = result[0], Weight1 = result.ElementAtOrDefault(1), Weight2 = result.ElementAtOrDefault(2) };
				}
				void Add(int bone, float weight) => mixed[bone] = mixed.GetValueOrDefault(bone) + weight;
			}
			var weights = new[] { w0, w1, w2 }.Where(weight => weight.Weight > 0)
				.GroupBy(weight => weight.BoneIndex)
				.Select(group => new SourceVertexWeight(group.Key, group.Sum(weight => weight.Weight))).ToArray();
			return vertex with { Weight0 = weights[0], Weight1 = weights.ElementAtOrDefault(1), Weight2 = weights.ElementAtOrDefault(2) };
		}).ToArray();
		return inputs with { Model = inputs.Model with { Bones = bones, PmxPhysics = source with { Bodies = bodies, Joints = joints } },
			Geometry = inputs.Geometry with { Vertices = vertices } };

		SourceVertexWeight Remap(SourceVertexWeight weight) =>
			weight.Weight > 0 && replacements.TryGetValue(weight.BoneIndex, out int bone)
				? weight with { BoneIndex = bone } : weight;

		void InterpolateRow(int row, int first, int last)
		{
			SourceBone At(int column) => grid[(row, column % SourceColumns)];
			var arc = new double[last-first+1];
			var chord = At(last).WorldOrigin - At(first).WorldOrigin;
			for (int col = first; col < last; col++)
			{
				var step = At(col+1).WorldOrigin - At(col).WorldOrigin;
				// A folded or coincident row does not give an unambiguous bracket.
				if (!(Vec3.Dot(step, chord) > 0) || !double.IsFinite(step.Length)) return;
				arc[col-first+1] = arc[col-first] + step.Length;
			}
			for (int col = first+1; col < last; col++)
			{
				var fraction = (float)(arc[col-first] / arc[^1]);
				if (fraction is > 0 and < 1)
					blends.Add(At(col).Index, (At(first).Index, At(last).Index, fraction));
			}
		}
	}

	private static (int, int) Pair(int a, int b) => a < b ? (a, b) : (b, a);
}
