using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Patching.Models;

namespace CardReminder.Scripts;

public sealed class CardPlayPatch : IPatchMethod
{
    public static string PatchId => "card_reminder_try_manual_play";
    public static string Description => "Show teammate debuff reminder when local player plays a card";
    public static bool IsCritical => false;
    public static ModPatchTarget[] GetTargets() =>
        [new(typeof(CardModel), nameof(CardModel.TryManualPlay))];

    public static bool Prefix(CardModel __instance, Creature? target, ref bool __result)
    {
        if (!ReminderCoordinator.Instance.TryPausePlay(__instance, target))
        {
            return true;
        }

        __result = false;
        return false;
    }

    public static void Postfix(CardModel __instance, Creature? target, bool __result)
    {
        if (__result)
        {
            ReminderCoordinator.Instance.OnCardPlayed(__instance, target);
        }
    }
}
