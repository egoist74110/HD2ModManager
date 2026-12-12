using System.Collections;
using System.Numerics;

namespace HD2SourceModel;

public enum MaterialAlphaMode { Opaque, Cutout, Translucent }

/// <summary>Counts each texel covered by a material's UV triangles once.</summary>
public readonly record struct MaterialAlpha(int Opaque, int Transparent, int Intermediate)
{
	// Allow a few quantization levels around either endpoint. A 0.1% opaque
	// tolerance filters stray texels, and <2% intermediate allows antialiased hard edges.
	public const byte OpaqueMin = 250;
	public const byte TransparentMax = 5;
	private const int OpaquePermille = 999;
	private const int IntermediatePercent = 2;

	public int Total => Opaque + Transparent + Intermediate;
	public MaterialAlphaMode Mode => Total == 0 || Opaque * 1000L >= Total * (long)OpaquePermille
		? MaterialAlphaMode.Opaque
		: Intermediate * 100L < Total * (long)IntermediatePercent ? MaterialAlphaMode.Cutout : MaterialAlphaMode.Translucent;

	public override string ToString() => Total == 0 ? "未覆盖像素" :
		FormattableString.Invariant($"{Mode}（实心 {(double)Opaque / Total:P2} / 全透明 {(double)Transparent / Total:P2} / 中间值 {(double)Intermediate / Total:P2}，{Total} 像素）");

	public static MaterialAlpha Measure(ReadOnlySpan<byte> rgba, int width, int height,
		IReadOnlyList<SourceVertex> vertices, IEnumerable<SourceTriangle> triangles, bool topOriginV = false)
		=> Measure(rgba, width, height, vertices, triangles, out _, topOriginV);

	public static MaterialAlpha Measure(ReadOnlySpan<byte> rgba, int width, int height,
		IReadOnlyList<SourceVertex> vertices, IEnumerable<SourceTriangle> triangles,
		out (byte Min, byte Max, bool AdjacentOpaque) evidence, bool topOriginV = false)
	{
		evidence = default;
		var coverage = Cover(width, height, vertices, triangles, topOriginV);
		if (coverage is null) return default;
		byte min = 255, max = 0;
		bool adjacent = false;
		int opaque = 0, transparent = 0, intermediate = 0;
		for (int i = 0; i < coverage.Length; i++)
		{
			if (!coverage[i]) continue;
			var alpha = rgba[4 * i + 3];
			min = Math.Min(min, alpha);
			max = Math.Max(max, alpha);
			if (alpha >= OpaqueMin)
			{
				opaque++;
				// Keep diagonal, one-texel strands distinct from scattered single pixels.
				if (!adjacent && opaque > 1)
				{
					int x = i % width;
					adjacent = x > 0 && coverage[i - 1] && rgba[4 * (i - 1) + 3] >= OpaqueMin;
					if (i >= width)
						for (int j = i - width - Math.Min(x, 1); !adjacent && j <= i - width + Math.Min(width - 1 - x, 1); j++)
							adjacent = coverage[j] && rgba[4 * j + 3] >= OpaqueMin;
				}
			}
			else if (alpha <= TransparentMax) transparent++;
			else intermediate++;
		}
		if (min <= max) evidence = (min, max, adjacent);
		return new(opaque, transparent, intermediate);
	}

	/// <summary>Rasterizes UVs in image-row order, including triangles crossing a repeat boundary.</summary>
	public static BitArray? Cover(int width, int height, IReadOnlyList<SourceVertex> vertices,
		IEnumerable<SourceTriangle> triangles, bool topOriginV = false)
	{
		BitArray? covered = null;
		Vector2 Uv(SourceVertex vertex) => new(vertex.U, topOriginV ? 1 - vertex.V : vertex.V);
		foreach (var triangle in triangles)
		{
			var a = Uv(vertices[triangle.A]);
			var b = Uv(vertices[triangle.B]);
			var c = Uv(vertices[triangle.C]);
			var min = Vector2.Min(a, Vector2.Min(b, c));
			var max = Vector2.Max(a, Vector2.Max(b, c));
			// Bound work for invalid or pathological tiling. Without coverage,
			// callers can still honor explicit source material intent.
			if (!float.IsFinite(min.X) || !float.IsFinite(min.Y) ||
				!(max.X - min.X <= 8 && max.Y - min.Y <= 8))
				return null;
			var tile = new Vector2(MathF.Floor(min.X), MathF.Floor(min.Y));
			a -= tile;
			b -= tile;
			c -= tile;
			max -= tile;
			covered ??= new BitArray(checked(width * height));
			bool sampled = false;
			var tileMax = Vector2.Max(Vector2.Zero, new(MathF.Ceiling(max.X) - 1, MathF.Ceiling(max.Y) - 1));
			var scale = new Vector2(width - 1, height - 1);
			for (int v = 0; v <= tileMax.Y; v++)
			for (int u = 0; u <= tileMax.X; u++)
			{
				Vector2 ToPixel(Vector2 uv) => new Vector2(uv.X - u, 1 - (uv.Y - v)) * scale;
				sampled |= Rasterize(covered, width, height, ToPixel(a), ToPixel(b), ToPixel(c));
			}
			if (!sampled)
			{
				// A sub-texel triangle or a constant UV still samples the image.
				var center = (a + b + c) / 3;
				var x = (int)MathF.Round((center.X - MathF.Floor(center.X)) * (width - 1));
				var y = (int)MathF.Round((1 - (center.Y - MathF.Floor(center.Y))) * (height - 1));
				covered[y * width + x] = true;
			}
		}
		return covered;
	}

	private static bool Rasterize(BitArray covered, int width, int height, Vector2 a, Vector2 b, Vector2 c)
	{
		var minY = Math.Max(0, (int)MathF.Ceiling(Math.Min(a.Y, Math.Min(b.Y, c.Y))));
		var maxY = Math.Min(height - 1, (int)MathF.Floor(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
		bool sampled = false;
		for (int y = minY; y <= maxY; y++)
		{
			float left = float.PositiveInfinity, right = float.NegativeInfinity;
			Intersect(a, b);
			Intersect(b, c);
			Intersect(c, a);
			if (left > right) continue;
			int from = Math.Max(0, (int)MathF.Ceiling(left));
			int to = Math.Min(width - 1, (int)MathF.Floor(right));
			for (int x = from; x <= to; x++) covered[y * width + x] = true;
			sampled |= from <= to;

			void Intersect(Vector2 start, Vector2 end)
			{
				if (y < Math.Min(start.Y, end.Y) || y > Math.Max(start.Y, end.Y)) return;
				if (start.Y == end.Y)
				{
					left = Math.Min(left, Math.Min(start.X, end.X));
					right = Math.Max(right, Math.Max(start.X, end.X));
					return;
				}
				var x = start.X + (end.X - start.X) * ((y - start.Y) / (end.Y - start.Y));
				left = Math.Min(left, x);
				right = Math.Max(right, x);
			}
		}
		return sampled;
	}
}
