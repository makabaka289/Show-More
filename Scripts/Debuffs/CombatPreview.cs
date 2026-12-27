using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.ValueProps;

namespace CardReminder.Scripts;

/// <summary>Read-only game previews, shared only within one evaluation of the current hands.</summary>
internal sealed partial class CombatPreview(IReadOnlyList<Creature> enemies)
{
    private sealed record Hit(Creature Dealer, ValueProp Props, decimal Raw, decimal Amount, int Damage, bool Penetrates, bool Lethal);
    private readonly Dictionary<(CardModel, Creature), Hit?> _hits = new();
    private readonly Dictionary<(CardModel, Creature, decimal), int> _boosted = new();
    private readonly Dictionary<(CardModel, Creature), int> _counts = new();
    private readonly Dictionary<(CardModel, Creature?), int> _plays = new();

    private int PlayCount(CardModel card, Creature? target)
    {
        if (card.CombatState is not { } combat) return 1;
        if (card.TargetType is not (TargetType.AnyAlly or TargetType.AnyEnemy)) target = null;
        if (_plays.TryGetValue((card, target), out int count)) return count;
        // Query the modifier only. The post-play hook would spend the duplicate.
        return _plays[(card, target)] =
            Hook.ModifyCardPlayCount(combat, card, card.GetEnchantedReplayCount() + 1, target, out _);
    }

    internal static int? XHits(CardModel card)
        => card.Id.Entry is "WHIRLWIND" or "SKEWER" && card.CombatState is { } combat
            ? Hook.ModifyXValue(combat, card, card.EnergyCost.GetAmountToSpend()) : null;

    private int HitCount(CardModel card, Creature enemy)
    {
        if (_counts.TryGetValue((card, enemy), out int count)) return count;
        if (card.Type != CardType.Attack) return 1;
        var values = card.DynamicVars.Values;
        count = card.Id.Entry == "DISMANTLE" && !enemy.HasPower<VulnerablePower>() ? 1
            : XHits(card) ?? (int?)values.OfType<CalculatedHitCountVar>().FirstOrDefault()?.Calculate(enemy)
            ?? values.OfType<HitCountVar>().FirstOrDefault()?.IntValue ?? 1;
        count = (int)Math.Clamp((long)count * PlayCount(card, enemy), 0, int.MaxValue);
        // Against several enemies only one random hit can be counted on a particular target.
        if (card.TargetType == TargetType.RandomEnemy && enemies.Count > 1) count = Math.Min(count, 1);
        return _counts[(card, enemy)] = count;
    }

    private readonly Dictionary<Creature, bool> _targetable = new();
    private bool CanTarget(CardModel? card, Creature enemy)
    {
        if (card?.TargetType != TargetType.AnyEnemy) return true;
        if (!_targetable.TryGetValue(enemy, out bool allowed))
            _targetable[enemy] = allowed = enemy.IsHittable && enemy.CombatState is { } combat
                && Hook.ShouldAllowTargeting(combat, enemy, out _);
        return allowed && card.IsValidTarget(enemy);
    }

    internal string? MatchSpecific(ComboCandidate first, ComboCandidate second, Creature? onlyEnemy = null)
    {
        if (first.Facts.EnergyGap > 0) return null;
        if (first.Card.TargetType == TargetType.AnyAlly && !first.Card.IsValidTarget(second.Card.Owner.Creature))
            return null;
        if (second.Facts.EnergyGap > 0)
            return ReminderRuleLogic.MatchPair(first.Facts, second.Facts, false, enemies.Count == 1);
        if (!SynergyCatalog.TryGetPayoff(second.Facts.Entry, out var payoff)) return null;

        if (payoff.Resource is ComboResource.RecipientBlock or ComboResource.SourceBlock)
        {
            var reason = ReminderRuleLogic.MatchPair(first.Facts, second.Facts, false, enemies.Count == 1);
            if (reason == null) return null;
            var recipient = payoff.Resource == ComboResource.SourceBlock ? first.Card.Owner : second.Card.Owner;
            return GainsBlock(first.Card, recipient.Creature) ? reason : null;
        }

        foreach (var enemy in enemies)
        {
            if (onlyEnemy != null && !ReferenceEquals(onlyEnemy, enemy)) continue;
            if (!CanTarget(first.Card, enemy) || !CanTarget(second.Card, enemy)) continue;
            int artifact = enemy.GetPowerAmount<ArtifactPower>();
            bool receptive = payoff.Resource == ComboResource.VulnerableStacks
                ? ReminderRuleLogic.CanApplyVulnerable(first.Facts.Entry, artifact) : artifact == 0;
            string? reason = ReminderRuleLogic.MatchPair(first.Facts, second.Facts,
                !enemy.HasPower<PoisonPower>(), enemies.Count == 1, enemy.GetPowerAmount<DoomPower>() % 10, receptive);
            if (reason == null || HitCount(first.Card, enemy) <= 0 || HitCount(second.Card, enemy) <= 0) continue;
            if (RemainingAfterSetup(first.Card, enemy) > 0) return reason;
        }
        return null;
    }

