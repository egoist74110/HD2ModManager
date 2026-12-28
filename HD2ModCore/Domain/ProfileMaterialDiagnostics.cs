namespace HD2ModCore.Domain;

// Purpose: Represents transient winner-first Unit, Material and Texture diagnostics for one profile revision.
public enum ProfileMaterialDiagnosticKind
{
	MissingMaterial,
	MissingTexture,
	CurrentGameMaterialFallback,
	CurrentGameMaterialCandidate,
	NoEffectiveUnitConsumer,
	UnreachableResource
}

public sealed record ProfileMaterialDiagnostic(
	ModNodeId NodeId,
	AssetKey AssetKey,
	ProfileMaterialDiagnosticKind Kind,
	string Summary,
	string Detail,
	AssetKey? RelatedAssetKey = null)
{
	/// <summary>这个 Unit 的所有材质都不可用，而不是缺其中一项。</summary>
	public bool AllMaterialsMissing { get; init; }
}

public sealed record ProfileMaterialDiagnostics(
	ProfileId ProfileId,
	long ProfileRevision,
	DateTimeOffset BuiltUtc,
	IReadOnlyList<ProfileMaterialDiagnostic> Items,
	IReadOnlyList<CoreIssue> Issues);