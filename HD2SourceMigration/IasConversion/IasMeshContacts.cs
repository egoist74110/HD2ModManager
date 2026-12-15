using System.Numerics;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public readonly record struct IasMeshContact(Vec3 A, Vec3 B, int MeshA, int MeshB, int TriangleA, int TriangleB,
	bool BetweenChains, bool AtBind);

public sealed record IasMeshEdge(Vec3 A, Vec3 B, Vec3 BindA, Vec3 BindB, int Mesh, int VertexA, int VertexB)
{
	public double ChangeMm => (Vec3.Distance(A, B) - Vec3.Distance(BindA, BindB)) * 1000;
	public IasMeshEdge At(IReadOnlyList<IasFitMesh> pose) =>
		this with { A = pose[Mesh].Points[VertexA], B = pose[Mesh].Points[VertexB] };
}

// Positive elongation relative to bind, on the same edge at the same time.
// Releasing compression is not stretching a seam.
public sealed record IasExtraStretch(int Frame, IasMeshEdge Edge, double BeforeMm)
{
	public double Mm => Math.Max(0, Edge.ChangeMm) - Math.Max(0, BeforeMm);

	internal static bool NewSevere(double rest, double before, double after)
	{
		// The existing per-action peak check allows a small shift in phase.
		// Also catch an abrupt new excursion on an edge that was long at
		// another time. Ignore tiny edges and noise at the threshold.
		var limit = Math.Max(.030, 3 * rest);
		return rest > .002 && before <= limit && after > limit &&
			after - rest > Math.Max(0, before - rest) * 1.1 + .003;
	}
}

public sealed record IasContactFrame(double BodyMm, double BetweenMm, double BindMm, int Crossings,
	double StretchMm, bool Complete, IReadOnlyList<IasMeshContact> Lines)
{
	public double NewMm => BodyMm + BetweenMm;
	public IasMeshEdge? WorstEdge { get; init; }
}

/// <summary>
/// Refit a fixed topology to skinned vertices. Each chain owns its dominant weighted region.
/// Only proper crossings count. An open hair card has no unambiguous inside or penetration depth.
/// </summary>
internal sealed class IasMeshContacts
{
	private readonly record struct Triangle(int A, int B, int C, int Mesh, int Face, int Group);
	private readonly record struct Node(int Left, int Right, int Start, int End);
	private readonly record struct Bounds(Vector3 Min, Vector3 Max)
	{
		public bool Meets(Bounds b) => Min.X <= b.Max.X && Max.X >= b.Min.X &&
			Min.Y <= b.Max.Y && Max.Y >= b.Min.Y && Min.Z <= b.Max.Z && Max.Z >= b.Min.Z;
		public Bounds Union(Bounds b) => new(Vector3.Min(Min, b.Min), Vector3.Max(Max, b.Max));
	}

	private readonly Triangle[] triangles;
	private readonly List<Node> nodes = [];
	private readonly List<(int Group, int Root)> roots = [];
	private readonly HashSet<long> existing = [];
	private readonly int[] sizes;
	private readonly int[] offsets;
	private readonly Vector3[] bind;
	private readonly bool bindComplete;
	internal int DrivenTriangles { get; }
	private const int MaxPairs = 4_000_000, MaxLines = 60_000;

	internal IasMeshContacts(IReadOnlyList<IasFitMesh> meshes, int[][] owners, CancellationToken ct)
	{
		sizes = meshes.Select(m => m.Points.Length).ToArray();
		offsets = new int[sizes.Length];
		bind = Positions(meshes, ct);
		var faces = new List<Triangle>();
		int offset = 0;
		for (int m = 0; m < meshes.Count; m++)
		{
			ct.ThrowIfCancellationRequested();
			offsets[m] = offset;
			var indices = meshes[m].Indices;
			var groups = owners[m];
			if (groups.Length != sizes[m] || indices.Length % 3 != 0)
				throw new InvalidDataException("蒙皮与三角形拓扑不一致。");
			for (int i = 0; i < indices.Length; i += 3)
			{
				int a = indices[i], b = indices[i+1], c = indices[i+2];
				if ((uint)a >= sizes[m] || (uint)b >= sizes[m] || (uint)c >= sizes[m])
					throw new InvalidDataException("物理预览三角形索引越界。");
				int x = groups[a], y = groups[b], z = groups[c];
				// Include transition faces. A hard seam between strands must never be compared to itself.
				int group = x == y || x == z ? x : y == z ? y : Math.Max(x, Math.Max(y,z));
				if (group != 0) DrivenTriangles++;
				faces.Add(new(a+offset, b+offset, c+offset, m, i/3, group));
			}
			offset += sizes[m];
		}
		triangles = faces.OrderBy(t => t.Group).ToArray();
		if (DrivenTriangles == 0) { bindComplete = true; return; }
		var centers = triangles.Select(t => (bind[t.A] + bind[t.B] + bind[t.C]) / 3).ToArray();
		var comparers = Enumerable.Range(0, 3).Select(axis =>
			Comparer<Vector3>.Create((a,b) => a[axis].CompareTo(b[axis]))).ToArray();
		int Build(int start, int end)
		{
			if (end-start <= 4)
			{
				nodes.Add(new(-1, -1, start, end));
				return nodes.Count - 1;
			}
			if (end-start > 1024) ct.ThrowIfCancellationRequested();
			var lo = centers[start];
			var hi = lo;
			for (int i = start + 1; i < end; i++)
			{
				lo = Vector3.Min(lo, centers[i]);
				hi = Vector3.Max(hi, centers[i]);
			}
			var size = hi - lo;
			var axis = size.X > size.Y ? 0 : 1;
			if (size.Z > size[axis]) axis = 2;
			Array.Sort(centers, triangles, start, end-start, comparers[axis]);
			var mid = start + (end-start)/2;
			var left = Build(start, mid);
			var right = Build(mid, end);
			nodes.Add(new(left, right, start, end));
			return nodes.Count - 1;
		}
		for (int start = 0, end; start < triangles.Length; start = end)
		{
			for (end = start+1; end < triangles.Length && triangles[end].Group == triangles[start].Group; end++) { }
			roots.Add((triangles[start].Group, Build(start, end)));
		}
		bindComplete = Inspect(bind, ct, false, true).Complete;
	}

