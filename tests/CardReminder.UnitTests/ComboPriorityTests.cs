using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ComboPriorityTests
{
    private sealed record Suggestion(
        string Id, string Reason, ulong Peer, ComboBenefit? Gain, bool First = false, int Gap = 0);

    private static string[] Picks(params Suggestion[] options)
        => ReminderRuleLogic.PickPreviewRows(options, x => x.First, x => x.Reason,
            x => ReminderRuleLogic.Rank(x.Gain, x.Gap), x => x.Peer).Select(x => x.Id).ToArray();

    [Fact]
    public void DecisivePlaysAndEnergyGapsBeatLargerOrdinaryNumbers()
    {
        var raw = new Suggestion("big", "combo_strength", 1, new(ComboBenefitKind.Damage, 25));
        var kill = new Suggestion("finish", "combo_vulnerable", 1, new(ComboBenefitKind.Damage, 1, EnablesKill: true));
        var save = new Suggestion("save", "combo_fade", 2, new(ComboBenefitKind.Block, 2, PreventsDeath: true));
        var energy = new Suggestion("unlock", "combo_energy", 3, new(ComboBenefitKind.Energy, 2), Gap: 2);
        Assert.Equal(["finish", "save", "unlock"], Picks(raw, energy, save, kill));
        Assert.Equal(["save", "unlock", "big"], Picks(raw, energy, save));
    }

    [Fact]
    public void FullPreviewDoesNotRepeatTheFirstPlayerWhenComparableAlternativesExist()
    {
        Suggestion Row(string id, string reason, ulong peer, int amount) =>
            new(id, reason, peer, new(ComboBenefitKind.Damage, amount));
        var options = new[]
        {
            Row("1-a", "a", 1, 6), Row("1-b", "b", 1, 5), Row("1-c", "c", 1, 4),
            Row("2-a", "a", 2, 6), Row("2-b", "b", 2, 5), Row("3-c", "c", 3, 4)
        };
        Assert.Equal(["1-a", "2-b", "3-c"], Picks(options));
    }

    [Fact]
    public void EqualDiscountsCanShowMoreThanOneExhaustSource()
    {
        var choices = new[] { 1UL, 2UL, 3UL }.SelectMany(peer =>
            new[] { "DEATH", "SHOCKWAVE" }.Select(entry =>
                new Suggestion(entry, "combo_exhaust_discount", peer, new(ComboBenefitKind.Discount, 1), Gap: 1)));
        var rows = ReminderRuleLogic.PickPreviewRows(choices, x => x.First, x => x.Reason,
            x => ReminderRuleLogic.Rank(x.Gain, x.Gap), x => x.Peer, x => x.Id);
        Assert.Equal(3, rows.DistinctBy(r => r.Peer).Count());
        Assert.Contains(rows, r => r.Id == "SHOCKWAVE");
        Assert.Contains(rows, r => r.Id == "DEATH");
    }

    [Fact]
    public void RepeatedIdenticalKillsDoNotCrowdOutDifferentPlays()
    {
        var finish = new Suggestion("BASH", "vulnerable", 1, new(ComboBenefitKind.Damage, 1, EnablesKill: true));
        Suggestion[] options = [finish, finish with { Peer = 2 }, finish with { Peer = 3 },
            new("BLAZE", "strength", 2, new(ComboBenefitKind.Damage, 5)),
            new("ONE_FOR_ALL", "zero", 3, new(ComboBenefitKind.Damage, 3))];
        var rows = ReminderRuleLogic.PickPreviewRows(options, x => x.First, x => x.Reason,
            x => ReminderRuleLogic.Rank(x.Gain), x => x.Peer, x => x.Id);
        Assert.Equal(["BASH", "BLAZE", "ONE_FOR_ALL"], rows.Select(x => x.Id));
    }

    [Fact]
    public void SplitHighlightStillListsBothDirectionsAndShowsBestResultFirst()
    {
        var same = new Suggestion("same", "a", 1, new(ComboBenefitKind.Damage, 4));
        var reverse = new Suggestion("reverse", "d", 2, null, First: true);
        Assert.Equal(["best", "same", "reverse"], Picks(same, reverse, same with { Id = "copy" },
            new Suggestion("best", "b", 3, new(ComboBenefitKind.Block, 20))));
    }

    [Fact]
    public void AQualitativeSetupStillGetsASlotAheadOfRedundantCopies()
    {
        var vigor = new Suggestion("a", "combo_vigor", 1, new(ComboBenefitKind.Damage, 6));
        var unknown = new Suggestion("poison", "combo_concoct", 1, null);
        Assert.Equal(["a", "b", "poison"], Picks(vigor, vigor with { Id = "b", Peer = 2 },
            vigor with { Id = "c", Peer = 3 }, unknown));
    }

    [Theory]
    [InlineData(10, 5, 3, 5, 18, true)]
    [InlineData(10, 5, 3, 5, 22, true)]
    [InlineData(10, 5, 3, 5, 23, false)]
    [InlineData(10, 5, 3, 5, 17, false)]
    [InlineData(10, 5, 3, 5, 0, false)]
    [InlineData(0, 0, 0, 8, 4, false)]
    [InlineData(5, 1, 2, 0, 8, false)]
    public void OnlyBlockThatChangesLethalDamageIntoSurvivalGetsUrgency(
        int hp, int currentBlock, int normalGain, int extra, int incoming, bool expected)
        => Assert.Equal(expected, ReminderRuleLogic.PreventsLethal(hp, currentBlock, normalGain, extra, incoming));

    [Fact]
    public void PassiveImportanceUsesEffectiveGainAndFinishesEvenAtOnePoint()
    {
        Assert.False(ReminderRuleLogic.IsImportant(null));
        Assert.False(ReminderRuleLogic.IsImportant(new(ComboBenefitKind.Damage, 1)));
        Assert.False(ReminderRuleLogic.IsImportant(new(ComboBenefitKind.Block, 2)));
        Assert.True(ReminderRuleLogic.IsImportant(new(ComboBenefitKind.Damage, 3)));
        Assert.True(ReminderRuleLogic.IsImportant(new(ComboBenefitKind.Block, 6)));
        Assert.True(ReminderRuleLogic.IsImportant(new(ComboBenefitKind.Damage, 1, EnablesKill: true)));
        Assert.True(ReminderRuleLogic.IsImportant(new(ComboBenefitKind.Block, 1, PreventsDeath: true)));
    }
}
