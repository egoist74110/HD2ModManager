using HD2SourceMigration.IasPackaging;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

/// <summary>物理调整窗口的选区：哪些面连成一块、哪些是身体、屏幕上点到了哪一面。</summary>
public sealed class IasPhysicsSelection
{
	private readonly IasFitModel model;
	private readonly int[] offsets;   // first triangle of each mesh
	private readonly int[] pieceOf;   // per triangle
	private readonly bool[] body;     // per piece
	private readonly int[][] pieces;
	private readonly IasBodyFrame? frame;

	public int Count => pieceOf.Length;
	public int Pieces => pieces.Length;
	public int PieceOf(int triangle) => pieceOf[triangle];
	public IReadOnlyList<int> Faces(int piece) => pieces[piece];
	public bool IsBody(int triangle) => body[pieceOf[triangle]];

	public IasPhysicsSelection(IasFitModel model, CancellationToken ct)
	{
		this.model = model;
		var meshes = model.Meshes;
		offsets = new int[meshes.Count + 1];
		for (int i = 0; i < meshes.Count; i++) offsets[i + 1] = offsets[i] + meshes[i].Indices.Length / 3;
		int count = offsets[^1];

		// One garment is split over several units, so surfaces are joined by place and material across all of them.
		var parent = new int[count];
		for (int i = 0; i < count; i++) parent[i] = i;
		int Find(int i)
		{
			while (parent[i] != i) i = parent[i] = parent[parent[i]];
			return i;
		}
		var seen = new Dictionary<(long, long, long, ulong), int>();
		for (int m = 0; m < meshes.Count; m++)
		{
			ct.ThrowIfCancellationRequested();
			var materials = Materials(meshes[m]);
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
				for (int c = 0; c < 3; c++)
				{
					var p = meshes[m].Points[meshes[m].Indices[(t - offsets[m]) * 3 + c]];
					var key = ((long)Math.Round(p.X * 5000), (long)Math.Round(p.Y * 5000), (long)Math.Round(p.Z * 5000), materials[t - offsets[m]]);
					if (!seen.TryAdd(key, t)) parent[Find(t)] = Find(seen[key]);
				}
		}
		pieces = Enumerable.Range(0, count).GroupBy(Find).Select(g => g.ToArray()).ToArray();
		pieceOf = new int[count];
		for (int i = 0; i < pieces.Length; i++)
			foreach (int t in pieces[i]) pieceOf[t] = i;
		body = new bool[pieces.Length];

		var places = new Dictionary<string, Vec3>();
		foreach (var rig in meshes.Select(m => m.SkinData?.Rig).OfType<IasFitRig>().Distinct())
			foreach (var name in new[] { "l_thigh", "r_thigh", "head", "neck" })
				if (!places.ContainsKey(name) && rig.Slot(name) is >= 0 and var slot) places.Add(name, rig.Bind(slot).Origin);
		if (places.TryGetValue("l_thigh", out var left) && places.TryGetValue("r_thigh", out var right) && places.TryGetValue("head", out var head))
		{
			frame = IasBodyFrame.Create(left, right, head);
			if (frame is { } f) FindFace(f, head);
		}
		FindLimbs(ct);
	}

	private static ulong[] Materials(IasFitMesh mesh)
	{
		var result = new ulong[mesh.Indices.Length / 3];
		if (mesh.PreviewSections.Length == 0) { Array.Fill(result, mesh.MaterialId); return result; }
		int at = 0;
		foreach (var section in mesh.PreviewSections)
			for (int i = 0; i < section.Indices.Length / 3 && at < result.Length; i++) result[at++] = section.MaterialId;
		return result;
	}

	/// <summary>Skin, stockings and shoes that follow the hands or the lower legs are the body itself, whatever else it is joined to.</summary>
	private void FindLimbs(CancellationToken ct)
	{
		var limbs = new Dictionary<IasFitRig, HashSet<int>>();
		var share = new double[pieces.Length];
		for (int m = 0; m < model.Meshes.Count; m++)
		{
			ct.ThrowIfCancellationRequested();
			var mesh = model.Meshes[m];
			if (mesh.SkinData is not { } skin) continue;
			if (!limbs.TryGetValue(skin.Rig, out var ends))
				limbs.Add(skin.Rig, ends = Ends(skin.Rig));
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
				share[pieceOf[t]] += skin.Weights[mesh.Indices[(t - offsets[m]) * 3]].Where(w => ends.Contains(w.Slot)).Sum(w => w.Weight);
		}
		for (int i = 0; i < pieces.Length; i++)
			if (share[i] > .3 * pieces[i].Length) body[i] = true;

		static HashSet<int> Ends(IasFitRig rig)
		{
			var hashes = new HashSet<uint>(new[] { "l_", "r_" }.SelectMany(side => new[] { "calf", "hand", "foot" }.Select(n => Hd2NameHash.Of(side + n))));
			var result = new HashSet<int>();
			for (int slot = 0; slot < rig.Count; slot++)
				for (int at = slot, steps = 0; at >= 0 && steps < rig.Count; at = rig.Parent(at), steps++)
					if (hashes.Contains(rig.Hash(at))) { result.Add(slot); break; }
			return result;
		}
	}

