using HD2ModAdaptation.PatchReconstruction;
using HD2SourceMigration.IasConversion;
using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.IasPackaging;

/// <summary>部位菜单的实时预览：<paramref name="Pieces"/> 与模型网格一一对应，标出部位和源材质。</summary>
public sealed record IasPartPreview(IasFitModel Model, IReadOnlyList<(string Region, int Material)> Pieces)
{
	internal static IasPartPreview Build(IReadOnlyList<(string Region, RetargetedMesh Mesh)> parts,
		IReadOnlyDictionary<int, ulong> materialIds)
	{
		var meshes = new List<IasFitMesh>();
		var pieces = new List<(string, int)>();
		foreach (var (region, mesh) in parts)
			foreach (var material in mesh.Sections.GroupBy(section => section.SourceMaterialIndex))
			{
				var remap = new Dictionary<int, int>();
				var points = new List<HD2SourceModel.Vec3>();
				var uv = new List<(float, float)>();
				var indices = new List<int>();
				foreach (var (a, b, c) in material.SelectMany(section => section.Triangles))
				{
					Add(a);
					Add(b);
					Add(c);
				}
				if (indices.Count == 0) continue;
				meshes.Add(new(points.ToArray(), indices.ToArray())
				{
					MaterialId = materialIds.GetValueOrDefault(material.Key),
					TextureCoordinates = uv.ToArray()
				});
				pieces.Add((region, material.Key));

				void Add(int index)
				{
					if (!remap.TryGetValue(index, out var at))
					{
						remap.Add(index, at = points.Count);
						var vertex = mesh.Vertices[index];
						points.Add(vertex.Position);
						uv.Add((vertex.U, vertex.V));
					}
					indices.Add(at);
				}
			}
		var all = meshes.SelectMany(mesh => mesh.Points).ToArray();
		HD2SourceModel.Vec3 min = default, max = default;
		if (all.Length > 0)
		{
			min = new(all.Min(p => p.X), all.Min(p => p.Y), all.Min(p => p.Z));
			max = new(all.Max(p => p.X), all.Max(p => p.Y), all.Max(p => p.Z));
		}
		return new(new("", meshes, min, max), pieces);
	}

	/// <summary>读刚转换好的材质包，贴图解析走公共实现。读不出时退回纯色。</summary>
	internal async Task<IasPartPreview> WithTexturesAsync(string materialDirectory, GameDataPackageResolver resolver,
		CancellationToken cancellationToken)
	{
		var entries = new List<PatchTocEntry>();
		var scanner = new PatchTocScanner();
		foreach (var file in Directory.EnumerateFiles(materialDirectory, "*.patch_*")
			.Where(file => !Path.GetFileName(file).Contains(".gpu", StringComparison.Ordinal)
				&& !Path.GetFileName(file).Contains(".stream", StringComparison.Ordinal)))
			entries.AddRange(await scanner.ScanEntriesAsync(file, cancellationToken).ConfigureAwait(false));
		var model = await IasStandardConverter.WithPreviewTexturesAsync(Model, entries,
			IasMaterialResolver.CreateLookup(resolver), cancellationToken).ConfigureAwait(false);
		return this with { Model = model };
	}
}
