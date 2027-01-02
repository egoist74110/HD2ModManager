using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

public enum IasPhysicsKind { Skirt, Hair, Ribbon, Sleeve, Cape, Ornament, Remove }
public enum IasPhysicsFirmness { Standard, Softer, Stiffer }

/// <summary>
/// 用户在成品上圈出的一块布料。成品和原始模型的顶点顺序不同，所以每个三角形用贴图坐标和身体坐标描述：
/// 三组 UV，再加中心点。每一项是一整块连通的面，九个数一个三角形。
/// </summary>
public sealed record IasPhysicsRegion(IasPhysicsKind Kind, IasPhysicsFirmness Firmness, float[][] Pieces)
{
	internal const int Stride = 9;
	/// <summary>转换警告里说明选区失败的那一句。窗口靠它从其他转换提示中挑出来。</summary>
	public const string MissedNote = " 处选区没能在原始模型上生成物理，请换一种类型或缩小选区。";

	/// <summary>Picking the same cloth again replaces what was made there before.</summary>
	public bool Covers(IasPhysicsRegion other)
	{
		// Both come from converted products of one model, so only rounding differs.
		static IEnumerable<(int, int, int, int, int)> Faces(IasPhysicsRegion region) => region.Pieces.SelectMany(p => p.Chunk(Stride)).Where(f => f.Length == Stride)
			.Select(f => ((int)MathF.Round(f[0] * 500), (int)MathF.Round(f[1] * 500), (int)MathF.Round(f[6] * 50), (int)MathF.Round(f[7] * 50), (int)MathF.Round(f[8] * 50)));
		var mine = Faces(this).ToHashSet();
		var theirs = Faces(other).ToArray();
		return theirs.Length > 0 && theirs.Count(mine.Contains) > .5 * theirs.Length;
	}
	internal double Scale => Firmness switch { IasPhysicsFirmness.Softer => .5, IasPhysicsFirmness.Stiffer => 2, _ => 1 };
}

/// <summary>Coordinates that mean the same on the source and on the converted body: from the hips, in thigh to head heights.</summary>
internal readonly record struct IasBodyFrame(Vec3 Origin, Vec3 Left, Vec3 Forward, double Height)
{
	internal static IasBodyFrame? Create(Vec3 leftThigh, Vec3 rightThigh, Vec3 head)
	{
		var origin = (leftThigh + rightThigh) * .5;
		var across = leftThigh - rightThigh;
		across = new(across.X, across.Y, 0);
		double height = head.Z - origin.Z;
		if (across.Length < 1e-6 || height < 1e-6) return null;
		var left = across.Normalized();
		return new(origin, left, Vec3.Cross(left, new(0, 0, 1)), height);
	}

	internal Vec3 Map(Vec3 p)
	{
		p -= Origin;
		return new Vec3(Vec3.Dot(p, Left), Vec3.Dot(p, Forward), p.Z) * (1 / Height);
	}
}

/// <summary>Finds the source faces of a region that was picked on the converted model.</summary>
internal static class PmxRegionMatcher
{
	private const int Cells = 200;
	private const float Tolerance = 1f / 700;