	/// <summary>Seen from inside the head, the chin and the cheeks are the first surface. Hair in front of them lies further out.</summary>
	private void FindFace(IasBodyFrame f, Vec3 head)
	{
		const int Turns = 12, Levels = 6;
		// Heights are in hip-to-head lengths. The mouth is close to the head joint.
		var centre = f.Map(head) + new Vec3(0, .02, .06);
		var nearest = new (double Distance, int Piece)[Turns * Levels];
		Array.Fill(nearest, (.22, -1));
		var reach = new double[pieces.Length];
		var front = new bool[pieces.Length];
		Array.Fill(front, true);
		for (int m = 0; m < model.Meshes.Count; m++)
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
			{
				var p = f.Map(Middle(model.Meshes[m], t - offsets[m])) - centre;
				int piece = pieceOf[t];
				double distance = p.Length;
				reach[piece] = Math.Max(reach[piece], distance);
				// Fringes hang down over the face from higher up.
				if (p.Y < 0 || p.Z > .08) front[piece] = false;
				if (distance > .22 || p.Y < .4 * distance || p.Z > .15 * distance || p.Z < -.7 * distance) continue;
				int cell = Math.Clamp((int)((p.X / distance + 1) / 2 * Turns), 0, Turns - 1) * Levels
					+ Math.Clamp((int)((p.Z / distance + .7) / .85 * Levels), 0, Levels - 1);
				if (distance < nearest[cell].Distance) nearest[cell] = (distance, piece);
			}
		var owners = nearest.Where(n => n.Piece >= 0).GroupBy(n => n.Piece).OrderByDescending(g => g.Count()).ToArray();
		if (owners.Length == 0) return;
		double skin = owners[0].Select(n => n.Distance).Order().ElementAt(owners[0].Count() * 3 / 4);
		foreach (var owner in owners)
			if (reach[owner.Key] < .45) body[owner.Key] = true;
		// Eyes, brows and lashes lie on or just inside the face.
		for (int i = 0; i < pieces.Length; i++)
			if (front[i] && reach[i] < 1.1 * skin) body[i] = true;
	}

	private static Vec3 Middle(IasFitMesh mesh, int t) =>
		(mesh.Points[mesh.Indices[t * 3]] + mesh.Points[mesh.Indices[t * 3 + 1]] + mesh.Points[mesh.Indices[t * 3 + 2]]) * (1 / 3d);

	/// <summary>The faces of one mesh of the model, as vertex indices.</summary>
	public IEnumerable<(int Mesh, int[] Indices)> Group(IReadOnlySet<int> triangles)
	{
		for (int m = 0; m < model.Meshes.Count; m++)
		{
			var indices = new List<int>();
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
				if (triangles.Contains(t)) indices.AddRange(model.Meshes[m].Indices.AsSpan((t - offsets[m]) * 3, 3));
			if (indices.Count > 0) yield return (m, [.. indices]);
		}
	}

