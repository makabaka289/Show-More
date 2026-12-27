using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.ValueProps;

namespace CardReminder.Scripts;

internal sealed partial class CombatPreview
{
    private readonly Dictionary<Creature, long?> _incoming = new();

    private ComboBenefit EvaluateBlock(Creature recipient, int gift, int normal, int boosted)
    {
        var gain = ReminderRuleLogic.BlockBenefit(recipient.Block, gift, normal, boosted);
        if (gain.Amount == 0) return gain;
        if (!_incoming.TryGetValue(recipient, out var incoming))
            _incoming[recipient] = incoming = IncomingDamage(recipient);
        return gain with
        {
            PreventsDeath = incoming is long damage && ReminderRuleLogic.PreventsLethal(
                recipient.CurrentHp, recipient.Block, normal, gain.Amount, damage)
        };
    }

    private static long? IncomingDamage(Creature recipient)
    {
        // The vanilla intent label uses the local player, even when asked about a teammate.
        // Use the actual recipient for modifiers. Don't promise survival with damage redirection,
        // a one-shot shield or another mechanic that can change the target between hits.
        if (recipient.CombatState is not { } combat || recipient.Player is not { } player
            || player.Osty is { IsAlive: true } || recipient.HasPower<BufferPower>()
            || recipient.HasPower<IntangiblePower>() || combat.Players.Any(p => p.Creature.HasPower<InterceptPower>()))
            return null;
        try
        {
            long incoming = 0;
            foreach (var enemy in combat.GetCreaturesOnSide(CombatSide.Enemy))
            {
                if (!enemy.IsAlive || enemy.Monster is not { IntendsToAttack: true } monster) continue;
                bool known = false;
                foreach (var attack in monster.NextMove.Intents.OfType<AttackIntent>())
                {
                    if (attack.DamageCalc is not { } damage) return null;
                    int hits = attack is MultiAttackIntent ? attack.Repeats : 1;
                    var amount = Hook.ModifyDamage(player.RunState, combat, recipient, enemy, damage(),
                        ValueProp.Move, null, null, ModifyDamageHookType.All, CardPreviewMode.None, out _);
                    incoming += (long)(int)amount * Math.Max(0, hits);
                    known = true;
                }
                if (!known) return null;
            }
            return incoming;
        }
        catch (Exception)
        {
            // A custom intent can depend on data only available during the monster turn.
            // Keep the measured block benefit with no urgency claim.
            return null;
        }
    }
}
