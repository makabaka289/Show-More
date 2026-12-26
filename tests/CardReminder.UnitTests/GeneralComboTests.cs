using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class GeneralComboTests
{
    [Fact]
    public void PureEnemyTargetingIsNotAnAttackAndExposeStripsArtifactFirst()
    {
        Assert.True(SynergyCatalog.TryGetRule(SynergyCatalog.VulnerablePowerId, out var vulnerable));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(vulnerable, EnemySkill));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(vulnerable, Attack));
        Assert.False(ReminderRuleLogic.CanApplyEnemyEffect("BASH", false));
        Assert.True(ReminderRuleLogic.CanApplyEnemyEffect("EXPOSE", false));
        Assert.True(ReminderRuleLogic.CanApplyEnemyEffect("BASH", true));
    }

    [Theory]
    [InlineData(SynergyCatalog.StrengthPowerId)]
    [InlineData(SynergyCatalog.DexterityPowerId)]
    [InlineData(SynergyCatalog.VigorPowerId)]
    [InlineData(SynergyCatalog.StretchPowerId)]
    public void OnlyPositiveAllyBuffsAreInferred(string powerId)
    {
        Assert.True(ReminderRuleLogic.CanSupplyAllyPower(powerId, 1, true));
        Assert.False(ReminderRuleLogic.CanSupplyAllyPower(powerId, 1, false));
        Assert.False(ReminderRuleLogic.CanSupplyAllyPower(powerId, 0, true));
        Assert.False(ReminderRuleLogic.CanSupplyAllyPower(powerId, -1, true));
        Assert.False(ReminderRuleLogic.CanSupplyAllyPower(SynergyCatalog.PoisonPowerId, 1, true));
        Assert.True(SynergyCatalog.TryGetRule(powerId, out var spec));
        Assert.Equal(EffectKind.AllyBuff, spec.Kind);
    }

    [Theory]
    [InlineData(SynergyCatalog.DexterityPowerId)]
    [InlineData(SynergyCatalog.FadePowerId)]
    [InlineData(SynergyCatalog.StretchPowerId)]
    public void DoublingExistingBlockDoesNotBenefitFromPoweredBlockBuffs(string id)
    {
        Assert.True(SynergyCatalog.TryGetRule(id, out var spec));
        var block = Skill with { GrantsCardBlock = true };
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(spec, block));
        Assert.False(ReminderRuleLogic.MatchesPlayedCard(spec, block with { IgnoresBlockBonuses = true }));
    }

    private static readonly PlayedCardFacts Skill = new(
        IsAttack: false, IsSkill: true, TargetsEnemy: false, TargetsSingleEnemy: false,
        GrantsCardBlock: false, CostsX: false, ResolvedEnergyCost: 1);

    private static readonly PlayedCardFacts EnemySkill = Skill with { TargetsEnemy = true, TargetsSingleEnemy = true };
    private static readonly PlayedCardFacts Attack = EnemySkill with { IsAttack = true, IsSkill = false };

    private static ComboCardFacts Source(
        string entry = "CUSTOM_CARD", bool enemy = false, bool ally = false, int? poison = null,
        int? doom = null, int energy = 0, bool block = false, int ownerBlock = 0,
        bool exhaust = false, bool power = false, bool dupe = false)
    {
        var input = ReminderRuleLogic.ResolveComboInputs(entry, enemy, ally, poison, doom, energy,
            block, ownerBlock, exhaust, power, dupe);
        var play = (enemy ? EnemySkill : Skill) with { GrantsCardBlock = block, IsPower = power, IsSkill = !power };
        return new ComboCardFacts(entry, play, EnergyGift: input.EnergyGift, DoomAdded: input.Doom,
            PoisonAdded: input.Poison, GrantsAllyBlock: input.GrantsAllyBlock, Exhausts: input.Exhausts);
    }

    [Fact]
    public void UnregisteredCardsSupplyOnlyTheResourcesTheyActuallyApply()
    {
        var poison = Source("MOD_POISON", enemy: true, poison: 2);
        var doom = Source("MOD_DOOM", enemy: true, doom: 3);
        var mirage = new ComboCardFacts("MIRAGE", Skill);
        var timesUp = new ComboCardFacts("TIMES_UP", Attack);

        Assert.Equal("combo_mirage", ReminderRuleLogic.MatchPair(poison, mirage, false, true));
        Assert.Equal("combo_doom", ReminderRuleLogic.MatchPair(doom, timesUp, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(poison, timesUp, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(doom, mirage, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(mirage, poison, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(poison, new ComboCardFacts("MOD_UNKNOWN", Attack), false, true));
    }

    [Theory]
    [InlineData(1, 8, null)]
    [InlineData(1, 9, "combo_no_escape")]
    [InlineData(9, 1, "combo_no_escape")]
    [InlineData(10, 0, "combo_no_escape")]
    [InlineData(25, 0, "combo_no_escape")]
    [InlineData(0, 9, null)]
    public void NoEscapeUsesTheActualDoomIncreaseAndExistingRemainder(int amount, int remainder, string? expected)
    {
        var source = Source(enemy: true, doom: amount);
        var payoff = new ComboCardFacts("NO_ESCAPE", EnemySkill);
        Assert.Equal(expected, ReminderRuleLogic.MatchPair(source, payoff, false, true, remainder));
    }

    [Fact]
    public void RandomTargetsOnlySupportGlobalPayoffsOrASingleRemainingEnemy()
    {
        var source = Source(enemy: true, poison: 3, doom: 10) with
        {
            RandomTarget = true, Play = EnemySkill with { TargetsSingleEnemy = false }
        };
        var bubble = new ComboCardFacts("BUBBLE_BUBBLE", EnemySkill);
        var timesUp = new ComboCardFacts("TIMES_UP", Attack);
        Assert.Null(ReminderRuleLogic.MatchPair(source, bubble, true, false));
        Assert.Null(ReminderRuleLogic.MatchPair(source, timesUp, true, false));
        Assert.Equal("combo_poison", ReminderRuleLogic.MatchPair(source, bubble, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(source, bubble, false, true));
        Assert.Equal("combo_doom", ReminderRuleLogic.MatchPair(source, timesUp, true, true));
        Assert.Equal("combo_mirage", ReminderRuleLogic.MatchPair(source, new("MIRAGE", Skill), false, false));
        Assert.Equal("combo_poison_trigger", ReminderRuleLogic.MatchPair(source, new("OUTBREAK", EnemySkill), false, false));
    }

    [Theory]
    [InlineData("MIRAGE")]
    [InlineData("OUTBREAK")]
    [InlineData("BUBBLE_BUBBLE")]
    [InlineData("TIMES_UP")]
    [InlineData("NO_ESCAPE")]
    [InlineData("BULLY")]
    public void NoEligibleStackTargetSuppressesEvenGlobalPayoffs(string entry)
    {
        var source = Source(enemy: true, poison: 3, doom: 10) with
        {
            Play = EnemySkill with { AppliedPowerIds = new HashSet<string> { SynergyCatalog.VulnerablePowerId } }
        };
        Assert.Null(ReminderRuleLogic.MatchPair(source, new(entry, EnemySkill), true, true, canApplyStacks: false));
    }

    [Fact]
    public void ConditionalAndIndirectMentionsDoNotCountAsDirectStacks()
    {
        Assert.Equal(0, Source("BUBBLE_BUBBLE", enemy: true, poison: 9).PoisonAdded);
        Assert.Equal(0, Source("OBLIVION", enemy: true, doom: 3).DoomAdded);
        Assert.Equal(0, Source("END_OF_DAYS", enemy: true, doom: 15).DoomAdded);
        var self = Source(poison: 2, doom: 5);
        Assert.Equal(0, self.PoisonAdded);
        Assert.Equal(0, self.DoomAdded);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ExplicitNonPositiveAmountOverridesKnownFallbacks(int amount)
    {
        var poison = Source("DEADLY_POISON", enemy: true, poison: amount);
        var doom = Source("SCOURGE", enemy: true, doom: amount);
        Assert.Null(ReminderRuleLogic.MatchPair(poison, new("MIRAGE", Skill), true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(doom, new("TIMES_UP", Attack), true, true));
    }

    [Theory]
    [InlineData(true, 2, "combo_energy")]
    [InlineData(true, 1, null)]
    [InlineData(true, -1, null)]
    [InlineData(false, 3, null)]
    public void OnlyAllyEnergyCanUnlockAnUnregisteredPayoff(bool ally, int amount, string? expected)
    {
        var gift = Source(ally: ally, energy: amount);
        var payoff = new ComboCardFacts("MOD_ATTACK", Attack with { ResolvedEnergyCost = 3 }, EnergyGap: 2);
        Assert.Equal(expected, ReminderRuleLogic.MatchPair(gift, payoff, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(gift with { EnergyGap = 1 }, payoff, false, true));
    }

    [Fact]
    public void MidnightNeedsOneActualExhaustToCloseExactlyOneEnergyGap()
    {
        var source = Source(exhaust: true);
        var midnight = new ComboCardFacts("MIDNIGHT", Attack with { ResolvedEnergyCost = 4 }, EnergyGap: 1);
        Assert.Equal("combo_exhaust_discount", ReminderRuleLogic.MatchPair(source, midnight, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(source, midnight with { EnergyGap = 0 }, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(source, midnight with { EnergyGap = 2 }, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(source, midnight with { Entry = "MOD_ATTACK" }, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(source with { EnergyGap = 1 }, midnight, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(Source(), midnight, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(Source(exhaust: true, power: true), midnight, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(Source(exhaust: true, dupe: true), midnight, false, true));
    }

    [Theory]
    [InlineData("BODY_SLAM", "combo_block_damage")]
    [InlineData("ENTRENCH", "combo_block_double")]
    [InlineData("PROLONG", "combo_block_next_turn")]
    [InlineData("DEMONIC_SHIELD", "combo_block_transfer")]
    public void BlockMustGoToThePlayerWhoseCardReadsIt(string entry, string reason)
    {
        var grant = Source(ally: true, block: true);
        var defend = Source(block: true) with { BlocksSelf = true };
        var payoff = new ComboCardFacts(entry, entry == "BODY_SLAM" ? Attack : Skill);
        Assert.Equal(reason, ReminderRuleLogic.MatchPair(grant, payoff, true, false));
        Assert.Null(ReminderRuleLogic.MatchPair(defend, payoff, true, false));
        Assert.Null(ReminderRuleLogic.MatchPair(grant, new("MIMIC", Skill), true, false));
        Assert.Equal("combo_mimic", ReminderRuleLogic.MatchPair(defend, new("MIMIC", Skill), true, false));
    }

    [Fact]
    public void TargetingAnAllyDoesNotGuaranteeThatAllyReceivesBlock()
    {
        Assert.False(Source("INTERCEPT", ally: true, block: true).GrantsAllyBlock);
        Assert.False(Source("MIMIC", ally: true, block: true).GrantsAllyBlock);
        Assert.False(Source("DEMONIC_SHIELD", ally: true, block: true, ownerBlock: 0).GrantsAllyBlock);
        Assert.True(Source("DEMONIC_SHIELD", ally: true, block: true, ownerBlock: 1).GrantsAllyBlock);
        Assert.False(Source(ally: true, block: false).GrantsAllyBlock);
    }
}
