using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class CombatBenefitTests
{
    private const string Vulnerable = SynergyCatalog.VulnerablePowerId;

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(2, 3, true)]
    [InlineData(12, 18, true)]
    [InlineData(5, 5, false)]
    public void DamageAmplificationMustChangeTheActualHit(int hit, int boosted, bool expected)
    {
        var target = new EffectTarget(Damage: hit, BoostedDamage: boosted);
        Assert.Equal(expected, ReminderRuleLogic.BenefitsTarget("BASH", "BODY_SLAM", Vulnerable, target));
        Assert.Equal(expected, ReminderRuleLogic.BenefitsTarget("FLANKING", "STRIKE", SynergyCatalog.FlankingPowerId, target));
        Assert.Equal(expected, ReminderRuleLogic.BenefitsTarget("NEUTRALIZE", "STRIKE", SynergyCatalog.WeakPowerId, target));
    }

    [Fact]
    public void NoAttackDamageDoesNotSuppressBlockOrAdditiveBuffs()
    {
        var attack = new PlayedCardFacts(true, false, true, true, false, false, 1);
        var slam = new ComboCardFacts("BODY_SLAM", attack);
        var lift = new ComboCardFacts("LIFT", default, GrantsAllyBlock: true);
        Assert.Equal("combo_block_damage", ReminderRuleLogic.MatchPair(lift, slam, false, true));
        Assert.True(ReminderRuleLogic.BenefitsTarget("BLAZE", "BODY_SLAM", SynergyCatalog.StrengthPowerId, new(Damage: 0)));
        Assert.False(ReminderRuleLogic.BenefitsTarget("UNDERWORLD", "BODY_SLAM", SynergyCatalog.UnderworldPowerId, new(Damage: 0)));
    }

    [Fact]
    public void ArtifactAndRedundancyMustBeCheckedOnTheSameEnemy()
    {
        EffectTarget[] enemies = [new(Artifact: 1), new(Covered: true)];
        Assert.DoesNotContain(enemies, target => ReminderRuleLogic.BenefitsTarget("BASH", "STRIKE", Vulnerable, target));
        Assert.True(ReminderRuleLogic.BenefitsTarget("BASH", "STRIKE", Vulnerable, new()));
        Assert.True(ReminderRuleLogic.BenefitsTarget("EXPOSE", "STRIKE", Vulnerable, new(Artifact: 2)));
    }

    [Theory]
    [InlineData("SHOCKWAVE")]
    [InlineData("UPPERCUT")]
    [InlineData("COMET")]
    [InlineData("FALLING_STAR")]
    public void FirstWeakConsumesOneArtifactBeforeVulnerable(string source)
    {
        Assert.False(ReminderRuleLogic.BenefitsTarget(source, "STRIKE", SynergyCatalog.WeakPowerId, new(Artifact: 1)));
        Assert.True(ReminderRuleLogic.BenefitsTarget(source, "STRIKE", Vulnerable, new(Artifact: 1)));
        Assert.False(ReminderRuleLogic.BenefitsTarget(source, "STRIKE", Vulnerable, new(Artifact: 2)));
    }

    [Fact]
    public void AFinishingSetupLeavesNoTargetForFollowUp()
    {
        Assert.False(ReminderRuleLogic.BenefitsTarget("BASH", "STRIKE", Vulnerable, new(SetupLethal: true)));
        Assert.False(ReminderRuleLogic.BenefitsTarget("KNOCKDOWN", "STRIKE", SynergyCatalog.KnockdownPowerId,
            new(SetupLethal: true)));
    }

    [Fact]
    public void ExtraStacksAndExtraHitsCanMatterWithoutGenericDamageGain()
    {
        Assert.True(ReminderRuleLogic.BenefitsTarget("BASH", "BULLY", Vulnerable, new(Covered: true)));
        Assert.False(ReminderRuleLogic.BenefitsTarget("BASH", "DISMANTLE", Vulnerable, new(Covered: true)));
        Assert.True(ReminderRuleLogic.BenefitsTarget("BASH", "DISMANTLE", Vulnerable, new(Damage: 1, BoostedDamage: 1)));
        Assert.False(ReminderRuleLogic.BenefitsTarget("BASH", "BULLY", Vulnerable, new(Artifact: 1)));
    }

    [Theory]
    [InlineData(6, false, false, true)]
    [InlineData(6, true, true, true)]
    [InlineData(0, false, false, false)]
    public void ConcoctNeedsHpDamageWhileUnderworldAlsoCountsBlock(int hit, bool penetrates, bool poison, bool doom)
    {
        var target = new EffectTarget(Damage: hit, Penetrates: penetrates);
        Assert.Equal(poison, ReminderRuleLogic.BenefitsTarget("CONCOCT", "STRIKE", SynergyCatalog.ConcoctPowerId, target));
        Assert.Equal(doom, ReminderRuleLogic.BenefitsTarget("UNDERWORLD", "STRIKE", SynergyCatalog.UnderworldPowerId, target));
    }

    [Theory]
    [InlineData(SynergyCatalog.ConcoctPowerId)]
    [InlineData(SynergyCatalog.UnderworldPowerId)]
    public void FollowUpCannotApplyPoisonOrDoomToADeadEnemy(string power)
        => Assert.False(ReminderRuleLogic.BenefitsTarget("SOURCE", "STRIKE", power, new(Damage: 8, FollowUpLethal: true)));

    [Fact]
    public void UncertainRandomFollowUpCannotPromiseTheSameTarget()
    {
        var attack = new PlayedCardFacts(true, false, true, false, false, false, 1);
        var source = new ComboCardFacts("BASH", attack with
            { AppliedPowerIds = new HashSet<string> { Vulnerable } });
        var follow = new ComboCardFacts("BULLY", attack, RandomTarget: true);
        Assert.Null(ReminderRuleLogic.MatchPair(source, follow, true, false));
        Assert.Equal("combo_bully", ReminderRuleLogic.MatchPair(source, follow, true, true));
    }

    [Theory]
    [InlineData(2, 5, 0, 1, true, true)]
    [InlineData(2, 5, 0, 2, false, false)]
    [InlineData(2, 5, 5, 1, false, true)]
    [InlineData(2, 5, 9, 0, true, true)]
    [InlineData(2, 5, 10, 0, false, true)]
    public void MultiHitApplicationsConsumeBlockAndArtifactInOrder(
        int hits, int damage, int block, int artifact, bool poison, bool doom)
    {
        var enemy = new EffectTarget(Artifact: artifact, Damage: damage, HitCount: hits, Block: block,
            Penetrates: damage > block);
        Assert.Equal(poison, ReminderRuleLogic.BenefitsTarget("CONCOCT", "TWIN_STRIKE", SynergyCatalog.ConcoctPowerId, enemy));
        Assert.Equal(doom, ReminderRuleLogic.BenefitsTarget("UNDERWORLD", "TWIN_STRIKE", SynergyCatalog.UnderworldPowerId, enemy));
    }

    [Fact]
    public void AnAttackThatAlreadyFinishesTheTargetAfterBashDoesNotNeedAMultiplier()
    {
        var enemy = new EffectTarget(Damage: 6, BoostedDamage: 9, RemainingAfterSetup: 6);
        Assert.False(ReminderRuleLogic.BenefitsTarget("BASH", "STRIKE", Vulnerable, enemy));
        Assert.True(ReminderRuleLogic.BenefitsTarget("BASH", "STRIKE", Vulnerable, enemy with { RemainingAfterSetup = 7 }));
    }

    [Fact]
    public void RandomFollowUpIsReliableWhenAnAreaSetupCoversEveryPossibleTarget()
    {
        int[] enemies = [1, 2];
        bool Match(bool area, bool random, int last) =>
            ReminderRuleLogic.HasUsefulTarget(enemies, area, random, enemy => enemy <= last);
        Assert.True(Match(true, true, 2));
        Assert.False(Match(false, true, 2));
        Assert.False(Match(true, true, 1));
        Assert.True(Match(false, false, 1));
    }

    [Theory]
    [InlineData(true, 0, false)]
    [InlineData(false, 2, true)]
    public void ActualXHitsOverrideCardUpgradeAndEnergyHeuristics(bool upgraded, int hits, bool expected)
        => Assert.Equal(expected, ReminderRuleLogic.HasEffectiveXCost(true, upgraded, 0, hits));

    [Theory]
    [InlineData(Vulnerable)]
    [InlineData(SynergyCatalog.StrengthPowerId)]
    [InlineData(SynergyCatalog.ConcoctPowerId)]
    public void NoHitsCannotUseAttackBonuses(string power)
        => Assert.False(ReminderRuleLogic.BenefitsTarget("SOURCE", "FLECHETTES", power, new(Damage: 5, HitCount: 0)));

    [Fact]
    public void ConditionalWeakRequiresAnAttackIntent()
    {
        var target = new EffectTarget(Attacking: false);
        Assert.False(ReminderRuleLogic.BenefitsTarget("GO_FOR_THE_EYES", "STRIKE", SynergyCatalog.WeakPowerId, target));
        Assert.True(ReminderRuleLogic.BenefitsTarget("GO_FOR_THE_EYES", "STRIKE", SynergyCatalog.WeakPowerId,
            target with { Attacking = true }));
        Assert.True(ReminderRuleLogic.BenefitsTarget("NEUTRALIZE", "STRIKE", SynergyCatalog.WeakPowerId, target));
    }
}
