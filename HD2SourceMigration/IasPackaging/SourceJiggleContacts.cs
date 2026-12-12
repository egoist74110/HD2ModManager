using System.Numerics;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.AutoPhysics;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.IasPackaging;

/// <summary>Evidence for Source contacts, in the same bind space as snapshotNodes.</summary>
internal static class SourceJiggleContacts
{
	internal sealed record Capsule(string Start, string End, float Radius);

	private static readonly (string Start, string End)[] Axes =
	[
		("hips", "spine"), ("spine", "spine1"), ("spine1", "chest"),
		("chest", "neck"), ("neck", "head"), ("l_thigh", "l_knee"), ("r_thigh", "r_knee"),
		("l_clavicle", "l_shoulder"), ("r_clavicle", "r_shoulder")
	];

	internal static Capsule[] Fit(RetargetedMesh mesh, UnitTransformInfo transform)
	{
		var indices = transform.NameHashes.Select((hash, i) => (hash, i))
			.GroupBy(item => item.hash).Where(group => group.Count() == 1)
			.ToDictionary(group => group.Key, group => group.Single().i);
		var used = new HashSet<int>();
		foreach (var section in mesh.Sections.Where(s => !s.DefaultDisabled))
		foreach (var (a, b, c) in section.Triangles)
		{
			used.Add(a);
			used.Add(b);
			used.Add(c);
		}
		var result = new List<Capsule>();
		foreach (var (start, end) in Axes)
		{
			var parent = Hd2NameHash.Of(start);
			var child = Hd2NameHash.Of(end);
			if (!indices.TryGetValue(parent, out var a) || !indices.TryGetValue(child, out var b) ||
				!DescendsFrom(b, a) || !Origin(a, out var p) || !Origin(b, out var q)) continue;
			var span = Vector3.Distance(p, q);
			if (!float.IsFinite(span) || span <= 1e-4f) continue;
			var axis = (q - p) / span;
			var u = Vector3.Normalize(Vector3.Cross(axis, Math.Abs(axis.Z) < .8f ? Vector3.UnitZ : Vector3.UnitX));
			var v = Vector3.Cross(axis, u);
			var radii = new HashSet<Vector3>();
			var sectors = new HashSet<int>();
			foreach (var index in used)
			{
				var vertex = mesh.Vertices[index];
				// Reject suspended geometry and weights from adjacent limbs.
				float weight = 0;
				foreach (var influence in vertex.Influences)
					if (influence.BoneHash == parent || influence.BoneHash == child)
						weight += influence.Weight;
				if (!(weight >= .85f && weight <= 1.001f)) continue;
				var position = vertex.Position;
				var offset = new Vector3((float)position.X, (float)position.Y, (float)position.Z) - p;
				var height = Vector3.Dot(offset, axis);
				if (!(height >= 0 && height <= span)) continue;
				var radial = offset - axis * height;
				if (radial.LengthSquared() <= 1e-10f) continue;
				var angle = MathF.Atan2(Vector3.Dot(radial, v), Vector3.Dot(radial, u));
				sectors.Add((int)MathF.Floor(angle * (4 / MathF.PI)) & 7);
				radii.Add(offset);
			}
			// A single flap or duplicate seam is not evidence for the body around the axis.
			if (radii.Count < 12 || sectors.Count < 6) continue;
			var distances = radii.Select(offset => BodyCollision.DistanceToSegment(offset, Vector3.Zero, q - p)).ToArray();
			var radius = Math.Min(span, .8f * BodyCollision.Percentile(distances, .25f));
			if (float.IsFinite(radius) && radius > 1e-4f) result.Add(new(start, end, radius));
		}
		return result.ToArray();

		bool Origin(int index, out Vector3 origin)
		{
			origin = default;
			if (index >= transform.Matrices.Count || transform.Matrices[index].Values is not { Count: >= 15 } m)
				return false;
			origin = new(m[12], m[13], m[14]);
			return true;
		}

		bool DescendsFrom(int node, int parent)
		{
			for (var depth = 0; depth < transform.Entries.Count && node < transform.Entries.Count; depth++)
			{
				var entry = transform.Entries[node];
				if (entry.Increment == 0 || entry.ParentIndex == node) break;
				node = entry.ParentIndex;
				if (node == parent) return true;
			}
			return false;
		}
	}
}
