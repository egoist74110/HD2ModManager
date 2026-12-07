using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>Fits the source hand surface and skin to the native bind pose before unit compilation.</summary>
internal static class NativeHandFit
{
	private sealed class Node(Vec3 bind, Vec3 source, double[] weights, bool protectedBone)
	{
		internal readonly Vec3 Bind = bind, Source = source;
		internal readonly double[] Weights = weights;
		internal readonly NativeHandSurface.DigitWeights Digit = NativeHandSurface.DigitWeights.From(weights);
		internal readonly bool Protected = protectedBone;
		internal readonly HashSet<int> Adjacent = [];
		internal readonly List<int> Copies = [];
		internal Vec3 Position = bind, Normal;
		internal double Alpha, Scale = 1;
		internal Mat3 Rotation = Mat3.Identity;
		internal Edge[] Edges = [];
		internal NativeHandSurface.Match Match;
	}
	private readonly record struct Edge(int To, Vec3 SourceEdge, double Stiffness);
	private readonly record struct Frame(Vec3 Wrist, Mat3 Rotation, double Scale, Vec3 TemplateWrist)
	{
		internal Vec3 ToTemplate(Vec3 p) => TemplateWrist + Rotation.Transform(p - Wrist) * Scale;
		internal Vec3 ToRig(Vec3 p) => Wrist + Rotation.TransformTransposed(p - TemplateWrist) / Scale;
	}
	private static Mat3 Basis(Vec3 along, Vec3 across)
	{
		var x = along.Normalized();
		var z = Vec3.Cross(x, across).Normalized();
		return Mat3.FromColumns(x, Vec3.Cross(z, x), z);
	}

	internal static void Apply(RetargetedVertex[] vertices, IReadOnlyList<RetargetedSection> sections,
		Func<int, Vec3> aligned, UnitTransformInfo rig, IReadOnlySet<string>? sides = null)
	{
		if (sides is { Count: 0 }) return;
		foreach (var surface in NativeHandSurface.Both.Value)
		{
			if (sides is not null && !sides.Contains(surface.Side)) continue;
			if (!surface.Bones.All(hash => rig.NameHashes.Contains(hash))) continue;
			bool Head(string name, out Vec3 point) => ForearmWeightReweight.TryHead(rig, Hd2NameHash.Of(surface.Side + "_" + name), out point);
			if (!Head("hand", out var wrist) || !Head("middle_finger1", out var middle) ||
				!Head("index_finger1", out var index) || !Head("pinky_finger1", out var pinky)) continue;
			var basis = Basis(middle - wrist, index - pinky);
			if (basis.Determinant < .99 || (middle - wrist).Length < .001) continue;
			var scale = (surface.Middle - surface.Wrist).Length / (middle - wrist).Length;
			var frame = new Frame(wrist, Basis(surface.Middle - surface.Wrist, surface.Across) * basis.Transposed(), scale, surface.Wrist);
			FitSide(vertices, sections, aligned, surface, frame);
		}
	}

