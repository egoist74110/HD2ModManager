namespace HD2SourceModel;

/// <summary>Cross sections of the actual triangles, independent of vertex density and UV seams.</summary>
internal sealed class HumanoidSections(Vec3[] points, IReadOnlyList<SourceTriangle> triangles)
{
	internal readonly record struct Section(double Low, double High, double Front, double Back)
	{
		public double Middle => (Low + High) * .5;
		public double Depth => (Front + Back) * .5;
		public double Width => High - Low;
		internal Section Union(Section other) => new(Math.Min(Low, other.Low), Math.Max(High, other.High),
			Math.Min(Front, other.Front), Math.Max(Back, other.Back));
	}

	public List<Section> AtHeight(double z) => Slice(z, vertical: false);
	public List<Section> AtSide(double x) => Slice(x, vertical: true);

	private List<Section> Slice(double offset, bool vertical)
	{
		var segments = Intersections(offset, vertical).Select(edge => Bounds(edge.A, edge.B, vertical))
			.OrderBy(section => section.Low).ToArray();
		var merged = new List<Section>();
		foreach (var segment in segments)
		{
			if (merged.Count == 0 || segment.Low > merged[^1].High + .002)
				merged.Add(segment);
			else
				merged[^1] = merged[^1].Union(segment);
		}
		return merged;
	}

	// Keep disconnected contours distinct even when a skirt surrounds both shins in projection.
	internal Section[] ContoursAtHeight(double z)
	{
		var endpoint = new Dictionary<(long X, long Y), int>();
		var parents = new List<int>();
		var bounds = new List<Section>();
		foreach (var (a, b) in Intersections(z, vertical: false))
		{
			var piece = Bounds(a, b, vertical: false);
			var first = Component(a);
			var second = Component(b);
			parents[second] = first;
			bounds[first] = bounds[first].Union(bounds[second]).Union(piece);
		}
		return bounds.Where((_, i) => parents[i] == i).ToArray();

		int Component(Vec3 point)
		{
			var key = ((long)Math.Round(point.X * 1e6), (long)Math.Round(point.Y * 1e6));
			if (!endpoint.TryGetValue(key, out var i))
			{
				i = parents.Count;
				endpoint.Add(key, i);
				parents.Add(i);
				bounds.Add(new(point.X, point.X, point.Y, point.Y));
			}
			while (parents[i] != i) i = parents[i] = parents[parents[i]];
			return i;
		}
	}

	private static Section Bounds(Vec3 a, Vec3 b, bool vertical)
	{
		double u = vertical ? a.Z : a.X, v = vertical ? b.Z : b.X;
		return new(Math.Min(u, v), Math.Max(u, v), Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y));
	}

	private IEnumerable<(Vec3 A, Vec3 B)> Intersections(double offset, bool vertical)
	{
		foreach (var tri in triangles)
		{
			var a = points[tri.A];
			var b = points[tri.B];
			var c = points[tri.C];
			double da = (vertical ? a.X : a.Z) - offset;
			double db = (vertical ? b.X : b.Z) - offset;
			double dc = (vertical ? c.X : c.Z) - offset;
			// A half-open plane gives shared vertices a consistent side.
			if ((da < 0) == (db < 0) && (da < 0) == (dc < 0)) continue;
			if ((da < 0) == (db < 0))
				yield return Segment(c, a, b, dc, da, db);
			else if ((da < 0) == (dc < 0))
				yield return Segment(b, c, a, db, dc, da);
			else
				yield return Segment(a, b, c, da, db, dc);
		}

		static (Vec3, Vec3) Segment(Vec3 p, Vec3 q, Vec3 r, double dp, double dq, double dr) =>
			(p + (q - p) * (dp / (dp - dq)), p + (r - p) * (dp / (dp - dr)));
	}
}
