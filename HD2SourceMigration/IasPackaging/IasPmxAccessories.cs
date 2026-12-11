using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.IasPackaging;

internal sealed class IasPmxAccessories : IDisposable
{
	private sealed record Part(PmxAssetArchive Model, IasAccessoryMount Mount, int MaterialStart);
	private readonly Dictionary<BodyRegion, Part> parts = [];
	internal IReadOnlyList<EmbeddedCharacterArchive> Archives => parts.Values.Select(part => (EmbeddedCharacterArchive)part.Model).ToArray();
	internal IReadOnlyList<string> MaterialPaths => parts.Values.SelectMany(part => part.Model.Character.Model.MaterialPaths).ToArray();

	internal IasPmxAccessories(string path, PmxAssetArchive? character, IReadOnlyList<IasPmxAccessory> selections,
		IReadOnlyDictionary<BodyRegion, MeshGroup> groups, int materialStart)
	{
		if (selections.Count == 0)
			return;
		if (character is null)
			throw new InvalidDataException("PMX 配件只能和同包的 PMX 角色一起打包。");
		var eligible = PmxAssetArchive.ListModels(path).Except(PmxAssetArchive.ListCharacterModels(path), StringComparer.Ordinal).ToHashSet();
		try
		{
			foreach (var selection in selections)
			{
				var region = Mount(selection.Mount).Region;
				if (!eligible.Remove(selection.EntryPath))
					throw new InvalidDataException($"不是可用的独立 PMX 配件：{selection.EntryPath}");
				if (!groups.ContainsKey(region) || parts.ContainsKey(region))
					throw new InvalidDataException($"挂点 {selection.Mount} 对应部位缺失，或已经有一个配件开关。");
				var model = PmxAssetArchive.Open(path, selection.EntryPath);
				parts.Add(region, new(model, selection.Mount, materialStart));
				materialStart += model.Character.Model.MaterialPaths.Count;
			}
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	internal string? Name(BodyRegion region) => parts.TryGetValue(region, out var part)
		? Path.GetFileNameWithoutExtension(part.Model.ModelPath) : null;

	internal RetargetedMesh? WithAccessory(BodyRegion region, RetargetedMesh body, UnitTransformInfo avatar, double characterScale)
	{
		if (!parts.TryGetValue(region, out var part))
			return null;
		var (_, boneName) = Mount(part.Mount);
		uint hash = Hd2NameHash.Of(boneName);
		int index = avatar.NameHashes.ToList().IndexOf(hash);
		if (index < 0)
			throw new InvalidDataException($"找不到配件挂点骨 {boneName}。");
		var anchor = Hd2RigReader.FromHd2RowVector(avatar.Matrices[index].Values).Origin;
		var mesh = part.Model.Character.Geometry;
		if (mesh.Vertices.Count == 0 || mesh.Triangles.Count == 0)
			throw new InvalidDataException($"PMX 配件没有可挂载的网格：{part.Model.ModelPath}");
		double scale = .0254 * characterScale;
		// PMX faces -Y after import to Z-up. The player faces +Y.
		Vec3 Rotate(Vec3 point) => new(-point.X, -point.Y, point.Z);
		var low = new Vec3(mesh.Vertices.Min(v => -v.Position.X), mesh.Vertices.Min(v => -v.Position.Y), mesh.Vertices.Min(v => v.Position.Z));
		var high = new Vec3(mesh.Vertices.Max(v => -v.Position.X), mesh.Vertices.Max(v => -v.Position.Y), mesh.Vertices.Max(v => v.Position.Z));
		var center = (low + high) * .5;
		Vec3 origin;
		switch (part.Mount)
		{
			case IasAccessoryMount.Back:
			case IasAccessoryMount.Waist:
				var rise = part.Mount == IasAccessoryMount.Back ? Math.Clamp((high.Z - low.Z) * scale * .8, .08, .20) : 0;
				var top = anchor.Z + rise;
				var offsetZ = top - high.Z * scale;
				// Match depth at each overlapping height so the hem and shoulders cannot set the whole offset.
				var bodyBack = body.Vertices.Where(v => Math.Abs(v.Position.X - anchor.X) < .08).ToArray();
				double depth = double.PositiveInfinity;
				const int slices = 8;
				double step = (high.Z - low.Z) * scale / slices;
				for (int slice = 0; slice < slices; slice++)
				{
					double z = top - (slice + .5) * step;
					var back = bodyBack.Where(v => Math.Abs(v.Position.Z - z) < Math.Max(step, .025))
						.Select(v => v.Position.Y).DefaultIfEmpty(double.PositiveInfinity).Min();
					var front = mesh.Vertices.Where(v => Math.Abs(v.Position.Z * scale + offsetZ - z) <= step)
						.Select(v => -v.Position.Y * scale).DefaultIfEmpty(double.NegativeInfinity).Max();
					depth = Math.Min(depth, back - front);
				}
				if (!double.IsFinite(depth))
					depth = body.Vertices.Min(v => v.Position.Y) - high.Y * scale;
				origin = new(anchor.X - center.X * scale, depth - .002, offsetZ);
				break;
			case IasAccessoryMount.Head:
				origin = new(anchor.X - center.X * scale, anchor.Y - center.Y * scale,
					body.Vertices.Max(v => v.Position.Z) - low.Z * scale);
				break;
			default:
				origin = anchor - new Vec3(center.X, center.Y, high.Z) * scale;
				break;
		}

		var influence = new[] { new RetargetedInfluence(hash, 1) };
		var vertices = mesh.Vertices.Select(v => new RetargetedVertex(origin + Rotate(v.Position) * scale,
			Rotate(v.Normal), v.U, 1 - v.V, influence)).ToArray();
		var local = new RetargetedMesh(vertices, mesh.Triangles.GroupBy(t => t.MaterialIndex).Select(group =>
			new RetargetedSection(part.MaterialStart + group.Key, group.Select(t => (t.A, t.C, t.B)).ToArray())).ToArray());
		var normalized = UvTileNormalizer.Apply(local).Mesh;
		int offset = body.Vertices.Count;
		return new([.. body.Vertices, .. normalized.Vertices], [.. body.Sections, .. normalized.Sections.Select(section =>
			section with { Triangles = section.Triangles.Select(t => (t.A + offset, t.B + offset, t.C + offset)).ToArray() })]);
	}

	private static (BodyRegion Region, string Bone) Mount(IasAccessoryMount mount) => mount switch
	{
		IasAccessoryMount.Back => (BodyRegion.Chest, "chest"),
		IasAccessoryMount.Waist => (BodyRegion.Hips, "hips"),
		IasAccessoryMount.Head => (BodyRegion.Head, "head"),
		IasAccessoryMount.LeftHand => (BodyRegion.LeftArm, "l_hand"),
		IasAccessoryMount.RightHand => (BodyRegion.RightArm, "r_hand"),
		_ => throw new InvalidDataException($"无效的配件挂点：{mount}"),
	};

	public void Dispose()
	{
		foreach (var part in parts.Values)
			part.Model.Dispose();
	}
}