	/// <returns>For each source face the index of the region that claims it, or -1. A later region wins.</returns>
	internal static (int[] Owners, int[] Matched) Match(SourceGeometry geometry, IReadOnlyList<int[]> sourcePieces, IasBodyFrame frame,
		IReadOnlyList<IasPhysicsRegion> regions, CancellationToken ct)
	{
		var pieceOf = new int[geometry.Vertices.Count];
		for (int i = 0; i < sourcePieces.Count; i++)
			foreach (int v in sourcePieces[i]) pieceOf[v] = i;
		var triangles = geometry.Triangles;
		var centres = new Vec3[triangles.Count];
		var index = new Dictionary<(int, int), List<int>>();
		for (int t = 0; t < triangles.Count; t++)
		{
			var (a, b, c) = Corners(t);
			centres[t] = frame.Map((a.Position + b.Position + c.Position) * (1 / 3d));
			var key = Cell((a.U + b.U + c.U) / 3, (a.V + b.V + c.V) / 3);
			if (!index.TryGetValue(key, out var list)) index.Add(key, list = []);
			list.Add(t);
		}

		// The converted model may store the V axis either way up. The right one matches far more faces.
		var sample = regions.SelectMany(r => r.Pieces).SelectMany(Faces).ToArray();
		int step = Math.Max(1, sample.Length / 400);
		int Hits(bool flip) => sample.Where((_, i) => i % step == 0).Count(f => Candidates(f, flip).Any());
		bool flipped = Hits(true) > Hits(false);

		var result = Enumerable.Repeat(-1, triangles.Count).ToArray();
		// 一个源面可对应成品的正反面和多个分件。按成品面统计命中，源面归属仍只写一次。
		var matched = new int[regions.Count];
		for (int r = 0; r < regions.Count; r++)
			foreach (var piece in regions[r].Pieces)
			{
				ct.ThrowIfCancellationRequested();
				var open = Faces(piece).Select(f => (Centre: new Vec3(f[6], f[7], f[8]), Found: Candidates(f, flipped).ToArray()))
					.Where(f => f.Found.Length > 0).ToList();
				var taken = new HashSet<int>();
				// Strands often share one texture. Settle a whole surface at once, or neighbours would swap faces.
				while (open.Count > 0)
				{
					var votes = new Dictionary<int, (int Count, double Distance)>();
					foreach (var face in open)
						foreach (var near in face.Found.GroupBy(t => pieceOf[triangles[t].A]))
						{
							var old = votes.GetValueOrDefault(near.Key);
							votes[near.Key] = (old.Count + 1, old.Distance + near.Min(t => (centres[t] - face.Centre).Length));
						}
					int most = votes.Values.Max(v => v.Count);
					int best = votes.Where(v => v.Value.Count >= .9 * most).MinBy(v => v.Value.Distance / v.Value.Count).Key;
					open.RemoveAll(face =>
					{
						var own = face.Found.Where(t => pieceOf[triangles[t].A] == best).ToArray();
						if (own.Length == 0) return false;
						int nearest = own.Where(t => !taken.Contains(t)).DefaultIfEmpty(own[0]).MinBy(t => (centres[t] - face.Centre).Length);
						// The same texture on the other side of the body is not the same part.
						if ((centres[nearest] - face.Centre).Length < .6)
						{
							taken.Add(nearest);
							matched[r]++;
							result[nearest] = r;
						}
						return true;
					});
				}
			}
		return (result, matched);

		(SourceVertex, SourceVertex, SourceVertex) Corners(int t) =>
			(geometry.Vertices[triangles[t].A], geometry.Vertices[triangles[t].B], geometry.Vertices[triangles[t].C]);
		static (int, int) Cell(float u, float v) => ((int)MathF.Floor(u * Cells), (int)MathF.Floor(v * Cells));
		static IEnumerable<float[]> Faces(float[] piece) => piece.Chunk(IasPhysicsRegion.Stride).Where(f => f.Length == IasPhysicsRegion.Stride);

		IEnumerable<int> Candidates(float[] face, bool flip)
		{
			float V(int i) => flip ? 1 - face[i] : face[i];
			var (cu, cv) = Cell((face[0] + face[2] + face[4]) / 3, (V(1) + V(3) + V(5)) / 3);
			for (int x = -1; x <= 1; x++)
				for (int y = -1; y <= 1; y++)
					if (index.TryGetValue((cu + x, cv + y), out var list))
						foreach (int t in list)
						{
							var (a, b, c) = Corners(t);
							if (Same(a, b, c) || Same(b, c, a) || Same(c, a, b) || Same(a, c, b) || Same(c, b, a) || Same(b, a, c)) yield return t;
						}

			bool Same(SourceVertex a, SourceVertex b, SourceVertex c) => Near(a, 0) && Near(b, 2) && Near(c, 4);
			bool Near(SourceVertex v, int at) => Math.Abs(v.U - face[at]) < Tolerance && Math.Abs(v.V - V(at + 1)) < Tolerance;
		}
	}
}

