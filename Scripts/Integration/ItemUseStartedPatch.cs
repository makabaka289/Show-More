using MegaCrit.Sts2.Core.Models;
using STS2RitsuLib.Patching.Models;

namespace CardReminder.Scripts;

/// <summary>
/// Both wrappers remove the item before the normal "playing"/"using" hooks.
/// Track that transition here. Only the resolved lifecycle events confirm completion.
/// </summary>
public sealed class ItemUseStartedPatch : IPatchMethod
{
    public static string PatchId => "card_reminder_item_use_started";
    public static string Description => "Observe card and potion execution before they leave the hand or belt";
    public static bool IsCritical => false;
    public static ModPatchTarget[] GetTargets() =>
    [
        new(typeof(CardModel), nameof(CardModel.OnPlayWrapper)),
        new(typeof(PotionModel), nameof(PotionModel.OnUseWrapper))
    ];

    public static void Prefix(AbstractModel __instance) => RunEventHub.NotifyItemUseStarted(__instance);
}