    internal bool HasBenefit(CardModel source, CardModel? followUp, Player beneficiary, DebuffInfo effect,
        Creature? onlyEnemy = null)
    {
        if (source.TargetType == TargetType.AnyAlly && !source.IsValidTarget(beneficiary.Creature)) return false;
        bool debuff = effect.Kind == EffectKind.EnemyDebuff;
        if (!debuff && effect.PowerId is not (SynergyCatalog.ConcoctPowerId or SynergyCatalog.UnderworldPowerId))
            return followUp?.Type != CardType.Attack || (onlyEnemy != null
                ? CanTarget(followUp, onlyEnemy) && HitCount(followUp, onlyEnemy) > 0
                : enemies.Any(e => CanTarget(followUp, e) && HitCount(followUp, e) > 0));
        if (debuff && enemies.Count > 1 && source.TargetType == TargetType.RandomEnemy) return false;

        if (onlyEnemy != null) return Useful(onlyEnemy);
        return ReminderRuleLogic.HasUsefulTarget(enemies, !debuff || source.TargetType == TargetType.AllEnemies,
            followUp?.TargetType == TargetType.RandomEnemy, Useful);

        bool Useful(Creature enemy)
        {
            if (!CanTarget(source, enemy) || !CanTarget(followUp, enemy)) return false;
            var power = effect.CanonicalPower == null ? null :
                enemy.Powers.FirstOrDefault(p => p.Id == effect.CanonicalPower.Id && p.Amount > 0);
            var target = new EffectTarget(Artifact: enemy.GetPowerAmount<ArtifactPower>(), Covered: power != null,
                CoveredByOther: power != null && !ReferenceEquals(power.Applier, beneficiary.Creature),
                HitCount: followUp == null ? null : HitCount(followUp, enemy), Block: enemy.Block,
                Attacking: enemy.Monster?.IntendsToAttack == true);
            bool Benefits(EffectTarget facts)
                => ReminderRuleLogic.BenefitsTarget(source.Id.Entry, followUp?.Id.Entry ?? "", effect.PowerId, facts);
            if (!Benefits(target)) return false;
            long remaining = RemainingAfterSetup(source, enemy);
            if (remaining == 0) return false;
            var hit = followUp == null ? null : Attack(followUp, enemy);
            if (hit == null || followUp == null) return true;
            if (!hit.Props.IsPoweredAttack() && !debuff) return false;
            return Benefits(target with
            {
                Damage = hit.Damage, Penetrates = hit.Penetrates, RemainingAfterSetup = remaining,
                FollowUpLethal = hit.Lethal || (long)hit.Damage * target.HitCount >= remaining,
                BoostedDamage = debuff ? BoostedDamage(source, followUp, enemy, hit, effect.PowerId) : null
            });
        }
    }

    private long RemainingAfterSetup(CardModel source, Creature enemy)
    {
        var setup = Attack(source, enemy);
        if (setup == null) return (long)enemy.CurrentHp + enemy.Block;
        return setup.Lethal ? 0 : ReminderRuleLogic.RemainingAfterAttack(enemy.CurrentHp, enemy.Block,
            setup.Damage, HitCount(source, enemy));
    }

    private bool GainsBlock(CardModel card, Creature recipient)
        => BlockAmount(card, recipient) is not <= 0;

    private Hit? Attack(CardModel card, Creature enemy)
    {
        if (card.Type != CardType.Attack) return null;
        if (_hits.TryGetValue((card, enemy), out var cached)) return cached;
        return _hits[(card, enemy)] = ReadHit(card, enemy);
    }