internal static partial class PmxGarmentRig
{
	/// <summary>Columns of links around a vertical axis, for skirts, capes and wide hair.</summary>
	private sealed class Sheet(State state, Vec3 centre, Func<Vec3, SourceBone> parent, double thigh, double half, double limit,
		IReadOnlySet<int> above, double firmness)
	{
		private readonly int[]?[] column = new int[Columns][];
		private readonly double[] ends = new double[Columns];
		private int links;

		internal double Root { get; private set; }
		internal int Count => column.Count(c => c is not null);

		private double Radius(Vec3 p) => Math.Sqrt((p.X - centre.X) * (p.X - centre.X) + (p.Y - centre.Y) * (p.Y - centre.Y));
		private double Angle(Vec3 p) => (Math.Atan2(p.X - centre.X, p.Y - centre.Y) / (2 * Math.PI) + 1) % 1;
		internal static double Wrap(double turn) => turn - Math.Round(turn);

		internal bool Lay(IReadOnlyList<Vec3> cloth, int least, bool hanging, double shortest = .15)
		{
			if (cloth.Count == 0) return false;
			Root = Math.Min(cloth.Max(p => p.Z) - .08 * thigh, limit);
			var bySector = cloth.Where(p => p.Z < Root + .05 * thigh).ToLookup(p => (int)(Angle(p) * Sectors));
			for (int c = 0; c < Columns; c++)
			{
				int middle = c * Sectors / Columns;
				var near = new[] { middle + Sectors - 1, middle }.SelectMany(s => bySector[s % Sectors]).ToArray();
				ends[c] = near.Length == 0 ? double.NaN : near.Min(p => p.Z);
				if (Root - ends[c] < shortest * thigh) ends[c] = double.NaN;
			}
			if (ends.Count(e => !double.IsNaN(e)) < least) return false;
			double longest = Root - ends.Where(e => !double.IsNaN(e)).Min();
			links = Math.Clamp((int)Math.Round(longest / (.17 * thigh)), 2, PmxClothStrips.Segments);

			for (int c = 0; c < Columns; c++)
			{
				if (double.IsNaN(ends[c])) continue;
				double turn = (double)c / Columns, step = (Root - ends[c]) / links;
				var own = cloth.Where(p => Math.Abs(Wrap(Angle(p) - turn)) < 1.2 / Sectors).ToArray();
				var points = new List<Vec3>();
				double last = own.Select(Radius).DefaultIfEmpty(1.5 * half).Average();
				for (int i = 0; i <= links; i++)
				{
					double z = Root - i * step;
					var level = own.Where(p => Math.Abs(p.Z - z) < .6 * step).ToArray();
					if (level.Length > 0) last = level.Average(Radius);
					points.Add(new(centre.X + last * Math.Sin(turn * 2 * Math.PI), centre.Y + last * Math.Cos(turn * 2 * Math.PI), z));
				}
				column[c] = state.Chain(points, parent(points[0]), $"hem_{c}", hanging, hanging || links > 2 ? 0 : Bend / links, firmness);
			}
			if (hanging)
				for (int c = 0; c < Columns; c++)
					if (column[c] is { } a && column[(c + 1) % Columns] is { } b)
						state.seams.AddRange(a.Zip(b, (x, y) => (Math.Min(x, y), Math.Max(x, y))));
			return true;
		}

		internal SourceVertex Hang(SourceVertex vertex, Vec3 at)
		{
			double arm = vertex.Influences().Where(w => above.Contains(w.BoneIndex)).Sum(w => (double)w.Weight);
			if (at.Z >= Root) return vertex;
			double turn = Angle(at) * Columns;
			int a = (int)turn % Columns, b = (a + 1) % Columns;
			double side = turn - Math.Floor(turn);
			if (column[a] is null && column[b] is null) return vertex;
			if (column[a] is null) side = 1;
			if (column[b] is null) side = 0;
			double end = (column[a] is null ? 0 : ends[a] * (1 - side)) + (column[b] is null ? 0 : ends[b] * side);
			double depth = Math.Clamp((Root - at.Z) / Math.Max(1e-6, Root - end), 0, 1) * links;
			double hold = Math.Min(1, depth / .35) * Math.Clamp(1 - 4 * arm, 0, 1);
			return Mix(vertex, hold, depth, [(column[a], 1 - side), (column[b], side)]);
		}
	}

	/// <summary>Hands a vertex over to chains, blended between the centres of the two nearest links.</summary>
	private static SourceVertex Mix(SourceVertex vertex, double hold, double depth, ReadOnlySpan<(int[]? Path, double Share)> chains)
	{
		if (hold <= 0) return vertex;
		var mixed = new Dictionary<int, double>();
		void Add(int bone, double weight) { if (weight > 1e-6) mixed[bone] = mixed.GetValueOrDefault(bone) + weight; }
		foreach (var old in vertex.Influences()) Add(old.BoneIndex, old.Weight * (1 - hold));
		foreach (var (path, part) in chains)
		{
			if (path is null || part <= 0) continue;
			double along = Math.Clamp(depth - .5, 0, path.Length - 1);
			int upper = Math.Min((int)along, path.Length - 1), lower = Math.Min(upper + 1, path.Length - 1);
			Add(path[upper], hold * part * (1 - along + upper));
			Add(path[lower], hold * part * (along - upper));
		}
		return PmxClothStrips.Reduce(vertex, mixed);
	}

