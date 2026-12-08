using System.Text.Json;
using HD2ModCore.Infrastructure;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModCli.Regression;

internal static class RegressionLegs
{
	private enum Side { Other, Left, Right }
	private readonly record struct Texel(int U, int V) : IComparable<Texel>
	{
		public int CompareTo(Texel other) => U == other.U ? V.CompareTo(other.V) : U.CompareTo(other.U);
	}
	private readonly record struct Face(Texel A, Texel B, Texel C);
	private sealed record SourceFace(int Material, int A, int B, int C);
	private readonly record struct Match(bool SameSide, bool Pelvis);
	private sealed record Correspondence(Side Side, IReadOnlyCollection<int> Vertices, bool AllFoot, bool AnyFoot);
	private readonly record struct LateralAxis(Vec3 Center, Vec3 TowardLeft)
	{
		public static LateralAxis? From(Vec3? left, Vec3? right) => left is { } l && right is { } r && Vec3.Distance(l, r) > 1e-6
			? new((l + r) * 0.5, (l - r).Normalized()) : null;

		public Side GetSide(Vec3 point)
		{
			var offset = Vec3.Dot(point - Center, TowardLeft);
			return offset > 0.001 ? Side.Left : offset < -0.001 ? Side.Right : Side.Other;
		}
	}

	internal sealed record FootVertex(RegressionSurface Surface, int Index, string Side);

