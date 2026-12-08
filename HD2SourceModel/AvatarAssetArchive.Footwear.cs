using Assimp;
using System.Numerics;

namespace HD2SourceModel;

public sealed partial class AvatarAssetArchive
{
	// Some FBX outfits carry multiple authored bind poses for the same duplicate
	// foot skeleton. Only substitute a complete pose if it encloses the actual
	// corresponding bare toes on every sampled side.
	private static Dictionary<int, Dictionary<string, Matrix4x4>> FootwearBindPoses(Scene scene,
		List<Joint> nodes, ILookup<string, int> byName, int[] drivers)
	{
		var result = new Dictionary<int, Dictionary<string, Matrix4x4>>();
		if (!nodes.Where((n, i) => drivers[i] != i).Any(n => n.Parent >= 0 &&
			nodes[drivers[n.Parent]].Role?.EndsWith("_Toe0", StringComparison.Ordinal) == true)) return result;
		if (scene.Meshes.Sum(m => (long)m.VertexCount) > 2_000_000 || scene.Meshes.Sum(m => (long)m.FaceCount) > 4_000_000)
			throw new InvalidDataException("VRChat 模型超过网格预算。");
		var toes = new Dictionary<int, List<Vector3>>();
		var weighted = scene.Meshes.Select(m => m.Bones.Where(b => b.VertexWeights.Any(w => w.Weight > 0)).ToArray()).ToArray();
		int JointIndex(Bone b) => byName[b.Name].Where(i => !nodes[i].Node.HasMeshes).DefaultIfEmpty(-1).First();
		for (int m = 0; m < weighted.Length; m++)
		foreach (var b in weighted[m])
		{
			int i = JointIndex(b);
			if (i < 0 || nodes[i].Role?.EndsWith("_Toe0", StringComparison.Ordinal) != true) continue;
			var points = b.VertexWeights.Where(w => w.Weight > .5f).ToArray();
			if (points.Length == 0) continue;
			if (!toes.TryGetValue(i, out var samples)) toes.Add(i, samples = []);
			var positions = BindPositions(scene.Meshes[m], weighted[m], null);
			foreach (var weight in points.Where((_, k) => k % Math.Max(1, points.Length / 32) == 0))
				samples.Add(positions[weight.VertexID]);
		}
		if (toes.Count == 0) return result;
		for (int m = 0; m < weighted.Length; m++)
		{
			var skin = weighted[m];
			int[] copies = skin.Select(JointIndex).ToArray();
			if (copies.Length == 0 || copies.Any(i => i < 0 || drivers[i] == i)) continue;
			var anchors = copies.Select(i => drivers[i]).Where(toes.ContainsKey).Distinct().ToArray();
			if (anchors.Length == 0) continue;
			var mesh = scene.Meshes[m];
			var samples = anchors.SelectMany(i => toes[i]).ToArray();
			int Covered(Vector3[] surface) => samples.Count(p => Inside(mesh, surface, p));
			if (Covered(BindPositions(mesh, skin, null)) == samples.Length) continue;
			foreach (var donor in scene.Meshes)
			{
				var matrices = donor.Bones.ToDictionary(b => b.Name, b => b.OffsetMatrix);
				if (skin.Any(b => !matrices.ContainsKey(b.Name)) || skin.All(b => matrices[b.Name] == b.OffsetMatrix)) continue;
				if (Covered(BindPositions(mesh, skin, matrices)) != samples.Length) continue;
				result[m] = matrices;
				break;
			}
		}
		return result;

		Vector3[] BindPositions(Mesh mesh, Bone[] skin, Dictionary<string, Matrix4x4>? overrides)
		{
			var positions = new Vector3[mesh.VertexCount];
			var sums = new float[positions.Length];
			foreach (var b in skin)
			{
				int joint = JointIndex(b);
				if (joint < 0) continue;
				var bind = Matrix4x4.Transpose(overrides?[b.Name] ?? b.OffsetMatrix) * nodes[joint].World;
				foreach (var w in b.VertexWeights)
				{
					if ((uint)w.VertexID >= mesh.VertexCount || !float.IsFinite(w.Weight) || w.Weight < 0)
						throw new InvalidDataException($"蒙皮骨 {b.Name} 包含无效顶点权重。");
					positions[w.VertexID] += Vector3.Transform(mesh.Vertices[w.VertexID], bind) * w.Weight;
					sums[w.VertexID] += w.Weight;
				}
			}
			for (int i = 0; i < sums.Length; i++) if (sums[i] > 0) positions[i] /= sums[i];
			return positions;
		}
	}

	private static bool Inside(Mesh mesh, Vector3[] points, Vector3 origin)
	{
		// A non-axis-aligned ray avoids double crossings at the shoe's UV seams.
		var ray = new Vector3(1, .0217f, .0373f);
		var hits = new List<float>();
		foreach (var face in mesh.Faces)
		{
			var indices = face.Indices;
			if (indices.Count != 3 || indices.Any(i => (uint)i >= points.Length))
				throw new InvalidDataException("VRChat 蒙皮网格包含无效三角面。");
			var a = points[indices[0]];
			var e = points[indices[1]] - a;
			var f = points[indices[2]] - a;
			var h = Vector3.Cross(ray, f);
			float det = Vector3.Dot(e, h);
			if (Math.Abs(det) <= float.Epsilon) continue;
			var delta = origin - a;
			float u = Vector3.Dot(delta, h) / det;
			if (u < 0 || u > 1) continue;
			var q = Vector3.Cross(delta, e);
			float v = Vector3.Dot(ray, q) / det;
			if (v < 0 || u + v > 1) continue;
			float t = Vector3.Dot(f, q) / det;
			if (t > 0 && !hits.Contains(t)) hits.Add(t);
		}
		return hits.Count % 2 == 1;
	}
}
