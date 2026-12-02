using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Runs;

namespace CardReminder.Scripts;

internal static class MultiplayerPlayerInfo
{
    public static bool IsPlayerDisconnected(Player player)
    {
        try
        {
            if (RunManager.Instance is { } runManager
                && !runManager.IsSingleplayerOrFakeMultiplayer
                && runManager.RunLobby is { } lobby)
            {
                return !lobby.PlayerIds.Contains(player.NetId);
            }
        }
        catch
        {
            // Fall back to assuming connected if lobby state is unavailable.
        }

        return false;
    }

    public static string GetPlayerDisplayName(Player player)
    {
        try
        {
            var netService = RunManager.Instance?.NetService;
            if (netService != null)
            {
                string raw = PlatformUtil.GetPlayerNameRaw(netService.Platform, player.NetId);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    return raw;
                }
            }
        }
        catch
        {
            // Fall back to NetId below.
        }

        return player.NetId.ToString();
    }
}