	public static (LegResult[] Legs, IReadOnlyList<FootVertex> Feet) Measure(SourceCharacter character, IReadOnlyList<RegressionSurface> surfaces,
		string modDirectory, bool flipSourceV)
	{
		var geometry = character.Geometry;
		var bones = character.Model.Bones.ToDictionary(bone => bone.Index);
		var sourceNames = geometry.Vertices.Select(vertex =>
		{
			var main = vertex.Influences().DefaultIfEmpty().MaxBy(weight => weight.Weight);
			return main.Weight > 0 ? bones.GetValueOrDefault(main.BoneIndex)?.Name : null;
		}).ToArray();
		var sides = sourceNames.Select(SourceSide).ToArray();
		var sourceAxis = LateralAxis.From(SourceJoint("L_Calf"), SourceJoint("R_Calf"));
		Vec3? SourceJoint(string name) => character.Model.Bones.FirstOrDefault(bone =>
			string.Equals(bone.Name, RegressionMetrics.ValvePrefix + name, StringComparison.OrdinalIgnoreCase))?.WorldBind.Origin;

		// Geometry moves during fitting and is compacted when it is split across
		// Units. UV topology survives both operations. Match within the exported
		// material where possible, and never infer a source side from output weights.
		using var report = JsonDocument.Parse(File.ReadAllText(VpkConversionReport.GetPath(modDirectory)));
		var origins = RegressionTextures.ReadOrigins(report.RootElement);
		var sourceMaterials = character.Model.MaterialPaths.Select((name, index) => (Name: Stem(name), Index: index))
			.ToLookup(item => item.Name, item => item.Index, StringComparer.OrdinalIgnoreCase);
		var surfaceMaterials = surfaces.Select(surface => origins[surface.Material].Where(origin => !origin.Placeholder)
			.SelectMany(origin => sourceMaterials[Stem(origin.Material)]).ToHashSet()).ToArray();
		var sourceUvs = geometry.Vertices.Select(vertex => new RegressionUv(vertex.U, flipSourceV ? 1 - vertex.V : vertex.V)).ToArray();
		var opposite = geometry.Vertices.Select(vertex => new RegressionUv(vertex.U, flipSourceV ? vertex.V : 1 - vertex.V)).ToArray();
		// The final Unit may have passed through a UV writer as well as the
		// format adapter. Establish the orientation with matching material/UV
		// triangles across the sample before using any vertex-level fallback.
		// The reference is the source's default outfit. A second, deliberately disabled skin
		// contributes no vertices to the default patch and must not double the denominator.
		var hidden = character.Model.VisibilityOptions.Where(o => !o.DefaultEnabled)
			.SelectMany(o => o.Materials).ToHashSet();
		if (OrientationHits(opposite) > OrientationHits(sourceUvs)) sourceUvs = opposite;
		var sourceFaces = new Dictionary<Face, List<SourceFace>>();
		var sourcePoints = new Dictionary<(int Material, Texel Uv), HashSet<int>>();
		var referenced = new HashSet<int>();
		foreach (var triangle in geometry.Triangles)
		{
			if (hidden.Contains(triangle.MaterialIndex)) continue;
			var corners = new[] { triangle.A, triangle.B, triangle.C };
			var key = Order(sourceUvs, corners);
			if (!sourceFaces.TryGetValue(key, out var faces)) sourceFaces.Add(key, faces = []);
			faces.Add(new(triangle.MaterialIndex, corners[0], corners[1], corners[2]));
			foreach (var index in corners)
			{
				referenced.Add(index);
				var point = (triangle.MaterialIndex, TilePoint(sourceUvs[index]));
				if (!sourcePoints.TryGetValue(point, out var indices)) sourcePoints.Add(point, indices = []);
				indices.Add(index);
			}
		}

		var matched = new Dictionary<int, Match>();
		var feet = new List<FootVertex>();
		var otherBones = new Dictionary<(Side Side, string Bone), HashSet<int>>();
		var targetSides = surfaces.Select(surface => surface.Rig).Distinct().ToDictionary(rig => rig,
			rig => rig.Rig.Bones.Select(bone => TargetSide(rig.Rig, bone.Index)).ToArray());
		foreach (var (surface, materials) in surfaces.Zip(surfaceMaterials))
		{
			var axis = LateralAxis.From(surface.Rig.Rig.Find("l_knee")?.WorldOrigin, surface.Rig.Rig.Find("r_knee")?.WorldOrigin);
			var candidates = new HashSet<int>?[surface.Vertices.Length];
			var fallback = new Dictionary<Texel, HashSet<int>>();
			var resolved = new Dictionary<(HashSet<int> Candidates, Side SpatialSide), Correspondence?>();
			var counted = new HashSet<(Correspondence Correspondence, string? Bone, bool SameSide)>();
			foreach (var triangle in surface.Faces)
			{
				var corners = new[] { triangle.A, triangle.B, triangle.C };
				var key = Order(surface.Uvs, corners);
				if (key.A == key.B || key.B == key.C || !sourceFaces.TryGetValue(key, out var faces)) continue;
				foreach (var face in faces)
				{
					if (materials.Count > 0 && !materials.Contains(face.Material)) continue;
					(candidates[corners[0]] ??= []).Add(face.A);
					(candidates[corners[1]] ??= []).Add(face.B);
					(candidates[corners[2]] ??= []).Add(face.C);
				}
			}

			for (var index = 0; index < surface.Vertices.Length; index++)
			{
				var indices = candidates[index];
				if (indices is null)
				{
					var key = TilePoint(surface.Uvs[index]);
					if (!fallback.TryGetValue(key, out indices))
					{
						fallback.Add(key, indices = []);
						foreach (var material in materials)
							if (sourcePoints.TryGetValue((material, key), out var points))
								indices.UnionWith(points);
					}
				}
				if (indices.Count == 0) continue;
				var vertex = surface.Vertices[index];
				var spatialSide = axis?.GetSide(vertex.Position) ?? Side.Other;
				var keySide = (indices, spatialSide);
				if (!resolved.TryGetValue(keySide, out var correspondence))
				{
					correspondence = Resolve(indices, spatialSide);
					resolved.Add(keySide, correspondence);
				}
				if (correspondence is not { } match) continue;
				var side = match.Side;
				var bone = Dominant(vertex);
				var same = bone.Slot >= 0 && targetSides[surface.Rig][bone.Slot] == side;
				if (counted.Add((match, bone.Bone, same)))
				{
					var pelvis = bone.Bone == "hips";
					foreach (var source in match.Vertices)
						matched[source] = matched.TryGetValue(source, out var previous)
							? new(previous.SameSide && same, previous.Pelvis || pelvis) : new(same, pelvis);
					if (!same)
					{
						var key = (side, bone.Bone ?? "(无)");
						if (!otherBones.TryGetValue(key, out var affected)) otherBones.Add(key, affected = []);
						affected.UnionWith(match.Vertices);
					}
				}
				var label = side == Side.Left ? "l" : "r";
				var ankle = surface.Rig.Rig.Find(label + "_foot");
				// Some shared UV islands cover both the calf and foot. In that
				// case the ankle plane disambiguates the foot-facing vertices.
				if (match.AllFoot || (match.AnyFoot && ankle is not null && vertex.Position.Z <= ankle.WorldOrigin.Z))
					feet.Add(new(surface, index, label));
			}
		}
		return ([Result(Side.Left, "L"), Result(Side.Right, "R")], feet);

		Correspondence? Resolve(HashSet<int> indices, Side spatialSide)
		{
			IReadOnlyCollection<int> corresponding = indices;
			var side = sides[indices.First()];
			if (indices.Any(source => sides[source] != side))
			{
				// Mirrored UV islands share the same texture coordinates. Bind
				// geometry resolves the side without consulting output weights.
				if (spatialSide == Side.Other || sourceAxis is not { } sourceLateral) return null;
				corresponding = indices.Where(source => sourceLateral.GetSide(geometry.Vertices[source].Position) == spatialSide).ToArray();
				if (corresponding.Count == 0 || corresponding.Any(source => sides[source] != spatialSide)) return null;
				side = spatialSide;
			}
			if (side == Side.Other) return null;
			var footVertices = corresponding.Count(source => IsSourceFoot(sourceNames[source]));
			return new(side, corresponding, footVertices == corresponding.Count, footVertices > 0);
		}

		LegResult Result(Side side, string label)
		{
			var rows = matched.Where(row => sides[row.Key] == side).Select(row => row.Value).ToArray();
			var sourceCount = referenced.Count(index => sides[index] == side);
			return new(label, rows.Length, rows.Count(row => row.SameSide),
				rows.Count(row => row.Pelvis), rows.Length == 0 ? "没有可对应的源腿部顶点" : null, sourceCount, rows.Length,
				otherBones.Where(row => row.Key.Side == side).OrderByDescending(row => row.Value.Count)
					.ToDictionary(row => row.Key.Bone, row => row.Value.Count));
		}

		int OrientationHits(RegressionUv[] uvs)
		{
			var keys = geometry.Triangles.Where(face => !hidden.Contains(face.MaterialIndex))
				.Select(face => (face.MaterialIndex, Key: Order(uvs, [face.A, face.B, face.C])))
				.Where(row => row.Key.A != row.Key.B && row.Key.B != row.Key.C).ToLookup(row => row.Key, row => row.MaterialIndex);
			return surfaces.Zip(surfaceMaterials).Sum(row => row.First.Faces.Count(face =>
			{
				var key = Order(row.First.Uvs, [face.A, face.B, face.C]);
				return row.Second.Count == 0 ? keys.Contains(key) : keys[key].Any(row.Second.Contains);
			}));
		}
	}