	private sealed partial class State
	{
		// More chains than this cost frames without looking any better.
		private const int MaximumStrands = 12;

		internal int[] Chain(IReadOnlyList<Vec3> points, SourceBone parent, string name, bool cloth, double stop, double firmness)
		{
			var path = new List<int>();
			for (int i = 0; i + 1 < points.Count; i++)
			{
				path.Add(bones.Count);
				var bind = new Mat4(1, 0, 0, points[i].X, 0, 1, 0, points[i].Y, 0, 0, 1, points[i].Z, 0, 0, 0, 1);
				bones.Add(new(bones.Count, null, i == 0 ? parent.Index : path[i - 1], bind.Inverse(), bind, null, parent.Namespace)
					{ OriginalName = $"{name}_{i}" });
			}
			Bind(path, points, cloth, stop, firmness);
			return [.. path];
		}

		/// <summary>Builds what the user asked for before any rule looks at the model.</summary>
		internal int Author(IReadOnlyList<IasPhysicsRegion> regions, List<IasPhysicsRegion> missed, CancellationToken ct)
		{
			if (Role("L_Thigh") is not { } left || Role("R_Thigh") is not { } right || Role("Head1") is not { } head || Role("Pelvis") is not { } pelvis
				|| IasBodyFrame.Create(left.WorldOrigin, right.WorldOrigin, head.WorldOrigin) is not { } frame)
				throw new InvalidDataException("原始模型缺少躯干或头部骨骼，无法按选区生成物理。");
			var hip = (left.WorldOrigin + right.WorldOrigin) * .5;
			double thigh = Role("L_Calf") is { } knee ? Math.Max(1e-3, hip.Z - knee.WorldOrigin.Z) : .65 * frame.Height;
			double half = .5 * Math.Abs(left.WorldOrigin.X - right.WorldOrigin.X);
			var (faces, matched) = PmxRegionMatcher.Match(inputs.Geometry, Pieces(), frame, regions, ct);
			int made = 0;
			for (int r = 0; r < regions.Count; r++)
			{
				ct.ThrowIfCancellationRequested();
				var region = regions[r];
				var own = inputs.Geometry.Triangles.Where((_, t) => faces[t] == r).ToArray();
				int wanted = region.Pieces.Sum(p => p.Length / IasPhysicsRegion.Stride);
				if (matched[r] < .5 * wanted && r == regions.Count - 1) missed.Add(region);
				var members = own.SelectMany(f => new[] { f.A, f.B, f.C }).Distinct().ToArray();
				if (members.Length == 0) continue;
				foreach (int v in members)
				{
					owned[v] = true;
					vertices[v] = Settle(vertices[v]);
				}
				var host = HostOf(region.Kind, members, hip, thigh);
				if (host is not null)
				{
					// What hangs from moving cloth goes along with it first and swings on its own second.
					foreach (int v in members)
						if (host.Nearest(vertices[v].Position) is { } near)
							vertices[v] = vertices[v] with { Weight0 = near.Weight0, Weight1 = near.Weight1, Weight2 = near.Weight2 };
					if (members.Max(v => vertices[v].Position.Z) - members.Min(v => vertices[v].Position.Z) < .2 * thigh) { made++; continue; }
				}
				bool cap = region.Kind == IasPhysicsKind.Hair && Around();
				bool done = region.Kind switch
				{
					IasPhysicsKind.Remove => true,
					IasPhysicsKind.Skirt => Sheet(pelvis, hip, hip.Z + .22 * thigh, true),
					IasPhysicsKind.Cape => (Role("Spine4") ?? Role("Spine2") ?? Role("Spine1")) is { } chest && Sheet(chest, chest.WorldOrigin, double.MaxValue, true),
					IasPhysicsKind.Sleeve => Sleeves(members, region.Scale),
					// What lies on the skull stays there. Only the part below the ears swings.
					IasPhysicsKind.Hair when cap => Sheet(head, head.WorldOrigin, head.WorldOrigin.Z + .05 * frame.Height, false),
					_ => false,
				};
				// A blouse picked for its sleeves is one piece. As a strand, all of it would swing.
				if (!done && !cap && region.Kind != IasPhysicsKind.Sleeve) done = Strands(own, region, head, pelvis, thigh, host);
				if (done) made++; else missed.Add(region);

				bool Sheet(SourceBone parent, Vec3 centre, double limit, bool cloth)
				{
					var sheet = new Sheet(this, centre, at => host?.Bone(at, bones) ?? parent, thigh, half, limit, new HashSet<int>(), region.Scale);
					if (!sheet.Lay(members.Select(v => vertices[v].Position).ToArray(), 1, cloth, .06)) return false;
					foreach (int v in members) vertices[v] = sheet.Hang(vertices[v], vertices[v].Position);
					return true;
				}

				// A single wide surface at the back of the head needs several columns to bend across its width.
				bool Around()
				{
					foreach (var piece in Connected(own))
					{
						if (piece.Length < .5 * members.Length) continue;
						double top = piece.Max(v => vertices[v].Position.Z), low = piece.Min(v => vertices[v].Position.Z);
						if (top - low < .5 * thigh) return false;
						return piece.Where(v => vertices[v].Position.Z < .5 * (top + low))
							.Select(v => vertices[v].Position - head.WorldOrigin)
							.Select(p => (int)((Math.Atan2(p.X, p.Y) / (2 * Math.PI) + 1) % 1 * Sectors)).Distinct().Count() >= Sectors / 3;
					}
					return false;
				}
			}
			Weigh();
			return made;
		}

