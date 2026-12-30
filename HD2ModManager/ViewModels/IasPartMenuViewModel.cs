using System.Collections.ObjectModel;
using System.Windows;
using HD2ModCore.Localization;
using HD2ModManager.Services.Ias;
using HD2SourceMigration.IasPackaging;

namespace HD2ModManager.ViewModels;

/// <summary>差分部位菜单：每个部位配几套预设，游戏里每个部位单选。</summary>
public sealed class IasPartMenuViewModel : BaseViewModel
{
    private readonly TaskCompletionSource<IReadOnlyList<IasPartPreset>> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IasPartMenuRequest _request;
    private readonly string? _problem;
    private IasPartViewModel _current;
    private bool _textured = true;

    public IasPartMenuViewModel(IasPartMenuPrompt prompt)
    {
        _request = prompt.Request;
        _problem = prompt.Problem;
        Preview = prompt.Preview;
        var switches = _request.Parts.SelectMany(part => part.Items).Select(item => item.Id).Distinct().Count();
        Outfits = _request.Outfits.Select(outfit => new IasOutfitViewModel(outfit)).ToArray();
        Title = HasOutfits ? L.F($"{prompt.RoleName}：挑外观和配件，做成部位菜单")
            : L.F($"{prompt.RoleName}：作者做了 {switches} 个开关，挑几套做成部位菜单");
        Parts = _request.Parts.Select(part => new IasPartViewModel(part, this)).ToArray();
        Restore(prompt.Previous ?? []);
        _current = Parts.FirstOrDefault(part => part.HasItems) ?? Parts[0];
        _current.IsCurrent = true;

        SelectCommand = new(value => { if (value is IasPartViewModel part) Current = part; });
        DeleteCommand = new(value =>
        {
            if (value is not IasPresetViewModel { IsFixed: false } preset) return;
            if (Current.Shown == preset) Current.Shown = null;
            preset.Group.Presets.Remove(preset);
            Refresh();
        });
        ToggleCommand = new(value =>
        {
            if (value is not IasPartChipViewModel chip || chip.Preset.IsFixed) return;
            chip.IsSelected = !chip.IsSelected;
            Current.Shown = chip.Preset;
            Refresh();
        });
        ShowCommand = new(value => { Current.Shown = value as IasPresetViewModel; Refresh(); });
        TexturedCommand = new(_ => Textured = true);
        PlainCommand = new(_ => Textured = false);
        AddCommand = new(value => { var group = Group(value); group.Add(Current.Source.DefaultWorn, null); ShowLast(group); },
            _ => Current.HasItems);
        EachCommand = new(value => { var group = Group(value); group.AddEach(); ShowLast(group); }, _ => Current.HasItems);
        AllCommand = new(value => { var group = Group(value); group.AddAll(); ShowLast(group); }, _ => Current.HasItems);
        ClearCommand = new(value => { Current.Shown = null; Group(value).Presets.Clear(); Refresh(); },
            value => Group(value).Presets.Count > 0);
        ToggleOutfitCommand = new(value =>
        {
            if (value is not IasOutfitViewModel outfit) return;
            if (outfit.IsIncluded && Outfits.Count(other => other.IsIncluded) == 1) { outfit.Notify(); return; }
            outfit.IsIncluded = !outfit.IsIncluded;
            if (!MainOutfit!.IsIncluded) SetMain(Outfits.First(other => other.IsIncluded));
            foreach (var part in Parts) part.Shown = null;
            Refresh();
        });
        MainCommand = new(value =>
        {
            if (value is not IasOutfitViewModel { IsIncluded: true } outfit) return;
            SetMain(outfit);
            foreach (var part in Parts) part.Shown = null;
            Refresh();
        });
        WholeCommand = new(value =>
        {
            if (value is not IasOutfitViewModel outfit) return;
            foreach (var part in Parts)
                part.Shown = part.Groups.FirstOrDefault(group => group.Outfit == outfit && group.IsVisible)?.Fixed;
            Refresh();
        });
        ConfirmCommand = new(_ => _result.TrySetResult(Selected()), _ => Error is null);
        SkipCommand = new(_ => _result.TrySetResult([]));
        Refresh();
    }

