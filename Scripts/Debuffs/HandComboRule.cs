using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;

namespace CardReminder.Scripts;

internal sealed record ComboCandidate(
    CardModel Card, ComboCardFacts Facts, IReadOnlyList<DebuffInfo> Effects, Predicate<DebuffInfo>[] Filters);

internal readonly record struct ComboTargets(bool AnyUnpoisoned, bool SingleEnemy, int MaxDoomRemainder, bool CanApplyStacks);

internal sealed record HandCombo(
    CardModel First, CardModel Second, Player Teammate, string Reason, int EnergyGap, int EnergyGift,
    int OtherChoices = 0);

/// <summary>Keep card identity and order intact. A preview never consumes a play reminder.</summary>
internal sealed class HandComboRule : IReminderRule
{
    public string? SuggestPair(ComboCandidate first, ComboCandidate second, ComboTargets targets)
    {
        bool canApply = ReminderRuleLogic.CanApplyEnemyEffect(first.Facts.Entry, targets.CanApplyStacks);
        string? specific = ReminderRuleLogic.MatchPair(first.Facts, second.Facts,
            targets.AnyUnpoisoned, targets.SingleEnemy, targets.MaxDoomRemainder, canApply);
        if (specific != null || first.Facts.EnergyGap != 0 || second.Facts.EnergyGap != 0)
        {
            return specific;
        }

        foreach (DebuffInfo effect in first.Effects)
        {
            if (effect.IsCardAffliction || (effect.Kind == EffectKind.EnemyDebuff && !canApply)
                || !second.Filters.All(filter => filter(effect)))
            {
                continue;
            }
            if (ReminderRuleLogic.MatchEffect(effect.PowerId, second.Facts) is { } reason)
            {
                return reason;
            }
        }

        return null;
    }
}

internal sealed partial class ReminderRuleEngine
{
    // Evaluate only the focused card against the opposite hand(s), once per card in either direction.
    public IReadOnlyList<HandCombo> CollectHandCombos(CardModel focus, ComboRoles<CardModel>? roles = null,
        CombatSynergyContext? combatContext = null)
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
        // A single application cannot both strip Artifact and supply the stacks. Compute
        // the threshold only on enemies that could actually receive the first application.
        var receptive = enemies.Where(enemy => !enemy.HasPower<ArtifactPower>()).ToArray();
        var targets = new ComboTargets(receptive.Any(enemy => !enemy.HasPower<PoisonPower>()),
            enemies.Length == 1, receptive.Length == 0 ? 0 : receptive.Max(enemy => enemy.GetPowerAmount<DoomPower>() % 10),
            receptive.Length > 0);
        CombatSynergyContext context = combatContext ?? CardDebuffInspector.ResolveCombatContext(combat);
        bool HasTracking(Player player) => context.AnyPlayerHasTracking && player.Creature.HasPower<TrackingPower>();

        ComboCandidate? Inspect(CardModel card, bool hasTracking)
        {
            if (card.Owner.PlayerCombatState is not { } state
                || !ReminderRuleLogic.HasEffectiveXCost(card.EnergyCost.CostsX, card.IsUpgraded, state.Energy))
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

            string entry = card.Id.Entry;
            CardDebuffAnalysis analysis = CardDebuffInspector.AnalyzeCard(card, context);
            PlayedCardFacts play = CardDebuffInspector.BuildPlayedCardFacts(card, context, analysis)!.Value;
            ComboInputs inputs = CardDebuffInspector.ReadComboInputs(card);
            bool blocksSelf = play.GrantsCardBlock && (card.TargetType != TargetType.AnyAlly || entry == "INTERCEPT");
            var facts = new ComboCardFacts(entry, play, gap, inputs.EnergyGift, hasTracking,
                blocksSelf, card.TargetType == TargetType.RandomEnemy, inputs.Doom, inputs.Poison,
                inputs.GrantsAllyBlock, inputs.Exhausts);
            // The beneficiary, not necessarily the local player, owns the attack and its modifiers.
            var filters = GetFilters(new ReminderEvaluationContext(card.Owner, play, enemies, context));
            return new ComboCandidate(card, facts, analysis.Debuffs, filters);
        }

        if (Inspect(focus, HasTracking(owner)) is not { } selected)
        {
            return [];
        }

        var matches = new List<HandCombo>();
        void Match(ComboCandidate first, ComboCandidate second, Player teammate)
        {
            foreach (IReminderRule rule in rules)
            {
                if (rule.SuggestPair(first, second, targets) is { } reason)
                {
                    roles?.Add(first.Card, second.Card);
                    matches.Add(new HandCombo(first.Card, second.Card, teammate, reason,
                        second.Facts.EnergyGap, first.Facts.EnergyGift));
                    break;
                }
            }
        }

        foreach (Player other in combat.Players)
        {
            if (other == owner || (owner != local && other != local) || !CanCooperate(other))
            {
                continue;
            }
            Player teammate = other == local ? owner : other;
            bool hasTracking = HasTracking(other);
            foreach (CardModel card in other.PlayerCombatState!.Hand.Cards)
            {
                if (Inspect(card, hasTracking) is { } candidate)
                {
                    Match(selected, candidate, teammate);
                    Match(candidate, selected, teammate);
                }
            }
        }

        // Keep narrow payoffs ahead of generic attack buffs. Repeated copies take just one row.
        var ranked = matches.OrderBy(combo => ReminderRuleLogic.ComboPriority(combo.Reason))
            .ThenByDescending(combo => combo.EnergyGap)
            .ThenByDescending(combo => combo.Second.Rarity == CardRarity.Basic ? 0 : 1)
            .DistinctBy(combo => (combo.Teammate.NetId, combo.First.Owner.NetId, combo.First.Id,
                combo.First.CurrentUpgradeLevel, combo.Second.Id, combo.Second.CurrentUpgradeLevel))
            // One example per recipient and gap when hovering a gift. An unaffordable card
            // still lists each different source of energy when hovered in the other direction.
            .GroupBy(combo => (combo.Teammate, combo.First, combo.EnergyGap,
                FollowUp: combo.EnergyGap > 0 && combo.First == focus ? null : combo.Second))
            .Select(group => group.First() with { OtherChoices = group.Count() - 1 });
        return ReminderRuleLogic.PickPreviewRows(ranked, combo => ReferenceEquals(combo.First, focus), combo => combo.Reason);
    }
}
