namespace HD2SourceModel;

/// <summary>Source 来源的统一角色输入。骨架、绑定姿势和材质引用在 Model 中，蒙皮网格在 Geometry 中。</summary>
public sealed record SourceCharacter(SourceModelDocument Model, SourceGeometry Geometry, int Lod0VertexCount, bool UsedV7Stride)
{
	private static readonly string[] RequiredBones = ["Pelvis", "Spine", "Head1", "L_Thigh", "L_UpperArm"];

	/// <summary>Authored dynamic bodies observed before the format adapter selects supported spring chains.</summary>
	public bool HasAuthoredPhysics { get; init; }

	public static string? GetRigProblem(SourceModelDocument model)
	{
		var names = model.Bones.Select(bone => bone.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var missing = RequiredBones.Where(name => !names.Contains("ValveBiped.Bip01_" + name)).ToArray();
		return missing.Length == 0 ? null : $"骨架不是角色骨架，缺少 ValveBiped 骨骼：{string.Join("、", missing)}。";
	}

	public static SourceCharacter Read(ISourceAssetArchive archive, SourceModelFiles files)
	{
		var model = SourceModelReader.Read(archive.Read(files.Mdl));
		var vertices = SourceVertexReader.Read(archive.Read(files.Vvd), out _, out var lod0VertexCount);
		var indices = SourceIndexReader.Read(archive.Read(files.Vtx), out _, out var usedV7Stride);
		return new(model, SourceGeometryBuilder.Build(model, vertices, indices), lod0VertexCount, usedV7Stride);
	}
}