    public string Title { get; }
    public IReadOnlyList<IasOutfitViewModel> Outfits { get; }
    public bool HasOutfits => Outfits.Count > 0;
    public IEnumerable<IasOutfitViewModel> IncludedOutfits => Outfits.Where(outfit => outfit.IsIncluded);
    public bool Mixed => Outfits.Count(outfit => outfit.IsIncluded) > 1;
    internal IasOutfitViewModel? MainOutfit => Outfits.FirstOrDefault(outfit => outfit.IsMain);

    private void SetMain(IasOutfitViewModel main)
    {
        foreach (var outfit in Outfits) outfit.IsMain = outfit == main;
    }

    private IasOutfitGroupViewModel Group(object? value) => value as IasOutfitGroupViewModel ?? Current.MainGroup;

    private void Restore(IReadOnlyList<IasPartPreset> previous)
    {
        bool chosen = HasOutfits && previous.Any(preset => preset.Default);
        if (HasOutfits)
        {
            foreach (var outfit in Outfits) outfit.IsIncluded = !chosen || previous.Any(preset => preset.Outfit == outfit.Id);
            SetMain((chosen ? Outfits.FirstOrDefault(outfit => outfit.Id == previous.First(preset => preset.Default).Outfit) : null)
                ?? Outfits[0]);
        }
        foreach (var preset in previous.Where(preset => !preset.Default))
        {
            var part = Parts.FirstOrDefault(part => part.Source.Region == preset.Region);
            var group = part?.Groups.FirstOrDefault(group => group.Outfit?.Id == preset.Outfit);
            if (group is null) continue;
            // 其他外观固定自带的默认项不当成用户预设。
            if (preset.Name is null && group.Outfit is { IsMain: false }
                && preset.Items.ToHashSet().SetEquals(part!.Source.DefaultWorn)) continue;
            group.Add(preset.Items, preset.Name);
        }
    }
    public IReadOnlyList<IasPartViewModel> Parts { get; }
    public Task<IReadOnlyList<IasPartPreset>> Result => _result.Task;

    public IasPartViewModel Current
    {
        get => _current;
        private set
        {
            _current.IsCurrent = false;
            SetField(ref _current, value);
            value.IsCurrent = true;
            Refresh();
        }
    }

    public IasPartPreview? Preview { get; }
    public bool HasPreview => Preview is { Model.Meshes.Count: > 0 };
    /// <summary>预览里要重画。</summary>
    public event EventHandler? PreviewChanged;

    public bool Textured
    {
        get => _textured;
        private set { if (SetField(ref _textured, value)) { OnPropertyChanged(nameof(Plain)); PreviewChanged?.Invoke(this, EventArgs.Empty); } }
    }

    public bool Plain => !Textured;

    /// <summary>各部位正在看的那一套叠在一起后，每个预览网格是否显示。</summary>
    public bool Shows((string Region, int Material) piece)
    {
        var part = Parts.FirstOrDefault(part => part.Source.Region == piece.Region);
        return part is null || part.Source.Shows(piece.Material, part.ShownPreset.Worn, part.ShownPreset.Group.Outfit?.Id);
    }

    public string ViewingText => L.F($"正在看：{Current.Label} · {MenuLabel(Current.ShownPreset)}");
    public string MenuTitle => L.F($"F4 里「{Current.Label}」的菜单");

    /// <summary>当前部位在游戏里的菜单，第一项是进游戏的默认外观。</summary>
    public IReadOnlyList<IasMenuRowViewModel> MenuRows => Current.Groups.Where(group => group.IsVisible)
        .OrderByDescending(group => group.Outfit?.IsMain ?? true)
        .SelectMany(group => group.Presets.Prepend(group.Fixed))
        .Select(preset => new IasMenuRowViewModel(preset, MenuLabel(preset), preset == Current.ShownPreset)).ToArray();

    private string MenuLabel(IasPresetViewModel preset)
    {
        var worn = preset.Worn;
        var name = !string.IsNullOrWhiteSpace(preset.Name) && !preset.IsFixed ? preset.Name.Trim()
            : preset.IsFixed || (Mixed && worn.ToHashSet().SetEquals(preset.Part.Source.DefaultWorn)) ? L.T("默认", "部位")
            : worn.Length == 0 ? L.T("不穿戴") : preset.Part.Describe(worn);
        return Mixed ? $"{preset.Group.Outfit!.Name}·{name}" : name;
    }