		/// <summary>Moving cloth outside the selection, for lookups by place.</summary>
		private sealed class Host(double cell)
		{
			private readonly Dictionary<(int, int, int), List<SourceVertex>> cells = [];
			private (int, int, int) Key(Vec3 p) => ((int)Math.Floor(p.X / cell), (int)Math.Floor(p.Y / cell), (int)Math.Floor(p.Z / cell));

			internal void Add(SourceVertex vertex)
			{
				if (!cells.TryGetValue(Key(vertex.Position), out var list)) cells.Add(Key(vertex.Position), list = []);
				list.Add(vertex);
			}

			internal SourceVertex? Nearest(Vec3 p, int reach = 12)
			{
				var (x, y, z) = Key(p);
				SourceVertex? best = null;
				double distance = double.MaxValue;
				for (int ring = 0; ring <= reach && distance > (ring - 1) * cell; ring++)
					for (int i = -ring; i <= ring; i++)
						for (int j = -ring; j <= ring; j++)
							for (int k = -ring; k <= ring; k++)
								if (Math.Max(Math.Abs(i), Math.Max(Math.Abs(j), Math.Abs(k))) == ring && cells.TryGetValue((x + i, y + j, z + k), out var list))
									foreach (var vertex in list)
										if (Vec3.Distance(vertex.Position, p) is var d && d < distance) (distance, best) = (d, vertex);
				return best;
			}

			internal SourceBone? Bone(Vec3 p, IReadOnlyList<SourceBone> bones) =>
				Nearest(p) is { } near ? bones[near.Influences().MaxBy(w => w.Weight).BoneIndex] : null;
		}

		private Host? HostOf(IasPhysicsKind kind, int[] members, Vec3 hip, double thigh)
		{
			if (kind is IasPhysicsKind.Remove or IasPhysicsKind.Hair or IasPhysicsKind.Cape or IasPhysicsKind.Sleeve) return null;
			double top = members.Max(v => vertices[v].Position.Z), low = members.Min(v => vertices[v].Position.Z);
			// A skirt that reaches the waist hangs from the body, whatever else moves next to it.
			if (kind == IasPhysicsKind.Skirt && top > hip.Z - .1 * thigh) return null;
			var inside = members.ToHashSet();
			// A single swinging bone is soft tissue. Cloth hangs in rows of them.
			var hanging = bones.Where(b => b.PmxMotion is { } motion && (motion.ClothTip is not null || b.ParentIndex >= 0 && bones[b.ParentIndex].PmxMotion is not null))
				.SelectMany(b => new[] { b.Index, b.ParentIndex }).Where(b => b >= 0 && bones[b].PmxMotion is not null).ToHashSet();
			var host = new Host(.05 * thigh);
			var around = new Host(.05 * thigh);
			bool Hangs(SourceVertex vertex) => vertex.Influences().Where(w => hanging.Contains(w.BoneIndex)).Sum(w => w.Weight) > .5f;
			for (int v = 0; v < vertices.Length; v++)
			{
				if (inside.Contains(v)) continue;
				around.Add(vertices[v]);
				if (Hangs(vertices[v])) host.Add(vertices[v]);
			}
			// Hair may fall next to a tie. Only the surface the top edge lies on carries it.
			var ring = members.Where(v => vertices[v].Position.Z > top - .15 * (top - low)).ToArray();
			return ring.Count(v => around.Nearest(vertices[v].Position, 1) is { } near && Hangs(near)) > .6 * ring.Length ? host : null;
		}