	private static void FitSide(RetargetedVertex[] vertices, IReadOnlyList<RetargetedSection> sections,
		Func<int, Vec3> aligned, NativeHandSurface surface, Frame frame)
	{
		var nodes = new List<Node>();
		var faces = new List<(int A, int B, int C)>();
		var weld = new Dictionary<(long, long, long, bool), int>();
		var compact = new Dictionary<int, int>();
		var radius = .24 / frame.Scale;
		var found = new HashSet<int>();
		// Most units (helmet, boots, etc.) have no finger influences.
		foreach (var v in vertices)
		{
			foreach (var w in v.Influences)
			{
				if (w.Weight < .05) continue;
				var slot = Array.IndexOf(surface.Bones, w.BoneHash);
				if (slot >= 3) found.Add((slot - 3) / 3);
			}
			if (found.Count == 5) break;
		}
		if (found.Count < 5) return;
		foreach (var section in sections)
			foreach (var (a, b, c) in section.Triangles)
			{
				var center = (vertices[a].Position + vertices[b].Position + vertices[c].Position) / 3;
				if (Vec3.Distance(center, frame.Wrist) > radius) continue;
				var x = Add(a);
				var y = Add(b);
				var z = Add(c);
				if (x == y || x == z || y == z) continue;
				faces.Add((x, y, z));
				Join(x, y); Join(y, z); Join(z, x);
			}

		int Add(int i)
		{
			if (compact.TryGetValue(i, out var k)) return k;
			var vertex = vertices[i];
			var p = frame.ToTemplate(vertex.Position);
			var protect = vertex.Influences.Count == 0 || vertex.Influences.Any(w => w.Weight > 0 && Array.IndexOf(surface.Bones, w.BoneHash) < 0);
			var key = ((long)Math.Round(p.X * 1e6), (long)Math.Round(p.Y * 1e6), (long)Math.Round(p.Z * 1e6), protect);
			if (!weld.TryGetValue(key, out k))
			{
				k = nodes.Count; weld.Add(key, k);
				var weights = new double[surface.Bones.Length];
				foreach (var influence in vertex.Influences)
				{
					var slot = Array.IndexOf(surface.Bones, influence.BoneHash);
					if (slot >= 0) weights[slot] += influence.Weight;
				}
				nodes.Add(new(p, aligned(i) * frame.Scale, weights, protect));
			}
			nodes[k].Copies.Add(i);
			compact.Add(i, k);
			return k;
		}
		void Join(int a, int b) { nodes[a].Adjacent.Add(b); nodes[b].Adjacent.Add(a); }


		var active = SelectHandBody(nodes, surface);
		if (active.Length == 0) return;
		var mesh = nodes.ToArray();
		foreach (var n in mesh)
			n.Edges = n.Adjacent.Select(j =>
			{
				var e = n.Source - mesh[j].Source;
				return new Edge(j, e, Math.Clamp(.005 / Math.Max(e.Length, .001), .28, 2));
			}).ToArray();
		void Normals()
		{
			foreach (var n in mesh) n.Normal = default;
			foreach (var (a, b, c) in faces)
			{
				var normal = Vec3.Cross(mesh[b].Position - mesh[a].Position, mesh[c].Position - mesh[a].Position);
				mesh[a].Normal += normal; mesh[b].Normal += normal; mesh[c].Normal += normal;
			}
			foreach (var n in mesh) n.Normal = n.Normal.Normalized();
		}
		Normals();
		var heap = new PriorityQueue<int, double>(38);
		var orientation = active.Sum(i => Math.Sign(Vec3.Dot(mesh[i].Normal, surface.NearestNormal(mesh[i].Bind, heap)))) < 0 ? -1 : 1;
		var shading = active.Sum(i => Math.Sign(Vec3.Dot(mesh[i].Normal, frame.Rotation.Transform(vertices[mesh[i].Copies[0]].Normal)))) < 0 ? -1 : 1;
		void Project()
		{
			Normals();
			foreach (var i in active)
			{
				var n = mesh[i];
				n.Match = surface.Project(n.Position, n.Normal * orientation, n.Digit, heap);
			}
		}
		// Smooth the displacement across welded UV seams before restoring local source detail.
		var rhs = new Vec3[mesh.Length];
		var field = new Vec3[mesh.Length];
		for (var iteration = 0; iteration < 8; iteration++)
		{
			Project();
			foreach (var i in active) rhs[i] = (mesh[i].Match.Point - mesh[i].Bind) * mesh[i].Alpha;
			Solve(mesh, active, rhs, field, 1.2, false);
			foreach (var i in active)
				mesh[i].Position = mesh[i].Position * .22 + (mesh[i].Bind + field[i]) * .78;
		}
		RestoreFingerShape(mesh, active, rhs, field, Project);
		Project();
		var output = TransferWeights(mesh, active, surface, rhs, field);
		foreach (var i in active)
		{
			var n = mesh[i];
			var weights = RetargetedMeshBuilder.PackWeights(surface.Bones.Select((hash, k) =>
				new KeyValuePair<uint, double>(hash, output[i][k])).Where(pair => pair.Value > 0));
			foreach (var j in n.Copies)
				vertices[j] = vertices[j] with { Position = frame.ToRig(n.Position), Normal = frame.Rotation.TransformTransposed(n.Normal) * shading, Influences = weights };
		}
	}

	private static int[] SelectHandBody(List<Node> nodes, NativeHandSurface surface)
	{
		var along = (surface.Middle - surface.Wrist).Normalized();
		var seen = new bool[nodes.Count];
		for (var start = 0; start < nodes.Count; start++)
		{
			if (seen[start]) continue;
			var component = new List<int> { start }; seen[start] = true;
			var digitMask = 0;
			for (var j = 0; j < component.Count; j++)
			{
				var n = nodes[component[j]];
				for (var d = 0; d < 5; d++)
					if (n.Weights[3 + 3 * d] + n.Weights[4 + 3 * d] + n.Weights[5 + 3 * d] > .2) digitMask |= 1 << d;
				foreach (var adj in n.Adjacent)
					if (!seen[adj]) { seen[adj] = true; component.Add(adj); }
			}
			if (digitMask != 31) continue; // Separate finger accessories and unbound palms keep their original skin.
			foreach (var i in component)
			{
				var n = nodes[i];
				var p = n.Bind - surface.Wrist;
				if (n.Protected || p.Length >= .24) continue;
				var q = Math.Clamp((Vec3.Dot(p, along) + .024) / .047, 0, 1);
				n.Alpha = q * q * (3 - 2 * q);
			}
		}
		return Enumerable.Range(0, nodes.Count).Where(i => nodes[i].Alpha > 0).ToArray();
	}