    private void ShowLast(IasOutfitGroupViewModel group)
    {
        Current.Shown = group.Presets.LastOrDefault() ?? Current.Shown;
        Refresh();
    }

    public RelayCommand ShowCommand { get; }
    public RelayCommand TexturedCommand { get; }
    public RelayCommand PlainCommand { get; }
    public RelayCommand SelectCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand ToggleCommand { get; }
    public RelayCommand AddCommand { get; }
    public RelayCommand EachCommand { get; }
    public RelayCommand AllCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand ConfirmCommand { get; }
    public RelayCommand SkipCommand { get; }
    public RelayCommand ToggleOutfitCommand { get; }
    public RelayCommand MainCommand { get; }
    public RelayCommand WholeCommand { get; }

    public int Used => _request.FixedRecords + Parts.Sum(part => part.ExtraRecords);
    public string UsedText => L.F($"约 {Used} / {_request.RecordLimit}");
    public bool Over => Used > _request.RecordLimit;
    public bool Near => !Over && Used > _request.RecordLimit * 0.9;
    public GridLength UsedWidth => new(Math.Min(Used, _request.RecordLimit), GridUnitType.Star);
    public GridLength FreeWidth => new(Math.Max(0, _request.RecordLimit - Used), GridUnitType.Star);

    /// <summary>不能开始转换的原因。</summary>
    public string? Error
    {
        get
        {
            var duplicated = Parts.FirstOrDefault(part => part.HasDuplicate);
            if (duplicated is not null) return L.F($"{duplicated.Label}有两套内容一样的预设。");
            return Over ? L.F($"容量超了 {Used - _request.RecordLimit}，请删掉几套，或去掉预设里的配件。") : null;
        }
    }

    public bool HasError => Error is not null;
    public string HintText => Error ?? L.T("不填名字时，用里面的配件名当菜单项名称。");
    public string Description => _problem is null
        ? L.T("开关已按长在身上的位置自动分到各部位，你只挑每个部位留哪几套。没放进预设的配件保持默认状态。")
        : L.F($"上次的选择打包时放不下：{_problem} 请删掉几套再试。");

    public string OutfitHint => L.T("IAS 不能同时做整套切换和部位菜单，换整套要逐个部位切。");

    private IReadOnlyList<IasPartPreset> Selected()
    {
        var selected = new List<IasPartPreset>();
        foreach (var part in Parts)
        {
            var region = part.Source.Region;
            if (HasOutfits)
                selected.Add(new(region, null, part.Source.DefaultWorn, MainOutfit!.Id, Default: true));
            foreach (var group in part.Groups.Where(group => group.IsVisible))
            {
                if (group.Outfit is { IsMain: false } other) selected.Add(new(region, null, part.Source.DefaultWorn, other.Id));
                selected.AddRange(group.Presets.Select(preset => new IasPartPreset(region,
                    string.IsNullOrWhiteSpace(preset.Name) ? null : preset.Name.Trim(), preset.Worn, group.Outfit?.Id)));
            }
        }
        return selected;
    }

    internal void Cancel() => _result.TrySetCanceled();

    internal void Refresh()
    {
        foreach (var part in Parts) part.Refresh();
        foreach (var name in new[] { nameof(Used), nameof(UsedText), nameof(Over), nameof(Near), nameof(UsedWidth), nameof(FreeWidth),
            nameof(Error), nameof(HasError), nameof(HintText), nameof(ViewingText), nameof(MenuRows), nameof(MenuTitle),
            nameof(Mixed), nameof(IncludedOutfits) })
            OnPropertyChanged(name);
        PreviewChanged?.Invoke(this, EventArgs.Empty);
        AddCommand?.RaiseCanExecuteChanged();
        EachCommand?.RaiseCanExecuteChanged();
        AllCommand?.RaiseCanExecuteChanged();
        ClearCommand?.RaiseCanExecuteChanged();
        ConfirmCommand?.RaiseCanExecuteChanged();
    }
}

public sealed class IasPartViewModel : BaseViewModel
{
    private readonly IasPartMenuViewModel _owner;
    private bool _current;

    internal IasPartViewModel(IasPart source, IasPartMenuViewModel owner)
    {
        Source = source;
        _owner = owner;
    }

