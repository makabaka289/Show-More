using System;
using System.Collections.Generic;
using System.Linq;

namespace CardReminder.Scripts;

public readonly record struct PlayedCardFacts(
    bool IsAttack,
    bool IsSkill,
    bool TargetsEnemy,
    bool TargetsSingleEnemy,
    bool GrantsCardBlock,
    bool CostsX,
    int ResolvedEnergyCost,
    IReadOnlySet<string>? AppliedPowerIds = null,
    bool IsPower = false,
    bool IsOstyAttack = false,
    bool IgnoresBlockBonuses = false);

public readonly record struct CombatSynergyContext(bool AnyPlayerHasTracking);

/// <summary>Share a scan across a HUD refresh and preview, up to the next state change or frame.</summary>
internal sealed class CombatSynergyCache<TCombat>(Func<TCombat, CombatSynergyContext> resolve) where TCombat : class
{
    private TCombat? _combat;
    private ulong _frame;
    private CombatSynergyContext _context;

    public CombatSynergyContext Get(TCombat combat, ulong frame)
    {
        if (!ReferenceEquals(_combat, combat) || _frame != frame)
        {
            _context = resolve(combat);
            _combat = combat;
            _frame = frame;
        }
        return _context;
    }

    public void Invalidate() => _combat = null;
}

[Flags]
internal enum ComboRole
{
    None = 0,
    First = 1,
    Second = 2,
    Both = First | Second
}

/// <summary>Track each actual hand instance, including duplicates omitted from the short preview.</summary>
internal sealed class ComboRoles<T> where T : class
{
    private readonly Dictionary<T, ComboRole> _cards = new(ReferenceEqualityComparer.Instance);

    public ComboRole this[T card] => _cards.GetValueOrDefault(card);

    public void Add(T first, T second)
    {
        _cards[first] = this[first] | ComboRole.First;
        _cards[second] = this[second] | ComboRole.Second;
    }

    public void Clear() => _cards.Clear();
}

// A positive gap means energy is the *only* reason this card cannot be played.
internal readonly record struct ComboCardFacts(
    string Entry, PlayedCardFacts Play, int EnergyGap = 0, int EnergyGift = 0,
    bool HasTracking = false, bool BlocksSelf = false, bool RandomTarget = false, int? DoomAdded = null,
    int? PoisonAdded = null, bool GrantsAllyBlock = false, bool Exhausts = false);

internal readonly record struct ComboInputs(int Poison, int Doom, int EnergyGift, bool GrantsAllyBlock, bool Exhausts);

/// <summary>Evaluates cooperative reminder decisions from facts supplied by the game-facing rules.</summary>
internal static class ReminderRuleLogic
{
    internal static bool AllowsTrigger(ReminderTriggerScope scope, bool isAttack, bool isSkill)
        => scope switch
        {
            ReminderTriggerScope.None => false,
            ReminderTriggerScope.Attack => isAttack,
            ReminderTriggerScope.Skill => isSkill,
            _ => true
        };

    internal static bool AllowsTrigger(bool isAttack, bool attackCardsOnly)
        => AllowsTrigger(attackCardsOnly ? ReminderTriggerScope.Attack : ReminderTriggerScope.All, isAttack, isSkill: !isAttack);

    internal static bool MatchesCombatCondition(CombatCondition condition, CombatSynergyContext context)
        => condition switch
        {
            CombatCondition.AnyPlayerHasTracking => context.AnyPlayerHasTracking,
            _ => true
        };

    internal static bool MatchesPlayedCard(SynergyRuleSpec spec, PlayedCardFacts? played)
    {
        if (played is not { } card)
        {
            return true;
        }

        if (card.IsOstyAttack && spec.PowerId is SynergyCatalog.StrengthPowerId
            or SynergyCatalog.VigorPowerId or SynergyCatalog.ConcoctPowerId)
        {
            // These powers check the dealer, not the owner of the card that ordered the attack.
            return false;
        }

        if (spec.SkipIfPlayedCardAppliesSamePower
            && card.AppliedPowerIds != null
            && card.AppliedPowerIds.Contains(spec.PowerId))
        {
            return false;
        }

        return spec.PlayedCardMatch switch
        {
            PlayedCardMatch.Any => true,
            PlayedCardMatch.Attack => card.IsAttack,
            PlayedCardMatch.AttackOrEnemyTarget => card.IsAttack || card.TargetsEnemy,
            PlayedCardMatch.SingleTargetAttack => card.IsAttack && card.TargetsSingleEnemy,
            PlayedCardMatch.ZeroCostNonXAttack => card.IsAttack && !card.CostsX && card.ResolvedEnergyCost == 0,
            PlayedCardMatch.CardBlock => card.GrantsCardBlock && !card.IgnoresBlockBonuses,
            PlayedCardMatch.Power => card.IsPower,
            _ => true
        };
    }