		/// <summary>Takes a vertex off everything that moves by itself and gives it to the body.</summary>
		private SourceVertex Settle(SourceVertex vertex)
		{
			if (vertex.Influences().All(w => Stable(w.BoneIndex) == w.BoneIndex)) return vertex;
			var mixed = new Dictionary<int, double>();
			foreach (var weight in vertex.Influences())
			{
				int bone = Stable(weight.BoneIndex);
				mixed[bone] = mixed.GetValueOrDefault(bone) + weight.Weight;
			}
			return PmxClothStrips.Reduce(vertex, mixed);
		}

		private int Stable(int bone)
		{
			for (int at = bone; at >= 0; at = bones[at].ParentIndex)
				if (bones[at].IsPmxHumanoid) return at;
			return bone;
		}

		private List<int[]> Connected(IReadOnlyList<SourceTriangle> faces)
		{
			var parent = new Dictionary<int, int>();
			int Find(int i)
			{
				while (parent[i] != i) i = parent[i] = parent[parent[i]];
				return i;
			}
			var welded = new Dictionary<(long, long, long), int>();
			foreach (var face in faces)
			{
				int a = Add(face.A);
				parent[Find(Add(face.B))] = Find(a);
				parent[Find(Add(face.C))] = Find(a);
			}
			return parent.Keys.GroupBy(Find).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Select(g => g.ToArray()).ToList();

			int Add(int v)
			{
				if (!parent.TryAdd(v, v)) return v;
				var p = vertices[v].Position;
				var key = ((long)Math.Round(p.X * 500), (long)Math.Round(p.Y * 500), (long)Math.Round(p.Z * 500));
				if (welded.TryGetValue(key, out int other)) parent[Find(v)] = Find(other);
				else welded.Add(key, v);
				return v;
			}
		}

		private bool Strands(IReadOnlyList<SourceTriangle> faces, IasPhysicsRegion region, SourceBone head, SourceBone pelvis, double thigh, Host? host)
		{
			var pieces = Connected(faces);
			var inside = pieces.SelectMany(p => p).ToHashSet();
			// The nearest skin tells the fixed end from the free one.
			int stride = Math.Max(1, vertices.Length / 6000);
			var rest = Enumerable.Range(0, vertices.Length).Where(v => v % stride == 0 && !inside.Contains(v)).Select(v => vertices[v].Position).ToArray();
			double Gap(Vec3 p) => rest.Length == 0 ? 0 : Math.Sqrt(rest.Min(q => Vec3.Dot(q - p, q - p)));

			var strands = new List<(Vec3[] Line, List<int> Members)>();
			var loose = new List<int[]>();
			foreach (var piece in pieces)
			{
				var line = piece.Length < 8 || strands.Count > 0 && piece.Length < .03 * inside.Count ? null : Centre(piece, faces, Gap, thigh);
				if (line is null) { loose.Add(piece); continue; }
				int twin = strands.FindIndex(s => Vec3.Distance(s.Line[0], line[0]) < .1 * thigh && Vec3.Distance(s.Line[^1], line[^1]) < .15 * thigh);
				if (twin >= 0) strands[twin].Members.AddRange(piece);
				else if (strands.Count < MaximumStrands) strands.Add((line, [.. piece]));
				else loose.Add(piece);
			}
			if (strands.Count == 0) return false;
			foreach (var piece in loose)
			{
				var middle = piece.Aggregate(Vec3.Zero, (sum, v) => sum + vertices[v].Position) * (1.0 / piece.Length);
				strands.MinBy(s => Along(s.Line, middle).Distance).Members.AddRange(piece);
			}

			for (int s = 0; s < strands.Count; s++)
			{
				var (line, members) = strands[s];
				double length = Length(line);
				int links = Math.Clamp((int)Math.Round(length / (.17 * thigh)), 2, PmxClothStrips.Segments);
				var points = Enumerable.Range(0, links + 1).Select(i => At(line, length * i / links)).ToArray();
				bool cloth = region.Kind is IasPhysicsKind.Ribbon or IasPhysicsKind.Skirt or IasPhysicsKind.Cape
					&& points[0].Z - points[^1].Z > .5 * length;
				var parent = region.Kind == IasPhysicsKind.Hair ? head : host?.Bone(points[0], bones) ?? Carrier(members, line, length) ?? pelvis;
				var path = Chain(points, parent, $"strand_{s}", cloth, cloth || links > 2 ? 0 : Bend / links, region.Scale);
				foreach (int v in members)
				{
					double depth = Along(line, vertices[v].Position).Travel / length * links;
					vertices[v] = Mix(vertices[v], Math.Min(1, depth / .35), depth, [(path, 1)]);
				}
			}
			return true;
		}

