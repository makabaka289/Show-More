using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CardReminder.Scripts;

internal sealed record ComboCandidate(
    CardModel Card, ComboCardFacts Facts, IReadOnlyList<DebuffInfo> Effects, DebuffFilter[] Filters);

// Preserve the matched effect: one card can supply different effects for different partners.
internal readonly record struct ComboMatch(string Reason, DebuffInfo? Effect = null);

internal sealed record HandCombo(
    CardModel First, CardModel Second, Player Teammate, ComboMatch Match, int EnergyGap, int EnergyGift,
    int OtherChoices = 0)
{
    public string Reason => Match.Reason;
    public ComboBenefit? Benefit { get; init; }
    public (int Tier, int Amount) Rank => ReminderRuleLogic.Rank(Benefit, EnergyGap);
    public IReadOnlyList<Creature> Targets { get; init; } = [];

    // Positive numbers give Energy. A negative number reduces the second card's cost.
    public int EnergyAdjustment => Reason switch
    {
        "combo_energy" => EnergyGift,
        "combo_exhaust_discount" => -EnergyGap,
        _ => 0
    };
}

/// <summary>Keep card identity and order intact. A preview never consumes a play reminder.</summary>
internal sealed class HandComboRule : IReminderRule
{
    public ComboMatch? SuggestPair(ComboCandidate first, ComboCandidate second, CombatPreview preview)
    {
        if (preview.MatchSpecific(first, second) is { } specific)
        {
            return new ComboMatch(specific);
        }
        if (first.Facts.EnergyGap != 0 || second.Facts.EnergyGap != 0)
        {
            return null;
        }

        foreach (DebuffInfo effect in first.Effects)
        {
            if (effect.IsCardAffliction || !second.Filters.All(filter => filter(first.Card, effect)))
            {
                continue;
            }
            if (ReminderRuleLogic.MatchEffect(effect.PowerId, second.Facts) is { } reason)
            {
                return new ComboMatch(reason, effect);
            }
        }

        return null;
    }
}

internal sealed partial class ReminderRuleEngine
{
    private ComboCandidate AnalyzeCandidate(CardModel card, CombatSynergyContext context,
        CombatPreview preview, int gap = 0, PlayedCardFacts? played = null)
    {
        string entry = card.Id.Entry;
        CardDebuffAnalysis analysis = CardDebuffInspector.AnalyzeCard(card, context);
        PlayedCardFacts play = played ?? CardDebuffInspector.BuildPlayedCardFacts(card, context, analysis)!.Value;
        ComboInputs inputs = CardDebuffInspector.ReadComboInputs(card);
        bool blocksSelf = play.GrantsCardBlock && (card.TargetType != TargetType.AnyAlly || entry == "INTERCEPT");
        bool tracking = context.AnyPlayerHasTracking && card.Owner.Creature.HasPower<TrackingPower>();
        var facts = new ComboCardFacts(entry, play, gap, inputs.EnergyGift, tracking,
            blocksSelf, card.TargetType == TargetType.RandomEnemy, inputs.Doom, inputs.Poison,
            inputs.GrantsAllyBlock, inputs.Exhausts);
        var filters = GetFilters(new ReminderEvaluationContext(card.Owner, play, card, preview, context));
        return new ComboCandidate(card, facts, analysis.Debuffs, filters);
    }

    private HandCombo? EvaluatePair(ComboCandidate first, ComboCandidate second, Player teammate, CombatPreview preview)
    {
        foreach (IReminderRule rule in rules)
        {
            if (rule.SuggestPair(first, second, preview) is not { } match) continue;
            var pair = new HandCombo(first.Card, second.Card, teammate, match,
                second.Facts.EnergyGap, first.Facts.EnergyGift);
            return preview.Describe(pair, first, second);
        }
        return null;
    }

    // Evaluate only the focused card against the opposite hand(s), once per card in either direction.
    public IReadOnlyList<HandCombo> CollectHandCombos(CardModel focus, ComboRoles<CardModel>? roles = null,
        CombatSynergyContext? combatContext = null)
        => EvaluateHandCombos(focus, roles, combatContext, requestedSecond: null);

    // Revalidate a specific pair on both sides of a ping. The recipient's top three may differ.
    internal HandCombo? FindHandCombo(CardModel first, CardModel second)
        => EvaluateHandCombos(first, null, null, second).FirstOrDefault();

