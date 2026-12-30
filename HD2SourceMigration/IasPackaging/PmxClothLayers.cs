using HD2SourceMigration.Retarget;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

/// <summary>
/// 一件衣服有里外两层时，两层各有骨链，各摆各的就会互相穿过，IAS 也不算布料之间的碰撞。
/// 被外层盖住的里层改用外层的骨骼，跟着外层一起动；露在外面的部分保留自己的物理。
/// 贴在大片布料外面的窄配件（垂带、腰饰）反过来跟着底下的布料，不会陷进去。
/// </summary>
internal static class PmxClothLayers
{
	private const int Sectors = 72;
	// Share of a column that has to lie behind the other layer before it gives up its own swing.
	private const double Covered = .6;

	// Share of a narrow trim that has to lie on the cloth below it. The rest may hang over a slit.
	private const double Resting = .4;

	private readonly record struct Hit(int Triangle, double Distance, double B, double C);

	internal static RetargetInputs Apply(RetargetInputs inputs, out int layered, CancellationToken ct)
	{
		layered = 0;
		if (inputs.Model.PmxPhysics is not { } physics) return inputs;
		var bones = inputs.Model.Bones.ToArray();
		SourceBone? Role(string role) => bones.FirstOrDefault(b => b.Name == "ValveBiped.Bip01_" + role);
		if (Role("L_Thigh") is not { } left || Role("R_Thigh") is not { } right || Role("L_Calf") is not { } knee) return inputs;
		var hip = (left.WorldOrigin + right.WorldOrigin) * .5;
		double thigh = hip.Z - knee.WorldOrigin.Z;
		if (thigh < 1e-3) return inputs;

		// A column is one chain of cloth links that starts near the hips.
		var column = Enumerable.Repeat(-1, bones.Length).ToArray();
		var roots = new List<int>();
		foreach (var bone in bones.Where(b => b.PmxMotion?.ClothTip is not null))
		{
			int root = bone.Index;
			for (int up = bones[root].ParentIndex; up >= 0 && bones[up].PmxMotion?.ClothTip is not null; up = bones[up].ParentIndex) root = up;
			if (Math.Abs(bones[root].WorldOrigin.Z - hip.Z) > .6 * thigh) continue;
			int at = roots.IndexOf(root);
			if (at < 0) { at = roots.Count; roots.Add(root); }
			column[bone.Index] = at;
		}
		if (roots.Count < 2) return inputs;

		var vertices = inputs.Geometry.Vertices.ToArray();
		var triangles = inputs.Geometry.Triangles;
		var main = new int[vertices.Length];
		var held = new double[vertices.Length];
		for (int v = 0; v < vertices.Length; v++)
		{
			main[v] = -1;
			double best = 0;
			foreach (var group in vertices[v].Influences().Where(w => column[w.BoneIndex] >= 0).GroupBy(w => column[w.BoneIndex]))
			{
				double weight = group.Sum(w => (double)w.Weight);
				held[v] += weight;
				if (weight > best) (best, main[v]) = (weight, group.Key);
			}
		}

		// Columns joined by their skin form one layer. Everything is sewn together at the waist, so only skin below the hips counts.
		var layer = Enumerable.Range(0, roots.Count).ToArray();
		int Find(int i) { while (layer[i] != i) i = layer[i] = layer[layer[i]]; return i; }
		bool Loose(int v) => main[v] >= 0 && held[v] > .9 && vertices[v].Position.Z < hip.Z - .1 * thigh;
		foreach (var t in triangles)
			if (Loose(t.A) && Loose(t.B) && Loose(t.C))
			{
				layer[Find(main[t.A])] = Find(main[t.B]);
				layer[Find(main[t.B])] = Find(main[t.C]);
			}
		if (Enumerable.Range(0, roots.Count).Select(Find).Distinct().Count() < 2) return inputs;

		var walls = Enumerable.Range(0, triangles.Count).Where(t => held[triangles[t].A] > .5 && held[triangles[t].B] > .5 && held[triangles[t].C] > .5).ToArray();
		var cells = new Dictionary<(int, int), List<int>>();
		double height = .1 * thigh;
		foreach (int t in walls)
		{
			var corners = Corners(t);
			int low = (int)Math.Floor(corners.Min(p => p.Z) / height), high = (int)Math.Floor(corners.Max(p => p.Z) / height);
			double first = Turn(corners[0]);
			var turns = corners.Select(p => first + Math.IEEERemainder(Turn(p) - first, 1)).ToArray();
			if (turns.Max() - turns.Min() > .4) continue; // Around the axis itself there is no outside.
			for (int s = (int)Math.Floor(turns.Min() * Sectors); s <= (int)Math.Floor(turns.Max() * Sectors); s++)
				for (int z = low; z <= high; z++)
				{
					var key = ((s % Sectors + Sectors) % Sectors, z);
					if (!cells.TryGetValue(key, out var list)) cells.Add(key, list = []);
					list.Add(t);
				}
		}

		// A narrow trim outside a wide layer is carried by it, and never leads what it lies on.
		var trimOf = Enumerable.Repeat(-1, roots.Count).ToArray();
		var hits = new Hit?[vertices.Length];
		var ring = Enumerable.Range(0, vertices.Length).Where(v => main[v] >= 0 && held[v] >= .5).ToLookup(v => Find(main[v]));
		var width = ring.ToDictionary(g => g.Key, g => g.Select(v => (int)Math.Floor(Turn(vertices[v].Position) * Sectors)).Distinct().Count());
		foreach (int trim in width.OrderByDescending(p => p.Value).ThenBy(p => p.Key).Select(p => p.Key))
		{
			ct.ThrowIfCancellationRequested();
			var host = ring[trim].Select(v => (Vertex: v, Hit: Along(v, -1))).Where(p => p.Hit is not null)
				.GroupBy(p => Find(main[triangles[p.Hit!.Value.Triangle].A])).OrderByDescending(g => g.Count()).FirstOrDefault();
			if (host is null || host.Count() < Resting * ring[trim].Count() || width[trim] * 2 > width[host.Key] || trimOf[host.Key] >= 0) continue;
			foreach (var (v, hit) in host) hits[v] = hit;
			for (int c = 0; c < roots.Count; c++)
				if (Find(c) == trim) trimOf[c] = host.Key;
		}

		// Straight out from the axis, the last other layer is the one that is seen.
		var behind = new Dictionary<(int Inner, int Outer), int>();
		var size = new int[roots.Count];
		for (int v = 0; v < vertices.Length; v++)
		{
			if ((v & 1023) == 0) ct.ThrowIfCancellationRequested();
			if (main[v] < 0 || held[v] < .5 || trimOf[main[v]] >= 0) continue;
			size[main[v]]++;
			if (Along(v, 1) is not { } hit) continue;
			hits[v] = hit;
			var key = (main[v], Find(main[triangles[hit.Triangle].A]));
			behind[key] = behind.GetValueOrDefault(key) + 1;
		}
		var follows = new int[roots.Count];
		for (int c = 0; c < roots.Count; c++)
		{
			var over = behind.Where(p => p.Key.Inner == c && width[p.Key.Outer] * 2 > width[Find(c)]).OrderByDescending(p => p.Value).FirstOrDefault();
			follows[c] = over.Value > Covered * Math.Max(1, size[c]) ? over.Key.Outer : -1;
		}
		// A layer that is itself led by another one cannot lead.
		for (int c = 0; c < roots.Count; c++)
			if (follows[c] >= 0 && Enumerable.Range(0, roots.Count).Count(o => Find(o) == follows[c] && follows[o] >= 0) * 2
				> Enumerable.Range(0, roots.Count).Count(o => Find(o) == follows[c])) follows[c] = -1;
		for (int c = 0; c < roots.Count; c++)
			if (trimOf[c] >= 0) follows[c] = trimOf[c];
		if (follows.All(f => f < 0)) return inputs;

		var source = inputs.Geometry.Vertices;
		bool Led(int bone) => column[bone] >= 0 && follows[column[bone]] >= 0;
		double Share(int v) => main[v] < 0 ? 0 : source[v].Influences().Where(w => Led(w.BoneIndex)).Sum(w => (double)w.Weight);
		var donors = Enumerable.Range(0, vertices.Length).Where(v => main[v] >= 0 && trimOf[main[v]] < 0 && hits[v] is { } h && follows[main[v]] == Find(main[triangles[h.Triangle].A])).ToArray();
		var led = Enumerable.Range(0, vertices.Length).Where(v => Share(v) > 0).ToLookup(v => trimOf[main[v]] >= 0);
		foreach (int v in led[false])
		{
			var mixed = Kept(v, out double open);
			if (source[v].Influences().All(w => !Led(w.BoneIndex) || trimOf[column[w.BoneIndex]] >= 0) && open < 1 - 1e-6)
			{
				// Cloth that only borrowed a little from a trim goes on without it.
				foreach (int bone in mixed.Keys.ToArray()) mixed[bone] /= 1 - open;
				Write(v, mixed);
				continue;
			}
			int from = v;
			if (!(hits[v] is { } own && follows[main[v]] == Find(main[triangles[own.Triangle].A])))
			{
				// Behind a slit the nearest covered spot of the same cloth decides.
				var near = donors.Where(d => Math.Abs(source[d].Position.Z - source[v].Position.Z) < height).ToArray();
				if (near.Length == 0) near = donors;
				if (near.Length == 0) continue;
				from = near.MinBy(d => Vec3.Distance(source[d].Position, source[v].Position));
			}
			Blend(mixed, hits[from]!.Value, open, source);
			Write(v, mixed);
		}

		// Trims come last, so that they take what the cloth below them ended up with.
		var worn = vertices.ToArray();
		foreach (var trim in led[true].GroupBy(v => Find(main[v])))
		{
			// Over a slit a trim takes the mean of what lies below it at that height, so the two sides do not pull it apart.
			var rows = new SortedDictionary<int, (double Lying, Dictionary<int, double> Mean)>();
			foreach (var row in trim.GroupBy(v => (int)Math.Floor(source[v].Position.Z / height)))
			{
				var lying = row.Where(v => hits[v] is not null).ToArray();
				if (lying.Length == 0) continue;
				var mean = new Dictionary<int, double>();
				foreach (int v in lying) Blend(mean, hits[v]!.Value, 1d / lying.Length, worn);
				rows.Add(row.Key, (Math.Min(1, 2d * lying.Length / row.Count()), mean));
			}
			foreach (int v in trim)
			{
				var mixed = Kept(v, out double open);
				double at = source[v].Position.Z / height - .5;
				int lower = rows.Keys.Where(k => k <= at).DefaultIfEmpty(rows.Keys.First()).Max();
				int upper = rows.Keys.Where(k => k >= at).DefaultIfEmpty(rows.Keys.Last()).Min();
				double up = upper > lower ? (at - lower) / (upper - lower) : 0;
				double close = hits[v] is null ? 0 : (1 - up) * rows[lower].Lying + up * rows[upper].Lying;
				if (hits[v] is { } spot) Blend(mixed, spot, open * close, worn);
				foreach (var (row, part) in new[] { (lower, 1 - up), (upper, up) })
					foreach (var (bone, weight) in rows[row].Mean)
						mixed[bone] = mixed.GetValueOrDefault(bone) + weight * part * open * (1 - close);
				Write(v, mixed);
			}
		}

		var gone = Enumerable.Range(0, bones.Length).Where(b => column[b] >= 0 && follows[column[b]] >= 0).ToHashSet();
		foreach (int b in gone) bones[b] = bones[b] with { Jiggle = null, PmxMotion = null };
		var bodies = physics.Bodies.Select(b => gone.Contains(b.Bone) && b.Mode != 0 ? b with { Bone = -1, Mask = 0 } : b).ToArray();
		bool Lost(int body) => (uint)body < bodies.Length && gone.Contains(physics.Bodies[body].Bone);
		layered = follows.Count(f => f >= 0);
		return inputs with
		{
			Model = inputs.Model with
			{
				Bones = bones,
				PmxPhysics = physics with
				{
					Bodies = bodies,
					Joints = physics.Joints.Where(j => !Lost(j.A) && !Lost(j.B)).ToArray(),
					ClothSeams = physics.ClothSeams.Where(s => !gone.Contains(s.A) && !gone.Contains(s.B)).ToArray(),
				},
			},
			Geometry = inputs.Geometry with { Vertices = vertices },
		};

		double Turn(Vec3 p) => Math.Atan2(p.X - hip.X, p.Y - hip.Y) / (2 * Math.PI);
		Vec3[] Corners(int t) => [vertices[triangles[t].A].Position, vertices[triangles[t].B].Position, vertices[triangles[t].C].Position];

		// What a vertex keeps: its own free cloth, and of the rest the part its led cloth does not replace.
		Dictionary<int, double> Kept(int v, out double open)
		{
			double share = Share(v) / held[v];
			var kept = new Dictionary<int, double>();
			foreach (var w in source[v].Influences())
				if (!Led(w.BoneIndex)) kept[w.BoneIndex] = kept.GetValueOrDefault(w.BoneIndex) + (column[w.BoneIndex] >= 0 ? w.Weight : w.Weight * (1 - share));
			open = 1 - kept.Values.Sum();
			return kept;
		}

		void Write(int v, Dictionary<int, double> mixed)
		{
			foreach (int bone in mixed.Keys.Where(b => Led(b) || mixed[b] < 1e-6).ToArray()) mixed.Remove(bone);
			vertices[v] = PmxClothStrips.Reduce(source[v], mixed);
		}

		void Blend(Dictionary<int, double> into, Hit hit, double part, IReadOnlyList<SourceVertex> skin)
		{
			var face = triangles[hit.Triangle];
			foreach (var (corner, share) in new[] { (face.A, 1 - hit.B - hit.C), (face.B, hit.B), (face.C, hit.C) })
				foreach (var w in skin[corner].Influences())
					into[w.BoneIndex] = into.GetValueOrDefault(w.BoneIndex) + w.Weight * share * part;
		}

		// Outwards the farthest other layer, inwards the nearest one.
		Hit? Along(int v, int side)
		{
			var p = inputs.Geometry.Vertices[v].Position;
			var way = new Vec3(p.X - hip.X, p.Y - hip.Y, 0);
			if (way.Length < 1e-3) return null;
			way = way.Normalized() * side;
			int own = Find(main[v]);
			Hit? best = null;
			var key = ((int)Math.Floor(((Turn(p) % 1 + 1) % 1) * Sectors) % Sectors, (int)Math.Floor(p.Z / height));
			if (!cells.TryGetValue(key, out var list)) return null;
			foreach (int t in list)
			{
				int other = main[triangles[t].A];
				if (Find(other) == own || trimOf[other] >= 0) continue;
				var c = Corners(t);
				Vec3 e1 = c[1] - c[0], e2 = c[2] - c[0], h = Vec3.Cross(way, e2);
				double det = Vec3.Dot(e1, h);
				if (Math.Abs(det) < 1e-9) continue;
				var s = p - c[0];
				double b = Vec3.Dot(s, h) / det;
				var q = Vec3.Cross(s, e1);
				double g = Vec3.Dot(way, q) / det, d = Vec3.Dot(e2, q) / det;
				if (b < 0 || g < 0 || b + g > 1 || d < 0 || d > .35 * thigh) continue;
				if (best is null || (d - best.Value.Distance) * side > 0) best = new(t, d, b, g);
			}
			return best;
		}
	}
}