		/// <summary>The body part that holds the fixed end.</summary>
		private SourceBone? Carrier(IReadOnlyList<int> members, Vec3[] line, double length)
		{
			var shares = new Dictionary<int, double>();
			foreach (int v in members)
				if (Along(line, vertices[v].Position).Travel < .25 * length)
					foreach (var weight in vertices[v].Influences())
						if (bones[weight.BoneIndex].IsPmxHumanoid)
							shares[weight.BoneIndex] = shares.GetValueOrDefault(weight.BoneIndex) + weight.Weight;
			return shares.Count == 0 ? null : bones[shares.MaxBy(s => s.Value).Key];
		}

		/// <summary>The middle line of one surface, from its fixed end to its free end.</summary>
		private Vec3[]? Centre(int[] piece, IReadOnlyList<SourceTriangle> faces, Func<Vec3, double> gap, double thigh)
		{
			const int Bins = 12;
			// Vertices at one place count as one, so split normals and UVs do not cut the surface.
			var node = new Dictionary<int, int>();
			var places = new Dictionary<(long, long, long), int>();
			var at = new List<Vec3>();
			foreach (int v in piece)
			{
				var p = vertices[v].Position;
				var key = ((long)Math.Round(p.X * 500), (long)Math.Round(p.Y * 500), (long)Math.Round(p.Z * 500));
				if (!places.TryGetValue(key, out int i)) { places.Add(key, i = at.Count); at.Add(p); }
				node.Add(v, i);
			}
			var next = new List<int>[at.Count];
			for (int i = 0; i < next.Length; i++) next[i] = [];
			foreach (var face in faces)
				if (node.TryGetValue(face.A, out int a) && node.TryGetValue(face.B, out int b) && node.TryGetValue(face.C, out int c))
				{
					next[a].Add(b); next[b].Add(a); next[b].Add(c); next[c].Add(b); next[c].Add(a); next[a].Add(c);
				}
			var from = Reach(Farthest(Reach(0)));
			int far = Farthest(from);
			double length = from[far];
			if (length < .08 * thigh) return null;
			var back = Reach(far);
			Vec3 End(double[] d) => Average(Enumerable.Range(0, at.Count).Where(i => d[i] < .08 * length).Select(i => at[i]));
			Vec3 one = End(from), other = End(back);
			double oneGap = gap(one), otherGap = gap(other);
			bool swap = Math.Max(oneGap, otherGap) > .08 * thigh && Math.Min(oneGap, otherGap) < .4 * Math.Max(oneGap, otherGap)
				? otherGap < oneGap : other.Z > one.Z;
			var travel = swap ? back : from;
			var bins = Enumerable.Range(0, at.Count).ToLookup(i => Math.Min(Bins - 1, (int)(travel[i] / length * Bins)));
			var line = new List<Vec3> { swap ? other : one };
			for (int i = 1; i < Bins - 1; i++)
				if (bins[i].Any()) line.Add(Average(bins[i].Select(n => at[n])));
			line.Add(swap ? one : other);
			return Length(line) < .08 * thigh ? null : [.. line];

			static Vec3 Average(IEnumerable<Vec3> points)
			{
				var sum = Vec3.Zero;
				int count = 0;
				foreach (var p in points) { sum += p; count++; }
				return sum * (1.0 / Math.Max(1, count));
			}

			int Farthest(double[] d)
			{
				int best = 0;
				for (int i = 1; i < d.Length; i++) if (d[i] < double.MaxValue && d[i] > d[best]) best = i;
				return best;
			}

			double[] Reach(int start)
			{
				var d = Enumerable.Repeat(double.MaxValue, at.Count).ToArray();
				var queue = new PriorityQueue<int, double>();
				d[start] = 0;
				queue.Enqueue(start, 0);
				while (queue.TryDequeue(out int i, out double soFar))
				{
					if (soFar > d[i]) continue;
					foreach (int j in next[i])
						if (soFar + Vec3.Distance(at[i], at[j]) is var reach && reach < d[j]) queue.Enqueue(j, d[j] = reach);
				}
				return d;
			}
		}

