using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;
using System.Text.Json;

namespace HD2SourceMigration.IasConversion;

public sealed record IasPreviewSection(ulong MaterialId, int[] Indices);

public sealed record IasFitMesh(Vec3[] Points, int[] Indices)
{
    public IasPreviewSection[] PreviewSections { get; internal init; } = [];
	public string UnitId { get; internal init; } = "";
    public IasBodyPreview.ChestRegion Region { get; internal init; }
    public uint MaterialSlot { get; internal init; }
    public ulong MaterialId { get; internal init; }
    public (float U, float V)[] TextureCoordinates { get; internal init; } = [];
    internal int MeshIndex { get; init; }
    internal int SectionIndex { get; init; }
    internal int[] Faces { get; init; } = [];
    internal ChestPair Pair { get; init; } = new([]);
	internal double[] ChestMask { get; init; } = [];
	public double ChestInfluence(int index) => ChestMask.Length == 0 ? 0 : ChestMask[index];
	internal IasFitSkin? SkinData { get; init; }
}
public sealed record IasFitModel(string Name, IReadOnlyList<IasFitMesh> Meshes, Vec3 Min, Vec3 Max)
{
    public IReadOnlyDictionary<ulong,IasPreviewTexture> PreviewTextures { get; internal init; } = new Dictionary<ulong,IasPreviewTexture>();
    internal Dictionary<int,int[]> ShapePeers { get; init; } = [];
    public IEnumerable<int> LinkedPieces(int index) =>
        ShapePeers.TryGetValue(index, out var peers) ? peers : new[] { index };

	public double Height => Max.Z - Min.Z;
	public double Width => Max.X - Min.X;

