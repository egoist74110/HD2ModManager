using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>Welded faces and their intersection with the horizontal plane through the knee.</summary>
internal sealed class NativeLegSectionTopology
{
    private readonly Vec3[] positions;
    private readonly Dictionary<Vec3, int> ids;
    private readonly HashSet<(int, int, int)> faces = [];
    private readonly Dictionary<(int, int), int> incidentFaces = [];
    private readonly Dictionary<(int, int), HashSet<(int, int)>> section = [];

    internal NativeLegSectionTopology(HashSet<Vec3> component, IReadOnlyList<(Vec3 A, Vec3 B, Vec3 C)> triangles, double height)
    {
        positions = component.ToArray();
        ids = positions.Select((p, i) => (p, i)).ToDictionary(t => t.p, t => t.i);
        foreach (var (p, q, r) in triangles)
        {
            if (!ids.TryGetValue(p, out int a)) continue;
            // The connected-component pass welded all three positions of this triangle.
            int b = ids[q], c = ids[r];
            if (a == b || b == c || c == a || !faces.Add(FaceKey(a, b, c))) continue;
            CountEdge(a, b);
            CountEdge(b, c);
            CountEdge(c, a);
            bool aboveA = p.Z > height, aboveB = q.Z > height, aboveC = r.Z > height;
            if (aboveA == aboveB && aboveB == aboveC) continue;
            // Rotate the triangle so that both crossed edges meet at A.
            if (aboveA == aboveB) (a, b, c) = (c, a, b);
            else if (aboveA == aboveC) (a, b, c) = (b, c, a);
            var first = EdgeKey(a, b);
            var second = EdgeKey(a, c);
            AddNeighbor(first, second);
            AddNeighbor(second, first);
        }
    }

    internal bool IsClosed => section.Count >= 3 && section.Values.All(neighbors => neighbors.Count == 2);

    internal double? FirstOpenEdgeAbove(double knee) => incidentFaces
        .Where(edge => edge.Value == 1)
        .Select(edge => Math.Min(positions[edge.Key.Item1].Z, positions[edge.Key.Item2].Z))
        .Where(z => z > knee).Select(z => (double?)z).Min();

    internal bool IsLayeredRibbon(RetargetedMesh[] meshes)
    {
        if (section.Count < 3 || section.Values.Any(neighbors => neighbors.Count > 2)) return false;
        // Starting at the ends must visit every segment. An additional closed contour
        // could be a second leg and cannot be discarded as an accessory.
        var pending = new Queue<(int, int)>(section.Where(p => p.Value.Count == 1).Select(p => p.Key));
        var visited = new HashSet<(int, int)>();
        while (pending.TryDequeue(out var node))
            if (visited.Add(node))
                foreach (var neighbor in section[node]) pending.Enqueue(neighbor);
        if (visited.Count != section.Count) return false;

        var materials = new Dictionary<(int, int, int), int>();
        var paired = new HashSet<(int, int, int)>();
        foreach (var mesh in meshes)
            foreach (var part in mesh.Sections)
                foreach (var (a, b, c) in part.Triangles)
                {
                    if (!ids.TryGetValue(mesh.Vertices[a].Position, out int i) ||
                        !ids.TryGetValue(mesh.Vertices[b].Position, out int j) ||
                        !ids.TryGetValue(mesh.Vertices[c].Position, out int k)) continue;
                    var face = FaceKey(i, j, k);
                    if (!materials.TryAdd(face, part.SourceMaterialIndex) && materials[face] != part.SourceMaterialIndex)
                        paired.Add(face);
                }
        return faces.IsSubsetOf(paired);
    }

    private void CountEdge(int a, int b)
    {
        var edge = EdgeKey(a, b);
        incidentFaces[edge] = incidentFaces.GetValueOrDefault(edge) + 1;
    }

    private void AddNeighbor((int, int) edge, (int, int) other)
    {
        if (!section.TryGetValue(edge, out var neighbors)) section[edge] = neighbors = [];
        neighbors.Add(other);
    }

    private static (int, int) EdgeKey(int a, int b) => a < b ? (a, b) : (b, a);

    private static (int, int, int) FaceKey(int a, int b, int c)
    {
        if (a > b) (a, b) = (b, a);
        if (b > c) (b, c) = (c, b);
        if (a > b) (a, b) = (b, a);
        return (a, b, c);
    }
}
