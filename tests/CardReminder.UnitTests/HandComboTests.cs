using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class HandComboTests
{
    private sealed record Copy(string Name);

    [Fact]
    public void TrackingScanIsSharedOnlyWithinOneUnchangedCombatAndFrame()
    {
        int scans = 0;
        bool tracking = false;
        var cache = new CombatSynergyCache<Copy>(_ =>
        {
            scans++;
            return new CombatSynergyContext(tracking);
        });
        var combat = new Copy("combat");
        Assert.False(cache.Get(combat, 1).AnyPlayerHasTracking);
        Assert.False(cache.Get(combat, 1).AnyPlayerHasTracking);
        Assert.Equal(1, scans);

        tracking = true;
        cache.Invalidate();
        Assert.True(cache.Get(combat, 1).AnyPlayerHasTracking);
        Assert.True(cache.Get(combat, 1).AnyPlayerHasTracking);
        Assert.Equal(2, scans);

        tracking = false;
        Assert.False(cache.Get(combat, 2).AnyPlayerHasTracking);
        Assert.Equal(3, scans);
        tracking = true;
        Assert.True(cache.Get(new Copy("combat"), 2).AnyPlayerHasTracking);
        Assert.Equal(4, scans);
    }

    [Fact]
    public void AFullPreviewKeepsBothOrdersAndDifferentBenefits()
    {
        string[] choices = ["first-hit-1", "first-hit-2", "first-hit-3", "first-block", "second-vigor"];
        var rows = ReminderRuleLogic.PickPreviewRows(choices, x => x.StartsWith("first"), x => x.Split('-')[1]);
        Assert.Equal(["first-hit-1", "second-vigor", "first-block"], rows);
    }

    [Fact]
    public void RepeatedBenefitsStillFillThePreviewInPriorityOrder()
    {
        string[] choices = ["a", "b", "c", "d"];
        var rows = ReminderRuleLogic.PickPreviewRows(choices, _ => false, _ => "attack");
        Assert.Equal(["a", "b", "c"], rows);
    }

    [Fact]
    public void HighlightUsesTheActualEligibleCopiesBeforeRowDeduplication()
    {
        var roles = new ComboRoles<Copy>();
        var setup = new Copy("BASH");
        var attacks = Enumerable.Range(0, 5).Select(_ => new Copy("STRIKE")).ToArray();
        foreach (Copy attack in attacks)
        {
            roles.Add(setup, attack);
        }
        Assert.Equal(ComboRole.First, roles[setup]);
        Assert.All(attacks, attack => Assert.Equal(ComboRole.Second, roles[attack]));
        Assert.Equal(ComboRole.None, roles[new Copy("STRIKE")]);
    }

    [Fact]
    public void DifferentOrdersCanCoexistAndResetWithoutLeavingAStaleRole()
    {
        var roles = new ComboRoles<Copy>();
        var a = new Copy("BASH");
        var b = new Copy("GANG_UP");
        var c = new Copy("BLAZE");
        roles.Add(a, b);
        roles.Add(c, a);
        Assert.Equal(ComboRole.Both, roles[a]);
        Assert.Equal(ComboRole.Second, roles[b]);
        Assert.Equal(ComboRole.First, roles[c]);
        roles.Clear();
        Assert.Equal(ComboRole.None, roles[a]);
        Assert.Equal(ComboRole.None, roles[b]);
        Assert.Equal(ComboRole.None, roles[c]);
    }

    private static readonly PlayedCardFacts Attack = new(
        IsAttack: true, IsSkill: false, TargetsEnemy: true, TargetsSingleEnemy: true,
        GrantsCardBlock: false, CostsX: false, ResolvedEnergyCost: 1);

    private static readonly PlayedCardFacts Skill = Attack with { IsAttack = false, IsSkill = true };
    private static readonly PlayedCardFacts Support = Skill with { TargetsEnemy = false, TargetsSingleEnemy = false };

    [Theory]
    [InlineData(SynergyCatalog.StrengthPowerId, false)]
    [InlineData(SynergyCatalog.ConcoctPowerId, false)]
    [InlineData(SynergyCatalog.VigorPowerId, false)]
    [InlineData(SynergyCatalog.VulnerablePowerId, true)]
    [InlineData(SynergyCatalog.UnderworldPowerId, true)]
    public void OstyOnlyBenefitsFromEffectsThatAllowAnotherDealer(string power, bool applies)
    {
        Assert.True(SynergyCatalog.TryGetRule(power, out var rule));
        Assert.True(ReminderRuleLogic.MatchesPlayedCard(rule, Attack));
        Assert.Equal(applies, ReminderRuleLogic.MatchesPlayedCard(rule, Attack with { IsOstyAttack = true }));
    }

    [Theory]
    [InlineData("DEBILITATE", false)]
    [InlineData("BULLY", false)]
    [InlineData("DISMANTLE", false)]
    [InlineData("MOLTEN_FIST", false)]
    [InlineData("BASH", true)]
    [InlineData("SHOCKWAVE", true)]
    public void MentioningAPowerDoesNotAlwaysApplyIt(string entry, bool suppliesVulnerable)
    {
        Assert.Equal(suppliesVulnerable, ReminderRuleLogic.CanSupplyEnemyPower(entry, SynergyCatalog.VulnerablePowerId));
        Assert.False(ReminderRuleLogic.CanSupplyEnemyPower("DEBILITATE", SynergyCatalog.WeakPowerId));
    }

    [Theory]
    [InlineData(7, 2, null)]
    [InlineData(7, 3, "combo_no_escape")]
    [InlineData(11, 0, "combo_no_escape")]
    public void NegativePulseCanCrossTheNextDoomThreshold(int added, int remainder, string? reason)
    {
        var pulse = new ComboCardFacts("NEGATIVE_PULSE", Skill, DoomAdded: added);
        Assert.Equal(reason, ReminderRuleLogic.MatchPair(pulse, new ComboCardFacts("NO_ESCAPE", Skill),
            false, false, remainder));
    }

    [Fact]
    public void GangUpFollowsAttacksThatHitEnemies()
    {
        var gangUp = new ComboCardFacts("GANG_UP", Attack);
        var strike = new ComboCardFacts("STRIKE_IRONCLAD", Attack);
        var thunderclap = new ComboCardFacts("THUNDERCLAP", Attack with { TargetsSingleEnemy = false });
        var fear = new ComboCardFacts("FEAR", Skill);

        Assert.Equal("combo_gang_up", ReminderRuleLogic.MatchPair(strike, gangUp, true, false));
        Assert.Equal("combo_gang_up", ReminderRuleLogic.MatchPair(thunderclap, gangUp, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(fear, gangUp, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(gangUp, strike, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(strike with { EnergyGap = 1 }, gangUp, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(strike, gangUp with { EnergyGap = 1 }, true, true));
    }

    [Fact]
    public void RandomHitsAreOnlyReliableAgainstALoneEnemy()
    {
        var random = new ComboCardFacts("RANDOM", Attack with { TargetsSingleEnemy = false }, RandomTarget: true);
        var gangUp = new ComboCardFacts("GANG_UP", Attack);
        Assert.Null(ReminderRuleLogic.MatchPair(random, gangUp, true, singleEnemy: false));
        Assert.Equal("combo_gang_up", ReminderRuleLogic.MatchPair(random, gangUp, true, singleEnemy: true));
    }

    [Theory]
    [InlineData("BULLY", "combo_bully")]
    [InlineData("MOLTEN_FIST", "combo_molten_fist")]
    [InlineData("DOMINATE", "combo_dominate")]
    [InlineData("DISMANTLE", null)]
    public void StackingVulnerableOnlyBypassesRedundancyWhenAmountMatters(string entry, string? expected)
    {
        var bash = new ComboCardFacts("BASH", Attack with
        {
            AppliedPowerIds = new HashSet<string> { SynergyCatalog.VulnerablePowerId }
        });
        var followUp = new ComboCardFacts(entry, entry == "DOMINATE" ? Skill : Attack);
        Assert.Equal(expected, ReminderRuleLogic.MatchPair(bash, followUp, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(bash with { Play = Attack }, followUp, true, true));
    }

    [Fact]
    public void AGiftDoesNotMakeAnXCostCardIntoAFixedCostCombo()
    {
        var gift = new ComboCardFacts("CONSTELLATION", Support, EnergyGift: 1);
        var xCost = new ComboCardFacts("X", Attack with { CostsX = true }, EnergyGap: 1);
        Assert.Null(ReminderRuleLogic.MatchPair(gift, xCost, true, true));
    }

    [Fact]
    public void MimicCopiesTheOtherPlayersOwnBlock()
    {
        var block = Support with { GrantsCardBlock = true };
        var mimic = new ComboCardFacts("MIMIC", block);
        var defend = new ComboCardFacts("DEFEND_IRONCLAD", block, BlocksSelf: true);
        var lift = new ComboCardFacts("LIFT", block, BlocksSelf: false);

        Assert.Equal("combo_mimic", ReminderRuleLogic.MatchPair(defend, mimic, true, false));
        Assert.Null(ReminderRuleLogic.MatchPair(lift, mimic, true, false));
    }

    [Theory]
    [InlineData(2, 2, "combo_energy")]
    [InlineData(3, 2, "combo_energy")]
    [InlineData(1, 2, null)]
    [InlineData(2, 0, null)]
    public void EnergyNeedsToUnlockAnOtherwiseUnaffordableCard(int gift, int gap, string? expected)
    {
        var provider = new ComboCardFacts("ENERGY_SURGE", Support, EnergyGift: gift);
        var payoff = new ComboCardFacts("KNOCKDOWN", Attack with { ResolvedEnergyCost = 3 }, EnergyGap: gap);

        Assert.Equal(expected, ReminderRuleLogic.MatchPair(provider, payoff, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(provider with { EnergyGap = 1 }, payoff, true, true));
    }

    [Theory]
    [InlineData("DEADLY_POISON")]
    [InlineData("POISONED_STAB")]
    [InlineData("OUTBREAK")]
    public void PoisonEnablesBubbleBubbleButAlwaysAddsToMirage(string entry)
    {
        var source = new ComboCardFacts(entry, entry switch
        {
            "POISONED_STAB" => Attack,
            "OUTBREAK" => Skill with { TargetsSingleEnemy = false },
            _ => Skill
        });
        var bubble = new ComboCardFacts("BUBBLE_BUBBLE", Skill);
        var mirage = new ComboCardFacts("MIRAGE", Support with { GrantsCardBlock = true }, BlocksSelf: true);

        Assert.Equal("combo_poison", ReminderRuleLogic.MatchPair(source, bubble, anyUnpoisoned: true, singleEnemy: false));
        Assert.Null(ReminderRuleLogic.MatchPair(source, bubble, anyUnpoisoned: false, singleEnemy: false));
        Assert.Equal("combo_mirage", ReminderRuleLogic.MatchPair(source, mirage, anyUnpoisoned: false, singleEnemy: true));
        Assert.Null(ReminderRuleLogic.MatchPair(bubble, mirage, true, true));
        Assert.Null(ReminderRuleLogic.MatchPair(source, new ComboCardFacts("STRIKE_SILENT", Attack), true, true));
    }

    [Theory]
    [InlineData("SCOURGE", "combo_no_escape")]
    [InlineData("DEATHBRINGER", "combo_no_escape")]
    [InlineData("NO_ESCAPE", "combo_no_escape")]
    [InlineData("NEGATIVE_PULSE", null)]
    public void DoomAlwaysScalesTimesUpButNoEscapeNeedsTenStacks(string entry, string? noEscapeReason)
    {
        var source = new ComboCardFacts(entry, Skill with { TargetsSingleEnemy = entry is "SCOURGE" or "NO_ESCAPE" });
        var timesUp = new ComboCardFacts("TIMES_UP", Attack with { ResolvedEnergyCost = 2 });
        var noEscape = new ComboCardFacts("NO_ESCAPE", Skill);

        Assert.Equal("combo_doom", ReminderRuleLogic.MatchPair(source, timesUp, false, true));
        Assert.Equal(noEscapeReason, ReminderRuleLogic.MatchPair(source, noEscape, false, true));
        Assert.Null(ReminderRuleLogic.MatchPair(timesUp, noEscape, false, true));
    }

    [Fact]
    public void WeakOnlyBenefitsTheAttackerWithTracking()
    {
        var strike = new ComboCardFacts("STRIKE_SILENT", Attack);

        Assert.Null(ReminderRuleLogic.MatchEffect(SynergyCatalog.WeakPowerId, strike));
        Assert.Equal("combo_tracking", ReminderRuleLogic.MatchEffect(
            SynergyCatalog.WeakPowerId, strike with { HasTracking = true }));
    }

    [Fact]
    public void VulnerableDistinguishesDismantleFromNormalAttacksAndEnemyTargetingSkills()
    {
        const string power = SynergyCatalog.VulnerablePowerId;

        Assert.Null(ReminderRuleLogic.MatchEffect(power, new ComboCardFacts("DEADLY_POISON", Skill)));
        Assert.Equal("combo_vulnerable", ReminderRuleLogic.MatchEffect(power, new ComboCardFacts("STRIKE_IRONCLAD", Attack)));
        Assert.Equal("combo_dismantle", ReminderRuleLogic.MatchEffect(power, new ComboCardFacts("DISMANTLE", Attack)));
    }
}
