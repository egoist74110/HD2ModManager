using HD2ModCore.Ias;
using HD2ModCore.Localization;

namespace HD2ModManager.ViewModels;

/// <summary>转换前请用户选外观（官方 options）的提示卡片：互斥项单选，可叠加项多选。</summary>
public sealed class IasOptionPromptViewModel : BaseViewModel
{
    private readonly TaskCompletionSource<string[]?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IasOptionPromptViewModel(IasOptionPrompt prompt, int position, int total)
    {
        RoleName = prompt.RoleName;
        _prompt = prompt;
        Description = prompt.Description ?? (prompt.SingleChoice ? L.T("这次只转换选中的玩家模型。") : L.T("转换前请选一下要转换的外观，选的内容会记在这个角色上。"));
        Retry = prompt.Retry;
        PositionText = total > 1 ? L.F($"第 {position} / {total} 个") : "";
        Groups = prompt.SingleChoice ? [new(L.T("选一个"), true, prompt.Options, this)] : BuildAppearanceGroups(prompt.Options);
        // 上次的选择优先；没有时，作者在选项名里标了「必选」的默认勾上（如 Airi 的 RS89 模型和默认配色）。
        foreach (var option in Groups.SelectMany(group => group.Options).Where(option => option.Required ||
            (prompt.Preselected.Count > 0 ? prompt.Preselected.Contains(option.Key) :
                !prompt.SingleChoice && !option.FromLibrary && IsMarkedRequired(option.Name))))
            option.SetSelected(true);
        ConfirmCommand = new(_ => _result.TrySetResult([.. SelectedKeys]), _ => CanConfirm);
        SkipCommand = new(_ => _result.TrySetResult(null));
        Refresh();
    }

    private IReadOnlyList<IasOptionGroupViewModel> BuildAppearanceGroups(IReadOnlyList<IasConversionOption> options)
    {
        if (options.Count > 0 && options.All(item => item.ParentKey != null))
            return [.. options.GroupBy(item => item.ParentKey).Select(group =>
                new IasOptionGroupViewModel((group.First().GroupTitle ?? L.T("独立选项")) +
                    (group.All(option => option.Required) ? L.T(" · 必选") : group.First().Exclusive ? L.T(" · 单选") : L.T(" · 可多选")),
                    group.First().Exclusive, group.ToArray(), this))];
        var groups = IasOptionGroups.Split(options);
        var singles = groups.Where(group => !IasOptionGroups.IsExclusive(group)).SelectMany(group => group).ToArray();
        var list = groups.Where(IasOptionGroups.IsExclusive)
            .Select(group => new IasOptionGroupViewModel(L.T("选一个"), true, group, this)).ToList();
        if (singles.Length > 0) list.Add(new(list.Count == 0 ? L.T("选择要转换的外观（可多选）") : L.T("可叠加（可多选）"), false, singles, this));
        return list;
    }

    private static bool IsMarkedRequired(string name) =>
        name.Contains("必选", StringComparison.Ordinal) || name.Contains("required", StringComparison.OrdinalIgnoreCase);

    public string RoleName { get; }
    private readonly IasOptionPrompt _prompt;
    private bool Unchanged => SelectedKeys.ToHashSet().SetEquals(_prompt.Preselected);
    private bool Verified => _prompt.Verified && Unchanged;
    public string Title => (_prompt.Verified || Retry) && !Unchanged ? L.T("已调整外观，需重新转换") : L.Message(_prompt.Reason);
    public string ConfirmText => Verified ? L.T("使用试转成品") : L.T("开始转换");
    public bool ShowQuickConfirm => Verified && Groups.Count > 3;
    public string Description { get; }
    public bool Retry { get; }
    public string PositionText { get; }
    public bool HasPosition => PositionText.Length > 0;
    public IReadOnlyList<IasOptionGroupViewModel> Groups { get; }
    public RelayCommand ConfirmCommand { get; }
    public RelayCommand SkipCommand { get; }
    public Task<string[]?> Result => _result.Task;

