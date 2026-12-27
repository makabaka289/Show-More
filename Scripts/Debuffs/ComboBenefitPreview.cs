using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.ValueProps;

namespace CardReminder.Scripts;

// The same evaluation supplies the number, the ordered enemy list and the eligibility
// of the two cards. All memoized values expire with this hand evaluation.
internal sealed partial class CombatPreview
{
    private readonly Dictionary<(CardModel, Creature), int?> _block = new();
    private readonly Dictionary<(CardModel, Creature, string), int?> _powers = new();
    private readonly Dictionary<(CardModel, Creature, decimal), int?> _increased = new();

    internal HandCombo? Describe(HandCombo pair, ComboCandidate first, ComboCandidate second)
    {
        if (pair.Reason == "combo_energy")
            return pair with { Benefit = new(ComboBenefitKind.Energy, pair.EnergyGift) };
        if (pair.Reason == "combo_exhaust_discount")
            return pair with { Benefit = new(ComboBenefitKind.Discount, pair.EnergyGap) };

        if (pair.Reason is "combo_block_double" or "combo_mimic" or "combo_fade" or "combo_dexterity" or "combo_stretch")
        {
            var block = ExtraBlock(pair);
            return block is { Amount: <= 0 } ? null : pair with { Benefit = block };
        }

        bool selectable = pair.First.TargetType == TargetType.AnyEnemy || pair.Second.TargetType == TargetType.AnyEnemy;
        bool damage = pair.Reason is "combo_vulnerable" or "combo_tracking" or "combo_multiplier"
            or "combo_dismantle" or "combo_strength" or "combo_vigor" or "combo_zero_cost" or "combo_block_damage";
        // Never suggest aiming a random or all-enemy action at an individual enemy.
        if (!selectable && (!damage || enemies.Count != 1)) return pair;

        // Shockwave can help one enemy via Vulnerable and another via Tracking.
        // Keep both in the same row and use the preferred enemy's explanation.
        DebuffInfo? alternate = null;
        if (pair.Match.Effect is { } primary && second.Facts.HasTracking
            && ReminderRuleLogic.AppliesWeakBeforeVulnerable(first.Facts.Entry))
        {
            alternate = first.Effects.FirstOrDefault(e => e.PowerId != primary.PowerId
                && e.PowerId is SynergyCatalog.VulnerablePowerId or SynergyCatalog.WeakPowerId
                && second.Filters.All(filter => filter(first.Card, e)));
        }
        var options = new List<ComboTarget<Creature>>(enemies.Count);
        Dictionary<Creature, ComboMatch>? alternatives = null;
        foreach (var enemy in enemies)
        {
            if (!CanTarget(pair.First, enemy) || !CanTarget(pair.Second, enemy)) continue;
            HandCombo choice = pair;
            bool valid = pair.Match.Effect is { } effect
                ? HasBenefit(pair.First, pair.Second, pair.Second.Owner, effect, enemy)
                : MatchSpecific(first, second, enemy) == pair.Reason;
            if (!valid)
            {
                if (alternate == null || !HasBenefit(pair.First, pair.Second, pair.Second.Owner, alternate, enemy)
                    || ReminderRuleLogic.MatchEffect(alternate.PowerId, second.Facts) is not { } reason) continue;
                choice = pair with { Match = new ComboMatch(reason, alternate) };
                (alternatives ??= new())[enemy] = choice.Match;
            }
            var gain = damage ? ExtraDamage(choice, enemy) : null;
            options.Add(new(enemy, gain));
        }
        var ranked = ReminderRuleLogic.RankTargets(options);
        if (ranked.Length == 0) return null;
        return pair with
        {
            Match = alternatives?.GetValueOrDefault(ranked[0].Enemy, pair.Match) ?? pair.Match,
            Benefit = ranked[0].Benefit,
            Targets = selectable ? ranked.Select(t => t.Enemy).ToArray() : []
        };
    }

    private ComboBenefit? ExtraDamage(HandCombo pair, Creature enemy)
    {
        var card = pair.Second;
        if (Attack(card, enemy) is not { } hit || !hit.Props.IsPoweredAttack()
            || card.TargetType == TargetType.RandomEnemy && enemies.Count > 1) return null;
        int hits = HitCount(card, enemy);
        int boostedHits = hits;
        int plays = PlayCount(card, enemy);
        if (plays > 1 && (pair.Reason == "combo_vigor" || card.Owner.Creature.HasPower<VigorPower>()
            || card.DynamicVars.Values.OfType<CalculatedHitCountVar>().Any())) return null;
        if (PlayCount(pair.First, pair.First.TargetType == TargetType.AnyAlly ? card.Owner.Creature : enemy) > 1)
            return null; // Repeated setups may stack a buff or consume Artifact between applications.
        int? improved;
        if (pair.Reason == "combo_block_damage")
        {
            if (BlockAmount(pair.First, card.Owner.Creature) is not int block) return null;
            improved = IncreasedHit(card, enemy, hit, card.DynamicVars.ExtraDamage.BaseValue * block);
        }
        else if (pair.Reason is "combo_strength" or "combo_vigor" or "combo_zero_cost")
        {
            // Multiplicative enchantments are applied before flat power bonuses.
            // Do not multiply a hypothetical bonus along with the base damage.
            if (card.Enchantment != null || Bonus(pair) is not int bonus) return null;
            improved = IncreasedHit(card, enemy, hit, bonus);
        }
        else
        {
            if (pair.Match.Effect is not { } effect) return null;
            improved = BoostedDamage(pair.First, card, enemy, hit, effect.PowerId);
            if (pair.Reason == "combo_dismantle")
                boostedHits = (card.DynamicVars.Values.OfType<HitCountVar>().FirstOrDefault()?.IntValue ?? 1) * plays;
        }
        if (improved == null) return null;
        return ReminderRuleLogic.DamageBenefit(hit.Damage, hits, improved.Value, boostedHits,
            RemainingAfterSetup(pair.First, enemy));
    }

