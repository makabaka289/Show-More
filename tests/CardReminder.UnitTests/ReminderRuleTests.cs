using System.Collections.Generic;
using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ReminderRuleTests
{
    [Theory]
    [InlineData(ReminderTriggerScope.All, true, false, true)]
    [InlineData(ReminderTriggerScope.All, false, true, true)]
    [InlineData(ReminderTriggerScope.All, false, false, true)]
    [InlineData(ReminderTriggerScope.Attack, true, false, true)]
    [InlineData(ReminderTriggerScope.Attack, false, true, false)]
    [InlineData(ReminderTriggerScope.Skill, true, false, false)]
    [InlineData(ReminderTriggerScope.Skill, false, true, true)]
    [InlineData(ReminderTriggerScope.None, true, false, false)]
    [InlineData(ReminderTriggerScope.None, false, true, false)]
    public void TriggerScopeRuleSupportsAllAttackSkillAndNone(
        ReminderTriggerScope scope, bool isAttack, bool isSkill, bool expected)
        => Assert.Equal(expected, ReminderRuleLogic.AllowsTrigger(scope, isAttack, isSkill));

    [Fact]
    public void SynergyCatalogRegistersAllPlanCardsAndExcludesRegularPoison()
    {
        string[] expectedCards =
        [
            "CARD.COORDINATE",
            "CARD.BLAZE",
            "CARD.KNOCKDOWN",
            "CARD.TAG_TEAM",
            "CARD.FLANKING",
            "CARD.CONCOCT",
            "CARD.FADE",
            "CARD.UNDERWORLD",
            "CARD.IMITATION_LEARNING",
            "CARD.ONE_FOR_ALL",
            "CARD.ENRAPTURE",
            "CARD.YOGA"
        ];

        foreach (string cardId in expectedCards)
        {
            Assert.True(SynergyCatalog.TryGetCardPowerIds(cardId, out IReadOnlyList<string> powerIds), $"Missing mapping for {cardId}");
            Assert.NotEmpty(powerIds);
            foreach (string powerId in powerIds)
            {
                Assert.True(SynergyCatalog.TryGetRule(powerId, out _), $"Missing rule spec for {powerId}");
            }
        }

        // Enrapture provides both Vigor (attack) and Stretch (block).
        Assert.True(SynergyCatalog.TryGetCardPowerIds("CARD.ENRAPTURE", out IReadOnlyList<string> enrapturePowers));
        Assert.Equal([SynergyCatalog.VigorPowerId, SynergyCatalog.StretchPowerId], enrapturePowers);

        // Concoct uses the Poison icon, while regular Poison cards are excluded from auto-discovery.
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.ConcoctPowerId, out SynergyRuleSpec concoctRule));
        Assert.Equal(SynergyCatalog.PoisonPowerId, concoctRule.IconPowerId);
        Assert.False(SynergyCatalog.IsAutoDiscoveredEnemyPower(SynergyCatalog.PoisonPowerId));
        Assert.False(SynergyCatalog.IsAutoDiscoveredEnemyPower("POWER.DOOM_POWER"));

        // Vulnerable and Weak remain auto-discovered for all enemy-targeting debuff cards.
        Assert.True(SynergyCatalog.IsAutoDiscoveredEnemyPower(SynergyCatalog.VulnerablePowerId));
        Assert.True(SynergyCatalog.IsAutoDiscoveredEnemyPower(SynergyCatalog.WeakPowerId));
    }

    [Theory]
    [InlineData("CARD.FADE", SynergyCatalog.FadePowerId, SynergyCatalog.DexterityPowerId, false, true, false)]
    [InlineData("CARD.UNDERWORLD", SynergyCatalog.UnderworldPowerId, SynergyCatalog.DoomPowerId, true, false, false)]
    [InlineData("CARD.IMITATION_LEARNING", SynergyCatalog.ImitationLearningPowerId, SynergyCatalog.ImitationLearningPowerId, false, false, true)]
    public void AllySetupsMatchOnlyTheirCorrespondingPlays(
        string cardId, string powerId, string iconId, bool attack, bool block, bool power)
    {
        Assert.True(SynergyCatalog.TryGetCardPowerIds(cardId, out var powerIds));
        Assert.Equal(powerId, Assert.Single(powerIds));
        Assert.True(SynergyCatalog.TryGetRule(powerId, out var spec));
        Assert.Equal(EffectKind.AllyBuff, spec.Kind);
        Assert.Equal(iconId, spec.IconPowerId);

        var strike = new PlayedCardFacts(IsAttack: true, IsSkill: false, TargetsEnemy: true, TargetsSingleEnemy: true,
            GrantsCardBlock: false, CostsX: false, ResolvedEnergyCost: 1);
        var defend = strike with { IsAttack = false, IsSkill = true, TargetsEnemy = false, TargetsSingleEnemy = false, GrantsCardBlock = true };
        var powerCard = defend with { IsSkill = false, GrantsCardBlock = false, IsPower = true };

        Assert.Equal(attack, ReminderRuleLogic.MatchesPlayedCard(spec, strike));
        Assert.Equal(attack, ReminderRuleLogic.MatchesPlayedCard(spec, strike with { TargetsSingleEnemy = false }));
        Assert.Equal(block, ReminderRuleLogic.MatchesPlayedCard(spec, defend));
        Assert.Equal(attack || block, ReminderRuleLogic.MatchesPlayedCard(spec, strike with { GrantsCardBlock = true }));
        Assert.Equal(power, ReminderRuleLogic.MatchesPlayedCard(spec, powerCard));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(spec, defend with { GrantsCardBlock = false }));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(spec, powerCard with { IsPower = false }));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void WeakRequiresActiveTrackingOnTeam(bool anyPlayerHasTracking, bool expected)
    {
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.WeakPowerId, out SynergyRuleSpec weakSpec));
        Assert.Equal(expected, ReminderRuleLogic.MatchesCombatCondition(
            weakSpec.CombatCondition, new CombatSynergyContext(anyPlayerHasTracking)));
    }

    [Theory]
    [InlineData("SHOCKWAVE")]
    [InlineData("UPPERCUT")]
    [InlineData("COMET")]
    [InlineData("FALLING_STAR")]
    public void DualDebuffBadgesDoNotRequireTrackingButWeakSynergyDoes(string card)
    {
        string[] powers = [SynergyCatalog.VulnerablePowerId, SynergyCatalog.WeakPowerId];
        var badges = powers.Where(power => SynergyCatalog.IsAutoDiscoveredEnemyPower(power)
            && ReminderRuleLogic.CanSupplyEnemyPower(card, power)).ToArray();
        Assert.Equal(powers, badges);
        Assert.Equal(SynergyCatalog.VulnerablePowerId,
            Assert.Single(badges, power => ReminderRuleLogic.IsActiveSynergy(power, default)));
        Assert.All(badges, power => Assert.True(ReminderRuleLogic.IsActiveSynergy(power, new(true))));
    }

    [Fact]
    public void ATooltipMentionOrAfflictionIsNotASourceOfWeakOrVulnerable()
    {
        Assert.False(ReminderRuleLogic.CanSupplyEnemyPower("DEBILITATE", SynergyCatalog.WeakPowerId));
        Assert.False(ReminderRuleLogic.CanSupplyEnemyPower("DEBILITATE", SynergyCatalog.VulnerablePowerId));
        Assert.False(ReminderRuleLogic.IsActiveSynergy("AFFLICTION.GALVANIZED", new(true)));
    }

    [Fact]
    public void OneForAllMatchesOnlyZeroCostNonXAttacks()
    {
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.OneForAllPowerId, out SynergyRuleSpec spec));

        var zeroCostAttack = new PlayedCardFacts(IsAttack: true, IsSkill: false, TargetsEnemy: true, TargetsSingleEnemy: true, GrantsCardBlock: false, CostsX: false, ResolvedEnergyCost: 0);
        var oneCostAttack = zeroCostAttack with { ResolvedEnergyCost = 1 };
        var xCostAttackAtZero = zeroCostAttack with { CostsX = true, ResolvedEnergyCost = 0 };
        var zeroCostSkill = new PlayedCardFacts(IsAttack: false, IsSkill: true, TargetsEnemy: false, TargetsSingleEnemy: false, GrantsCardBlock: true, CostsX: false, ResolvedEnergyCost: 0);

        Assert.True(ReminderRuleLogic.MatchesPlayedCard(spec, zeroCostAttack));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(spec, oneCostAttack));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(spec, xCostAttackAtZero));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(spec, zeroCostSkill));
    }

    [Fact]
    public void EnraptureAndYogaMatchAttackAndBlockEffectsIndependently()
    {
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.VigorPowerId, out SynergyRuleSpec vigor));
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.StretchPowerId, out SynergyRuleSpec stretch));

        var strike = new PlayedCardFacts(IsAttack: true, IsSkill: false, TargetsEnemy: true, TargetsSingleEnemy: true, GrantsCardBlock: false, CostsX: false, ResolvedEnergyCost: 1);
        var defend = new PlayedCardFacts(IsAttack: false, IsSkill: true, TargetsEnemy: false, TargetsSingleEnemy: false, GrantsCardBlock: true, CostsX: false, ResolvedEnergyCost: 1);
        var ironWave = new PlayedCardFacts(IsAttack: true, IsSkill: false, TargetsEnemy: true, TargetsSingleEnemy: true, GrantsCardBlock: true, CostsX: false, ResolvedEnergyCost: 1);

        Assert.True(ReminderRuleLogic.MatchesPlayedCard(vigor, strike));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(stretch, strike));

        Assert.False(ReminderRuleLogic.MatchesPlayedCard(vigor, defend));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(stretch, defend));

        Assert.True(ReminderRuleLogic.MatchesPlayedCard(vigor, ironWave));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(stretch, ironWave));
    }

    [Fact]
    public void TagTeamRequiresSingleTargetAttackWhileFlankingAndKnockdownAllowAoe()
    {
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.TagTeamPowerId, out SynergyRuleSpec tagTeam));
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.FlankingPowerId, out SynergyRuleSpec flanking));
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.KnockdownPowerId, out SynergyRuleSpec knockdown));

        var singleAttack = new PlayedCardFacts(IsAttack: true, IsSkill: false, TargetsEnemy: true, TargetsSingleEnemy: true, GrantsCardBlock: false, CostsX: false, ResolvedEnergyCost: 1);
        var aoeAttack = singleAttack with { TargetsSingleEnemy = false };

        Assert.True(ReminderRuleLogic.MatchesPlayedCard(tagTeam, singleAttack));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(tagTeam, aoeAttack));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(flanking, aoeAttack));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(knockdown, aoeAttack));
    }

    [Fact]
    public void VulnerableSkipsPlaysThatAlreadyApplyVulnerable()
    {
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.VulnerablePowerId, out SynergyRuleSpec vulnerable));

        var bash = new PlayedCardFacts(
            IsAttack: true,
            IsSkill: false,
            TargetsEnemy: true,
            TargetsSingleEnemy: true,
            GrantsCardBlock: false,
            CostsX: false,
            ResolvedEnergyCost: 2,
            AppliedPowerIds: new HashSet<string> { SynergyCatalog.VulnerablePowerId });
        var strike = bash with { AppliedPowerIds = null };

        Assert.False(ReminderRuleLogic.MatchesPlayedCard(vulnerable, bash));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(vulnerable, strike));
    }

    [Fact]
    public void OtherPlayerRedundancyIgnoresLocalPlayersOwnMark()
    {
        var enemies = new[] { (HasAny: true, HasFromTeammate: false) };

        Assert.False(ReminderRuleLogic.AllowsRedundancy(
            RedundancyPolicy.SkipIfAllEnemiesHavePower,
            enemies,
            static e => e.HasAny,
            static e => e.HasFromTeammate));

        Assert.True(ReminderRuleLogic.AllowsRedundancy(
            RedundancyPolicy.SkipIfAllEnemiesHaveOtherPlayerPower,
            enemies,
            static e => e.HasAny,
            static e => e.HasFromTeammate));

        var coveredByTeammate = new[] { (HasAny: true, HasFromTeammate: true) };
        Assert.False(ReminderRuleLogic.AllowsRedundancy(
            RedundancyPolicy.SkipIfAllEnemiesHaveOtherPlayerPower,
            coveredByTeammate,
            static e => e.HasAny,
            static e => e.HasFromTeammate));
    }

    [Theory]
    [InlineData(true, false, 0, false)]
    [InlineData(true, false, 1, true)]
    [InlineData(true, true, 0, true)]
    [InlineData(false, false, 0, true)]
    public void PlayabilityRuleFiltersOnlyUnupgradedXCostCardsWithoutEnergy(
        bool costsX, bool upgraded, int energy, bool expected)
        => Assert.Equal(expected, ReminderRuleLogic.HasEffectiveXCost(costsX, upgraded, energy));
}
