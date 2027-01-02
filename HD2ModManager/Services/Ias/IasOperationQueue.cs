using HD2ModCore.Ias;
using HD2ModCore.Localization;

namespace HD2ModManager.Services.Ias;

// Shell-owned. Queue mutations and task projections run on the UI context.
public sealed class IasOperationQueue(BackgroundTaskService tasks, IIasModuleService service)
{
    private static string ClosingReason => L.T("因关闭管理器取消");
    private readonly List<IasQueuedOperation> _waiting = [];
    private int _pauseCount;

    // 阶段名写进日志和报告时保持中文，只在提示里翻译。
    private static string StageText(string stage) => stage switch
    {
        "分配底子" => L.T("分配底子"),
        "打包角色" => L.T("打包角色"),
        "恢复检查" => L.T("恢复检查"),
        "导入模组库" => L.T("导入模组库"),
        "写模组库" => L.T("写模组库"),
        "部署到游戏" => L.T("部署到游戏"),
        "登记角色" => L.T("登记角色"),
        "官方转换与启用" => L.T("官方转换与启用"),
        "刷新管理器模组库" => L.T("刷新管理器模组库"),
        "查找可用 IAS 底子" => L.T("查找可用 IAS 底子"),
        "检查本机 IAS 组件" => L.T("检查本机 IAS 组件"),
        "获取 AQ SDK" => L.T("获取 AQ SDK"),
        "记录拖入源" => L.T("记录拖入源"),
        "识别与解包拖入文件" => L.T("识别与解包拖入文件"),
        "锁外准备 IAS 主包与配套包" => L.T("锁外准备 IAS 主包与配套包"),
        "锁外转换普通 Mod" => L.T("锁外转换普通 Mod"),
        "锁内复核转换源" => L.T("锁内复核转换源"),
        "IAS 处理（含官方步骤）" => L.T("IAS 处理（含官方步骤）"),
        "规划 IAS VPK 主体组" => L.T("规划 IAS VPK 主体组"),
        "拍快照" => L.T("拍快照"),
        "收尾" => L.T("收尾"),
        _ => stage
    };

    public IasQueuedOperation? Current { get; private set; }
    public IReadOnlyList<IasQueuedOperation> Waiting => _waiting.ToArray();
    public bool HasWaiting => _waiting.Count > 0;
    public bool HasWork => Current is not null || HasWaiting;
    public bool IsPaused => _pauseCount > 0;
    public bool IsStopping { get; private set; }
    public event EventHandler? Changed;
    public event Action<IasOperationResult>? ResultPublished;

    public bool Contains(string[] keys) =>
        Current?.Keys.Intersect(keys, StringComparer.OrdinalIgnoreCase).Any() == true ||
        _waiting.Any(item => item.Keys.Intersect(keys, StringComparer.OrdinalIgnoreCase).Any());

    public Task Enqueue(string operation, string name, string[] keys,
        Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute)
        => Enqueue(operation, name, keys, execute, requiresClosedGame: true);

    internal Task EnqueueInstallerDownload(string key,
        Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute)
        => Enqueue(L.T("下载安装 IAS"), L.T("官方安装器"), [key], execute, requiresClosedGame: false);

    private Task Enqueue(string operation, string name, string[] keys,
        Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute, bool requiresClosedGame)
    {
        if (IsStopping || Contains(keys)) return Task.CompletedTask;
        var task = tasks.Enqueue(BackgroundTaskKind.IasOperation, L.F($"{operation}：{name}"),
            origin: "IAS", presentation: BackgroundTaskPresentation.Foreground);
        var item = new IasQueuedOperation(operation, name, task, keys, execute, requiresClosedGame);
        _waiting.Add(item);
        task.PropertyChanged += OnWaitingTaskChanged;
        Changed?.Invoke(this, EventArgs.Empty);
        _ = DrainAsync();
        return item.Completion.Task;
    }

    public void Pause() => _pauseCount++;

    public void Resume()
    {
        if (--_pauseCount != 0) return;
        Changed?.Invoke(this, EventArgs.Empty);
        _ = DrainAsync();
    }

    public Task StopAsync()
    {
        if (!IsStopping)
        {
            IsStopping = true;
            foreach (var item in _waiting.ToArray()) item.Task.Cancel(ClosingReason);
            Current?.Task.Cancel(ClosingReason);
            Changed?.Invoke(this, EventArgs.Empty);
        }
        return Current?.Completion.Task ?? Task.CompletedTask;
    }