	internal static IasFitModel Create(string name, List<IasFitMesh> meshes)
	{
		var points = meshes.SelectMany(mesh => mesh.Points);
		if (meshes.Count == 0) throw new InvalidDataException($"{name}没有可比较的可见网格。");
		var min = new Vec3(double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity);
		var max = min * -1;
		foreach (var p in points)
		{
			min = new(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
			max = new(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
		}
		return new(name, meshes, min, max);
	}
}

public sealed record IasFitKit(string Name, ulong Archive, IReadOnlyList<ulong> Units);
public sealed record IasFitSelection(IReadOnlySet<ulong> SourceUnits, IasFitKit Target);
public sealed record IasModelFit(IasFitModel Source, IasFitModel Reference)
{
	public IasFitMotion? Motion { get; init; }
	public string? MotionError { get; init; }
	public const double MinimumScale = 0.01;
	public const double MaximumScale = 100;
	public double? RecommendedScale => Source.Height > 0.0001 && Reference.Height / Source.Height is
		>= MinimumScale and <= MaximumScale ? Reference.Height / Source.Height : null;

	public static void ValidateScale(double scale)
	{
		if (!(scale is >= MinimumScale and <= MaximumScale))
			throw new ArgumentOutOfRangeException(nameof(scale), "模型倍率须在 1% 到 10000% 之间。");
	}

	internal static Mat4 ScaleBind(Mat4 m, double s) => s == 1 ? m : new(
		m.M11, m.M12, m.M13, m.M14 * s, m.M21, m.M22, m.M23, m.M24 * s,
		m.M31, m.M32, m.M33, m.M34 * s, m.M41, m.M42, m.M43, m.M44);
}

public sealed partial class IasStandardConverter
{
	public static async Task<IasFitModel> ReadGeneratedFitAsync(string directory, IReadOnlySet<ulong> visibleSlots, CancellationToken ct, string? gameData = null)
	{
		using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "manifest.json"), ct).ConfigureAwait(false));
		var defaults = manifest.RootElement.GetProperty("options").EnumerateArray()
			.SelectMany(group => group.GetProperty("include").EnumerateArray())
			.Select(folder => Path.Combine(directory, folder.GetString()!)).Prepend(directory);
		var active = new List<PatchTocEntry>();
		var units = new Dictionary<AssetKey, (PatchTocEntry Entry, IReadOnlyList<PatchTocEntry> Entries)>();
		foreach (var folder in defaults)
		foreach (var path in Directory.EnumerateFiles(folder, "*.patch_*").Where(path =>
			int.TryParse(Path.GetFileName(path).Split(".patch_").Last(), out _)).Order(StringComparer.Ordinal))
		{
			var entries = await scanner.ScanEntriesAsync(path, ct).ConfigureAwait(false);
			active.AddRange(entries);
			foreach (var entry in entries.Where(e => e.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId && visibleSlots.Contains(e.AssetKey.FileId)))
				units[entry.AssetKey] = (entry, entries);
		}
		var meshes = new List<IasFitMesh>();
		var reader = new PatchUnitMeshReader();
		foreach (var (entry, entries) in units.Values)
		{
			var unit = await reader.ReadPreviewAsync(entry, entries, ct).ConfigureAwait(false);
			if (!UnitSourceVisibilityClassifier.Classify(unit).IsHidden) AddSurface(unit.Model, meshes, ct);
		}
		return await WithPreviewTexturesAsync(IasFitModel.Create("生成后的普通 Mod", meshes), active,
            gameData == null ? null : IasMaterialResolver.CreateLookup(new GameDataPackageResolver(gameData)), ct).ConfigureAwait(false);
	}

	public static async Task<IasModelFit> ReadFitAsync(string source, string gameData,
		Func<IasEquipment, IReadOnlyCollection<ulong>, IasFitSelection> select, CancellationToken ct, bool includePoses = true)
	{
		var plans = IasPackageRoutes.Read(Path.Combine(source, "companion", "HD2IndependentRig"));
		var (patches, _) = await ReadPatchesAsync(Path.Combine(source, "main"), ct).ConfigureAwait(false);
		var units = new PatchUnitMeshReader();
		var resolver = new GameDataPackageResolver(gameData);
		var game = new GameDataUnitMeshReader(resolver);
		var profiles = includePoses ? ReadProfiles(Path.Combine(source, "companion", "HD2IndependentRig"), plans.Select(p => p.Equipment).ToArray()) : null;
		var left = new List<IasFitMesh>();
		var right = new List<IasFitMesh>();
		var names = new List<string>();
		foreach (var plan in plans)
		{
			var routes = plan.Base.Concat(plan.Groups.SelectMany(group => group.Options[0].Routes)).ToArray();
			var selection = select(plan.Equipment, routes.Select(route => route.Source).Distinct().ToArray());
			var ids = routes.Where(route => selection.SourceUnits.Contains(route.Source)).Select(route => route.Published).Distinct();
			var inputs = await ReadPublishedUnitsAsync(plan.Equipment, ids, patches, ct).ConfigureAwait(false);
			foreach (var (published, input) in inputs.Where(pair => !pair.Value.Hidden))
			{
				var unit = await units.ReadPreviewAsync(input.Entry, input.Patch.Entries, ct).ConfigureAwait(false);
				AddSurface(unit.Model, left, ct, profiles?[published], includePoses, previewMaterials: includePoses);
			}
			var target = selection.Target;
			names.Add(target.Name);
			foreach (var id in target.Units)
			{
				var model = await game.ReadAsync(target.Archive.ToString("x16"), new(PatchUnitMeshReader.UnitTypeId, id),
					cancellationToken: ct, options: UnitMeshReadOptions.Preview).ConfigureAwait(false);
				try { AddSurface(model.Model, right, ct, includeSkin: includePoses, previewMaterials: includePoses); }
				catch (InvalidDataException e) { throw new InvalidDataException($"原版 {target.Name}/{id:x16}: {e.Message}", e); }
			}
		}
		var fit = new IasModelFit(IasFitModel.Create("IAS 默认外观", left), IasFitModel.Create(string.Join(" / ", names), right));
		if (!includePoses) return fit;
        var lookup = IasMaterialResolver.CreateLookup(resolver);
        fit = fit with
        {
            Source = await WithPreviewTexturesAsync(fit.Source,patches.SelectMany(p=>p.Entries).ToArray(),lookup,ct).ConfigureAwait(false),
            Reference = await WithPreviewTexturesAsync(fit.Reference,[],lookup,ct).ConfigureAwait(false)
        };
		try { return fit with { Motion = await IasFitMotion.ReadAsync(resolver, ct).ConfigureAwait(false) }; }
		catch (Exception e) when (e is InvalidDataException or IOException or KeyNotFoundException)
		{ return fit with { MotionError = $"动作读取失败，显示绑定姿势。{e.Message}" }; }
	}

	public static async Task<IasFitModel> ReadFitReferenceAsync(string patch,
		Func<IReadOnlySet<ulong>, IReadOnlyList<IasFitKit>> select, CancellationToken ct, string? gameData = null)
	{
		var entries = await scanner.ScanEntriesAsync(patch, ct).ConfigureAwait(false);
		var units = entries.Where(e => e.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId).ToDictionary(e => e.AssetKey.FileId);
		var kits = select(units.Keys.ToHashSet());
		var reader = new PatchUnitMeshReader();
		var meshes = new List<IasFitMesh>();
		foreach (var id in kits.SelectMany(kit => kit.Units).Distinct().Where(units.ContainsKey))
		{
			var unit = await reader.ReadPreviewAsync(units[id], entries, ct).ConfigureAwait(false);
			if (!UnitSourceVisibilityClassifier.Classify(unit).IsHidden) AddSurface(unit.Model, meshes, ct);
		}
		return await WithPreviewTexturesAsync(IasFitModel.Create(string.Join(" / ", kits.Select(kit => kit.Name)), meshes), entries,
            gameData == null ? null : IasMaterialResolver.CreateLookup(new GameDataPackageResolver(gameData)), ct).ConfigureAwait(false);
	}

	internal static void AddSurface(UnitMeshModel model, List<IasFitMesh> surfaces, CancellationToken ct,
		IasRigProfile? profile = null, bool includeSkin = true, bool splitSections = false, bool equipment = false,
        bool previewMaterials = true)
	{
		var rig = includeSkin ? new IasFitRig(model.TransformInfo, profile) : null;
		var selected = model.RawMeshData.Where(raw => raw.LodIndex == 0);
		if (equipment && !selected.Any())
			selected = model.RawMeshData.Where(raw=>raw.LodIndex < 0).OrderByDescending(raw=>raw.Vertices.Count).Take(1);
		foreach (var mesh in selected)
		{
			ct.ThrowIfCancellationRequested();
			var info = model.Meshes.Single(item => item.Index == mesh.MeshInfoIndex);
			if (info.SemanticInfo.IsCullingBody) continue;
			var world = Hd2RigReader.FromHd2RowVector(model.TransformInfo.Matrices[(int)info.TransformIndex].Values);
			var points = new List<Vec3>();
            var uv = new List<(float U,float V)>();
			var skin = new List<IReadOnlyList<(int Slot, float Weight)>>();
			var indices = new List<int>();
            var sections = new List<IasPreviewSection>();
            ulong MaterialId(uint slot) => model.Materials.FirstOrDefault(m => m.SectionId == slot)?.MaterialId ?? 0;
			var hasWeights = includeSkin && mesh.Vertices.FirstOrDefault()?.Components.Any(c => c.Type == 7) == true;
			var rigid = new[] { ((int)info.TransformIndex, 1f) };
			foreach (var group in mesh.Sections.Zip(info.Sections).Select((s,i) => (s.First,s.Second,Section: splitSections ? i : 0,Layer: LilToonUnit.IsOverlay(info.Sections,i)))
                .Where(s => !s.Layer).GroupBy(s => (s.Second.GroupIndex,s.Section)))
			{
                int start = indices.Count;
                var triangles = group.SelectMany(s => s.First.Triangles).ToArray();
                var live = Enumerable.Range(0, triangles.Length).Where(i =>
                {
                    var f = triangles[i];
                    return f.A != f.B && f.B != f.C && f.A != f.C;
                }).ToArray();
                if (live.Length == 0) continue;
                var weights = hasWeights ? IasNativeMesh.ReadGroupWeights(mesh, model.BoneInfos.Single(b => b.Index == mesh.LodIndex),
                    group.Key.GroupIndex, live.Select(i => triangles[i]).ToArray(), model.TransformInfo.Matrices.Count) : null;
                var remap = new Dictionary<uint, int>();
                int[][] pieces = splitSections ? ConnectedFaces(triangles, live) : [live];
                foreach (var piece in pieces)
                {
                    foreach (var index in piece)
                    {
                        var face = triangles[index];
                        indices.Add(Vertex(face.A));
                        indices.Add(Vertex(face.B));
                        indices.Add(Vertex(face.C));
                    }
                    if (!splitSections) continue;
                    surfaces.Add(new(points.ToArray(), indices.ToArray())
                    {
                        SkinData = rig is null ? null : new(rig, skin.ToArray()),
                        MaterialSlot = info.Sections[group.Key.Section].MaterialSlotId,
                        MaterialId = MaterialId(info.Sections[group.Key.Section].MaterialSlotId),
                        TextureCoordinates = uv.Count == points.Count ? uv.ToArray() : [],
                        MeshIndex = mesh.MeshInfoIndex, SectionIndex = group.Key.Section, Faces = piece
                    });
                    points.Clear();
                    uv.Clear();
                    indices.Clear();
                    skin.Clear();
                    remap.Clear();
                }

                // Keep the solver's shared vertices and face order intact. Only the draw
                // calls need to know which of these triangles belong to each material.
                if (previewMaterials && !splitSections)
                {
                    int end = 0, next = 0;
                    foreach (var section in group)
                    {
                        end += section.First.Triangles.Count;
                        int first = next;
                        while (next < live.Length && live[next] < end) next++;
                        if (next > first)
                            sections.Add(new(MaterialId(section.Second.MaterialSlotId),
                                indices.GetRange(start+3*first,3*(next-first)).ToArray()));
                    }
                }

				int Vertex(uint i)
				{
					if (remap.TryGetValue(i, out var index)) return index;
					if (i >= mesh.Vertices.Count) throw new InvalidDataException($"网格 {mesh.MeshInfoIndex} 顶点 {i} 越界。");
					var field = IasNativeMesh.Component(mesh.Vertices[(int)i], 0);
					var pos = field.FloatValues;
					if (pos.Length < 3) throw new InvalidDataException($"网格 {mesh.MeshInfoIndex} 坐标解码失败 {string.Join(" ", model.StreamAbiResolution.Evidence)}");
					var point = world.TransformPoint(new(pos[0], pos[1], pos[2]));
					if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) || !double.IsFinite(point.Z))
						throw new InvalidDataException("模型包含无效的顶点坐标。");
					remap.Add(i, index = points.Count);
					points.Add(point);
                    if ((splitSections || previewMaterials) && mesh.Vertices[(int)i].Components.FirstOrDefault(c=>c.Type==4 && c.Index==0)?.FloatValues
                        is [var u,var v,..] && float.IsFinite(u) && float.IsFinite(v))
                        uv.Add((u,v)); // Final GPU UVs already use the same top-left origin as the DDS.
					if (includeSkin) skin.Add(weights is null ? rigid : weights[i]);
					return index;
				}
			}
            if (indices.Count > 0) surfaces.Add(new(points.ToArray(), indices.ToArray())
            {
                SkinData = rig is null ? null : new(rig, skin.ToArray()),
                TextureCoordinates = uv.Count == points.Count ? uv.ToArray() : [],
                PreviewSections = sections.ToArray()
            });
		}
	}

    // Preserve raw triangle ordinals, including gaps left by previously hidden pieces.
    internal static int[][] ConnectedFaces(UnitTriangleIndices[] triangles, int[] live)
    {
        var owners = new Dictionary<uint, int>();
        var parents = Enumerable.Range(0, triangles.Length).ToArray();
        int Root(int i)
        {
            while (parents[i] != i)
            {
                parents[i] = parents[parents[i]];
                i = parents[i];
            }
            return i;
        }
        void Link(uint vertex, int i)
        {
            if (owners.TryGetValue(vertex, out var other)) parents[Root(other)] = Root(i);
            else owners.Add(vertex, i);
        }
        foreach (var i in live)
        {
            var t = triangles[i];
            Link(t.A, i);
            Link(t.B, i);
            Link(t.C, i);
        }
        return live.GroupBy(Root).Select(g => g.ToArray()).ToArray();
    }
}
