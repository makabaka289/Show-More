using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using STS2RitsuLib.Patching.Models;
using STS2RitsuLib.Scaffolding.Godot.NodeAttachments;

namespace CardReminder.Scripts;

/// <summary>Tracks the teammate and debuff pairs already shown during the local turn.</summary>
internal static class ReminderTurnState
{
    private static readonly HashSet<(ulong PlayerId, string PowerId)> Reminded = new();
    private static int _round = -1;
    private static int _playerTurn = -1;
    public static bool PausedPlay { get; private set; }

    public static void Reset()
    {
        _round = _playerTurn = -1;
        Reminded.Clear();
        PausedPlay = false;
        PlayCardDebuffReminder.DismissActive();
    }

    public static void BeginTurn(int round, int playerTurn)
    {
        if (_round != round || _playerTurn != playerTurn)
        {
            Reset();
            _round = round;
            _playerTurn = playerTurn;
        }
    }

    public static List<TeammateDebuffSummary> NewOpportunities(IEnumerable<TeammateDebuffSummary> teammates)
        => Filter(teammates, (playerId, powerId) => !Reminded.Contains((playerId, powerId)));

    public static List<TeammateDebuffSummary> Filter(
        IEnumerable<TeammateDebuffSummary> teammates, Func<ulong, string, bool> include)
    {
        return teammates.Select(teammate => teammate with
            {
                Debuffs = teammate.Debuffs.Where(debuff => include(teammate.Player.NetId, debuff.PowerId)).ToArray()
            })
            .Where(teammate => teammate.Debuffs.Count > 0)
            .ToList();
    }

    public static void MarkShown(IEnumerable<TeammateDebuffSummary> teammates, bool pausedPlay)
    {
        foreach (TeammateDebuffSummary teammate in teammates)
        {
            foreach (DebuffInfo debuff in teammate.Debuffs)
            {
                Reminded.Add((teammate.Player.NetId, debuff.PowerId));
            }
        }

        PausedPlay |= pausedPlay;
    }
}

/// <summary>Shows a local hint after a valid play, with an optional first-play confirmation.</summary>
public sealed class CardPlayReminderPatch : IPatchMethod
{
    public static string PatchId => "card_reminder_try_manual_play";
    public static string Description => "Show teammate debuff reminder when local player plays a card";
    public static bool IsCritical => false;
    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(CardModel), nameof(CardModel.TryManualPlay))];

    public static bool Prefix(CardModel __instance, Creature? target, ref bool __result)
    {
        if (!CardReminderSettings.InterceptFirstPlayOnReminder || !TryShow(__instance, target, pausePlay: true))
        {
            return true;
        }

        __result = false;
        return false;
    }

    public static void Postfix(CardModel __instance, Creature? target, bool __result)
    {
        if (__result && CardReminderSettings.EnablePlayCardReminder
            && !CardReminderSettings.InterceptFirstPlayOnReminder && LocalContext.IsMine(__instance))
        {
            // Leave the native input and action enqueue path before inspecting teammate hands.
            Callable.From(() => { TryShow(__instance, target, pausePlay: false); }).CallDeferred();
        }
    }

    private static bool TryShow(CardModel card, Creature? target, bool pausePlay)
    {
        try
        {
            if (!CardReminderSettings.EnablePlayCardReminder
                || !CombatManager.Instance.IsInProgress || !LocalContext.IsMine(card)
                || (CardReminderSettings.ReminderAttackCardsOnly && card.Type != CardType.Attack)
                || card.Owner is not { PlayerCombatState: { } playerState } owner
                || (card.CombatState ?? owner.Creature.CombatState) is not { } combat
                || combat.Players.Count <= 1)
            {
                return false;
            }

            int round = combat.RoundNumber;
            int turn = playerState.TurnNumber;
            ReminderTurnState.BeginTurn(round, turn);
            if (MultiplayerHudGuard.IsHudObscuredOrHidden()
                || (pausePlay && (ReminderTurnState.PausedPlay || !card.CanPlayTargeting(target))))
            {
                return false;
            }

            List<TeammateDebuffSummary> CollectCurrent()
            {
                if (!CardReminderSettings.EnablePlayCardReminder || !CombatManager.Instance.IsInProgress
                    || pausePlay != CardReminderSettings.InterceptFirstPlayOnReminder
                    || (CardReminderSettings.ReminderAttackCardsOnly && card.Type != CardType.Attack)
                    || !ReferenceEquals(owner.Creature.CombatState, combat)
                    || combat.CurrentSide != CombatSide.Player
                    || combat.RoundNumber != round || owner.PlayerCombatState?.TurnNumber != turn
                    || CombatManager.Instance.IsPlayerReadyToEndTurn(owner))
                {
                    return [];
                }

                return DebuffAnalyzer.CollectTeammateDebuffs(combat, owner, target,
                    pausePlay || CardReminderSettings.ReminderOnlyPlayableDebuffs, playedCard: card);
            }

            List<TeammateDebuffSummary> current = CollectCurrent();
            List<TeammateDebuffSummary> opportunities = ReminderTurnState.NewOpportunities(current);
            if (!PlayCardDebuffReminder.Show(opportunities, current, pausePlay, CollectCurrent))
            {
                return false;
            }

            ReminderTurnState.MarkShown(opportunities, pausePlay);
            return true;
        }
        catch (Exception ex)
        {
            Entry.Logger.Error($"[CardPlayReminderPatch] Error checking teammate debuffs: {ex}");
            return false;
        }
    }
}

