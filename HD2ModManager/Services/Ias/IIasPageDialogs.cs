using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

public sealed record IasConfirmation(string Title, string Message, string ConfirmLabel, string? CheckBoxLabel = null,
    string CancelLabel = "")
{
    public string CancelLabel { get; init; } = CancelLabel.Length == 0 ? L.T("取消") : CancelLabel;
}

public interface IIasPageDialogs
{
    void EditModel(IIasPhysicsPreviewService service, string id, string name) { }
    void PreviewPhysics(IIasPhysicsPreviewService service, string id, string name);
    // null 表示取消；false 表示确认且未勾选。
    bool? Confirm(IasConfirmation confirmation);
    string[]? ChooseRebuildFiles(string format) => null;
    // 重新部署 IAS 引导包前选前置：mdl3Detected 为 false 时仍可选 MDL3 但会提醒；默认选 MDL3（检测到时）。
    // null 表示取消；true 用 MDL3 前置，false 用 IAS 自带前置。
    bool? ChooseBootstrapLoader(bool mdl3Detected) => null;
    // 对话框先打开、在里面异步加载候选（显示加载中）。null 表示取消；确认时返回勾选的全部候选（至少一个）。
    IReadOnlyList<IasLibraryCandidate>? ChooseLibraryMods(
        Func<CancellationToken, Task<IReadOnlyList<IasLibraryCandidate>>> loadCandidates, CancellationToken ct);
}