	/// <summary>Draws the triangle numbers as an orthographic view would show them, -1 where there is nothing.</summary>
	public int[] Rasterize(IasFitModel pose, int width, int height, Func<Vec3, (double X, double Y, double Depth)> project, CancellationToken ct)
	{
		var result = new int[width * height];
		Array.Fill(result, -1);
		var depth = new double[width * height];
		Array.Fill(depth, double.MaxValue);
		for (int m = 0; m < pose.Meshes.Count; m++)
		{
			ct.ThrowIfCancellationRequested();
			var mesh = pose.Meshes[m];
			var points = mesh.Points.Select(project).ToArray();
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
			{
				int at = (t - offsets[m]) * 3;
				var (a, b, c) = (points[mesh.Indices[at]], points[mesh.Indices[at + 1]], points[mesh.Indices[at + 2]]);
				double area = (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
				if (Math.Abs(area) < 1e-9) continue;
				int x0 = Math.Max(0, (int)Math.Ceiling(Math.Min(a.X, Math.Min(b.X, c.X)) - .5));
				int x1 = Math.Min(width - 1, (int)Math.Floor(Math.Max(a.X, Math.Max(b.X, c.X)) - .5));
				int y0 = Math.Max(0, (int)Math.Ceiling(Math.Min(a.Y, Math.Min(b.Y, c.Y)) - .5));
				int y1 = Math.Min(height - 1, (int)Math.Floor(Math.Max(a.Y, Math.Max(b.Y, c.Y)) - .5));
				for (int y = y0; y <= y1; y++)
					for (int x = x0; x <= x1; x++)
					{
						double px = x + .5, py = y + .5;
						double u = ((b.X - px) * (c.Y - py) - (b.Y - py) * (c.X - px)) / area;
						double v = ((c.X - px) * (a.Y - py) - (c.Y - py) * (a.X - px)) / area;
						if (u < 0 || v < 0 || u + v > 1) continue;
						double z = u * a.Depth + v * b.Depth + (1 - u - v) * c.Depth;
						if (z >= depth[y * width + x]) continue;
						depth[y * width + x] = z;
						result[y * width + x] = t;
					}
			}
		}
		return result;
	}

	/// <summary>Whatever shows inside the frame, on both sides of the body, without the body.</summary>
	/// <param name="touchedBody">The frame held body faces, so an empty result deserves an explanation.</param>
	public HashSet<int> Box(IasFitModel pose, int[] view, int width, int height, Func<Vec3, (double X, double Y, double Depth)> project,
		(double X0, double Y0, double X1, double Y1) box, out bool touchedBody)
	{
		var visible = new HashSet<int>();
		touchedBody = false;
		for (int y = Math.Max(0, (int)box.Y0); y < Math.Min(height, box.Y1); y++)
			for (int x = Math.Max(0, (int)box.X0); x < Math.Min(width, box.X1); x++)
				if (view[y * width + x] is >= 0 and var t)
				{
					if (body[pieceOf[t]]) touchedBody = true;
					else visible.Add(pieceOf[t]);
				}
		var result = new HashSet<int>();
		var inside = new Dictionary<int, List<int>>();
		for (int m = 0; m < pose.Meshes.Count; m++)
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
				if (visible.Contains(pieceOf[t]))
				{
					var (x, y, _) = project(Middle(pose.Meshes[m], t - offsets[m]));
					if (x < box.X0 || x > box.X1 || y < box.Y0 || y > box.Y1) continue;
					if (!inside.TryGetValue(pieceOf[t], out var list)) inside.Add(pieceOf[t], list = []);
					list.Add(t);
				}
		// A frame that nearly holds a whole piece means the whole piece.
		foreach (var (piece, faces) in inside) result.UnionWith(faces.Count > .85 * pieces[piece].Length ? pieces[piece] : faces);
		return result;
	}

	public IasPhysicsRegion ToRegion(IReadOnlySet<int> triangles, IasPhysicsKind kind, IasPhysicsFirmness firmness)
	{
		if (frame is not { } f) throw new InvalidDataException("成品缺少髋部或头部骨骼，无法记录选区。");
		var byPiece = new SortedDictionary<int, List<float>>();
		for (int m = 0; m < model.Meshes.Count; m++)
		{
			var mesh = model.Meshes[m];
			for (int t = offsets[m]; t < offsets[m + 1]; t++)
			{
				if (!triangles.Contains(t)) continue;
				if (mesh.TextureCoordinates.Length != mesh.Points.Length) throw new InvalidDataException("所选部件没有贴图坐标，无法对应到原始模型。");
				if (!byPiece.TryGetValue(pieceOf[t], out var values)) byPiece.Add(pieceOf[t], values = []);
				for (int c = 0; c < 3; c++)
				{
					var (u, v) = mesh.TextureCoordinates[mesh.Indices[(t - offsets[m]) * 3 + c]];
					values.Add(MathF.Round(u, 5));
					values.Add(MathF.Round(v, 5));
				}
				var centre = f.Map(Middle(mesh, t - offsets[m]));
				values.Add((float)Math.Round(centre.X, 4));
				values.Add((float)Math.Round(centre.Y, 4));
				values.Add((float)Math.Round(centre.Z, 4));
			}
		}
		return new(kind, firmness, byPiece.Values.Select(v => v.ToArray()).ToArray());
	}
}