    internal IasPart Source { get; }
    public string Label => Source.Region switch
    {
        "LeftArm" => L.T("左臂"), "RightArm" => L.T("右臂"), "LeftLeg" => L.T("左腿"), "RightLeg" => L.T("右腿"),
        "Chest" => L.T("上身", "部位"), "TorsoArmor" => L.T("胸甲"), "Hips" => L.T("腰胯", "部位"), "Head" => L.T("头部"),
        _ => Source.Label
    };
    public bool HasItems => Source.Items.Count > 0;
    public bool HasNoItems => !HasItems;
    public IReadOnlyList<IasOutfitGroupViewModel> Groups => _groups ??= (_owner.Outfits.Count == 0
        ? new IasOutfitViewModel?[] { null } : _owner.Outfits.ToArray())
        .Select(outfit => new IasOutfitGroupViewModel(this, _owner, outfit)).ToArray();
    private IReadOnlyList<IasOutfitGroupViewModel>? _groups;

    internal IasOutfitGroupViewModel MainGroup => Groups.FirstOrDefault(group => group.Outfit?.IsMain ?? true) ?? Groups[0];
    public IReadOnlyList<IasPresetViewModel> Presets => Groups.Where(group => group.IsVisible).SelectMany(group => group.Presets).ToArray();

    private IasPresetViewModel? _shown;

    /// <summary>预览里这个部位显示哪一套；null 是默认外观。</summary>
    public IasPresetViewModel? Shown
    {
        get => _shown;
        set => SetField(ref _shown, value);
    }

    internal IasPresetViewModel ShownPreset => _shown ?? MainGroup.Fixed;
    public bool ShowsDefault => ShownPreset.IsFixed;
    public string CountText => HasItems || Groups.Count(group => group.IsVisible) > 1
        ? L.F($"{Presets.Count + Groups.Count(group => group.IsVisible)} 套") : L.T("无开关");

    public bool IsCurrent
    {
        get => _current;
        set => SetField(ref _current, value);
    }

    internal string Describe(IReadOnlyCollection<int> worn)
    {
        var names = Source.Items.Where(item => worn.Contains(item.Id)).Select(item => item.Name).ToArray();
        return names.Length == 0 ? L.T("什么都不穿戴") : string.Join("＋", names);
    }

    // 外观对本部位没影响时，两套配件组合相同就是同一项。
    private string Key(IReadOnlyCollection<int> worn, int? outfit) =>
        string.Join(",", worn.Order()) + "|" + string.Join(",", Source.HiddenFor(outfit).Order());

    internal bool HasDuplicate => Groups.Where(group => group.IsVisible)
        .SelectMany(group => group.Presets.Prepend(group.Fixed))
        .GroupBy(preset => Key(preset.Worn, preset.Group.Outfit?.Id)).Any(group => group.Count() > 1);

    /// <summary>除请求里已经计入的原默认外观外，本部位多占的记录。</summary>
    internal int ExtraRecords => MainGroup.Fixed.Cost - Source.Records(Source.DefaultWorn)
        + Groups.Where(group => group.IsVisible)
            .Sum(group => group.Presets.Sum(preset => preset.Cost) + (group == MainGroup ? 0 : group.Fixed.Cost));

    internal bool Differs(int? first, int? second) => !Source.HiddenFor(first).ToHashSet().SetEquals(Source.HiddenFor(second));

    internal void Refresh()
    {
        foreach (var group in Groups)
        {
            group.Refresh();
            foreach (var preset in group.Presets.Prepend(group.Fixed)) preset.IsShown = preset == ShownPreset;
        }
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(ShowsDefault));
    }
}

/// <summary>一个部位里同一套外观的预设。</summary>
public sealed class IasOutfitGroupViewModel : BaseViewModel
{
    private readonly IasPartViewModel _part;
    private readonly IasPartMenuViewModel _owner;

    internal IasOutfitGroupViewModel(IasPartViewModel part, IasPartMenuViewModel owner, IasOutfitViewModel? outfit)
    {
        _part = part;
        _owner = owner;
        Outfit = outfit;
        Fixed = new(this, part.Source.DefaultWorn, null, isFixed: true);
    }

