using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>Bind-space triangles and skin weights of the AR186220 hand body, excluding rings, clothing and textures.</summary>
internal sealed class NativeHandSurface
{
	internal static readonly string[] Digits = ["thumb", "index", "middle", "ring", "pinky"];
	internal static readonly Lazy<NativeHandSurface[]> Both = new(Read);
	internal readonly string Side;
	internal readonly uint[] Bones;
	internal readonly Vec3 Wrist, Middle, Across;
	private readonly Vec3[] _points;
	private readonly double[][] _weights;
	private readonly DigitWeights[] _digits;
	private readonly Face[] _faces;
	private readonly int[] _tree;

	internal readonly record struct DigitWeights(double Thumb, double Index, double Middle, double Ring, double Pinky)
	{
		internal static DigitWeights From(double[] w) => new(Sum(w, 0), Sum(w, 1), Sum(w, 2), Sum(w, 3), Sum(w, 4));
		private static double Sum(double[] w, int d) => w[3 + 3 * d] + w[4 + 3 * d] + w[5 + 3 * d];
		internal double Max => Math.Max(Math.Max(Thumb, Index), Math.Max(Middle, Math.Max(Ring, Pinky)));
		internal double Dot(DigitWeights b) => Thumb * b.Thumb + Index * b.Index + Middle * b.Middle + Ring * b.Ring + Pinky * b.Pinky;
		internal static DigitWeights Mix(DigitWeights a, DigitWeights b, DigitWeights c, Vec3 q) => new(
			a.Thumb * q.X + b.Thumb * q.Y + c.Thumb * q.Z, a.Index * q.X + b.Index * q.Y + c.Index * q.Z,
			a.Middle * q.X + b.Middle * q.Y + c.Middle * q.Z, a.Ring * q.X + b.Ring * q.Y + c.Ring * q.Z,
			a.Pinky * q.X + b.Pinky * q.Y + c.Pinky * q.Z);
	}

	private readonly record struct Face(int A, int B, int C, Vec3 Center, Vec3 Normal);
	internal readonly record struct Match(int Face, Vec3 Coordinates, Vec3 Point);

	private static NativeHandSurface[] Read()
	{
		using var stream = typeof(NativeHandSurface).Assembly.GetManifestResourceStream("HD2.NativeHandSurface")
			?? throw new InvalidDataException("Missing embedded native hand surface.");
		using var reader = new BinaryReader(stream);
		if (reader.ReadUInt32() != 0x31444e48) throw new InvalidDataException("Invalid hand surface header.");
		return [new("l", reader), new("r", reader)];
	}

	private NativeHandSurface(string side, BinaryReader reader)
	{
		Side = side;
		Bones = new[] { "elbow", "hand_twist", "hand" }.Concat(Digits.SelectMany(d =>
			Enumerable.Range(1, 3).Select(i => $"{d}_finger{i}"))).Select(n => Hd2NameHash.Of(side + "_" + n)).ToArray();
		Vec3 ReadPivot() => new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
		Wrist = ReadPivot(); Middle = ReadPivot(); Across = ReadPivot();
		_points = new Vec3[reader.ReadInt32()];
		_faces = new Face[reader.ReadInt32()];
		_weights = new double[_points.Length][];
		_digits = new DigitWeights[_points.Length];
		for (var i = 0; i < _points.Length; i++)
		{
			_points[i] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
			var w = _weights[i] = new double[Bones.Length];
			var count = reader.ReadByte();
			for (var j = 0; j < count; j++)
				w[Array.IndexOf(Bones, reader.ReadUInt32())] += reader.ReadSingle();
			_digits[i] = DigitWeights.From(w);
		}
		for (var i = 0; i < _faces.Length; i++)
		{
			int a = reader.ReadUInt16(), b = reader.ReadUInt16(), c = reader.ReadUInt16();
			_faces[i] = new(a, b, c, (_points[a] + _points[b] + _points[c]) / 3,
				Vec3.Cross(_points[b] - _points[a], _points[c] - _points[a]).Normalized());
		}
		_tree = Enumerable.Range(0, _faces.Length).ToArray();
		Build(0, _tree.Length, 0);
	}

	private static double Axis(Vec3 p, int axis) => axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;

	private void Build(int start, int end, int axis)
	{
		if (end - start < 2) return;
		Array.Sort(_tree, start, end - start, Comparer<int>.Create((a, b) => Axis(_faces[a].Center, axis).CompareTo(Axis(_faces[b].Center, axis))));
		var mid = (start + end) / 2;
		Build(start, mid, (axis + 1) % 3);
		Build(mid + 1, end, (axis + 1) % 3);
	}

