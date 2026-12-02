using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ReminderTurnTrackerTests
{
    private const ulong Teammate = 1001;
    private const ulong OtherTeammate = 1002;

    [Fact]
    public void DeduplicatesByTeammateAndPowerWithinATurn()
    {
        var tracker = new ReminderTurnTracker();
        Assert.True(tracker.BeginTurn(3, 2));

        tracker.MarkShown([(Teammate, "VULNERABLE")], pausedPlay: false);

        Assert.False(tracker.BeginTurn(3, 2));
        Assert.True(tracker.HasShown(Teammate, "VULNERABLE"));
        Assert.False(tracker.HasShown(OtherTeammate, "VULNERABLE"));
    }

    [Fact]
    public void ANewDebuffInTheSameTeammatesHandCanTrigger()
    {
        var tracker = new ReminderTurnTracker();
        tracker.BeginTurn(3, 2);
        tracker.MarkShown([(Teammate, "VULNERABLE")], pausedPlay: false);

        (ulong PlayerId, string PowerId)[] available =
            [(Teammate, "VULNERABLE"), (Teammate, "WEAK")];
        var newOpportunities = available.Where(key => !tracker.HasShown(key.PlayerId, key.PowerId));

        Assert.Equal((Teammate, "WEAK"), Assert.Single(newOpportunities));
    }

    [Fact]
    public void AnExtraTurnInTheSameRoundClearsDeduplicationAndPause()
    {
        var tracker = new ReminderTurnTracker();
        tracker.BeginTurn(3, 2);
        tracker.MarkShown([(Teammate, "WEAK")], pausedPlay: true);

        Assert.True(tracker.BeginTurn(3, 3));
        Assert.False(tracker.HasShown(Teammate, "WEAK"));
        Assert.False(tracker.PausedPlay);
    }

    [Fact]
    public void PassiveRemindersDoNotSetOrClearTheFirstPlayPause()
    {
        var tracker = new ReminderTurnTracker();
        tracker.BeginTurn(3, 2);
        tracker.MarkShown([(Teammate, "WEAK")], pausedPlay: false);
        Assert.False(tracker.PausedPlay);

        tracker.MarkShown([(Teammate, "VULNERABLE")], pausedPlay: true);
        tracker.MarkShown([(Teammate, "POISON")], pausedPlay: false);
        Assert.True(tracker.PausedPlay);
    }

    [Fact]
    public void ResetLetsTheSameTurnBeInitializedAgain()
    {
        var tracker = new ReminderTurnTracker();
        tracker.BeginTurn(3, 2);
        tracker.MarkShown([(Teammate, "WEAK")], pausedPlay: true);

        tracker.Reset();

        Assert.True(tracker.BeginTurn(3, 2));
        Assert.False(tracker.HasShown(Teammate, "WEAK"));
        Assert.False(tracker.PausedPlay);
    }
}