    public IEnumerable<string> SelectedKeys => Groups.SelectMany(group => group.Options).Where(option => option.IsSelected)
        .Select(option => option.Key);

    public bool CanConfirm => SelectedKeys.Any() && !(Retry && Unchanged);

    public string HintText => Verified ? L.T("确认后直接使用试转成品。") : Retry && Unchanged ? L.T("上次的选择官方不接受，请调整后再试。") :
        CanConfirm ? L.T("选好了，点「开始转换」。") : L.T("请先选一项。");

    internal void Refresh()
    {
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(ConfirmText));
        OnPropertyChanged(nameof(ShowQuickConfirm));
        ConfirmCommand.RaiseCanExecuteChanged();
    }

    internal void Cancel() => _result.TrySetResult(null);
}

public sealed class IasOptionGroupViewModel
{
    internal IasOptionGroupViewModel(string title, bool exclusive, IReadOnlyList<IasConversionOption> options,
        IasOptionPromptViewModel owner)
    {
        Title = title;
        IsExclusive = exclusive;
        Options = [.. options.Select(option => new IasOptionItemViewModel(option, exclusive, owner) { Group = this })];
    }

    public string Title { get; }
    public bool IsExclusive { get; }
    public IReadOnlyList<IasOptionItemViewModel> Options { get; }
}

public sealed class IasOptionItemViewModel : BaseViewModel
{
    private readonly IasConversionOption _option;
    private readonly IasOptionPromptViewModel _owner;
    private bool _selected;

    internal IasOptionItemViewModel(IasConversionOption option, bool exclusive, IasOptionPromptViewModel owner)
    {
        _option = option;
        _owner = owner;
        IsExclusive = exclusive;
        ToggleCommand = new(_ => Toggle(), _ => !Required && _option.Unavailable is null);
    }

    internal IasOptionGroupViewModel? Group { get; init; }
    public string Key => _option.Key;
    public string Name => Required ? _option.Name + L.T(" · 必选") : _option.Name;
    public bool Required => _option.Required;
    internal bool FromLibrary => _option.ParentKey != null;
    public string? PreviewPath => _option.PreviewPath;
    public bool HasPreview => PreviewPath != null;
    public string? Notes => _option.Notes;
    public bool HasNotes => !string.IsNullOrWhiteSpace(Notes);
    public bool IsExclusive { get; }
    public RelayCommand ToggleCommand { get; }

    public bool IsSelected
    {
        get => _selected;
        private set { SetField(ref _selected, value); }
    }

    /// <summary>已选的项与它互斥（可叠加项的情形）。互斥组内用单选切换，不会置灰。</summary>
    public bool IsBlocked => _option.Unavailable != null || (!IsExclusive && !_selected && OwnerSelectedConflicts());

    public string? BlockedText => _option.Unavailable ?? (IsBlocked ? L.T("与已选的项互斥") : null);

    internal void SetSelected(bool value) => IsSelected = value && _option.Unavailable is null;

    private void RefreshBlocked()
    {
        OnPropertyChanged(nameof(IsBlocked));
        OnPropertyChanged(nameof(BlockedText));
    }

    private bool OwnerSelectedConflicts() =>
        _owner.Groups.SelectMany(group => group.Options).Any(other => other._selected && (
            (other._option.Conflicts?.Contains(Key) ?? false) || (_option.Conflicts?.Contains(other.Key) ?? false)));

    private void Toggle()
    {
        if (IsBlocked || Required) return;
        if (IsExclusive)
        {
            foreach (var other in Group!.Options) other.IsSelected = other == this;
        }
        else IsSelected = !IsSelected;
        foreach (var option in _owner.Groups.SelectMany(group => group.Options)) option.RefreshBlocked();
        _owner.Refresh();
    }
}