	// Fixed-size nearest-centroid search, identical neighbourhood size to the Blender fit.
	private void Search(Vec3 p, int start, int end, int axis, PriorityQueue<int, double> heap, int count)
	{
		if (start >= end) return;
		var mid = (start + end) / 2;
		var id = _tree[mid];
		var delta = p - _faces[id].Center;
		var dist = Vec3.Dot(delta, delta);
		if (heap.Count < count) heap.Enqueue(id, -dist);
		else if (heap.TryPeek(out _, out var worst) && dist < -worst) heap.DequeueEnqueue(id, -dist);
		var split = Axis(delta, axis);
		var next = (axis + 1) % 3;
		Search(p, split < 0 ? start : mid + 1, split < 0 ? mid : end, next, heap, count);
		if (heap.Count < count || (heap.TryPeek(out _, out var furthest) && split * split <= -furthest))
			Search(p, split < 0 ? mid + 1 : start, split < 0 ? end : mid, next, heap, count);
	}

	internal Vec3 NearestNormal(Vec3 p, PriorityQueue<int, double> heap)
	{
		heap.Clear(); Search(p, 0, _tree.Length, 0, heap, 1);
		return _faces[heap.Peek()].Normal;
	}

	internal Match Project(Vec3 p, Vec3 normal, DigitWeights digit, PriorityQueue<int, double> heap)
	{
		heap.Clear(); Search(p, 0, _tree.Length, 0, heap, 38);
		var best = double.PositiveInfinity;
		var match = default(Match);
		foreach (var item in heap.UnorderedItems)
		{
			var f = _faces[item.Element];
			var q = Closest(p, _points[f.A], _points[f.B], _points[f.C]);
			var point = _points[f.A] * q.X + _points[f.B] * q.Y + _points[f.C] * q.Z;
			var delta = point - p;
			var label = DigitWeights.Mix(_digits[f.A], _digits[f.B], _digits[f.C], q);
			var conflict = .046 * Math.Max(0, digit.Max * label.Max - digit.Dot(label));
			var tilt = .008 * (1 - Math.Clamp(Vec3.Dot(normal, f.Normal), -1, 1));
			var cost = Vec3.Dot(delta, delta) + tilt * tilt + conflict * conflict;
			if (cost < best)
			{
				best = cost;
				match = new(item.Element, q, point);
			}
		}
		return match;
	}

	internal double Weight(Match match, int bone)
	{
		var f = _faces[match.Face];
		var q = match.Coordinates;
		return _weights[f.A][bone] * q.X + _weights[f.B][bone] * q.Y + _weights[f.C][bone] * q.Z;
	}

	// Voronoi-region closest point on a nondegenerate triangle, returned as barycentric coordinates.
	internal static Vec3 Closest(Vec3 p, Vec3 a, Vec3 b, Vec3 c)
	{
		var ab = b - a;
		var ac = c - a;
		var ap = p - a;
		var d1 = Vec3.Dot(ab, ap);
		var d2 = Vec3.Dot(ac, ap);
		if (d1 <= 0 && d2 <= 0) return new(1, 0, 0);
		var bp = p - b;
		var d3 = Vec3.Dot(ab, bp);
		var d4 = Vec3.Dot(ac, bp);
		if (d3 >= 0 && d4 <= d3) return new(0, 1, 0);
		var vc = d1 * d4 - d3 * d2;
		if (vc <= 0 && d1 >= 0 && d3 <= 0) { var t = d1 / (d1 - d3); return new(1 - t, t, 0); }
		var cp = p - c;
		var d5 = Vec3.Dot(ab, cp);
		var d6 = Vec3.Dot(ac, cp);
		if (d6 >= 0 && d5 <= d6) return new(0, 0, 1);
		var vb = d5 * d2 - d1 * d6;
		if (vb <= 0 && d2 >= 0 && d6 <= 0) { var t = d2 / (d2 - d6); return new(1 - t, 0, t); }
		var va = d3 * d6 - d5 * d4;
		if (va <= 0 && d4 >= d3 && d5 >= d6) { var t = (d4 - d3) / ((d4 - d3) + (d5 - d6)); return new(0, 1 - t, t); }
		var sum = va + vb + vc;
		return new(va / sum, vb / sum, vc / sum);
	}
}
