using System.IO.Compression;
using System.Security.Cryptography;

namespace HD2SourceModel;

public sealed partial class PmxAssetArchive
{
	// Only suppress character selection if every candidate can be represented
	// by one base mesh and compatible replacements.
	public static IReadOnlyList<string> IasCharacterChoices(string path, IReadOnlyList<string> models, CancellationToken token)
	{
		if (models.Count < 2) return models;
		using var zip = ZipFile.OpenRead(path);
		var (items, _) = ReadZipItems(path, zip);
		var selected = SelectModel(items.Where(i => IsModel(i.Path)).ToArray(), models[0]);
		if (selected is null) return models;
		try
		{
			token.ThrowIfCancellationRequested();
			using var reader = new BinaryReader(new MemoryStream(ReadBytes(selected.Entry), false));
			var pmx = new PmxReader(reader).Read();
			return MergeSiblings(pmx, selected, items, token) is null ? models : [models[0]];
		}
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return models; }
	}

	private static PmxModel? MergeSiblings(PmxModel basis, ZipItem selected, ZipItem[] items, CancellationToken token,
		IncrementalHash? hash = null)
	{
		var siblings = items.Where(i => i.Index != selected.Index && IsModel(i.Path)).ToArray();
		if (siblings.Length == 0 || siblings.Any(i => Path.GetDirectoryName(NormalizePath(i.Path)) !=
			Path.GetDirectoryName(NormalizePath(selected.Path)))) return null;
		var variants = new List<(string Name, PmxModel Model)>();
		long vertices = basis.Geometry.Vertices.Count, faces = basis.Geometry.Triangles.Count;
		try
		{
			foreach (var item in siblings)
			{
				token.ThrowIfCancellationRequested();
				var data = ReadBytes(item.Entry);
				using var reader = new BinaryReader(new MemoryStream(data, false));
				var model = new PmxReader(reader).Read();
				if (!CompatibleRig(basis, model) || (vertices += model.Geometry.Vertices.Count) > 2_000_000 ||
					(faces += model.Geometry.Triangles.Count) > 4_000_000) return null;
				hash?.AppendData(data);
				variants.Add((Path.GetFileNameWithoutExtension(item.Path), model));
			}
		}
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return null; }
		return CombineVariants(basis, Path.GetFileNameWithoutExtension(selected.Path), variants);
	}

	private static bool CompatibleRig(PmxModel a, PmxModel b) =>
		a.Bones.Length == b.Bones.Length && a.Bones.Zip(b.Bones).All(pair =>
			pair.First.Name == pair.Second.Name && pair.First.ParentIndex == pair.Second.ParentIndex &&
			pair.First.WorldBind.Equals(pair.Second.WorldBind)) &&
		(a.Physics?.Bodies ?? []).SequenceEqual(b.Physics?.Bodies ?? []) &&
		(a.Physics?.Joints ?? []).SequenceEqual(b.Physics?.Joints ?? []);

	internal static PmxModel? CombineVariants(PmxModel basis, string name, List<(string Name, PmxModel Model)> variants)
	{
		var materials = basis.Materials.ToList();
		var textures = basis.Textures.ToList();
		var vertices = basis.Geometry.Vertices.ToList();
		var faces = basis.Geometry.Triangles.ToList();
		var options = basis.VisibilityOptions.ToList();
		var group = UniqueGroup(options, "pmx-outfit");
		var source = Surfaces(basis);
		int[]? replaced = null;
		foreach (var (label, other) in variants)
		{
			if (!CompatibleRig(basis, other)) return null;
			var target = Surfaces(other);
			var remainder = target.Keys.ToHashSet();
			var removed = new List<int>();
			foreach (var (index, surface) in source)
			{
				var match = remainder.FirstOrDefault(j => surface.Length == target[j].Length &&
					EquivalentMaterial(basis, index, other, j) && SameVertices(surface, target[j], other), -1);
				if (match < 0) removed.Add(index);
				else remainder.Remove(match);
			}
			// Require the majority of both models to be identical, including skin weights,
			// normals, UVs and texture paths. Keep any existing morph-controlled surfaces.
			var shared = basis.Geometry.Triangles.Count - removed.Sum(i => source[i].Length);
			if (shared * 2 <= Math.Max(source.Values.Sum(s => s.Length), target.Values.Sum(s => s.Length)) ||
				!SafeReplacement(basis, removed) || !SafeReplacement(other, remainder)) return null;
			if (removed.Count == 0 && remainder.Count == 0) continue;
			if (replaced is null)
			{
				replaced = removed.ToArray();
				options.Add(new(name, replaced, group, true));
			}
			else if (!removed.SequenceEqual(replaced)) return null;
			var added = new List<int>();
			var remap = new Dictionary<int, int>();
			foreach (int index in remainder.Order())
			{
				var material = other.Materials[index];
				int texture = -1;
				if (material.Texture >= 0)
				{
					string reference = other.Textures[material.Texture];
					texture = textures.IndexOf(reference);
					if (texture < 0) { texture = textures.Count; textures.Add(reference); }
				}
				added.Add(materials.Count);
				foreach (var t in target[index]) faces.Add(new(Map(t.A), Map(t.B), Map(t.C), materials.Count));
				materials.Add(material with { Texture = texture });
			}
			options.Add(new(label, added.ToArray(), group, false));
			int Map(int index)
			{
				if (remap.TryGetValue(index, out int mapped)) return mapped;
				remap[index] = mapped = vertices.Count;
				vertices.Add(other.Geometry.Vertices[index]);
				return mapped;
			}
		}
		if (replaced is null) return null;
		var part = basis.Geometry.Parts.Single() with { VertexCount = vertices.Count, TriangleCount = faces.Count };
		return basis with { Materials = materials.ToArray(), Textures = textures.ToArray(),
			Geometry = new(vertices, faces, [part]), VisibilityOptions = options };

		static Dictionary<int, SourceTriangle[]> Surfaces(PmxModel model) => model.Geometry.Triangles
			.GroupBy(t => t.MaterialIndex).ToDictionary(g => g.Key, g => g.ToArray());
		bool SameVertices(SourceTriangle[] a, SourceTriangle[] b, PmxModel other)
		{
			var left = basis.Geometry.Vertices;
			var right = other.Geometry.Vertices;
			for (int i = 0; i < a.Length; i++)
				if (left[a[i].A] != right[b[i].A] || left[a[i].B] != right[b[i].B] || left[a[i].C] != right[b[i].C])
					return false;
			return true;
		}
		static bool SafeReplacement(PmxModel model, IEnumerable<int> indices)
		{
			var protectedIds = model.VisibilityOptions.SelectMany(o => o.Materials).ToHashSet();
			return indices.All(i => !protectedIds.Contains(i) && model.Materials[i].Diffuse.W == 1 &&
				!Matches(model.Materials[i].Name, ProtectedSurfaces));
		}
		static bool EquivalentMaterial(PmxModel a, int i, PmxModel b, int j)
		{
			var x = a.Materials[i];
			var y = b.Materials[j];
			return x.Diffuse == y.Diffuse && x.DoubleSided == y.DoubleSided &&
				(x.Texture < 0 ? y.Texture < 0 : y.Texture >= 0 && a.Textures[x.Texture] == b.Textures[y.Texture]);
		}
	}
}
