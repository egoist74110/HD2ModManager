namespace HD2SourceMigration.IasPackaging;

public enum IasRigGender { Female, Male }

public enum IasPmxPhysicsTrial { Off, Contacts, Strips, Automatic }
public enum IasAccessoryMount { Back, Waist, Head, LeftHand, RightHand }
public sealed record IasPmxAccessory(string EntryPath, IasAccessoryMount Mount);

public sealed record IasPackagingOptions(string OutputDirectory, string GameDataDirectory)
{
	public string? GeneratorDirectory { get; init; }
	public string? AqSdkDirectory { get; init; }
	public string? TexconvPath { get; init; }
	public string? TextureEncodingDevice { get; init; }
	public string? Name { get; init; }
	public IasRigGender RigGender { get; init; } = IasRigGender.Female;
	public bool WithIasPhys { get; init; } = true;
	/// <summary>PMX 布料与身体逐节碰撞，防穿模最好但明显更耗性能。默认用轻量规则，裙子跟随大腿抬起。</summary>
	public bool FullPhysics { get; init; }
	public bool AutoIasPhysics { get; init; }
	/// <summary>手工指定摆动链的 JSON 文件，仅非 PMX 来源。</summary>
	public string? JiggleChainsPath { get; init; }
	/// <summary>按源网格名定义穿戴开关的 JSON。</summary>
	public string? MeshSwitchesPath { get; init; }
	/// <summary>分号分隔的源材质名，给它们补反向面。</summary>
	public string? TwoSidedMaterials { get; init; }
	// Standalone packaging keeps its existing behavior. The desktop app opts in per conversion.
	public bool AutoFitEquipment { get; init; } = true;
	/// <summary>实验：仅在配套护甲和头盔一起使用时，将刚性眼饰移至空闲胸甲。</summary>
	public bool UseSpareEyeSlot { get; init; }
	/// <summary>实验：为光翼复用没有差分的右臂，每个选项都保留右臂基础网格。</summary>
	public bool UseSpareWingSlot { get; init; }
	public IasPmxPhysicsTrial PmxPhysicsTrial { get; init; } = IasPmxPhysicsTrial.Automatic;
	public Guid? ModelId { get; init; }
	public string? BoneHashPath { get; init; }
	public string? L4d2Directory { get; init; }
	/// <summary>附加材质来源。按文件名升序叠加，同文件名取列表中的最后一份。</summary>
	public IReadOnlyList<string> MaterialVpkPaths { get; init; } = [];
	/// <summary>保留的 F4 差分编号，null 全选，空集合只输出默认外观。</summary>
	public IReadOnlySet<int>? IncludedVisibilityChoices { get; init; }
	/// <summary>自带开关的角色模型按部位配菜单；null 时按部位合并成开关。</summary>
	public IasPartMenuChooser? PartMenu { get; init; }
	// Diagnostic control only. Keep attachment assembly and the first look identical.
	internal int? PatchLooksPerSlot { get; init; }
	public string? ModelStem { get; init; }
	public IReadOnlyList<IasPmxAccessory> PmxAccessories { get; init; } = [];
	/// <summary>用户在物理调整窗口里圈出的区域，仅 PMX 来源。</summary>
	public IReadOnlyList<IasPhysicsRegion> PhysicsRegions { get; init; } = [];
	public string? BodyArchive { get; init; }
	public string? HelmetArchive { get; init; }
	public Action<string, TimeSpan>? RecordTiming { get; init; }
}

public sealed record IasPackagingTargets(IReadOnlyList<string> BodyArchives, IReadOnlyList<string> HelmetArchives);

public sealed record IasPackagingResult(
	string? MainModZip, string? CompanionZip, Guid? ModelId, string? Name,
	IReadOnlyList<string> Warnings, IReadOnlyList<string> Errors)
{
	public bool IsSuccess => MainModZip is not null && CompanionZip is not null && Errors.Count == 0;
	public IasAutoPhysicsResult? AutoPhysics { get; init; }
	public System.Text.Json.JsonElement? PreviewCapacity { get; init; }
	public IReadOnlyDictionary<int, string>? AdjustableVisibilityChoices { get; init; }
	public string? MissingSlotArchive { get; init; }
}

public sealed record IasAutoPhysicsResult(
	IReadOnlyList<AutoPhysics.AutoPhysicsPartResult> Added,
	IReadOnlyList<AutoPhysics.AutoPhysicsSkip> Skipped);