    internal IasPartViewModel Part => _part;
    internal IasOutfitViewModel? Outfit { get; }
    public IasPresetViewModel Fixed { get; }
    public ObservableCollection<IasPresetViewModel> Presets { get; } = [];
    public string Header => Outfit?.Name ?? "";
    public bool ShowsHeader => _owner.Mixed && IsVisible;
    public bool IsMainMark => _owner.Mixed && Outfit is { IsMain: true };
    public bool HasItems => _part.HasItems;

    /// <summary>默认那套总在；其他外观只在改动了本部位时出现。</summary>
    public bool IsVisible => Outfit is null || Outfit.IsMain
        || Outfit.IsIncluded && _part.Differs(Outfit.Id, _owner.MainOutfit?.Id);

    internal void Add(IReadOnlyCollection<int> worn, string? name) => Presets.Add(new(this, worn, name));

    private bool Has(IEnumerable<int> worn)
    {
        var set = worn.ToHashSet();
        return set.SetEquals(_part.Source.DefaultWorn) || Presets.Any(preset => set.SetEquals(preset.Worn));
    }

    /// <summary>每个配件各配一套：在默认外观上单独穿上或摘下它。</summary>
    internal void AddEach()
    {
        foreach (var item in _part.Source.Items)
        {
            var worn = _part.Source.DefaultWorn.ToHashSet();
            if (!worn.Remove(item.Id)) worn.Add(item.Id);
            if (!Has(worn)) Add(worn, null);
        }
    }

    internal void AddAll()
    {
        var worn = _part.Source.Items.Select(item => item.Id).ToArray();
        if (!Has(worn)) Add(worn, L.T("全部穿戴"));
    }

    internal void Refresh()
    {
        foreach (var name in new[] { nameof(IsVisible), nameof(ShowsHeader), nameof(IsMainMark) }) OnPropertyChanged(name);
    }
}

public sealed class IasOutfitViewModel : BaseViewModel
{
    private bool _included = true, _main;

    internal IasOutfitViewModel(IasOutfit source)
    {
        Id = source.Id;
        Name = source.Name;
    }

    internal int? Id { get; }
    public string Name { get; }
    public bool IsIncluded { get => _included; set => SetField(ref _included, value); }
    public bool IsMain { get => _main; set => SetField(ref _main, value); }
    /// <summary>不允许取消最后一套时，让勾选框回到原状。</summary>
    internal void Notify() => OnPropertyChanged(nameof(IsIncluded));
}

public sealed record IasMenuRowViewModel(IasPresetViewModel Preset, string Label, bool IsShown);

public sealed class IasPresetViewModel : BaseViewModel
{
    private string _name;

    internal IasPresetViewModel(IasOutfitGroupViewModel group, IReadOnlyCollection<int> worn, string? name, bool isFixed = false)
    {
        Group = group;
        IsFixed = isFixed;
        _name = name ?? "";
        Chips = group.Part.Source.Items.Select(item => new IasPartChipViewModel(this, item, worn.Contains(item.Id))).ToArray();
    }

    internal IasOutfitGroupViewModel Group { get; }
    internal IasPartViewModel Part => Group.Part;
    internal bool IsFixed { get; }
    public string Description => Part.Describe(Worn);
    private bool _isShown;
    public bool IsShown { get => _isShown; set => SetField(ref _isShown, value); }
    public IReadOnlyList<IasPartChipViewModel> Chips { get; }
    public string Name { get => _name; set => SetField(ref _name, value); }
    internal int[] Worn => Chips.Where(chip => chip.IsSelected).Select(chip => chip.Id).ToArray();
    public string Placeholder => Part.Describe(Worn);
    public int Cost => Part.Source.Records(Worn, Group.Outfit?.Id);

    internal void Changed()
    {
        OnPropertyChanged(nameof(Placeholder));
        OnPropertyChanged(nameof(Cost));
    }
}

public sealed class IasPartChipViewModel : BaseViewModel
{
    private readonly IasPresetViewModel _preset;
    private bool _selected;

    internal IasPartChipViewModel(IasPresetViewModel preset, IasPartItem item, bool selected)
    {
        _preset = preset;
        _selected = selected;
        Id = item.Id;
        Name = item.Name;
    }

    internal int Id { get; }
    internal IasPresetViewModel Preset => _preset;
    public string Name { get; }

    public bool IsSelected
    {
        get => _selected;
        set { if (SetField(ref _selected, value)) _preset.Changed(); }
    }
}
