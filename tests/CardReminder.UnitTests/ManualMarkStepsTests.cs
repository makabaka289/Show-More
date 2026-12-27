using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ManualMarkStepsTests
{
    private sealed record Item(string Name);

    [Fact]
    public void PickingAgainReplacesOnlyTheSecondStep()
    {
        var a = new Item("card");
        var b = new Item("potion");
        var c = new Item("potion");
        var steps = new ManualMarkSteps<Item>(a).Pick(b).Pick(c);
        Assert.Same(a, steps.First);
        Assert.Same(c, steps.Second);
        Assert.Null(steps.Pick(a).Second);
    }

    [Fact]
    public void OneMarkCompletesOnlyForTheExactInstance()
    {
        var item = new Item("potion");
        var steps = new ManualMarkSteps<Item>(item);
        Assert.Equal(MarkChange.None, steps.Used(new Item("potion")));
        Assert.Equal(MarkChange.Completed, steps.Used(item));
        Assert.Equal(MarkChange.None, steps.Used(item));
        Assert.Equal(1, steps.Completed);
    }

    [Theory]
    [InlineData("card", "potion")]
    [InlineData("potion", "card")]
    [InlineData("potion", "potion")]
    [InlineData("card", "card")]
    public void OnlyUseAdvancesAndAReplayCannotCompleteTheFollowUp(string a, string b)
    {
        var first = new Item(a);
        var second = new Item(b);
        var steps = new ManualMarkSteps<Item>(first, second);
        Assert.False(steps.StillPossible(x => ReferenceEquals(x, second)));
        steps.BeginUse(first);
        Assert.True(steps.StillPossible(x => ReferenceEquals(x, second)));
        Assert.Equal(0, steps.Completed);
        Assert.Equal(MarkChange.Advanced, steps.Used(first));
        Assert.Equal(MarkChange.None, steps.Used(first));
        Assert.Same(second, steps.Current);
        Assert.False(steps.StillPossible(_ => false));
        Assert.Equal(MarkChange.Completed, steps.Used(second));
        Assert.Equal(2, steps.Completed);
        Assert.Null(steps.Current);
    }

    [Fact]
    public void WrongTargetInvalidatesOnlyTheMarkedItem()
    {
        var item = new Item("strike");
        var steps = new ManualMarkSteps<Item>(item);
        Assert.Equal(MarkChange.None, steps.Used(new Item("strike"), targetMatches: false));
        steps.BeginUse(item);
        Assert.Equal(MarkChange.Invalidated, steps.Used(item, targetMatches: false));
        Assert.Equal(0, steps.Completed);
        Assert.False(steps.InUse);
    }

    [Fact]
    public void TargetIsOneActionEvenIfThePlayRemovesBothCardAndEnemy()
    {
        var item = new Item("fire potion");
        var steps = new ManualMarkSteps<Item>(item);
        steps.BeginUse(item);
        Assert.True(steps.StillPossible(_ => false));
        Assert.Equal(MarkChange.Completed, steps.Used(item, targetMatches: true));
        Assert.Equal(1, steps.Completed);
        Assert.True(steps.StillPossible(_ => false));
    }

    [Fact]
    public void OutOfOrderUseInvalidatesInsteadOfAdvancing()
    {
        var second = new Item("follow-up");
        var steps = new ManualMarkSteps<Item>(new Item("setup"), second);
        Assert.Equal(MarkChange.Invalidated, steps.Used(second));
        Assert.Equal(0, steps.Completed);
    }
}