		private static double Length(IReadOnlyList<Vec3> line) => line.Zip(line.Skip(1), Vec3.Distance).Sum();

		private static Vec3 At(Vec3[] line, double travel)
		{
			for (int i = 1; i < line.Length; i++)
			{
				double step = Vec3.Distance(line[i - 1], line[i]);
				if (travel <= step && step > 1e-9) return line[i - 1] + (line[i] - line[i - 1]) * (travel / step);
				travel -= step;
			}
			return line[^1];
		}

		private static (double Travel, double Distance) Along(Vec3[] line, Vec3 p)
		{
			double travel = 0, best = 0, distance = double.MaxValue;
			for (int i = 1; i < line.Length; i++)
			{
				var edge = line[i] - line[i - 1];
				double length = edge.Length;
				if (length < 1e-9) continue;
				double t = Math.Clamp(Vec3.Dot(p - line[i - 1], edge) / (length * length), 0, 1);
				double gap = (line[i - 1] + edge * t - p).Length;
				if (gap < distance) (distance, best) = (gap, travel + t * length);
				travel += length;
			}
			return (best, distance);
		}

		/// <summary>A sleeve hangs off the arm sideways: the further a vertex is from the arm, the more it swings.</summary>
		private bool Sleeves(int[] members, double firmness)
		{
			bool made = false;
			foreach (var side in new[] { "L_", "R_" })
			{
				if (Role(side + "Forearm") is not { } elbow || Role(side + "Hand") is not { } hand || Role(side + "UpperArm") is not { } shoulder) continue;
				var arm = new HashSet<int>();
				foreach (var bone in bones)
					for (int at = bone.Index; at >= 0; at = bones[at].ParentIndex)
						if (at == shoulder.Index) { arm.Add(bone.Index); break; }
				double reach = Vec3.Distance(elbow.WorldOrigin, hand.WorldOrigin);
				Vec3[] axis = [shoulder.WorldOrigin, elbow.WorldOrigin, hand.WorldOrigin];
				var own = members.Where(v => vertices[v].Influences().Where(w => arm.Contains(w.BoneIndex)).Sum(w => w.Weight) > .5f)
					.Select(v => (V: v, P: vertices[v].Position, On: Along(axis, vertices[v].Position))).ToArray();
				if (own.Length < 8 || reach < 1e-6) continue;
				var radii = own.Select(o => o.On.Distance).Order().ToArray();
				double hug = Math.Max(.15 * reach, radii[radii.Length / 5]), deepest = radii[^Math.Max(1, radii.Length / 50)];
				if (deepest - hug < .15 * reach) continue;
				var loose = own.Where(o => o.On.Distance > hug + .5 * (deepest - hug)).ToArray();
				double low = loose.Min(o => o.On.Travel), high = loose.Max(o => o.On.Travel);
				int columns = high - low > .5 * reach ? 2 : 1;
				int links = Math.Clamp((int)Math.Round((deepest - hug) / (.35 * reach)), 2, 4);
				var paths = new List<(double Travel, int[] Path)>();
				for (int c = 0; c < columns; c++)
				{
					double travel = low + (high - low) * (columns == 1 ? .5 : .2 + .6 * c);
					var near = loose.OrderBy(o => Math.Abs(o.On.Travel - travel)).Take(Math.Max(4, loose.Length / 4)).ToArray();
					var on = At(axis, travel);
					var way = (near.Aggregate(Vec3.Zero, (sum, o) => sum + o.P) * (1.0 / near.Length) - on).Normalized();
					var points = Enumerable.Range(0, links + 1).Select(i => on + way * (hug + (deepest - hug) * i / links)).ToArray();
					var parent = travel < Vec3.Distance(axis[0], axis[1]) ? shoulder : elbow;
					paths.Add((travel, Chain(points, parent, $"sleeve_{side}{c}", way.Z < -.5, way.Z < -.5 || links > 2 ? 0 : Bend / links, firmness)));
				}
				foreach (var (v, _, on) in own)
				{
					double depth = Math.Clamp((on.Distance - hug) / (deepest - hug), 0, 1) * links;
					double side2 = columns == 1 ? 0 : Math.Clamp((on.Travel - paths[0].Travel) / (paths[1].Travel - paths[0].Travel), 0, 1);
					vertices[v] = Mix(vertices[v], Math.Min(1, depth / .35), depth,
						[(paths[0].Path, 1 - side2), (columns == 1 ? null : paths[1].Path, side2)]);
				}
				made = true;
			}
			return made;
		}
	}
}
