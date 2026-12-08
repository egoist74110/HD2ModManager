namespace HD2SourceModel;

/// <summary>Foot skin near the selected ankle in source bind space (Z up, Source inches).</summary>
public sealed record SourceFootSupport(int VertexCount, Vec3 Contact)
{
	public double SoleZ => Contact.Z;
	public static SourceFootSupport? Measure(IReadOnlyList<SourceBone> bones, SourceGeometry geometry,
		int thighIndex, int kneeIndex, int footIndex)
	{
		var hip = bones[thighIndex].WorldOrigin;
		var knee = bones[kneeIndex].WorldOrigin;
		var ankle = bones[footIndex].WorldOrigin;
		if (!(hip.Z > knee.Z && knee.Z > ankle.Z)) return null;
		var shinLength = Vec3.Distance(knee, ankle);
		var footBones = new HashSet<int> { footIndex };
		var children = bones.ToLookup(b => b.ParentIndex);
		var pending = new Stack<int>();
		pending.Push(footIndex);
		while (pending.TryPop(out int parent))
			foreach (var child in children[parent])
				if (footBones.Add(child.Index)) pending.Push(child.Index);

		var points = new List<Vec3>();
		foreach (var v in geometry.Vertices)
		{
			if (v.Position.Z >= knee.Z || Vec3.Distance(v.Position, ankle) > shinLength) continue;
			double Weight(SourceVertexWeight weight) => footBones.Contains(weight.BoneIndex) ? weight.Weight : 0;
			if (Weight(v.Weight0) + Weight(v.Weight1) + Weight(v.Weight2) >= .5)
				points.Add(v.Position);
		}
		if (points.Count == 0) return null;
		points.Sort((a, b) => a.Z.CompareTo(b.Z));
		// A single stray weighted vertex should not set the scale of a whole character.
		return new(points.Count, points[(points.Count - 1) / 100]);
	}
}
