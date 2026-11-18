namespace HD2ModCore.Domain;

/// <summary>
/// 溯源文档 Schema 常量。
/// </summary>
public static class ModProvenanceSchema
{
	public const string Current = "hd2mod.provenance/1";
}

/// <summary>
/// 某个来源条目在当前产物中的参与状态。
/// </summary>
public static class ModProvenanceParticipation
{
	/// <summary>当前产物实际包含或依赖该来源的资产。</summary>
	public const string Active = "active";

	/// <summary>历史上曾导入或参与构建，但在后续重构建、拆件筛选或重打包中已退出当前产物。</summary>
	public const string Historical = "historical";
}

/// <summary>
/// 来源字段的证据等级（开放字符串常量，按可信度定义优先级权重）。
/// </summary>
public static class ModProvenanceEvidence
{
	public const string VerifiedRemote = "verified_remote";
	public const string FileDeclared = "file_declared";
	public const string WorkshopPath = "workshop_path";
	public const string Inherited = "inherited";
	public const string UnverifiedFilenameCandidate = "unverified_filename_candidate";
	public const string Unknown = "unknown";

	public static int WeightOf(string? evidence)
	{
		if (string.IsNullOrWhiteSpace(evidence))
			return 0;
		return evidence.Trim().ToLowerInvariant() switch
		{
			VerifiedRemote => 5,
			FileDeclared => 4,
			WorkshopPath => 3,
			Inherited => 2,
			UnverifiedFilenameCandidate => 1,
			_ => 0,
		};
	}

	public static string DescribeShort(string? evidence)
	{
		if (string.IsNullOrWhiteSpace(evidence))
			return string.Empty;
		return evidence.Trim().ToLowerInvariant() switch
		{
			VerifiedRemote => "已联网核验",
			FileDeclared => "文件声明",
			WorkshopPath => "创意工坊路径",
			Inherited => "上游继承",
			UnverifiedFilenameCandidate => "文件名推测（未验证）",
			_ => string.Empty,
		};
	}
}

/// <summary>
/// 来源游戏生态标识（预留 GMod 及其他来源扩展）。
/// </summary>
public static class ModProvenanceGame
{
	public const string L4d2 = "l4d2";
	public const string Hd2 = "hd2";
	public const string Gmod = "gmod";
	public const string Unknown = "unknown";

	public static string DisplayName(string? sourceGame)
	{
		if (string.IsNullOrWhiteSpace(sourceGame))
			return "未知";
		return sourceGame.Trim().ToLowerInvariant() switch
		{
			L4d2 => "Left 4 Dead 2",
			Hd2 => "Helldivers 2",
			Gmod => "Garry's Mod",
			_ => sourceGame.Trim(),
		};
	}
}

/// <summary>
/// 来源包格式类型标识（与具体目标转换格式解耦，预留 HD2IAS 与 GMod 扩展）。
/// </summary>
public static class ModProvenanceSourceKind
{
	public const string L4d2Vpk = "l4d2_vpk";
	public const string Hd2Patch = "hd2_patch";
	public const string Hd2Sectional = "hd2_sectional";
	public const string Hd2Ias = "hd2_ias";
	public const string GmodGma = "gmod_gma";
	public const string GmodFolder = "gmod_folder";
	public const string Unknown = "unknown";
}

/// <summary>
/// 来源文件在组合产物中承担的角色。
/// </summary>
public static class ModProvenanceRole
{
	public const string Model = "model";
	public const string Material = "material";
	public const string ComponentSwitch = "component_switch";
	public const string Patch = "patch";
	public const string Mixed = "mixed";

	public static string DisplayName(string? role)
	{
		if (string.IsNullOrWhiteSpace(role))
			return "资源";
		return role.Trim().ToLowerInvariant() switch
		{
			Model => "模型主体",
			Material => "材质包",
			ComponentSwitch => "组件开关",
			Patch => "补丁资源",
			Mixed => "综合资源",
			_ => role.Trim(),
		};
	}
}

/// <summary>
/// 作者身份角色区分（文件内声明作者 vs 平台上传者）。
/// </summary>
public static class ModProvenanceAuthorRole
{
	public const string AuthorDeclared = "author_declared";
	public const string WorkshopUploader = "workshop_uploader";
	public const string Unknown = "unknown";
}

/// <summary>
/// 转换与派生操作标识。
/// </summary>
public static class ModProvenanceOperation
{
	public const string L4d2VpkImport = "l4d2_vpk_import";
	public const string VpkRebuild = "vpk_rebuild";
	public const string LegacyToSectional = "legacy_to_sectional";
	public const string SectionalRebuild = "sectional_rebuild";
	public const string CustomModelConvert = "custom_model_convert";
	public const string CustomModelSectional = "custom_model_sectional";
	public const string CloneVariant = "clone_variant";
	public const string FamilyMerge = "family_merge";
	public const string HelmetToArmorMerge = "helmet_to_armor_merge";
	public const string CrossArmorTransfer = "cross_armor_transfer";
	public const string SameKeyReconstruction = "same_key_reconstruction";
	public const string ArmorNormalization = "armor_normalization";
	public const string PatchRepackage = "patch_repackage";
	public const string MaterialSplit = "material_split";
	public const string MaterialMerge = "material_merge";
	public const string H2IasConvert = "hd2_ias_convert";
	public const string GmodImport = "gmod_import";

