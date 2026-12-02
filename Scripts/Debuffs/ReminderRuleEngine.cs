using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

internal sealed class ReminderRuleEngine(params IReminderRule[] rules)
{
    public static ReminderRuleEngine Default { get; } = new(
        new TriggerScopeRule(),
        new PlayabilityRule(),
        new SynergyRelevanceRule(),
        new SynergyRedundancyRule());

    public bool AllowsTrigger(PlayedCardFacts? playedCard, ReminderTriggerScope triggerScope)
        => rules.All(rule => rule.AllowsTrigger(playedCard, triggerScope));

    public List<TeammateDebuffSummary> CollectTeammateDebuffs(
        ICombatState combatState,
        Player localPlayer,
        Creature? targetEnemy,
        bool onlyPlayable,
        CardModel? playedCard = null,
        ReminderTriggerScope triggerScope = ReminderTriggerScope.All,
        PlayedCardFacts? precomputedPlayedCard = null)
    {
        CombatSynergyContext combatContext = CardDebuffInspector.ResolveCombatContext(combatState);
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

        var evalContext = new ReminderEvaluationContext(localPlayer, playedFacts, enemyScope, combatContext);
        var debuffFilters = rules.Select(rule => rule.CreateDebuffFilter(evalContext))
            .OfType<Predicate<DebuffInfo>>()
            .ToArray();

        foreach (Player teammate in combatState.Players)
        {
            if (teammate == localPlayer || !teammate.Creature.IsAlive
                || MultiplayerPlayerInfo.IsPlayerDisconnected(teammate)
                || CombatManager.Instance.IsPlayerReadyToEndTurn(teammate)
                || teammate.PlayerCombatState is not { } pcs || pcs.Hand.IsEmpty)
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
                    if (effect.IsCardAffliction || !debuffFilters.All(filter => filter(effect)))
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
