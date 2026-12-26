using System;
using System.Collections.Generic;

namespace CardReminder.Scripts;

public enum EffectKind
{
    CardAffliction = 0,
    EnemyDebuff = 1,
    AllyBuff = 2
}

public enum PlayedCardMatch
{
    Any = 0,
    Attack = 1,
    AttackOrEnemyTarget = 2,
    SingleTargetAttack = 3,
    ZeroCostNonXAttack = 4,
    CardBlock = 5,
    Power = 6
}

public enum CombatCondition
{
    None = 0,
    AnyPlayerHasTracking = 1
}

public enum RedundancyPolicy
{
    Stackable = 0,
    SkipIfAllEnemiesHavePower = 1,
    SkipIfAllEnemiesHaveOtherPlayerPower = 2
}

public enum ReminderTriggerScope
{
    All = 0,
    Attack = 1,
    Skill = 2,
    None = 3
}

public sealed record SynergyRuleSpec(
    string PowerId,
    string IconPowerId,
    EffectKind Kind,
    DebuffCategory Category,
    PlayedCardMatch PlayedCardMatch,
    CombatCondition CombatCondition = CombatCondition.None,
    RedundancyPolicy Redundancy = RedundancyPolicy.Stackable,
    bool SkipIfPlayedCardAppliesSamePower = false);

// A payoff describes what it reads from combat, independently of which card supplied it.
internal enum ComboResource
{
    AttackHit, SourceBlock, RecipientBlock, VulnerableStacks, Poison, Doom, Exhaust
}

internal readonly record struct ComboPayoff(
    ComboResource Resource, string Reason, bool NeedsFreshTarget = false,
    bool CountsAllEnemies = false, int Threshold = 1);

/// <summary>
/// Declarative registry of cooperative card effects and reminder trigger rules.
/// Pure C# (no Godot or game assembly dependencies) so unit tests compile it directly.
/// To expand reminder support to more cards, add entries to <see cref="Rules"/> and <see cref="CardEffectPowerIds"/>.
/// </summary>
public static class SynergyCatalog
{
    public const string VulnerablePowerId = "POWER.VULNERABLE_POWER";
    public const string WeakPowerId = "POWER.WEAK_POWER";
    public const string PoisonPowerId = "POWER.POISON_POWER";
    public const string DoomPowerId = "POWER.DOOM_POWER";
    public const string StrengthPowerId = "POWER.STRENGTH_POWER";
    public const string DexterityPowerId = "POWER.DEXTERITY_POWER";
    public const string KnockdownPowerId = "POWER.KNOCKDOWN_POWER";
    public const string TagTeamPowerId = "POWER.TAG_TEAM_POWER";
    public const string FlankingPowerId = "POWER.FLANKING_POWER";
    public const string ConcoctPowerId = "POWER.CONCOCT_POWER";
    public const string FadePowerId = "POWER.FADE_POWER";
    public const string UnderworldPowerId = "POWER.UNDERWORLD_POWER";
    public const string ImitationLearningPowerId = "POWER.IMITATION_LEARNING_POWER";
    public const string OneForAllPowerId = "POWER.ONE_FOR_ALL_POWER";
    public const string VigorPowerId = "POWER.VIGOR_POWER";
    public const string StretchPowerId = "POWER.STRETCH_POWER";
    public const string TrackingPowerId = "POWER.TRACKING_POWER";

    private static readonly Dictionary<string, ComboPayoff> Payoffs = new(StringComparer.Ordinal)
    {
        ["GANG_UP"] = new(ComboResource.AttackHit, "combo_gang_up"),
        ["MIMIC"] = new(ComboResource.SourceBlock, "combo_mimic"),
        ["BODY_SLAM"] = new(ComboResource.RecipientBlock, "combo_block_damage"),
        ["ENTRENCH"] = new(ComboResource.RecipientBlock, "combo_block_double"),
        ["PROLONG"] = new(ComboResource.RecipientBlock, "combo_block_next_turn"),
        ["DEMONIC_SHIELD"] = new(ComboResource.RecipientBlock, "combo_block_transfer"),
        ["BULLY"] = new(ComboResource.VulnerableStacks, "combo_bully"),
        ["MOLTEN_FIST"] = new(ComboResource.VulnerableStacks, "combo_molten_fist"),
        ["DOMINATE"] = new(ComboResource.VulnerableStacks, "combo_dominate"),
        ["BUBBLE_BUBBLE"] = new(ComboResource.Poison, "combo_poison", NeedsFreshTarget: true),
        ["MIRAGE"] = new(ComboResource.Poison, "combo_mirage", CountsAllEnemies: true),
        ["OUTBREAK"] = new(ComboResource.Poison, "combo_poison_trigger", CountsAllEnemies: true),
        ["TIMES_UP"] = new(ComboResource.Doom, "combo_doom"),
        ["NO_ESCAPE"] = new(ComboResource.Doom, "combo_no_escape", Threshold: 10),
        ["MIDNIGHT"] = new(ComboResource.Exhaust, "combo_exhaust_discount")
    };

    internal static bool TryGetPayoff(string entry, out ComboPayoff payoff)
        => Payoffs.TryGetValue(entry, out payoff);

    // Fallback for models without a typed stack variable. An actual value of zero wins.
    internal static int KnownPoison(string entry) => entry switch
    {
        "DEADLY_POISON" => 5,
        "POISONED_STAB" or "BOUNCING_FLASK" => 3,
        "OUTBREAK" => 9,
        _ => 0
    };

    internal static int KnownDoom(string entry) => entry switch
    {
        "SCOURGE" => 13,
        "DEATHBRINGER" => 21,
        "NO_ESCAPE" => 10,
        "NEGATIVE_PULSE" => 7,
        _ => 0
    };