	private Vector3[] Positions(IReadOnlyList<IasFitMesh> meshes, CancellationToken ct)
	{
		var points = new Vector3[sizes.Sum()];
		if (sizes.Length != meshes.Count) throw new InvalidDataException("回放网格数量发生变化。");
		int v = 0;
		for (int m = 0; m < sizes.Length; m++)
		{
			ct.ThrowIfCancellationRequested();
			if (sizes[m] != meshes[m].Points.Length) throw new InvalidDataException("回放顶点数量发生变化。");
			foreach (var p in meshes[m].Points)
			{
				var value = new Vector3((float)p.X,(float)p.Y,(float)p.Z);
				if (!float.IsFinite(value.LengthSquared())) throw new InvalidDataException("蒙皮位置出现非有限值。");
				points[v++] = value;
			}
		}
		return points;
	}

	internal IasContactFrame Inspect(IReadOnlyList<IasFitMesh> meshes, CancellationToken ct, bool lines = false)
		=> Inspect(Positions(meshes, ct), ct, lines, false);

	internal IasExtraStretch? CompareStretch(int frame, IReadOnlyList<IasFitMesh> before,
		IReadOnlyList<IasFitMesh> after, IasExtraStretch? peak, CancellationToken ct)
	{
		ct.ThrowIfCancellationRequested();
		double largest = (peak?.Mm ?? .05) / 1000;
		void Check(int m, int a, int b)
		{
			var u = a - offsets[m];
			var v = b - offsets[m];
			var old = before[m].Points;
			var next = after[m].Points;
			var length = Vec3.Distance(next[u], next[v]);
			var previous = Vec3.Distance(old[u], old[v]);
			if (length - previous <= largest) return;
			var p = bind[a];
			var q = bind[b];
			Vec3 from = new(p.X,p.Y,p.Z), to = new(q.X,q.Y,q.Z);
			var rest = Vec3.Distance(from, to);
			var gain = length - Math.Max(rest, previous);
			if (gain <= largest) return;
			largest = gain;
			peak = new(frame, new(next[u], next[v], from, to, m, u, v), (previous - rest) * 1000);
		}
		// Group zero is sorted first. The BVH only reorders within each group.
		for (int i = triangles.Length - DrivenTriangles; i < triangles.Length; i++)
		{
			if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
			var t = triangles[i];
			Check(t.Mesh, t.A, t.B);
			Check(t.Mesh, t.B, t.C);
			Check(t.Mesh, t.C, t.A);
		}
		return peak;
	}

