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
    IReadOnlySet<string>? AppliedPowerIds = null);

public readonly record struct CombatSynergyContext(bool AnyPlayerHasTracking);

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
            PlayedCardMatch.CardBlock => card.GrantsCardBlock,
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
}
