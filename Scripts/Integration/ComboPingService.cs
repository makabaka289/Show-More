using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

/// <summary>Validates both ends against the local combat. No player-entered text or actions cross the wire.</summary>
internal sealed class ComboPingService
{
    private readonly ComboPingCooldown _sent = new();
    private readonly ComboPingCooldown _received = new();

    internal bool IsOnCooldown(ulong peerId) => _sent.IsActive(peerId, Environment.TickCount64);

    internal bool TrySend(HandCombo combo)
    {
        ulong peerId = combo.Teammate.NetId;
        if (IsOnCooldown(peerId) || !RunEventHub.CanPing(peerId)
            || LocalContext.NetId is not { } sender || Snapshot(combo.First, combo.Second, sender, peerId) is not { } ping
            || Recheck(combo.First, combo.Second) is not { } current
            || current.Reason != combo.Reason || current.EnergyAdjustment != combo.EnergyAdjustment
            || !RunEventHub.TrySendPing(peerId, ping.Encode()))
        {
            return false;
        }
        _sent.Mark(peerId, Environment.TickCount64);
        return true;
    }

    internal HandCombo? TryReceive(ulong peerId, byte[] payload)
    {
        var db = NetCombatCardDb.Instance;
        if (_received.IsActive(peerId, Environment.TickCount64) || !RunEventHub.CanPing(peerId)
            || !ComboPingPayload.TryDecode(payload, out var ping) || LocalContext.NetId != ping.Recipient
            || !db.TryGetCard(ping.FirstCard, out var first) || first == null
            || !db.TryGetCard(ping.SecondCard, out var second) || second == null
            || Snapshot(first, second, peerId, ping.Recipient) != ping
            || Recheck(first, second) is not { } combo)
        {
            return null;
        }
        _received.Mark(peerId, Environment.TickCount64);
        return combo;
    }

    internal static HandCombo? Recheck(CardModel first, CardModel second)
    {
        try
        {
            // Re-evaluating playability may call another mod's card implementation.
            return ReminderRuleEngine.Default.FindHandCombo(first, second);
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ComboPing] Pair validation failed: {ex.Message}");
            return null;
        }
    }

    internal static bool IsValidRelay(ulong sender, ComboPingPayload ping)
    {
        var db = NetCombatCardDb.Instance;
        return db.TryGetCard(ping.FirstCard, out var first) && first != null
            && db.TryGetCard(ping.SecondCard, out var second) && second != null
            && Snapshot(first, second, sender, ping.Recipient) == ping;
    }

    private static ComboPingPayload? Snapshot(CardModel first, CardModel second, ulong sender, ulong recipient)
    {
        var manager = CombatManager.Instance;
        var db = NetCombatCardDb.Instance;
        if (!manager.IsInProgress || !first.IsMutable || !second.IsMutable
            || first.CombatState is not { CurrentSide: CombatSide.Player } combat
            || !ReferenceEquals(combat, second.CombatState) || combat.RunState.RunLocation.roomId is not { } room
            || sender == recipient || combat.GetPlayer(sender) is not { } source || combat.GetPlayer(recipient) is not { } target
            || !((first.Owner == source && second.Owner == target) || (first.Owner == target && second.Owner == source))
            || !manager.IsPartOfPlayerTurn(source) || !manager.IsPartOfPlayerTurn(target)
            || first.Owner.PlayerCombatState is not { } firstState || second.Owner.PlayerCombatState is not { } secondState
            || !firstState.Hand.Cards.Contains(first) || !secondState.Hand.Cards.Contains(second)
            || !db.TryGetCardId(first, out uint firstId) || !db.TryGetCardId(second, out uint secondId))
        {
            return null;
        }
        // FindHandCombo separately checks live hand membership, readiness, resources and direction.
        return new ComboPingPayload(recipient, combat.RunState.TotalFloor, room, combat.RoundNumber,
            firstState.TurnNumber, secondState.TurnNumber, firstId, secondId);
    }
}
