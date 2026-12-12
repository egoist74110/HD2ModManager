using HD2ModCore.Ias;
using HD2ModManager.ViewModels;

namespace HD2ModCore.Tests;

public sealed class IasOptionPromptViewModelTests
{
    private static IasOptionPromptViewModel Create(IReadOnlyList<IasConversionOption> options, params string[] preselected) =>
        new(new("角色", "选择外观", options, false, preselected), 1, 1);

    [Fact]
    public void LibraryChoicesRespectDisabledOptionsAndAllowStackingEvenWithIdenticalGroupNames()
    {
        var card = Create([new("a", "Required trim") { ParentKey = "first", GroupTitle = "Details", Notes = "MUST SELECT" },
            new("b", "Trim") { ParentKey = "first", GroupTitle = "Details" },
            new("c", "Trim") { ParentKey = "second", GroupTitle = "Details" }]);
        Assert.Equal(2, card.Groups.Count);
        Assert.Empty(card.SelectedKeys);
        foreach (var item in card.Groups[0].Options) item.ToggleCommand.Execute(null);
        Assert.Equal(["a", "b"], card.SelectedKeys);
        card.Groups[0].Options[0].ToggleCommand.Execute(null);
        Assert.Equal(["b"], card.SelectedKeys);
    }

    [Fact]
    public async Task ResolutionPromptNeedsOneChoiceAndSwitchesBetweenExclusiveOptions()
    {
        var card = Create([new("0", "4K", ["1"]), new("1", "8K", ["0"])]);
        var group = Assert.Single(card.Groups);
        Assert.True(group.IsExclusive);
        Assert.False(card.CanConfirm);
        Assert.False(card.ConfirmCommand.CanExecute(null));

        group.Options[0].ToggleCommand.Execute(null);
        group.Options[1].ToggleCommand.Execute(null);

        Assert.True(card.CanConfirm);
        Assert.False(group.Options[0].IsSelected);
        card.ConfirmCommand.Execute(null);
        Assert.Equal(["1"], Assert.IsType<string[]>(await card.Result));
    }

    [Fact]
    public async Task GmodModelPromptRequiresAnExplicitSingleChoice()
    {
        var prompt = new IasOptionPrompt("GMod", "选择玩家模型",
            [new("a", "A（必选）"), new("b", "B")], false, []) { SingleChoice = true };
        var card = new IasOptionPromptViewModel(prompt, 1, 1);
        var group = Assert.Single(card.Groups);
        Assert.True(group.IsExclusive);
        Assert.False(card.ConfirmCommand.CanExecute(null));

        group.Options[0].ToggleCommand.Execute(null);
        group.Options[1].ToggleCommand.Execute(null);
        card.ConfirmCommand.Execute(null);
        Assert.Equal(["b"], Assert.IsType<string[]>(await card.Result));
    }

    [Fact]
    public void CheckOptionsBlockTheirConflictsButStayIndependentOtherwise()
    {
        var card = Create([new("0", "黑", ["1"]), new("1", "白", ["0"]), new("2", "边框")], "0");
        Assert.Contains(card.Groups, group => group.Options.Any(option => option.Name == "边框"));
        Assert.True(card.CanConfirm);
        Assert.Equal(["0"], card.SelectedKeys);

        var frame = card.Groups.SelectMany(group => group.Options).Single(option => option.Name == "边框");
        frame.ToggleCommand.Execute(null);
        Assert.Equal(["0", "2"], card.SelectedKeys);
    }

    [Fact]
    public void OptionsTheAuthorMarkedRequiredAreCheckedByDefault()
    {
        var card = Create([new("0", "模型（必选）"), new("1", "基础（必选）", ["2"]), new("2", "蓝色", ["1"])]);

        Assert.Equal(["0", "1"], card.SelectedKeys.Order());
        Assert.True(card.CanConfirm);
    }

    [Fact]
    public void TrialSelectionLocksRequiredAndBlockedItemsAndInvalidatesVerificationOnSwitch()
    {
        var card = new IasOptionPromptViewModel(new("角色", "试转成功",
            [new("m","Main") { Required = true, ParentKey = "root" },
             new("x","extra") { Unavailable = "非护甲", ParentKey = "root" },
             new("a","Red") { GroupTitle = "Color", Exclusive = true, ParentKey = "color" },
             new("b","Blue") { GroupTitle = "Color", Exclusive = true, ParentKey = "color" }],
            false, ["m","a"]) { Verified = true }, 1, 1);
        Assert.Equal("使用试转成品", card.ConfirmText);
        Assert.All(card.Groups[0].Options, item => Assert.False(item.ToggleCommand.CanExecute(null)));
        card.Groups[1].Options[1].ToggleCommand.Execute(null);
        Assert.Equal(["m","b"], card.SelectedKeys);
        Assert.Equal("开始转换", card.ConfirmText);
    }

    [Fact]
    public async Task SkippingReturnsNull()
    {
        var card = Create([new("0", "A")]);
        card.SkipCommand.Execute(null);
        Assert.Null(await card.Result);
    }
}