	// As-rigid-as-possible deformation: recover the aligned source's local finger thickness
	// while following the native triangles. The unfitted wrist remains a fixed boundary.
	private static void RestoreFingerShape(Node[] mesh, int[] active, Vec3[] rhs, Vec3[] field, Action project)
	{
		SetLocalScale(mesh, active);
		var boundary = mesh.Where(n => n.Alpha == 0 && n.Edges.Any(e => mesh[e.To].Alpha > 0)).ToArray();
		for (var iteration = 0; iteration < 12; iteration++)
		{
			project();
			foreach (var i in active) mesh[i].Rotation = FitRotation(mesh[i], mesh);
			// The one-ring outside the wrist band is a fixed positional boundary but still has a local rotation.
			foreach (var n in boundary) n.Rotation = FitRotation(n, mesh);
			foreach (var i in active)
			{
				var n = mesh[i];
				rhs[i] = (n.Bind + (n.Match.Point - n.Bind) * n.Alpha) * Fidelity(n);
				foreach (var e in n.Edges)
				{
					var other = mesh[e.To];
					var rotated = (n.Rotation.Transform(e.SourceEdge) * n.Scale + other.Rotation.Transform(e.SourceEdge) * other.Scale) * .5;
					rhs[i] += rotated * (.9 * e.Stiffness);
				}
			}
			for (var i = 0; i < mesh.Length; i++) field[i] = mesh[i].Position;
			Solve(mesh, active, rhs, field, .9, true);
			foreach (var i in active) mesh[i].Position = field[i];
		}
	}

	private static double[][] TransferWeights(Node[] mesh, int[] active, NativeHandSurface surface, Vec3[] rhs, Vec3[] field)
	{
		var output = new double[mesh.Length][];
		foreach (var i in active) output[i] = new double[surface.Bones.Length];
		// Solve three independent weight channels at a time with the same surface Laplacian.
		for (var bone = 0; bone < surface.Bones.Length; bone += 3)
		{
			Array.Clear(field);
			foreach (var i in active)
			{
				var n = mesh[i];
				double Delta(int b) => (surface.Weight(n.Match, b) - n.Weights[b]) * n.Alpha;
				rhs[i] = new(Delta(bone), Delta(bone + 1), Delta(bone + 2));
			}
			Solve(mesh, active, rhs, field, .30, false);
			foreach (var i in active)
			{
				var n = mesh[i];
				var v = field[i];
				output[i][bone] = n.Weights[bone] + v.X;
				output[i][bone + 1] = n.Weights[bone + 1] + v.Y;
				output[i][bone + 2] = n.Weights[bone + 2] + v.Z;
			}
		}
		return output;
	}

	private static double Fidelity(Node n) => 1.1 + 6 * (1 - n.Alpha);

	// Symmetric positive definite screened graph Laplacian. Boundary values are preloaded in field.
	private static void Solve(Node[] nodes, int[] active, Vec3[] rhs, Vec3[] field, double strength, bool shape)
	{
		for (var sweep = 0; sweep < 90; sweep++)
		{
			double maxChange = 0;
			foreach (var i in active)
			{
				var n = nodes[i];
				var sum = rhs[i];
				var diagonal = shape ? Fidelity(n) : 1;
				foreach (var e in n.Edges)
				{
					var weight = strength * (shape ? e.Stiffness : 1);
					sum += field[e.To] * weight;
					diagonal += weight;
				}
				var value = sum / diagonal;
				var change = value - field[i];
				maxChange = Math.Max(maxChange, Vec3.Dot(change, change));
				field[i] = value;
			}
			if (maxChange < 1e-16) break;
		}
	}

	private static void SetLocalScale(Node[] mesh, int[] active)
	{
		foreach (var i in active)
		{
			var n = mesh[i];
			var ratios = n.Edges.Select(e => (n.Bind - mesh[e.To].Bind).Length / Math.Max(.0001, e.SourceEdge.Length)).Order().ToArray();
			n.Scale = Math.Clamp((ratios[ratios.Length / 2] + ratios[(ratios.Length - 1) / 2]) * .5, .85, 1.5);
		}
		var scales = new double[mesh.Length];
		for (var pass = 0; pass < 4; pass++)
		{
			for (var i = 0; i < mesh.Length; i++)
			{
				var n = mesh[i];
				var degree = n.Edges.Sum(e => e.Stiffness);
				scales[i] = degree == 0 ? 1 : .5 * (n.Scale + n.Edges.Sum(e => e.Stiffness * mesh[e.To].Scale) / degree);
			}
			for (var i = 0; i < mesh.Length; i++) mesh[i].Scale = scales[i];
		}
	}

	private static Mat3 FitRotation(Node n, Node[] mesh)
	{
		var covariance = new double[3, 3];
		foreach (var e in n.Edges)
		{
			var a = e.SourceEdge * e.Stiffness;
			var b = n.Position - mesh[e.To].Position;
			covariance[0, 0] += a.X * b.X; covariance[0, 1] += a.X * b.Y; covariance[0, 2] += a.X * b.Z;
			covariance[1, 0] += a.Y * b.X; covariance[1, 1] += a.Y * b.Y; covariance[1, 2] += a.Y * b.Z;
			covariance[2, 0] += a.Z * b.X; covariance[2, 1] += a.Z * b.Y; covariance[2, 2] += a.Z * b.Z;
		}
		return RetargetMath.SurfaceRotation(covariance);
	}
}