/// <summary>
/// Keeps NMultiplayerPlayerState.Hitbox height aligned to the header row so the expanded
/// teammate hand card tray below Player ID receives hover events cleanly.
/// </summary>
public sealed class PlayerStateHitboxPatch : IPatchMethod
{
    public static string PatchId => "card_reminder_player_state_hitbox";

    public static string Description => "Clamp NMultiplayerPlayerState Hitbox height above teammate card tray";

    public static bool IsCritical => false;

    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(NMultiplayerPlayerState), "UpdateSelectionReticleWidth", ignoreIfMissing: true)];

    public static void Postfix(NMultiplayerPlayerState __instance)
    {
        if (ModNodeAttachmentRegistry.For(Entry.ModId).TryGetAttached<NMultiplayerPlayerState, TeammatePlayerStateAttachment>(
                __instance,
                TeammatePlayerStateAttachment.AttachmentId,
                out var attachment))
        {
            attachment.ClampHitboxToHeader(__instance);
        }
    }
}

/// <summary>
/// Suppresses the vanilla NMultiplayerPlayerState potion-obtained floating animation
/// so only our smooth 1.0s potion drop-in transition plays next to teammate Player IDs.
/// </summary>
public sealed class SuppressVanillaPotionObtainedAnimPatch : IPatchMethod
{
    public static string PatchId => "card_reminder_suppress_vanilla_potion_anim";

    public static string Description => "Hide vanilla NMultiplayerPlayerState.OnPotionProcured animation";

    public static bool IsCritical => false;

    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(NMultiplayerPlayerState), "OnPotionProcured", ignoreIfMissing: true)];

    public static bool Prefix()
    {
        return !CardReminderSettings.ShowGoldAndPotions;
    }
}

/// <summary>
/// Notifies teammate resource bars when Player.SyncWithSerializedPlayer silently reloads potions/gold
/// after reconnection or multiplayer state synchronization.
/// </summary>
public sealed class PlayerSyncPatch : IPatchMethod
{
    public static event Action<Player>? PlayerSynced;

    public static string PatchId => "card_reminder_player_sync";

    public static string Description => "Sync teammate resource bar after Player.SyncWithSerializedPlayer";

    public static bool IsCritical => false;

    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(Player), nameof(Player.SyncWithSerializedPlayer), ignoreIfMissing: true)];

    public static void Postfix(Player __instance)
    {
        try
        {
            PlayerSynced?.Invoke(__instance);
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[PlayerSyncPatch] Error notifying sync: {ex.Message}");
        }
    }
}