	private IasContactFrame Inspect(Vector3[] p, CancellationToken ct, bool lines, bool baseline)
	{
		var boxes = new Bounds[nodes.Count];
		var faceBoxes = new Bounds[triangles.Length];
		float stretch = 0;
		int startEdge = -1, endEdge = -1;
		void Edge(int i, int j)
		{
			float difference = Math.Abs(Vector3.Distance(p[i], p[j]) - Vector3.Distance(bind[i], bind[j]));
			if (difference <= stretch) return;
			stretch = difference;
			(startEdge, endEdge) = (i, j);
		}
		for (int i = 0; i < nodes.Count; i++)
		{
			if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
			var node = nodes[i];
			if (node.Left >= 0)
			{
				boxes[i] = boxes[node.Left].Union(boxes[node.Right]);
				continue;
			}
			for (int j = node.Start; j < node.End; j++)
			{
				var t = triangles[j];
				Vector3 a = p[t.A], b = p[t.B], c = p[t.C];
				faceBoxes[j] = new(Vector3.Min(a, Vector3.Min(b,c)), Vector3.Max(a, Vector3.Max(b,c)));
				boxes[i] = j == node.Start ? faceBoxes[j] : boxes[i].Union(faceBoxes[j]);
				if (!baseline && t.Group != 0) { Edge(t.A, t.B); Edge(t.B, t.C); Edge(t.C, t.A); }
			}
		}
		List<IasMeshContact> hits = [];
		double body = 0, between = 0, rest = 0;
		int pairs = 0, count = 0, found = 0;
		bool complete = baseline || bindComplete;
		void Compare(int i, int j)
		{
			if (!complete || !boxes[i].Meets(boxes[j])) return;
			var a = nodes[i];
			var b = nodes[j];
			if (a.Left >= 0 && (b.Left < 0 || a.End-a.Start >= b.End-b.Start))
			{
				Compare(a.Left, j); Compare(a.Right, j); return;
			}
			if (b.Left >= 0) { Compare(i, b.Left); Compare(i, b.Right); return; }
			for (int x = a.Start; x < a.End; x++)
			for (int y = b.Start; y < b.End; y++)
			{
				if ((++pairs & 16383) == 0) ct.ThrowIfCancellationRequested();
				if (pairs > MaxPairs || found >= MaxLines) { complete = false; return; }
				if (!faceBoxes[x].Meets(faceBoxes[y])) continue;
				var t = triangles[x];
				var u = triangles[y];
				if (Shared(t.A) || Shared(t.B) || Shared(t.C)) continue;
				bool Shared(int k) => u.A == k || u.B == k || u.C == k;
				if (!Cross(p[t.A], p[t.B], p[t.C], p[u.A], p[u.B], p[u.C], out var start, out var end)) continue;
				found++;
				long key = ((long)x << 32) | (uint)y;
				if (baseline) { existing.Add(key); continue; }
				var old = existing.Contains(key);
				double length = Vector3.Distance(start, end) * 1000;
				if (old) rest += length;
				else
				{
					count++;
					if (t.Group == 0) body += length;
					else between += length;
				}
				if (lines) hits.Add(new(new(start.X,start.Y,start.Z), new(end.X,end.Y,end.Z),
					t.Mesh, u.Mesh, t.Face, u.Face, t.Group != 0, old));
			}
		}
		for (int i = 0; i < roots.Count && complete; i++)
		{
			ct.ThrowIfCancellationRequested();
			for (int j = i+1; j < roots.Count && complete; j++) Compare(roots[i].Root, roots[j].Root);
		}
		static Vec3 Point(Vector3 v) => new(v.X, v.Y, v.Z);
		IasMeshEdge? edge = null;
		if (lines && startEdge >= 0)
		{
			int mesh = 0, offset = 0;
			while (startEdge >= offset + sizes[mesh]) offset += sizes[mesh++];
			edge = new(Point(p[startEdge]), Point(p[endEdge]), Point(bind[startEdge]), Point(bind[endEdge]),
				mesh, startEdge-offset, endEdge-offset);
		}
		return new(body, between, rest, count, stretch*1000, complete, hits) { WorstEdge = edge };
	}

	// Intersect each triangle with the other's plane. A proper crossing has two
	// non-empty, overlapping intervals on the common line. Ignore contact at an edge.
	internal static bool Cross(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 e, Vector3 f,
		out Vector3 start, out Vector3 end)
	{
		start = end = default;
		var n = Vector3.Cross(b-a, c-a);
		var m = Vector3.Cross(e-d, f-d);
		if (!Cut(a,b,c,d,m,out var s,out var t) || !Cut(d,e,f,a,n,out var u,out var v)) return false;
		var line = t-s;
		var length = line.LengthSquared();
		if (length < 1e-10f) return false;
		float l = Vector3.Dot(u-s,line)/length, r = Vector3.Dot(v-s,line)/length;
		float low = Math.Max(0, Math.Min(l,r)), high = Math.Min(1, Math.Max(l,r));
		if (low >= high || (high-low)*(high-low)*length < 1e-10f) return false;
		start = s + low * line;
		end = s + high * line;
		return true;
	}

	private static bool Cut(Vector3 a, Vector3 b, Vector3 c, Vector3 origin, Vector3 n,
		out Vector3 s, out Vector3 t)
	{
		s = t = default;
		float x = Vector3.Dot(a-origin,n), y = Vector3.Dot(b-origin,n), z = Vector3.Dot(c-origin,n);
		var tolerance = n.Length() * 0.000001f;
		if (Math.Min(x, Math.Min(y,z)) >= -tolerance || Math.Max(x, Math.Max(y,z)) <= tolerance) return false;
		if ((x < 0) == (y < 0)) { (a,c) = (c,a); (x,z) = (z,x); }
		else if ((x < 0) == (z < 0)) { (a,b) = (b,a); (x,y) = (y,x); }
		s = a + (b-a) * (x/(x-y));
		t = a + (c-a) * (x/(x-z));
		return true;
	}
}