    private int? IncreasedHit(CardModel card, Creature enemy, Hit hit, decimal extra)
    {
        var key = (card, enemy, extra);
        if (_increased.TryGetValue(key, out var known)) return known;
        decimal amount = Hook.ModifyDamage(card.Owner.RunState, card.CombatState, enemy, hit.Dealer, hit.Raw + extra,
            hit.Props, card, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _);
        return _increased[key] = Preview(card, enemy, hit.Dealer, hit.Props, amount)?.TotalDamage;
    }

    private int? Bonus(HandCombo pair)
    {
        var source = pair.First;
        var recipient = pair.Second.Owner.Creature;
        var key = (source, recipient, pair.Reason);
        if (_powers.TryGetValue(key, out var known)) return known;
        int? Read<T>() where T : PowerModel
        {
            if (source.CombatState is not { } combat
                || source.DynamicVars.Values.OfType<PowerVar<T>>().FirstOrDefault() is not { } variable) return null;
            var power = ModelDb.Power<T>();
            var giver = source.Owner.Creature;
            decimal given = Hook.ModifyPowerAmountGiven(combat, power, giver, variable.BaseValue, recipient, source, out _);
            return (int)Hook.ModifyPowerAmountReceived(combat, power, recipient, given, giver, out _);
        }
        return _powers[key] = pair.Reason switch
        {
            "combo_strength" => Read<StrengthPower>(),
            "combo_zero_cost" => Read<OneForAllPower>(),
            "combo_vigor" => Read<VigorPower>(),
            "combo_dexterity" or "combo_fade" => Read<DexterityPower>(),
            "combo_stretch" => Read<StretchPower>(),
            _ => null
        };
    }

    private ComboBenefit? ExtraBlock(HandCombo pair)
    {
        var card = pair.Second;
        var owner = card.Owner.Creature;
        int current = owner.Block;
        if (PlayCount(card, pair.First.Owner.Creature) != 1 || PlayCount(pair.First, owner) != 1) return null;
        if (pair.Reason == "combo_block_double")
        {
            if (BlockAmount(pair.First, owner) is not int gift || card.CombatState is not { } combat) return null;
            int Double(int block) => (int)Hook.ModifyBlock(combat, owner, block, ValueProp.Unpowered | ValueProp.Move,
                card, null, out _);
            return EvaluateBlock(owner, gift, Double(current), Double(current + gift));
        }
        if (pair.Reason == "combo_mimic")
        {
            var target = pair.First.Owner.Creature;
            if (BlockAmount(pair.First, target) is not int gift || card.CombatState is not { } combat
                || card.DynamicVars.Values.OfType<CalculatedBlockVar>().FirstOrDefault() is not { } copy) return null;
            decimal raw = copy.Calculate(target);
            int Copy(decimal amount) => (int)Hook.ModifyBlock(combat, owner, amount, copy.Props, card, null, out _);
            return EvaluateBlock(owner, 0, Copy(raw), Copy(raw + gift));
        }
        // A freely chosen ally may have different modifiers. Leave that gain qualitative.
        if (card.TargetType is TargetType.AnyAlly or TargetType.AllAllies || card.Enchantment != null
            || Bonus(pair) is not int bonus || BlockAmount(card, owner) is not int before
            || BlockAmount(card, owner, bonus) is not int after) return null;
        return EvaluateBlock(owner, 0, before, after);
    }

    private int? BlockAmount(CardModel card, Creature recipient, int extra = 0)
    {
        if (extra == 0 && _block.TryGetValue((card, recipient), out var known)) return known;
        if ((card.CombatState ?? recipient.CombatState) is not { } combat) return null;
        int? Resolve(decimal raw, ValueProp props)
        {
            if (extra != 0 && !props.IsPoweredCardOrMonsterMoveBlock()) return null;
            var modified = Hook.ModifyBlock(combat, recipient, raw + extra, props, card, null, out _);
            return (int)Math.Min(ReminderRuleLogic.BlockLimit - recipient.Block, modified);
        }
        int? amount = null;
        if (card.Id.Entry == "ENTRENCH")
            amount = Resolve(card.Owner.Creature.Block, ValueProp.Unpowered | ValueProp.Move);
        else if (card.DynamicVars.Values.OfType<BlockVar>().FirstOrDefault() is { } block)
            amount = Resolve(block.BaseValue, block.Props);
        else if (card.DynamicVars.Values.OfType<CalculatedBlockVar>().FirstOrDefault() is { } calculated)
            amount = Resolve(calculated.Calculate(recipient), calculated.Props);
        if (extra == 0) _block[(card, recipient)] = amount;
        return amount;
    }
}
