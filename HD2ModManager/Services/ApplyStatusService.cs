using HD2ModCore.Domain;
using HD2ModCore.Localization;

namespace HD2ModManager.Services
{
    // 作用：保存最近一次 Profile 应用结果，供状态页展示部署闭环。
    public sealed class ApplyStatusService
    {
        public DateTimeOffset? LastAppliedUtc { get; private set; }
        public ApplyExecutionStatus? LastActivation { get; private set; }
        public ApplyResult? LastCoreResult => LastActivation?.CoreResult;

        public void Record(ApplyExecutionStatus result)
        {
            LastAppliedUtc = DateTimeOffset.UtcNow;
            LastActivation = result;
        }

        public string Summary
        {
            get
            {
                if (LastActivation == null) return L.T("尚未应用配置");
                var core = LastActivation.CoreResult;
                if (core == null) return LastActivation.Message;
                var errors = core.Issues.Count(i => i.Severity == CoreIssueSeverity.Error);
                var warnings = core.Issues.Count(i => i.Severity == CoreIssueSeverity.Warning);
                return L.F($"{(core.Success ? L.T("成功") : L.T("失败"))} · 操作 {core.Operations.Count} · 错误 {errors} · 警告 {warnings}");
            }
        }

        public IReadOnlyList<string> Details
        {
            get
            {
                var core = LastActivation?.CoreResult;
                if (core == null) return Array.Empty<string>();

                var methodGroups = core.Operations
                    .Where(o => o.Method != null)
                    .GroupBy(o => o.Method!.Value)
                    .Select(g => $"{g.Key}: {g.Count()}");
                var issues = core.Issues.Take(20).Select(i =>
                {
                    var path = string.IsNullOrWhiteSpace(i.FilePath) ? string.Empty : L.F($" | 路径: {i.FilePath}");
                    var exception = string.IsNullOrWhiteSpace(i.ExceptionMessage) ? string.Empty : L.F($" | 异常: {i.ExceptionMessage}");
                    return $"[{i.Severity}] {i.Code}: {L.Message(i.Message)}{path}{exception}";
                });
                return methodGroups.Concat(issues).ToList();
            }
        }
    }
}
