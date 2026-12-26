namespace HD2ModCore.Ias;

public sealed record IasNativeRoleInputs(string Model, string? Companion)
{
	/// <summary>用户在官方转换器 options 列表里选定的分支键；为 null 表示没选过。</summary>
	public string[]? Branches { get; init; }
	public bool RepairRepeatedSkinIndex { get; init; }
	public string? OrdinaryVariants { get; init; }
}

/// <summary>官方转换器 options 列表里的一项。<see cref="Conflicts"/> 是与它互斥的其它项的键。</summary>
public sealed record IasConversionOption(string Key, string Name, string[]? Conflicts = null)
{
	public string? GroupTitle { get; init; }
	public string? PreviewPath { get; init; }
	public string? Notes { get; init; }
	public string? ParentKey { get; init; }
	public bool Required { get; init; }
	public bool Exclusive { get; init; }
	public string? Unavailable { get; init; }
}

/// <summary>官方 2.0 客户端输入检查器对一个路径的分类：rig / ready / ordinary / model / unsupported。</summary>
public sealed record IasOfficialInput(string Path, string Kind, string? Detail = null)
{
	/// <summary>Kind 为 options 时官方给出的清单指纹和可选项。</summary>
	public string? Manifest { get; init; }
	public IasConversionOption[]? Options { get; init; }
}

/// <summary>转换前需要用户在官方 options 里选择时，worker 回传的内容（放在 <see cref="IasWorkerResponse.Value"/> 里）。</summary>
public sealed record IasOptionsRequest(string Reason, IasConversionOption[] Options);

/// <summary>官方客户端读出的画面组件状态。Variant 为 null 表示还没装；Package/Loader 是官方 LaunchPackageStatus/LoaderStatus 的名字。</summary>
public sealed record IasOfficialGraphics(string? Variant, bool Shader, bool Fog, bool Cape, string Package, string Loader);

public sealed record IasWorkerRequest(
	string Command, string GameRoot, string Components, string Library, string Backup,
	string Export, string Icon, string Version, string? Argument = null, bool Enabled = false)
{
	public bool IsolatedRead { get; init; }
	public IasOfflineUpdate? ConfirmedUpdate { get; init; }
	public IasNativeRoleInputs? NativeRole { get; init; }
	/// <summary>用于回归对照，保持安装包内的官方模型转换器原样运行。</summary>
	public bool DisableLegacyRoleAdaptation { get; init; }
	/// <summary><c>inspect-official-inputs</c> 要检查的路径。</summary>
	public string[]? InspectPaths { get; init; }
}

public enum IasWorkerErrorKind { ReShadeConflict, OptionsRequired }

public sealed record IasOfflineUpdate(string Version, string SourceDigest);

public sealed record IasWorkerResponse(bool Success, string? Value = null, string? Error = null,
	IasWorkerErrorKind? ErrorKind = null);

public sealed record IasArchiveOwner(string Id, string Name, bool Enabled, string[] Archives);

public enum IasDlssMode { Off, FrameGeneration, NeuralRendering }

public sealed record IasGraphicsState(bool ReShadeEnabled, IasDlssMode Dlss);

public interface IIasWorker
{
	Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken cancellationToken);
}