    private IReadOnlyList<HandCombo> EvaluateHandCombos(CardModel focus, ComboRoles<CardModel>? roles,
        CombatSynergyContext? combatContext, CardModel? requestedSecond)
    {
        roles?.Clear();
        if (!CombatManager.Instance.IsInProgress
            || focus.CombatState is not { CurrentSide: CombatSide.Player, Players.Count: > 1 } combat
            || LocalContext.GetMe(combat) is not { } local || !CanCooperate(local)
            || focus.Owner is not { } owner || (owner != local && !CanCooperate(owner))
            || owner.PlayerCombatState?.Hand.Cards.Contains(focus) != true)
        {
            return [];
        }

        var enemies = combat.HittableEnemies.Where(enemy => enemy.IsAlive).ToArray();
        if (enemies.Length == 0)
        {
            return [];
        }
        var preview = new CombatPreview(enemies);
        CombatSynergyContext context = combatContext ?? CardDebuffInspector.ResolveCombatContext(combat);

        ComboCandidate? Inspect(CardModel card)
        {
            if (card.Owner.PlayerCombatState is not { } state
                || !ReminderRuleLogic.HasEffectiveXCost(card.EnergyCost.CostsX, card.IsUpgraded, state.Energy,
                    CombatPreview.XHits(card)))
            {
                return null;
            }

            int gap = 0;
            if (!card.CanPlay(out UnplayableReason reason, out _))
            {
                // A gift cannot fix a second blocker (e.g. insufficient stars or a play restriction).
                if (reason != UnplayableReason.EnergyCostTooHigh || card.EnergyCost.CostsX)
                {
                    return null;
                }
                gap = card.EnergyCost.GetAmountToSpend() - state.Energy;
                if (gap <= 0)
                {
                    return null;
                }
            }

            return AnalyzeCandidate(card, context, preview, gap);
        }

        if (Inspect(focus) is not { } selected)
        {
            return [];
        }

        var matches = new List<HandCombo>();
        void Match(ComboCandidate first, ComboCandidate second, Player teammate)
        {
            if (EvaluatePair(first, second, teammate, preview) is not { } suggestion) return;
            roles?.Add(first.Card, second.Card);
            matches.Add(suggestion);
        }

        foreach (Player other in combat.Players)
        {
            if (other == owner || (owner != local && other != local) || !CanCooperate(other))
            {
                continue;
            }
            Player teammate = other == local ? owner : other;
            foreach (CardModel card in other.PlayerCombatState!.Hand.Cards)
            {
                if (requestedSecond != null && !ReferenceEquals(card, requestedSecond))
                {
                    continue;
                }
                if (Inspect(card) is { } candidate)
                {
                    Match(selected, candidate, teammate);
                    if (requestedSecond != null)
                    {
                        return matches;
                    }
                    Match(candidate, selected, teammate);
                }
            }
        }

        if (matches.Count == 0)
        {
            return [];
        }

        // Keep the best live copy, even if it was drawn after a weaker copy of the same title.
        var ranked = matches.OrderByDescending(combo => combo.Rank)
            .ThenBy(combo => ReminderRuleLogic.ComboPriority(combo.Reason))
            .ThenByDescending(combo => combo.Second.Rarity == CardRarity.Basic ? 0 : 1)
            .DistinctBy(combo => (combo.Teammate.NetId, combo.First.Owner.NetId, combo.First.Id,
                combo.First.CurrentUpgradeLevel, combo.Second.Id, combo.Second.CurrentUpgradeLevel))
            // One example per recipient and gap when hovering a gift. An unaffordable card
            // still lists each different source of energy when hovered in the other direction.
            .GroupBy(combo => (combo.Teammate, combo.First, combo.EnergyGap,
                FollowUp: combo.EnergyGap > 0 && combo.First == focus ? null : combo.Second))
            .Select(group => group.First() with { OtherChoices = group.Count() - 1 });
        return ReminderRuleLogic.PickPreviewRows(ranked, combo => ReferenceEquals(combo.First, focus),
            combo => combo.Reason, combo => combo.Rank, combo => combo.Teammate.NetId,
            combo => (ReferenceEquals(combo.First, focus) ? combo.Second : combo.First).Id.Entry);
    }
}
