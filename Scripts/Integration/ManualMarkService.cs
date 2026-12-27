using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

internal sealed record ManualMark(Player Sender, AbstractModel First, AbstractModel? Second, Creature? Target = null);
internal readonly record struct MarkPeer(Player Player, MarkConnection Connection, bool Intended)
{
    internal bool CanReceive => Intended && Connection == MarkConnection.Available;
}

/// <summary>Manual plans need live items, not a built-in synergy or enough energy to play them now.</summary>
internal sealed class ManualMarkService
{
    private readonly ComboPingCooldown _sent = new(ManualMarkPayload.CooldownMs);
    private readonly ComboPingCooldown _received = new(ManualMarkPayload.CooldownMs);

    internal static Player? OwnerOf(AbstractModel item) => item switch
    {
        CardModel { IsMutable: true } card => card.Owner,
        PotionModel { IsMutable: true } potion => potion.Owner,
        _ => null
    };

    internal static bool IsHeld(AbstractModel item)
        => OwnerOf(item) is { } player && item switch
        {
            CardModel card => player.PlayerCombatState?.Hand.Cards.Contains(card) == true,
            PotionModel potion => player.GetPotionSlotIndex(potion) >= 0,
            _ => false
        };

    private static TargetType Targeting(AbstractModel item) => item switch
    {
        CardModel card => card.TargetType,
        PotionModel potion => potion.TargetType,
        _ => TargetType.None
    };

    internal static bool SupportsEnemyTarget(AbstractModel item)
        => Targeting(item) is TargetType.AnyEnemy or TargetType.AllEnemies;

    internal static bool AffectsAllEnemies(AbstractModel item) => Targeting(item) == TargetType.AllEnemies;

    // Preview and send use the same eligibility and cooldown. Looking at a draft
    // must never send anything, consume the cooldown or require a custom client.
    internal IReadOnlyList<MarkPeer> Audience(AbstractModel? first, AbstractModel? second, Creature? target,
        out long recheckMs)
    {
        recheckMs = 0;
        if (RunEventHub.CurrentCombat is not { } combat || LocalContext.GetMe(combat) is not { } me) return [];
        var draft = first == null ? null : Snapshot(combat, me, first, second, target);
        var peers = new List<MarkPeer>(combat.Players.Count - 1);
        long now = Environment.TickCount64;
        foreach (var player in combat.Players)
        {
            if (player == me) continue;
            var link = RunEventHub.MarkConnectionFor(player.NetId, _sent.RemainingMs(player.NetId, now), out long wait);
            bool intended = first == null || (draft != null
                && MarkAudience.Includes(me.NetId, player.NetId, draft.Value.First.Owner, draft.Value.Second?.Owner));
            peers.Add(new MarkPeer(player, link, intended));
            if (wait > 0 && (recheckMs == 0 || wait < recheckMs)) recheckMs = wait;
        }
        return peers;
    }

    internal static bool CanTarget(AbstractModel item, Creature target)
    {
        if (!IsHeld(item) || !VanillaMarkAdapter.IsLiveEnemy(target)
            || !ReferenceEquals(OwnerOf(item)?.Creature.CombatState, target.CombatState)) return false;

        // An area effect can call attention to one enemy without changing the game's targeting.
        // Check target validity independently of energy, since this is a plan for a future play.
        if (AffectsAllEnemies(item)) return true;
        return item switch
        {
            CardModel { TargetType: TargetType.AnyEnemy } card => card.IsValidTarget(target),
            PotionModel { TargetType: TargetType.AnyEnemy } potion => potion.IsValidTarget(target),
            _ => false
        };
    }

