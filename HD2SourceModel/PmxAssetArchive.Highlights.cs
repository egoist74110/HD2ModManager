namespace HD2SourceModel;

public sealed partial class PmxAssetArchive
{
	internal static SourceGeometry BakeHighlightLayers(PmxModel pmx, Dictionary<int, SourceRgbaImage> images, out HashSet<int> baked)
	{
		var geometry = pmx.Geometry;
		var skip = baked = [];
		var materials = pmx.Materials;
		var uses = materials.ToLookup(m => m.Texture);
		var controlled = pmx.VisibilityOptions.SelectMany(option => option.Materials).ToHashSet();
		int[] starts = new int[materials.Length + 1];
		for (int i = 0; i < materials.Length; i++) starts[i + 1] = starts[i] + materials[i].IndexCount / 3;

		// Bucket by cheap necessary matches while allowing a small bind position offset.
		var surfaces = Enumerable.Range(0, materials.Length)
			.Where(i => materials[i].IndexCount > 0 && materials[i].Diffuse.W == 1)
			.ToLookup(i => (materials[i].IndexCount, materials[i].Diffuse, materials[i].DoubleSided));
		var pairs = new List<(int Base, int Layer)>();
		for (int i = 0; i < materials.Length; i++)
		{
			var layer = materials[i];
			if (layer.IndexCount == 0 || layer.Diffuse.W is <= 0 or >= 1) continue;
			var candidates = surfaces[(layer.IndexCount, layer.Diffuse with { W = 1 }, layer.DoubleSided)];
			var matches = candidates.Where(j => j < i && SameSurface(geometry, starts[j], starts[i], layer.IndexCount / 3))
				.Take(2).ToArray();
			if (matches.Length == 1) pairs.Add((matches[0], i));
		}

		var overlaysPerSurface = pairs.ToLookup(pair => pair.Base);
		foreach (var (baseIndex, layerIndex) in pairs)
		{
			var surface = materials[baseIndex];
			var layer = materials[layerIndex];
			if (overlaysPerSurface[baseIndex].Count() != 1 || controlled.Contains(baseIndex) || controlled.Contains(layerIndex) ||
				surface.Texture == layer.Texture || uses[surface.Texture].Count() != 1 ||
				!images.TryGetValue(surface.Texture, out var target) || !images.TryGetValue(layer.Texture, out var highlight))
				continue;
			if (target.Width * (long)highlight.Height != target.Height * (long)highlight.Width) continue;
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
			skip.Add(layerIndex);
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
		bool SameFace(SourceTriangle t, SourceTriangle u) =>
			(Matches(t.A, u.A) && Matches(t.B, u.B) && Matches(t.C, u.C)) ||
			(Matches(t.A, u.B) && Matches(t.B, u.C) && Matches(t.C, u.A)) ||
			(Matches(t.A, u.C) && Matches(t.B, u.A) && Matches(t.C, u.B));

		var faces = geometry.Triangles;
		int k = 0;
		while (k < count && SameFace(faces[a + k], faces[b + k])) k++;
		if (k == count) return true;

		// Hash only exact attributes, ignoring corner order. Verify winding and positions
		// on every candidate, including hash collisions.
		int Corner(int i) => (geometry.Vertices[i] with { Position = Vec3.Zero }).GetHashCode();
		int Key(SourceTriangle t) => Corner(t.A) ^ Corner(t.B) ^ Corner(t.C);
		var bases = Enumerable.Range(a, count).ToLookup(i => Key(faces[i]));
		foreach (var layers in Enumerable.Range(b, count).GroupBy(i => Key(faces[i])))
		{
			var candidates = bases[layers.Key];
			if (candidates.Count() != layers.Count()) return false;
			if (layers.Count() == 1)
			{
				if (!SameFace(faces[candidates.First()], faces[layers.First()])) return false;
				continue;
			}

			// Near-coincident duplicates may have overlapping position tolerances.
			// Reassign an earlier match if needed so each face is consumed exactly once.
			var owner = new Dictionary<int, int>();
			var previous = new Dictionary<int, (int Layer, int Base)>();
			var pending = new Queue<(int Layer, int Base)>();
			foreach (int layer in layers)
			{
				previous.Clear();
				pending.Clear();
				pending.Enqueue((layer, -1));
				if (!Assign()) return false;
			}

			bool Assign()
			{
				while (pending.TryDequeue(out var current))
				foreach (int candidate in candidates)
				{
					if (previous.ContainsKey(candidate) || !SameFace(faces[candidate], faces[current.Layer])) continue;
					previous[candidate] = current;
					if (owner.TryGetValue(candidate, out int parent))
					{
						pending.Enqueue((parent, candidate));
						continue;
					}
					for (int free = candidate; free != -1; free = previous[free].Base)
						owner[free] = previous[free].Layer;
					return true;
				}
				return false;
			}
		}
		return true;
	}
}
