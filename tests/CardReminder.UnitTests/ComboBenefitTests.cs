using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ComboBenefitTests
{
    [Theory]
    [InlineData(6, 1, 9, 1, 100, 3, false)]
    [InlineData(0, 1, 11, 1, 100, 11, false)]
    [InlineData(6, 1, 9, 1, 8, 2, true)]
    [InlineData(6, 1, 9, 1, 6, 0, false)]
    [InlineData(8, 1, 12, 2, 100, 16, false)]
    [InlineData(5, 2, 8, 2, 14, 4, true)]
    [InlineData(5, 0, 8, 0, 40, 0, false)]
    [InlineData(6, 1, 9, 1, 0, 0, false)]
    [InlineData(1, 1, 1, 1, 50, 0, false)]
    [InlineData(500000, 100000, 600000, 100000, 500, 0, false)]
    public void OnlyExtraDamageOnALivingTargetCounts(int before, int hits, int after, int boostedHits,
        int remaining, int amount, bool enablesKill)
    {
        var gain = ReminderRuleLogic.DamageBenefit(before, hits, after, boostedHits, remaining);
        Assert.Equal(ComboBenefitKind.Damage, gain.Kind);
        Assert.Equal(amount, gain.Amount);
        Assert.Equal(enablesKill, gain.EnablesKill);
    }

    [Theory]
    [InlineData(0, 11, 0, 11, 22)]
    [InlineData(12, 11, 12, 23, 22)]
    [InlineData(0, 0, 5, 11, 6)]
    [InlineData(999999996, 0, 1, 8, 2)]
    [InlineData(999999995, 4, 4, 8, 0)]
    [InlineData(10, 0, 12, 12, 0)]
    public void CompareFinalBlockIncludingTheGiftAndTheCap(int current, int gift, int before, int after, int amount)
    {
        var gain = ReminderRuleLogic.BlockBenefit(current, gift, before, after);
        Assert.Equal(ComboBenefitKind.Block, gain.Kind);
        Assert.Equal(amount, gain.Amount);
    }

    [Fact]
    public void PreferredTargetAndAmountStayTogetherAndTiesKeepBattleOrder()
    {
        var options = new ComboTarget<string>[]
        {
            new("large", new(ComboBenefitKind.Damage, 9)),
            new("first", new(ComboBenefitKind.Damage, 3, true)),
            new("second", new(ComboBenefitKind.Damage, 3, true)),
            new("capped", new(ComboBenefitKind.Damage, 0)),
            new("qualitative", null)
        };
        var ranked = ReminderRuleLogic.RankTargets(options);
        Assert.Equal(["first", "second", "large", "qualitative"], ranked.Select(o => o.Enemy));
        Assert.Equal(3, ranked[0].Benefit?.Amount);
    }

    [Fact]
    public void UnquantifiedTargetsRemainUsableWithoutInventingADamageNumber()
    {
        var ranked = ReminderRuleLogic.RankTargets(new ComboTarget<string>[]
            { new("A", null), new("B", null) });
        Assert.Equal(["A", "B"], ranked.Select(o => o.Enemy));
        Assert.All(ranked, o => Assert.Null(o.Benefit));
    }

    [Theory]
    [InlineData(0, false, false, 2.25)]
    [InlineData(0, true, false, 1.5)]
    [InlineData(0, false, true, 1.5)]
    [InlineData(0, true, true, 1)]
    [InlineData(1, false, false, 1.5)]
    [InlineData(1, false, true, 1)]
    [InlineData(2, false, false, 1)]
    public void WeakAndVulnerableContributeOnlyNewMultipliers(int artifact, bool weak, bool vulnerable, double expected)
    {
        decimal factor = ReminderRuleLogic.DualDebuffFactor(artifact, weak, vulnerable, 1.5m, 1.5m);
        Assert.Equal((decimal)expected, factor);
    }

    [Fact]
    public void ReplaysAndMultiHitSetupsDoNotLeaveDeadTargetsOrInventKills()
    {
        Assert.Equal(0, ReminderRuleLogic.RemainingAfterAttack(9, 0, 5, 2));
        Assert.Equal(15, ReminderRuleLogic.RemainingAfterAttack(25, 0, 5, 2));
        Assert.Equal(3, ReminderRuleLogic.RemainingAfterAttack(9, 4, 5, 2));
        Assert.Equal(0, ReminderRuleLogic.DamageBenefit(6, 2, 9, 2, 8).Amount);
        Assert.Equal(6, ReminderRuleLogic.DamageBenefit(6, 2, 9, 2, 40).Amount);
    }
}
