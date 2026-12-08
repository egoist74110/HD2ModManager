namespace HD2SourceModel;

/// <summary>Source 来源的统一角色输入。骨架、绑定姿势和材质引用在 Model 中，蒙皮网格在 Geometry 中。</summary>
public sealed record SourceCharacter(SourceModelDocument Model, SourceGeometry Geometry, int Lod0VertexCount, bool UsedV7Stride)
{
	/// <summary>Authored dynamic bodies observed before the format adapter selects supported spring chains.</summary>
	public bool HasAuthoredPhysics { get; init; }

	public SourceRigReport RecognizeRig() => SourceRigRecognition.Analyze(Model, Geometry);

	public static SourceCharacter Read(ISourceAssetArchive archive, SourceModelFiles files)
	{
		var model = SourceModelReader.Read(archive.Read(files.Mdl));
		var vertices = SourceVertexReader.Read(archive.Read(files.Vvd), out _, out var lod0VertexCount);
		var indices = SourceIndexReader.Read(archive.Read(files.Vtx), out _, out var usedV7Stride);
		return new(model, SourceGeometryBuilder.Build(model, vertices, indices), lod0VertexCount, usedV7Stride);
	}
}
