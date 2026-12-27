using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

internal sealed partial class ReminderRuleEngine(params IReminderRule[] rules)
{
    public static ReminderRuleEngine Default { get; } = new(
        new TriggerScopeRule(),
        new PlayabilityRule(),
        new SynergyRelevanceRule(),
        new CombatBenefitRule(),
        new ImportantNoticeRule(),
        new HandComboRule());

    private DebuffFilter[] GetFilters(ReminderEvaluationContext context)
        => rules.Select(rule => rule.CreateDebuffFilter(context)).OfType<DebuffFilter>().ToArray();

    private static bool CanCooperate(Player player)
        => player.Creature.IsAlive && !MultiplayerPlayerInfo.IsPlayerDisconnected(player)
            && !CombatManager.Instance.IsPlayerReadyToEndTurn(player)
            && player.PlayerCombatState is { Hand.IsEmpty: false };

    public bool AllowsTrigger(PlayedCardFacts? playedCard, ReminderTriggerScope triggerScope)
        => rules.All(rule => rule.AllowsTrigger(playedCard, triggerScope));

    // A play is already accepted by the game. Price it against the actual chosen enemy
    // without asking whether the committed card is still in hand or affordable a second time.
    internal TeammateDebuffSummary? BestMissedPlay(ICombatState combat, Player owner, Creature? target,
        CardModel played, PlayedCardFacts? facts, CombatSynergyContext context, bool onlyPlayable)
    {
        if (facts is not { } play || !play.IsAttack && !play.GrantsCardBlock) return null;
        var enemies = combat.HittableEnemies.Where(e => e.IsAlive &&
            (target is not { IsEnemy: true } || ReferenceEquals(target, e))).ToArray();
        if (enemies.Length == 0) return null;
        var preview = new CombatPreview(enemies);
        var second = AnalyzeCandidate(played, context, preview, played: play);
        HandCombo? best = null;
        foreach (var teammate in combat.Players)
        {
            if (teammate == owner || !CanCooperate(teammate) || teammate.PlayerCombatState is not { } state)
                continue;
            foreach (var card in state.Hand.Cards)
            {
                if (!rules.All(rule => rule.AllowsCard(state, card, onlyPlayable))) continue;
                var first = AnalyzeCandidate(card, context, preview);
                if (EvaluatePair(first, second, teammate, preview) is not { } suggestion
                    || !rules.All(rule => rule.AllowsImportantNotice(suggestion))) continue;
                if (best == null || suggestion.Rank.CompareTo(best.Rank) > 0) best = suggestion;
            }
        }
        if (best == null) return null;
        var effect = best.Match.Effect ?? new DebuffInfo(best.Reason, best.First.Title,
            DebuffVisualCatalog.ResolveComboIcon(best), DebuffVisualCatalog.SynergyBuffColor,
            DebuffCategory.SynergyBuff, null, Kind: EffectKind.AllyBuff);
        return new TeammateDebuffSummary(best.Teammate, MultiplayerPlayerInfo.GetPlayerDisplayName(best.Teammate),
            [effect], [best.First]) { Missed = best };
    }

    internal bool StillAvailable(HandCombo missed, bool onlyPlayable)
        => CanCooperate(missed.Teammate) && missed.Teammate.PlayerCombatState is { } state
            && state.Hand.Cards.Contains(missed.First)
            && rules.All(rule => rule.AllowsCard(state, missed.First, onlyPlayable));

    public List<TeammateDebuffSummary> CollectTeammateDebuffs(
        ICombatState combatState,
        Player localPlayer,
        Creature? targetEnemy,
        bool onlyPlayable,
        CardModel? playedCard = null,
        ReminderTriggerScope triggerScope = ReminderTriggerScope.All,
        PlayedCardFacts? precomputedPlayedCard = null,
        CombatSynergyContext? precomputedContext = null)
    {
        CombatSynergyContext combatContext = precomputedContext ?? CardDebuffInspector.ResolveCombatContext(combatState);
        PlayedCardFacts? playedFacts = precomputedPlayedCard ?? CardDebuffInspector.BuildPlayedCardFacts(playedCard, combatContext);

        var results = new List<TeammateDebuffSummary>();
        if (!AllowsTrigger(playedFacts, triggerScope))
        {
            return results;
        }

        List<Creature> enemyScope = combatState.HittableEnemies
            .Where(enemy => enemy.IsAlive && (targetEnemy is not { IsEnemy: true } || ReferenceEquals(enemy, targetEnemy)))
            .ToList();
        if (enemyScope.Count == 0)
        {
            return results;
        }

        var evalContext = new ReminderEvaluationContext(localPlayer, playedFacts, playedCard,
            new CombatPreview(enemyScope), combatContext);
        var debuffFilters = GetFilters(evalContext);

        foreach (Player teammate in combatState.Players)
        {
            if (teammate == localPlayer || !CanCooperate(teammate) || teammate.PlayerCombatState is not { } pcs)
            {
                continue;
            }

            var teammateEffects = new Dictionary<string, DebuffInfo>(StringComparer.OrdinalIgnoreCase);
            var matchedCards = new List<CardModel>();
            foreach (CardModel card in pcs.Hand.Cards)
            {
                if (!rules.All(rule => rule.AllowsCard(pcs, card, onlyPlayable)))
                {
                    continue;
                }

                CardDebuffAnalysis analysis = CardDebuffInspector.AnalyzeCard(card, combatContext);
                if (!analysis.HasSynergyEffect)
                {
                    continue;
                }

                bool cardContributes = false;
                foreach (DebuffInfo effect in analysis.Debuffs)
                {
                    if (effect.IsCardAffliction || !debuffFilters.All(filter => filter(card, effect)))
                    {
                        continue;
                    }

                    teammateEffects.TryAdd(effect.PowerId, effect);
                    cardContributes = true;
                }

                if (cardContributes)
                {
                    matchedCards.Add(card);
                }
            }

            if (teammateEffects.Count == 0)
            {
                continue;
            }

            List<DebuffInfo> ordered = teammateEffects.Values
                .OrderByDescending(static effect => (int)effect.Category)
                .ThenBy(static effect => effect.PowerId, StringComparer.Ordinal)
                .ToList();

            results.Add(new TeammateDebuffSummary(
                teammate, MultiplayerPlayerInfo.GetPlayerDisplayName(teammate), ordered, matchedCards));
        }

        return results;
    }
}