    // Use the game's preview hooks without writing DynamicVar.PreviewValue, playing a card
    // or attaching a hypothetical power to an actual creature.
    private static Hit? ReadHit(CardModel card, Creature enemy)
    {
        var values = card.DynamicVars.Values;
        decimal raw;
        ValueProp props;
        Creature? dealer = card.Owner.Creature;
        if (values.OfType<CalculatedDamageVar>().FirstOrDefault() is { } calculated)
        {
            raw = calculated.Calculate(enemy);
            props = calculated.Props;
            if (calculated.IsFromOsty) dealer = card.Owner.Osty;
        }
        else if (values.OfType<DamageVar>().FirstOrDefault() is { } damage)
        {
            raw = damage.BaseValue;
            props = damage.Props;
        }
        else if (values.OfType<OstyDamageVar>().FirstOrDefault() is { } osty)
        {
            raw = osty.BaseValue;
            props = osty.Props;
            dealer = card.Owner.Osty;
        }
        else return null;
        if (dealer == null) return null;
        decimal amount = Hook.ModifyDamage(card.Owner.RunState, card.CombatState, enemy, dealer, raw, props,
            card, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _);
        var result = Preview(card, enemy, dealer, props, amount);
        if (result == null)
            return amount == 0 ? new Hit(dealer, props, raw, 0, 0, false, false) : null;
        return new Hit(dealer, props, raw, amount, result.TotalDamage, result.UnblockedDamage > 0, result.WasTargetKilled);
    }

    private static DamageResult? Preview(CardModel card, Creature enemy, Creature dealer, ValueProp props, decimal amount)
        => CreatureCmd.GetDamageResultsPreview(card.Owner.RunState, card.CombatState, enemy, amount, props, dealer,
            card, DamagePreviewTiming.Immediate).FirstOrDefault(r => r.Receiver == enemy);

    private int? BoostedDamage(CardModel source, CardModel card, Creature enemy, Hit hit, string power)
    {
        if (!hit.Props.IsPoweredAttack()) return hit.Damage;
        decimal factor = power switch
        {
            SynergyCatalog.VulnerablePowerId or SynergyCatalog.WeakPowerId
                when ReminderRuleLogic.AppliesWeakBeforeVulnerable(source.Id.Entry)
                && card.Owner.Creature.GetPowerAmount<TrackingPower>() is > 0 and var active =>
                ReminderRuleLogic.DualDebuffFactor(enemy.GetPowerAmount<ArtifactPower>(),
                    enemy.HasPower<WeakPower>(), enemy.HasPower<VulnerablePower>(),
                    1m + active / 100m, VulnerableFactor(card, enemy, hit)),
            SynergyCatalog.VulnerablePowerId => VulnerableFactor(card, enemy, hit),
            // The team-wide Weak badge/reminder also exists for non-holders. Only a holder
            // gets an ordered Tracking suggestion (MatchEffect) and a personal multiplier.
            SynergyCatalog.WeakPowerId when card.Owner.Creature.GetPowerAmount<TrackingPower>() is > 0 and var tracking
                => 1m + tracking / 100m,
            SynergyCatalog.FlankingPowerId => 2m,
            SynergyCatalog.KnockdownPowerId =>
                source.DynamicVars.Values.OfType<PowerVar<KnockdownPower>>().FirstOrDefault()?.BaseValue ?? 2m,
            _ => 0m
        };
        if (factor == 0m) return null;
        if (_boosted.TryGetValue((card, enemy, factor), out var cached)) return cached;
        // Existing bonuses are already in Amount. Only apply the cap again after multiplying.
        decimal amount = Hook.ModifyDamage(card.Owner.RunState, card.CombatState, enemy, hit.Dealer,
            hit.Amount * factor, hit.Props, card, null, ModifyDamageHookType.Cap, CardPreviewMode.Normal, out _);
        return _boosted[(card, enemy, factor)] = Preview(card, enemy, hit.Dealer, hit.Props, amount)?.TotalDamage ?? 0;
    }

    private static decimal VulnerableFactor(CardModel card, Creature enemy, Hit hit)
    {
        decimal factor = 1.5m;
        if (hit.Dealer.Player?.GetRelic<PaperPhrog>() is { } relic)
            factor = relic.ModifyVulnerableMultiplier(enemy, factor, hit.Props, hit.Dealer, card);
        if ((hit.Dealer.GetPower<CrueltyPower>() ?? hit.Dealer.PetOwner?.Creature.GetPower<CrueltyPower>()) is { } cruelty)
            factor = cruelty.ModifyVulnerableMultiplier(enemy, factor, hit.Props, hit.Dealer, card);
        if (enemy.GetPower<DebilitatePower>() is { } debilitate)
            factor = debilitate.ModifyVulnerableMultiplier(enemy, factor, hit.Props, hit.Dealer, card);
        return factor;
    }
}