    // Returns the number of queued recipients, or -1 if all applicable sends were rate-limited.
    internal int Send(AbstractModel first, AbstractModel? second = null, Creature? target = null)
    {
        if (RunEventHub.CurrentCombat is not { } combat || LocalContext.GetMe(combat) is not { } sender
            || Snapshot(combat, sender, first, second, target) is not { } plan) return 0;

        long now = Environment.TickCount64;
        int queued = 0;
        bool limited = false;
        foreach (Player peer in combat.Players)
        {
            var mark = plan with { Recipient = peer.NetId };
            if (!mark.IsIntendedFor(sender.NetId) || !RunEventHub.CanPing(peer.NetId)) continue;
            if (_sent.IsActive(peer.NetId, now))
            {
                limited = true;
                continue;
            }
            if (!RunEventHub.TrySendMark(peer.NetId, mark.Encode())) continue;
            _sent.Mark(peer.NetId, now);
            queued++;
        }
        return queued == 0 && limited ? -1 : queued;
    }

    internal ManualMark? TryReceive(ulong sender, byte[] data)
    {
        long now = Environment.TickCount64;
        if (_received.IsActive(sender, now) || !RunEventHub.CanPing(sender)
            || !ManualMarkPayload.TryDecode(data, out var mark) || LocalContext.NetId != mark.Recipient
            || Resolve(sender, mark) is not { } resolved) return null;
        _received.Mark(sender, now);
        return resolved;
    }

    internal static bool IsValidRelay(ulong sender, ManualMarkPayload mark) => Resolve(sender, mark) != null;

    private static ManualMark? Resolve(ulong senderId, ManualMarkPayload mark)
    {
        if (!mark.IsIntendedFor(senderId) || RunEventHub.CurrentCombat is not { } combat
            || combat.GetPlayer(senderId) is not { } sender || combat.GetPlayer(mark.Recipient) == null
            || ResolveItem(combat, mark.First) is not { } first) return null;

        var second = mark.Second is { } id ? ResolveItem(combat, id) : null;
        var target = mark.TargetCombatId is uint enemyId ? combat.GetCreature(enemyId) : null;
        if (mark.TargetCombatId.HasValue && target == null) return null;
        // Reconstruct the entire snapshot to check ownership, type, combat, turn and model IDs.
        return Snapshot(combat, sender, first, second, target) is { } current
            && (current with { Recipient = mark.Recipient }) == mark
                ? new ManualMark(sender, first, second, target) : null;
    }

    private static AbstractModel? ResolveItem(ICombatState combat, MarkItemId id)
    {
        if (id.Kind == MarkItemKind.Card)
            return NetCombatCardDb.Instance.TryGetCard(id.Index, out var card) ? card : null;
        var slots = combat.GetPlayer(id.Owner)?.PotionSlots;
        return slots != null && id.Index < slots.Count ? slots[(int)id.Index] : null;
    }

    private static ManualMarkPayload? Snapshot(ICombatState combat, Player sender, AbstractModel first,
        AbstractModel? second, Creature? target)
    {
        if (!CombatManager.Instance.IsInProgress || combat.CurrentSide != CombatSide.Player
            || combat.RunState.RunLocation.roomId is not { } room || sender.PlayerCombatState is not { } state
            || !sender.Creature.IsAlive || !CombatManager.Instance.IsPartOfPlayerTurn(sender)
            || ReferenceEquals(first, second) || Identify(combat, first) is not { } start) return null;

        if (target != null && (second != null || !target.CombatId.HasValue || !CanTarget(first, target))) return null;
        var end = second == null ? null : Identify(combat, second);
        if (second != null && end == null) return null;
        return new ManualMarkPayload(0, combat.RunState.TotalFloor, room, combat.RoundNumber,
            state.TurnNumber, start, end, target?.CombatId);
    }

    private static MarkItemId? Identify(ICombatState combat, AbstractModel item)
    {
        if (OwnerOf(item) is not { PlayerCombatState: { } state } owner || !owner.Creature.IsAlive
            || combat.GetPlayer(owner.NetId) != owner || !IsHeld(item)) return null;
        return item switch
        {
            CardModel card when NetCombatCardDb.Instance.TryGetCardId(card, out uint index) =>
                new MarkItemId(owner.NetId, state.TurnNumber, MarkItemKind.Card, index, card.EntrySortingId),
            PotionModel potion => new MarkItemId(owner.NetId, state.TurnNumber, MarkItemKind.Potion,
                (uint)owner.GetPotionSlotIndex(potion), potion.EntrySortingId),
            _ => null
        };
    }
}