    internal static bool AllowsRedundancy<TEnemy>(
        RedundancyPolicy policy,
        IEnumerable<TEnemy> enemies,
        Func<TEnemy, bool> hasAnyPower,
        Func<TEnemy, bool> hasOtherPlayerPower)
        => policy switch
        {
            RedundancyPolicy.SkipIfAllEnemiesHavePower => !enemies.All(hasAnyPower),
            RedundancyPolicy.SkipIfAllEnemiesHaveOtherPlayerPower => !enemies.All(hasOtherPlayerPower),
            _ => true
        };

    internal static bool AllowsVulnerable(bool? isAttack, bool targetsEnemy, bool appliesVulnerable)
        => (isAttack != false || targetsEnemy) && !appliesVulnerable;

    internal static bool AllowsAlreadyApplied<TEnemy>(
        DebuffCategory category, IEnumerable<TEnemy> enemies, Func<TEnemy, bool> hasPower)
        => category is not (DebuffCategory.Vulnerable or DebuffCategory.Weak) || !enemies.All(hasPower);

    internal static bool HasEffectiveXCost(bool costsX, bool upgraded, int energy)
        => !costsX || upgraded || energy > 0;

    // These cards explain Vulnerable in a tooltip, but need stacks from another source.
    internal static bool CanSupplyEnemyPower(string entry, string powerId)
        => powerId switch
        {
            SynergyCatalog.VulnerablePowerId => entry is not ("DISMANTLE" or "BULLY" or "MOLTEN_FIST" or "DEBILITATE"),
            SynergyCatalog.WeakPowerId => entry != "DEBILITATE",
            _ => true
        };

    internal static bool CanSupplyAllyPower(string powerId, decimal amount, bool allyTarget)
        => allyTarget && amount > 0 && powerId is (SynergyCatalog.StrengthPowerId
            or SynergyCatalog.DexterityPowerId or SynergyCatalog.VigorPowerId or SynergyCatalog.StretchPowerId);

    internal static bool CanApplyEnemyEffect(string entry, bool hasReceptiveEnemy)
        => hasReceptiveEnemy || entry == "EXPOSE"; // Strips Artifact before applying Vulnerable.

    internal static int ComboPriority(string reason) => reason switch
    {
        "combo_energy" or "combo_exhaust_discount" => 0,
        "combo_vulnerable" or "combo_strength" or "combo_vigor" or "combo_concoct" or "combo_stretch" => 3,
        "combo_multiplier" or "combo_tracking" or "combo_fade" or "combo_dexterity" or "combo_underworld" => 2,
        _ => 1
    };

    // A split border should have an example of each order, even when three teammates
    // hold the same high-priority setup. Keep the best result first.
    internal static IReadOnlyList<T> PickPreviewRows<T>(IEnumerable<T> ranked, Func<T, bool> focusFirst,
        Func<T, string> reason) where T : class
    {
        var rows = ranked.ToList();
        if (rows.Count <= 3)
        {
            return rows;
        }

        var picked = new List<T>(3) { rows[0] };
        rows.RemoveAt(0);
        int opposite = rows.FindIndex(row => focusFirst(row) != focusFirst(picked[0]));
        if (opposite >= 0)
        {
            picked.Add(rows[opposite]);
            rows.RemoveAt(opposite);
        }
        while (picked.Count < 3)
        {
            int next = rows.FindIndex(row => picked.All(p => reason(p) != reason(row)));
            next = Math.Max(0, next);
            picked.Add(rows[next]);
            rows.RemoveAt(next);
        }
        return picked;
    }

