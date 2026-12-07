namespace HD2SourceModel;

/// <summary>Cross sections of the actual triangles, independent of vertex density and UV seams.</summary>
internal sealed class HumanoidSections(Vec3[] points, IReadOnlyList<SourceTriangle> triangles)
{
	internal readonly record struct Section(double Low, double High, double Front, double Back)
	{
		public double Middle => (Low + High) * .5;
		public double Depth => (Front + Back) * .5;
		public double Width => High - Low;
	}

	public List<Section> AtHeight(double z) => Slice(z, vertical: false);
	public List<Section> AtSide(double x) => Slice(x, vertical: true);

	private List<Section> Slice(double offset, bool vertical)
	{
		var segments = new List<Section>();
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
				AddSegment(c, a, b, dc, da, db);
			else if ((da < 0) == (dc < 0))
				AddSegment(b, c, a, db, dc, da);
			else
				AddSegment(a, b, c, da, db, dc);
		}

		segments.Sort((a, b) => a.Low.CompareTo(b.Low));
		var merged = new List<Section>();
		foreach (var segment in segments)
		{
			if (merged.Count == 0 || segment.Low > merged[^1].High + .002)
			{
				merged.Add(segment);
				continue;
			}
			var prev = merged[^1];
			merged[^1] = new(prev.Low, Math.Max(prev.High, segment.High),
				Math.Min(prev.Front, segment.Front), Math.Max(prev.Back, segment.Back));
		}
		return merged;

		void AddSegment(Vec3 p, Vec3 q, Vec3 r, double dp, double dq, double dr)
		{
			var first = p + (q - p) * (dp / (dp - dq));
			var second = p + (r - p) * (dp / (dp - dr));
			double u = vertical ? first.Z : first.X;
			double v = vertical ? second.Z : second.X;
			segments.Add(new(Math.Min(u, v), Math.Max(u, v), Math.Min(first.Y, second.Y), Math.Max(first.Y, second.Y)));
		}
	}
}
