using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;

namespace CardReminder.Scripts;

/// <summary>
/// Centralized check for whether the multiplayer player list HUD is currently obscured
/// by full-screen UI (Map, Capstone screens like Pause/Settings/Piles/Expanded Player State,
/// Overlay screens like card selection/rewards) or hidden/faded out via AnimHide().
/// </summary>
internal static class MultiplayerHudGuard
{
    /// <summary>
    /// True when a modal/fullscreen UI screen is open over the combat room
    /// (Map, Capstone, OverlayStack, or our own Debuff Reminder overlay).
    /// </summary>
    public static bool IsScreenObscuringHud(bool includeReminder = true)
    {
        if (includeReminder && ReminderCoordinator.Instance.IsBlocking)
        {
            return true;
        }

        if (NMapScreen.Instance is { } mapScreen && GodotObject.IsInstanceValid(mapScreen) && mapScreen.IsOpen)
        {
            return true;
        }

        if (NCapstoneContainer.Instance is { } capstone && GodotObject.IsInstanceValid(capstone) && capstone.InUse)
        {
            return true;
        }

        if (NOverlayStack.Instance is { } overlays && GodotObject.IsInstanceValid(overlays) && overlays.ScreenCount > 0)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// True when the multiplayer HUD is obscured by another screen OR the vanilla
    /// MultiplayerPlayerContainer itself is hidden / animated off-screen (e.g. AnimHide).
    /// </summary>
    public static bool IsHudObscuredOrHidden(bool includeReminder = true)
    {
        if (IsScreenObscuringHud(includeReminder))
        {
            return true;
        }

        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container != null && GodotObject.IsInstanceValid(container))
        {
            if (!container.IsVisibleInTree() || container.Modulate.A < 0.5f || container.Position.X < -1f)
            {
                return true;
            }
        }

        return false;
    }
}