    // Follow the direction of the effect. A power mentioned by a card is not necessarily applied.
    internal static ComboInputs ResolveComboInputs(
        string entry, bool enemyTarget, bool allyTarget, int? poison, int? doom, int energy,
        bool grantsBlock, int ownerBlock, bool exhaustsOnPlay, bool isPower, bool isDupe)
    {
        bool givesBlock = allyTarget && grantsBlock && entry switch
        {
            "INTERCEPT" or "MIMIC" => false, // Both give Block to the caster.
            "DEMONIC_SHIELD" => ownerBlock > 0,
            _ => true
        };
        return new ComboInputs(
            enemyTarget && entry != "BUBBLE_BUBBLE" ? Math.Max(0, poison ?? SynergyCatalog.KnownPoison(entry)) : 0,
            enemyTarget && entry is not ("OBLIVION" or "END_OF_DAYS")
                ? Math.Max(0, doom ?? SynergyCatalog.KnownDoom(entry)) : 0,
            allyTarget ? Math.Max(0, energy) : 0, givesBlock,
            exhaustsOnPlay && !isPower && !isDupe);
    }

    // Ordered, preview-only matches. Ordinary poison and doom stay out of the badge/toast catalog.
    internal static string? MatchPair(ComboCardFacts first, ComboCardFacts second, bool anyUnpoisoned,
        bool singleEnemy, int maxDoomRemainder = 0, bool canApplyStacks = true)
    {
        if (first.EnergyGap != 0)
        {
            return null;
        }
        if (second.EnergyGap > 0 && !second.Play.CostsX && first.EnergyGift >= second.EnergyGap)
        {
            return "combo_energy";
        }
        if (!SynergyCatalog.TryGetPayoff(second.Entry, out ComboPayoff payoff))
        {
            return null;
        }
        if (second.EnergyGap > 0)
        {
            // Only suggest a discount if this one play actually makes the card affordable.
            return payoff.Resource == ComboResource.Exhaust && first.Exhausts
                && !second.Play.CostsX && second.EnergyGap == 1 ? payoff.Reason : null;
        }

        bool sameTarget = !first.RandomTarget || singleEnemy;
        bool applies = payoff.Resource switch
        {
            ComboResource.AttackHit => first.Play.IsAttack && first.Play.TargetsEnemy && sameTarget,
            ComboResource.SourceBlock => first.BlocksSelf,
            ComboResource.RecipientBlock => first.GrantsAllyBlock,
            ComboResource.VulnerableStacks => sameTarget && canApplyStacks
                && first.Play.AppliedPowerIds?.Contains(SynergyCatalog.VulnerablePowerId) == true,
            ComboResource.Poison => first.Play.TargetsEnemy && canApplyStacks
                && (first.PoisonAdded ?? SynergyCatalog.KnownPoison(first.Entry)) > 0
                && (payoff.CountsAllEnemies || sameTarget) && (!payoff.NeedsFreshTarget || anyUnpoisoned),
            ComboResource.Doom => first.Play.TargetsEnemy && canApplyStacks && sameTarget
                && ReachesThreshold(first.DoomAdded ?? SynergyCatalog.KnownDoom(first.Entry),
                    maxDoomRemainder, payoff.Threshold),
            _ => false
        };
        return applies ? payoff.Reason : null;
    }

    private static bool ReachesThreshold(int added, int remainder, int threshold)
        => added > 0 && (threshold == 1 || added >= threshold - remainder);

    // The normal relevance and target redundancy rules run before this more specific explanation.
    internal static string? MatchEffect(string powerId, ComboCardFacts second)
        => powerId switch
        {
            SynergyCatalog.VulnerablePowerId when SynergyCatalog.TryGetPayoff(second.Entry, out var payoff)
                && payoff.Resource == ComboResource.VulnerableStacks => payoff.Reason,
            SynergyCatalog.VulnerablePowerId when second.Entry == "DISMANTLE" => "combo_dismantle",
            SynergyCatalog.VulnerablePowerId when second.Play.IsAttack => "combo_vulnerable",
            SynergyCatalog.WeakPowerId when second.HasTracking => "combo_tracking",
            SynergyCatalog.TagTeamPowerId => "combo_tag_team",
            SynergyCatalog.FlankingPowerId or SynergyCatalog.KnockdownPowerId => "combo_multiplier",
            SynergyCatalog.StrengthPowerId => "combo_strength",
            SynergyCatalog.DexterityPowerId => "combo_dexterity",
            SynergyCatalog.ConcoctPowerId => "combo_concoct",
            SynergyCatalog.OneForAllPowerId => "combo_zero_cost",
            SynergyCatalog.VigorPowerId => "combo_vigor",
            SynergyCatalog.StretchPowerId => "combo_stretch",
            SynergyCatalog.FadePowerId => "combo_fade",
            SynergyCatalog.UnderworldPowerId => "combo_underworld",
            SynergyCatalog.ImitationLearningPowerId => "combo_imitation",
            _ => null
        };
}