	internal static FinalInfluence Dominant(FinalVertex vertex) =>
		vertex.Influences.Where(influence => influence.Weight > 0).DefaultIfEmpty().MaxBy(influence => influence.Weight);

	private static Side SourceSide(string? name) => name?.StartsWith(RegressionMetrics.ValvePrefix, StringComparison.OrdinalIgnoreCase) == true
		? LegSide(name[RegressionMetrics.ValvePrefix.Length..].ToLowerInvariant(), source: true) : Side.Other;

	/// <summary>目标骨所属的腿：沿父链找到第一个左右腿骨，返回 "l"/"r"，不属于腿则 null。</summary>
	internal static string? TargetLegSide(HD2SourceMigration.Hd2Rig rig, int index) => TargetSide(rig, index) switch
	{
		Side.Left => "l", Side.Right => "r", _ => null
	};

	private static Side TargetSide(HD2SourceMigration.Hd2Rig rig, int index)
	{
		while (index >= 0 && index < rig.Bones.Count)
		{
			var bone = rig.Bones[index];
			var side = LegSide(bone.Name ?? "", source: false);
			if (side != Side.Other) return side;
			if (bone.ParentIndex >= index) break;
			index = bone.ParentIndex;
		}
		return Side.Other;
	}

	private static bool IsSourceFoot(string? name) => name is not null &&
		name[(RegressionMetrics.ValvePrefix.Length + 2)..].ToLowerInvariant() is "foot" or "toe" or "toe0";

	private static Side LegSide(string name, bool source)
	{
		if (name.Length < 3 || name[1] != '_') return Side.Other;
		var segment = name.AsSpan(2);
		var leg = source ? segment is "thigh" or "calf" or "foot" or "toe" or "toe0" or "thightwist" or "calftwist"
			: segment is "thigh" or "hip" or "leg" or "knee" or "foot" or "ball" or "toe" or "thigh_twist" or "calf_twist";
		return leg ? name[0] switch { 'l' => Side.Left, 'r' => Side.Right, _ => Side.Other } : Side.Other;
	}

	private static string Stem(string name) => Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(name));

	private static Texel Quantize(float u, float v) => new(
		(int)Math.Round((float)(Half)u * 16384), (int)Math.Round((float)(Half)v * 16384));

	private static Texel TilePoint(RegressionUv point) => Quantize(point.U - MathF.Floor(point.U), point.V - MathF.Floor(point.V));

	private static Face Order(RegressionUv[] uvs, int[] corners)
	{
		var u = MathF.Floor(corners.Min(index => uvs[index].U));
		var v = MathF.Floor(corners.Min(index => uvs[index].V));
		var keys = corners.Select(index => Quantize(uvs[index].U - u, uvs[index].V - v)).ToArray();
		Array.Sort(keys, corners);
		return new(keys[0], keys[1], keys[2]);
	}
}