    private void OnWaitingTaskChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BackgroundTaskItem.Status) ||
            sender is not BackgroundTaskItem { Status: BackgroundTaskStatus.Canceled } task) return;
        var item = _waiting.Single(item => ReferenceEquals(item.Task, task));
        RemoveWaiting(item);
        Changed?.Invoke(this, EventArgs.Empty);
        item.Completion.TrySetResult();
    }

    private void RemoveWaiting(IasQueuedOperation item)
    {
        _waiting.Remove(item);
        item.Task.PropertyChanged -= OnWaitingTaskChanged;
    }

    private async Task DrainAsync()
    {
        while (!IsStopping && !IsPaused && Current is null && _waiting.Count > 0)
        {
            var item = _waiting[0];
            RemoveWaiting(item);
            Current = item;
            var task = item.Task;
            var token = task.CancellationToken;
            task.MarkRunning(L.T("正在处理…"));
            Changed?.Invoke(this, EventArgs.Empty);
            // Check again on delivery in case queued dispatcher callbacks arrive together.
            var publishProgress = new IasOperationProgress(value =>
            {
                if (task.Status != BackgroundTaskStatus.Running || token.IsCancellationRequested) return;
                task.UpdateStage(string.IsNullOrWhiteSpace(value.Detail) ? value.Title : $"{value.Title} · {value.Detail}");
                task.UpdateProgress(value.Percent is double percent && double.IsFinite(percent) ? percent / 100 : null);
            });
            var dispatchProgress = (IProgress<IasPageProgress>)new Progress<IasPageProgress>(publishProgress.Report);
            var progress = new IasOperationProgress(dispatchProgress.Report);
            IasOperationResult? result = null;
            try
            {
                token.ThrowIfCancellationRequested();
                if (item.RequiresClosedGame && service.IsGameRunning()) throw new IasGameRunningException();
                result = await item.Execute(progress, token);
                if (result.ReportPath is { } report)
                {
                    task.SetOutputArtifacts(null, report);
                    if (result.FailureStage is { } stage)
                        task.SetSuggestedAction(L.F($"失败阶段：{StageText(stage)}。打开本地报告查看错误和底子分配记录，调整后重试。"));
                }
                if (result.Success) task.MarkCompleted(result.Message);
                else task.MarkFailed(result.Message);
            }
            catch (OperationCanceledException exception) when (token.IsCancellationRequested || exception.CancellationToken == token)
            {
                task.MarkCanceled(token.IsCancellationRequested ? L.T("已取消") : exception.Message);
            }
            catch (Exception exception)
            {
                result = new(false, L.F($"{item.Operation}失败：{exception.Message}"), [])
                {
                    DownloadFailed = IasDownloadFailure.Is(exception)
                };
                task.MarkFailed(result.Message);
            }
            finally
            {
                Current = null;
                try
                {
                    if (result is not null) ResultPublished?.Invoke(result);
                    Changed?.Invoke(this, EventArgs.Empty);
                }
                finally { item.Completion.TrySetResult(); }
            }
        }
    }
}

public sealed class IasQueuedOperation
{
    internal IasQueuedOperation(string operation, string name, BackgroundTaskItem task, string[] keys,
        Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> execute, bool requiresClosedGame)
    {
        Operation = operation;
        Name = name;
        Task = task;
        Keys = keys;
        Execute = execute;
        RequiresClosedGame = requiresClosedGame;
    }

    public string Operation { get; }
    public string Name { get; }
    public BackgroundTaskItem Task { get; }
    internal string[] Keys { get; }
    internal bool RequiresClosedGame { get; }
    internal Func<IProgress<IasPageProgress>, CancellationToken, Task<IasOperationResult>> Execute { get; }
    internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed class IasOperationProgress(Action<IasPageProgress> next) : IProgress<IasPageProgress>
{
    private readonly IasProgressThrottle<(string Title, string? Detail, double? Percent, bool CanCancel)> _tracker = new();

    public void Report(IasPageProgress value)
    {
        var percent = value.Percent is double number && double.IsFinite(number) ? Math.Clamp(number, 0, 100) : 0;
        if (value.StageChange || _tracker.ShouldReport((value.Title, value.Detail, value.Percent is null ? null : Math.Round(percent), value.CanCancel)))
            next(value);
    }
}