    private static readonly SynergyRuleSpec[] AllRules =
    [
        new(
            PowerId: VulnerablePowerId,
            IconPowerId: VulnerablePowerId,
            Kind: EffectKind.EnemyDebuff,
            Category: DebuffCategory.Vulnerable,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.SkipIfAllEnemiesHavePower,
            SkipIfPlayedCardAppliesSamePower: true),

        new(
            PowerId: WeakPowerId,
            IconPowerId: WeakPowerId,
            Kind: EffectKind.EnemyDebuff,
            Category: DebuffCategory.Weak,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.AnyPlayerHasTracking,
            Redundancy: RedundancyPolicy.SkipIfAllEnemiesHavePower),

        new(
            PowerId: KnockdownPowerId,
            IconPowerId: KnockdownPowerId,
            Kind: EffectKind.EnemyDebuff,
            Category: DebuffCategory.SynergyDebuff,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.SkipIfAllEnemiesHaveOtherPlayerPower),

        new(
            PowerId: TagTeamPowerId,
            IconPowerId: TagTeamPowerId,
            Kind: EffectKind.EnemyDebuff,
            Category: DebuffCategory.SynergyDebuff,
            PlayedCardMatch: PlayedCardMatch.SingleTargetAttack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.SkipIfAllEnemiesHaveOtherPlayerPower),

        new(
            PowerId: FlankingPowerId,
            IconPowerId: FlankingPowerId,
            Kind: EffectKind.EnemyDebuff,
            Category: DebuffCategory.SynergyDebuff,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.SkipIfAllEnemiesHaveOtherPlayerPower),

        new(
            PowerId: StrengthPowerId,
            IconPowerId: StrengthPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.Stackable),

        new(
            PowerId: DexterityPowerId,
            IconPowerId: DexterityPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.CardBlock),

        new(
            PowerId: ConcoctPowerId,
            IconPowerId: PoisonPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.Poison,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.Stackable),

        new(
            PowerId: FadePowerId,
            IconPowerId: DexterityPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.CardBlock),

        new(
            PowerId: UnderworldPowerId,
            IconPowerId: DoomPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.Doom,
            PlayedCardMatch: PlayedCardMatch.Attack),

        new(
            PowerId: ImitationLearningPowerId,
            IconPowerId: ImitationLearningPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.Power),

        new(
            PowerId: OneForAllPowerId,
            IconPowerId: OneForAllPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.ZeroCostNonXAttack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.Stackable),

        new(
            PowerId: VigorPowerId,
            IconPowerId: VigorPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.Attack,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.Stackable),

        new(
            PowerId: StretchPowerId,
            IconPowerId: StretchPowerId,
            Kind: EffectKind.AllyBuff,
            Category: DebuffCategory.SynergyBuff,
            PlayedCardMatch: PlayedCardMatch.CardBlock,
            CombatCondition: CombatCondition.None,
            Redundancy: RedundancyPolicy.Stackable)
    ];

    private static readonly Dictionary<string, SynergyRuleSpec> RulesByPowerId = BuildRulesByPowerId();

    /// <summary>
    /// Enemy-targeting debuff powers automatically discovered via HoverTips / PowerVar inspection.
    /// Regular Poison, Doom, and miscellaneous debuffs are intentionally excluded.
    /// </summary>
    private static readonly HashSet<string> AutoDiscoveredEnemyPowerIds = new(StringComparer.OrdinalIgnoreCase)
    {
        VulnerablePowerId,
        WeakPowerId
    };

    /// <summary>
    /// Explicit card-to-effect mappings for multiplayer synergy cards (including ally buffs and bespoke enemy marks).
    /// </summary>
    private static readonly Dictionary<string, string[]> CardEffectPowerIds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CARD.COORDINATE"] = [StrengthPowerId],
        ["CARD.BLAZE"] = [StrengthPowerId],
        ["CARD.KNOCKDOWN"] = [KnockdownPowerId],
        ["CARD.TAG_TEAM"] = [TagTeamPowerId],
        ["CARD.FLANKING"] = [FlankingPowerId],
        ["CARD.CONCOCT"] = [ConcoctPowerId],
        ["CARD.FADE"] = [FadePowerId],
        ["CARD.UNDERWORLD"] = [UnderworldPowerId],
        ["CARD.IMITATION_LEARNING"] = [ImitationLearningPowerId],
        ["CARD.ONE_FOR_ALL"] = [OneForAllPowerId],
        ["CARD.ENRAPTURE"] = [VigorPowerId, StretchPowerId],
        ["CARD.YOGA"] = [StretchPowerId]
    };

    public static IReadOnlyList<SynergyRuleSpec> Rules => AllRules;

    public static bool TryGetRule(string? powerId, out SynergyRuleSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(powerId) && RulesByPowerId.TryGetValue(powerId, out SynergyRuleSpec? found))
        {
            spec = found;
            return true;
        }

        spec = null!;
        return false;
    }

    public static bool IsAutoDiscoveredEnemyPower(string? powerId)
        => !string.IsNullOrWhiteSpace(powerId) && AutoDiscoveredEnemyPowerIds.Contains(powerId);

    public static bool TryGetCardPowerIds(string? cardId, out IReadOnlyList<string> powerIds)
    {
        if (!string.IsNullOrWhiteSpace(cardId) && CardEffectPowerIds.TryGetValue(cardId, out string[]? mapped))
        {
            powerIds = mapped;
            return true;
        }

        powerIds = Array.Empty<string>();
        return false;
    }

    private static Dictionary<string, SynergyRuleSpec> BuildRulesByPowerId()
    {
        var map = new Dictionary<string, SynergyRuleSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (SynergyRuleSpec rule in AllRules)
        {
            map[rule.PowerId] = rule;
        }

        return map;
    }
}
