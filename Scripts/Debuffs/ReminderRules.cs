using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

internal sealed record ReminderEvaluationContext(
    Player LocalPlayer,
    PlayedCardFacts? PlayedCard,
    CardModel? FollowUp,
    CombatPreview Preview,
    CombatSynergyContext CombatContext);

internal delegate bool DebuffFilter(CardModel source, DebuffInfo effect);

internal interface IReminderRule
{
    bool AllowsTrigger(PlayedCardFacts? playedCard, ReminderTriggerScope triggerScope) => true;

    bool AllowsCard(PlayerCombatState playerState, CardModel card, bool onlyPlayable) => true;

    DebuffFilter? CreateDebuffFilter(ReminderEvaluationContext context) => null;

    bool AllowsImportantNotice(HandCombo combo) => true;

    ComboMatch? SuggestPair(ComboCandidate first, ComboCandidate second, CombatPreview preview) => null;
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

        if (!ReminderRuleLogic.HasEffectiveXCost(card.EnergyCost.CostsX, card.IsUpgraded, playerState.Energy,
            CombatPreview.XHits(card)))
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
    public DebuffFilter CreateDebuffFilter(ReminderEvaluationContext context)
        => (_, effect) => SynergyCatalog.TryGetRule(effect.PowerId, out SynergyRuleSpec spec)
            && ReminderRuleLogic.MatchesCombatCondition(spec.CombatCondition, context.CombatContext)
            && ReminderRuleLogic.MatchesPlayedCard(spec, context.PlayedCard);
}

internal sealed class CombatBenefitRule : IReminderRule
{
    public DebuffFilter CreateDebuffFilter(ReminderEvaluationContext context)
        => (source, effect) => context.Preview.HasBenefit(source, context.FollowUp, context.LocalPlayer, effect);
}

internal sealed class ImportantNoticeRule : IReminderRule
{
    public bool AllowsImportantNotice(HandCombo combo)
        => ReminderRuleLogic.IsImportant(combo.Benefit);
}