	public static bool IsRepeatableRebuild(string? operation)
		=> string.Equals(operation, VpkRebuild, StringComparison.OrdinalIgnoreCase)
			|| string.Equals(operation, SectionalRebuild, StringComparison.OrdinalIgnoreCase);

	public static string DisplayName(string? operation)
	{
		if (string.IsNullOrWhiteSpace(operation))
			return "转换处理";
		return operation.Trim().ToLowerInvariant() switch
		{
			L4d2VpkImport => "L4D2 VPK 导入转换",
			VpkRebuild => "从来源 VPK 重构建",
			LegacyToSectional => "普通 Mod 转 Sectional 分件模组",
			SectionalRebuild => "Sectional 分件重构建",
			CustomModelConvert => "生成自定义素体",
			CustomModelSectional => "生成分件自定义素体",
			CloneVariant => "复制为独立命名空间变体",
			FamilyMerge => "同族模型与材质归拢",
			HelmetToArmorMerge => "头盔合并至护甲",
			CrossArmorTransfer => "跨护甲模型迁移",
			SameKeyReconstruction => "同 ID 兼容性升级重构",
			ArmorNormalization => "护甲标准承载规整",
			PatchRepackage => "多源 Patch 资源重打包",
			MaterialSplit => "拆分内嵌材质与模型",
			MaterialMerge => "合并外部材质包",
			H2IasConvert => "IAS 格式兼容转换",
			GmodImport => "Garry's Mod 资源导入转换",
			_ => operation.Trim(),
		};
	}
}

/// <summary>
/// 单条原始来源记录。
/// </summary>
public sealed record ProvenanceSourceRecord(
	string SourceId,
	string Participation = ModProvenanceParticipation.Active,
	DateTimeOffset? DeactivatedUtc = null,
	string? DeactivatedReason = null,
	string SourceGame = ModProvenanceGame.Unknown,
	string SourceKind = ModProvenanceSourceKind.Unknown,
	string Role = ModProvenanceRole.Mixed,
	string? OriginalFileName = null,
	long? ByteLength = null,
	string? Sha256 = null,
	string? OriginalTitle = null,
	string TitleEvidence = ModProvenanceEvidence.Unknown,
	string? OriginalAuthor = null,
	string AuthorRole = ModProvenanceAuthorRole.Unknown,
	string? AuthorSteamId = null,
	string AuthorEvidence = ModProvenanceEvidence.Unknown,
	string? OriginalVersion = null,
	string? Platform = null,
	string? WorkshopId = null,
	string WorkshopEvidence = ModProvenanceEvidence.Unknown,
	string? CandidateWorkshopId = null,
	string? SourceUrl = null,
	string UrlEvidence = ModProvenanceEvidence.Unknown,
	string? LicenseNotes = null,
	DateTimeOffset FirstSeenUtc = default)
{
	[System.Text.Json.Serialization.JsonIgnore]
	public bool IsActive => !string.Equals(Participation, ModProvenanceParticipation.Historical, StringComparison.OrdinalIgnoreCase);

	[System.Text.Json.Serialization.JsonIgnore]
	public string DisplayTitle
		=> !string.IsNullOrWhiteSpace(OriginalTitle)
			? OriginalTitle!
			: !string.IsNullOrWhiteSpace(OriginalFileName)
				? OriginalFileName!
				: SourceId;
}

/// <summary>
/// 单条转换、重构建或派生操作记录。
/// </summary>
public sealed record ProvenanceStepRecord(
	int StepIndex,
	string Operation,
	string ToolName,
	string? ToolVersion,
	string? Contributor,
	string? Summary,
	IReadOnlyList<string> ActiveSourceIds,
	DateTimeOffset FirstExecutedUtc,
	DateTimeOffset LastExecutedUtc,
	int RunCount = 1);

/// <summary>
/// 存储在每个 Mod 节点根目录下的 <c>.hd2modmanager-provenance.json</c> 完整文档。
/// </summary>
public sealed record ModProvenanceDocument(
	string Schema,
	DateTimeOffset UpdatedUtc,
	IReadOnlyList<ProvenanceSourceRecord> Sources,
	IReadOnlyList<ProvenanceStepRecord> Steps)
{
	public static ModProvenanceDocument Empty { get; } = new(
		ModProvenanceSchema.Current,
		DateTimeOffset.MinValue,
		Array.Empty<ProvenanceSourceRecord>(),
		Array.Empty<ProvenanceStepRecord>());

	[System.Text.Json.Serialization.JsonIgnore]
	public IReadOnlyList<ProvenanceSourceRecord> ActiveSources
		=> Sources.Where(source => source.IsActive).ToArray();

	[System.Text.Json.Serialization.JsonIgnore]
	public IReadOnlyList<ProvenanceSourceRecord> HistoricalSources
		=> Sources.Where(source => !source.IsActive).ToArray();

	/// <summary>
	/// 是否包含可导出或可展示的有效溯源内容（至少 1 条当前有效来源，或至少 1 条转换/派生记录）。
	/// 纯未知且未经任何跨游戏/派生处理的普通补丁包为 <c>false</c>，不生成空白署名文件。
	/// </summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public bool HasExportableAttribution
		=> Sources.Any(source => source.IsActive) || Steps.Count > 0;
}
