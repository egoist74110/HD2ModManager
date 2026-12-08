namespace HD2SourceModel;

public sealed partial class PmxAssetArchive
{
	private static SourceGeometry BakeHighlightLayers(PmxModel pmx, Dictionary<int, SourceRgbaImage> images, out HashSet<int> baked)
	{
		var geometry = pmx.Geometry;
		var skip = baked = [];
		var materials = pmx.Materials;
		var byName = Enumerable.Range(0, materials.Length).ToLookup(i => materials[i].Name);
		var uses = materials.ToLookup(m => m.Texture);
		int[] starts = new int[materials.Length + 1];
		for (int i = 0; i < materials.Length; i++) starts[i + 1] = starts[i] + materials[i].IndexCount / 3;

		for (int i = 0; i < materials.Length; i++)
		{
			var layer = materials[i];
			if (!layer.Name.EndsWith('+') || layer.Texture < 0 || layer.Diffuse.W is <= 0 or >= 1) continue;
			var matches = byName[layer.Name[..^1]];
			if (matches.Count() != 1 || byName[layer.Name].Count() != 1) continue;
			int j = matches.First();
			var surface = materials[j];
			if (j >= i || surface.Texture < 0 || uses[surface.Texture].Count() != 1 ||
				surface.IndexCount == 0 || surface.IndexCount != layer.IndexCount ||
				surface.Diffuse != (layer.Diffuse with { W = 1 }) || surface.DoubleSided != layer.DoubleSided) continue;
			if (!images.TryGetValue(surface.Texture, out var target) || !images.TryGetValue(layer.Texture, out var highlight))
				continue;
			if (target.Width * (long)highlight.Height != target.Height * (long)highlight.Width) continue;
			if (!SameSurface(geometry, starts[j], starts[i], starts[i + 1] - starts[i])) continue;
			bool opaque = true;
			for (int a = 3; a < target.Pixels.Length && opaque; a += 4) opaque = target.Pixels[a] == 255;
			if (!opaque) continue;

			for (int y = 0; y < target.Height; y++)
			for (int x = 0; x < target.Width; x++)
			{
				int src = 4 * ((y * highlight.Height / target.Height) * highlight.Width + x * highlight.Width / target.Width);
				int dst = 4 * (y * target.Width + x);
				float alpha = highlight.Pixels[src + 3] / 255f * layer.Diffuse.W;
				for (int c = 0; c < 3; c++)
					target.Pixels[dst + c] = (byte)MathF.Round(target.Pixels[dst + c] * (1 - alpha) + highlight.Pixels[src + c] * alpha);
			}
			skip.Add(i);
		}
		if (skip.Count == 0) return geometry;
		var triangles = geometry.Triangles.Where(t => !skip.Contains(t.MaterialIndex)).ToArray();
		return geometry with { Triangles = triangles, Parts = [geometry.Parts.Single() with { TriangleCount = triangles.Length }] };
	}

	private static bool SameSurface(SourceGeometry geometry, int a, int b, int count)
	{
		bool Matches(int i, int j)
		{
			var v = geometry.Vertices[i];
			var w = geometry.Vertices[j];
			// PMX artists sometimes offset the overlay a fraction of a millimetre.
			return Vec3.Distance(v.Position, w.Position) < .01 && v with { Position = w.Position } == w;
		}
		for (int k = 0; k < count; k++)
		{
			var t = geometry.Triangles[a + k];
			var u = geometry.Triangles[b + k];
			if (!Matches(t.A, u.A) || !Matches(t.B, u.B) || !Matches(t.C, u.C)) return false;
		}
		return true;
	}
}
