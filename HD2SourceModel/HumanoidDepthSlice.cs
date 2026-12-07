namespace HD2SourceModel;

/// <summary>Contour of the mesh in a frontal plane through the limbs, excluding surfaces in front or behind.</summary>
internal sealed class HumanoidDepthSlice
{
	private readonly List<(Vec3 A, Vec3 B)> _edges = [];
	public double Depth { get; }

	public HumanoidDepthSlice(Vec3[] points, IReadOnlyList<SourceTriangle> triangles, double depth)
	{
		Depth = depth;
		foreach (var tri in triangles)
		{
			var a = points[tri.A];
			var b = points[tri.B];
			var c = points[tri.C];
			if ((a.Y < depth) == (b.Y < depth))
			{
				if ((a.Y < depth) == (c.Y < depth)) continue;
				(a, c) = (c, a);
			}
			else if ((a.Y < depth) == (c.Y < depth))
				(a, b) = (b, a);
			_edges.Add((a + (b - a) * ((depth - a.Y) / (b.Y - a.Y)),
				a + (c - a) * ((depth - a.Y) / (c.Y - a.Y))));
		}
	}

	public double Reach(double center, int side, double shoulderHeight)
	{
		double furthest = 0;
		foreach (var (a, b) in _edges)
		{
			if (a.Z > .43 && a.Z < shoulderHeight + .08) furthest = Math.Max(furthest, side * (a.X - center));
			if (b.Z > .43 && b.Z < shoulderHeight + .08) furthest = Math.Max(furthest, side * (b.X - center));
		}
		return furthest;
	}

	public List<HumanoidSections.Section> Cut(double offset, bool atSide)
	{
		var crossings = new List<double>();
		foreach (var (a, b) in _edges)
		{
			double u = atSide ? a.X : a.Z;
			double v = atSide ? b.X : b.Z;
			if ((u < offset) == (v < offset)) continue;
			var pt = a + (b - a) * ((offset - u) / (v - u));
			crossings.Add(atSide ? pt.Z : pt.X);
		}
		crossings.Sort();
		var ranges = new List<HumanoidSections.Section>();
		for (int i = 1; i < crossings.Count; i += 2)
			if (crossings[i] - crossings[i - 1] > .002)
				ranges.Add(new(crossings[i - 1], crossings[i], Depth, Depth));
		return ranges;
	}
}
