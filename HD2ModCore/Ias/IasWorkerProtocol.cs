namespace HD2ModCore.Ias;

public sealed record IasNativeRoleInputs(string Model, string? Companion);

/// <summary>官方 2.0 客户端输入检查器对一个路径的分类：rig / ready / ordinary / model / unsupported。</summary>
public sealed record IasOfficialInput(string Path, string Kind, string? Detail = null);

public sealed record IasWorkerRequest(
	string Command, string GameRoot, string Components, string Library, string Backup,
	string Export, string Icon, string Version, string? Argument = null, bool Enabled = false)
{
	public bool IsolatedRead { get; init; }
	public IasNativeRoleInputs? NativeRole { get; init; }
	/// <summary><c>inspect-official-inputs</c> 要检查的路径。</summary>
	public string[]? InspectPaths { get; init; }
}

public enum IasWorkerErrorKind { ReShadeConflict }

public sealed record IasWorkerResponse(bool Success, string? Value = null, string? Error = null,
	IasWorkerErrorKind? ErrorKind = null);

public sealed record IasArchiveOwner(string Id, string Name, bool Enabled, string[] Archives);

public enum IasDlssMode { Off, FrameGeneration, NeuralRendering }

public sealed record IasGraphicsState(bool ReShadeEnabled, IasDlssMode Dlss);

public interface IIasWorker
{
	Task<IasWorkerResponse> RunAsync(IasWorkerRequest request, CancellationToken cancellationToken);
}

