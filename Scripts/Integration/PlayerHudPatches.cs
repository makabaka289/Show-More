using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using STS2RitsuLib.Patching.Models;
using STS2RitsuLib.Scaffolding.Godot.NodeAttachments;

namespace CardReminder.Scripts;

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
