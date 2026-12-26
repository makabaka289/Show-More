using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

internal sealed record ReminderEvaluationContext(
    Player LocalPlayer,
    PlayedCardFacts? PlayedCard,
    IReadOnlyList<Creature> Enemies,
    CombatSynergyContext CombatContext);

internal interface IReminderRule
{
    bool AllowsTrigger(PlayedCardFacts? playedCard, ReminderTriggerScope triggerScope) => true;

    bool AllowsCard(PlayerCombatState playerState, CardModel card, bool onlyPlayable) => true;

    Predicate<DebuffInfo>? CreateDebuffFilter(ReminderEvaluationContext context) => null;

    string? SuggestPair(ComboCandidate first, ComboCandidate second, ComboTargets targets) => null;
}

internal sealed class TriggerScopeRule : IReminderRule
{
    public bool AllowsTrigger(PlayedCardFacts? playedCard, ReminderTriggerScope triggerScope)
        => playedCard is { } card
            ? ReminderRuleLogic.AllowsTrigger(triggerScope, card.IsAttack, card.IsSkill)
            : triggerScope != ReminderTriggerScope.None;
}

internal sealed class PlayabilityRule : IReminderRule
{
    public bool AllowsCard(PlayerCombatState playerState, CardModel card, bool onlyPlayable)
    {
        if (!onlyPlayable)
        {
            return true;
        }

        if (!ReminderRuleLogic.HasEffectiveXCost(card.EnergyCost.CostsX, card.IsUpgraded, playerState.Energy))
        {
            // Unupgraded X-cost cards apply 0 stacks at 0 energy.
            return false;
        }

        try
        {
            return card.CanPlay();
        }
        catch
        {
            return !card.Keywords.Contains(CardKeyword.Unplayable) && playerState.HasEnoughResourcesFor(card, out _);
        }
    }
}

internal sealed class SynergyRelevanceRule : IReminderRule
{
    public Predicate<DebuffInfo> CreateDebuffFilter(ReminderEvaluationContext context)
        => effect => SynergyCatalog.TryGetRule(effect.PowerId, out SynergyRuleSpec spec)
            && ReminderRuleLogic.MatchesCombatCondition(spec.CombatCondition, context.CombatContext)
            && ReminderRuleLogic.MatchesPlayedCard(spec, context.PlayedCard);
}

internal sealed class SynergyRedundancyRule : IReminderRule
{
    public Predicate<DebuffInfo> CreateDebuffFilter(ReminderEvaluationContext context)
        => effect => !SynergyCatalog.TryGetRule(effect.PowerId, out SynergyRuleSpec spec)
            || effect.CanonicalPower is not { } power
            || ReminderRuleLogic.AllowsRedundancy(
                spec.Redundancy,
                context.Enemies,
                enemy => enemy.Powers.Any(applied => applied.Id == power.Id && applied.Amount > 0),
                enemy => enemy.Powers.Any(applied =>
                    applied.Id == power.Id
                    && applied.Amount > 0
                    && !ReferenceEquals(applied.Applier, context.LocalPlayer.Creature)));
}
