using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal static class PmxMeshComponents
{
	internal static int[] FindByVertex(SourceGeometry geometry)
	{
		int count = geometry.Vertices.Count;
		var parent = Enumerable.Range(0, count).ToArray();
		var positionIds = new Dictionary<Vec3, int>();
		var positions = new int[count];
		for (int i = 0; i < count; i++)
		{
			var position = geometry.Vertices[i].Position;
			positionIds.TryAdd(position, i);
			positions[i] = positionIds[position];
		}
		// Rejoin UV and material seams by shared edges. Garments touching at a point remain distinct.
		var edges = new Dictionary<(int, int), int>();
		foreach (var face in geometry.Triangles)
		{
			Join(face.A, face.B);
			Join(face.A, face.C);
			JoinEdge(face.A, face.B);
			JoinEdge(face.B, face.C);
			JoinEdge(face.C, face.A);
		}
		return Enumerable.Range(0, count).Select(Find).ToArray();

		int Find(int index)
		{
			while (parent[index] != index)
			{
				parent[index] = parent[parent[index]];
				index = parent[index];
			}
			return index;
		}

		void Join(int a, int b)
		{
			int first = Find(a), second = Find(b);
			parent[second] = first;
		}

		void JoinEdge(int a, int b)
		{
			(int first, int second) = (positions[a], positions[b]);
			if (first == second)
				return;
			var key = first < second ? (first, second) : (second, first);
			if (!edges.TryAdd(key, a))
				Join(a, edges[key]);
		}
	}
}
