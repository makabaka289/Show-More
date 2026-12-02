using MegaCrit.Sts2.Core.Entities.Players;
using STS2RitsuLib.Patching.Models;

namespace CardReminder.Scripts;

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
