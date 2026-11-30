using System.Numerics;

namespace HD2SourceMigration.AutoPhysics;

public enum PartCategory { LongHair, Skirt, CapeOrRibbon, Tail, Accessory, Chest, Veil, ShortHair, CoatHem }
public enum PartConfidence { High, NeedsConfirmation, Uncertain }
public enum CoverageStatus { Uncovered, Covered, Unknown }
public enum PhysicsConclusion { Available, PartiallyAvailable, AlreadyCovered, None, Conflict, Unsupported }

public sealed record AnalysisBone(int Index, string Name, int Parent, Vector3 Origin, uint? Hash = null);
public readonly record struct AnalysisWeight(int Bone, float Weight);
public sealed record AnalysisVertex(Vector3 Position, Vector3 Normal, IReadOnlyList<AnalysisWeight> Weights);
public readonly record struct AnalysisTriangle(int A, int B, int C);
public sealed record AnalysisMesh(int Lod, string Mesh, string Variant, IReadOnlyList<AnalysisVertex> Vertices,
	IReadOnlyList<AnalysisTriangle> Triangles);
public sealed record AnalysisUnit(string Asset, IReadOnlyList<AnalysisBone> Bones, IReadOnlyList<AnalysisMesh> Meshes);
public sealed record PartLod(int Lod, string Mesh, int Vertices,
	[property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<int> VertexIndices)
{
	[System.Text.Json.Serialization.JsonIgnore]
	public IReadOnlyList<int> FreeVertexIndices { get; init; } = VertexIndices;
}
public sealed record ExistingChain(string Source, string Name, IReadOnlyList<int> DrivenBones)
{
	internal string BindingSource { get; init; } = Source;
}
public sealed record ChainCoverage(string Source, string Name, CoverageStatus Status, IReadOnlyList<PartLod> Lods, string Reason)
{
	public IReadOnlyList<string> DrivenNodes { get; init; } = [];
	internal bool Generated { get; init; }
}
public sealed record PartCandidate(string Id, PartCategory Category, PartConfidence Confidence, string Reason,
	int AnchorIndex, string Anchor, IReadOnlyList<PartLod> Lods, string? Rejection,
	CoverageStatus Coverage = CoverageStatus.Uncovered, string? CoverageReason = null);
public sealed record PartSpacing(string Hair, string Veil, int Lod, float MinimumVertexDistance, float DistanceInSkeletonScales, bool Layered);
public sealed record RigMatch(int Rig, IReadOnlyList<string> MatchedBones, IReadOnlyList<string> BonesInOtherUnits,
	IReadOnlyList<string> UnassignedBones);
public sealed record AnalyzedUnit(string Asset, IReadOnlyList<PartCandidate> Parts, IReadOnlyList<ChainCoverage> Chains,
	string? Conflict, string? Unsupported = null, string? Slot = null)
{
	public IReadOnlyList<PartSpacing> HairVeilSpacing { get; init; } = [];
	public IReadOnlyList<RigMatch> RigMatches { get; init; } = [];
	public string? NativeSimulation { get; init; }
	internal PatchPhysicsInput? PatchInput { get; init; }
}
public sealed record AnalysisIssue(string Input, string Code, string Reason);
public sealed record ModPhysicsAnalysis(string Name, string Path, PhysicsConclusion Conclusion, string Reason,
	int AutomaticParts, int ConfirmationParts, bool HasUncertainParts, bool ConflictSkip,
	IReadOnlyList<AnalyzedUnit> Units, IReadOnlyList<AnalysisIssue> Issues,
	IReadOnlyList<ModPhysicsAnalysis> Options, bool AlternativeOptions = false)
{
	internal IReadOnlyList<string> RelatedBodyPatches { get; init; } = [];
}
