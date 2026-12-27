using System.Reflection;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using STS2RitsuLib;
using STS2RitsuLib.Patching.Core;
using STS2RitsuLib.Scaffolding.Godot.NodeAttachments;

namespace CardReminder.Scripts;

[ModInitializer(nameof(Init))]
public static class Entry
{
    public const string ModId = "CardReminder";

    public static readonly Logger Logger = RitsuLibFramework.CreateLogger(ModId);

    public static void Init()
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        RitsuLibFramework.EnsureGodotScriptsRegistered(assembly, Logger);

        CardReminderSettings.Register();

        var attachments = ModNodeAttachmentRegistry.For(ModId);
        attachments.RegisterReadyChild<NRun, RunEventHub>(
            "run_event_hub",
            static _ => new RunEventHub(),
            new NodeAttachmentOptions
            {
                Name = "CardReminderRunEventHub",
                DuplicatePolicy = NodeAttachmentDuplicatePolicy.ReuseExistingByName
            });

        attachments.RegisterReadyChild<NGlobalUi, HandComboPreview>(
            "hand_combo_preview",
            static _ => new HandComboPreview(),
            new NodeAttachmentOptions
            {
                Name = "CardReminderComboPreview",
                DuplicatePolicy = NodeAttachmentDuplicatePolicy.ReuseExistingByName
            });

        attachments.RegisterReadyChild<NGlobalUi, ManualMarkOverlay>(
            "manual_marks",
            static _ => new ManualMarkOverlay(),
            new NodeAttachmentOptions
            {
                Name = "CardReminderManualMarks",
                DuplicatePolicy = NodeAttachmentDuplicatePolicy.ReuseExistingByName
            });

        attachments.RegisterReadyChild<NHandCardHolder, ComboCardHighlight>(
            "hand_combo_highlight",
            static _ => new ComboCardHighlight(),
            new NodeAttachmentOptions
            {
                Name = ComboCardHighlight.NodeName,
                DuplicatePolicy = NodeAttachmentDuplicatePolicy.ReuseExistingByName
            });

        attachments.RegisterReadyChild<NMultiplayerPlayerState, TeammatePlayerStateAttachment>(
            TeammatePlayerStateAttachment.AttachmentId,
            static _ => new TeammatePlayerStateAttachment(),
            static (parent, attachment) => attachment.Bind(parent),
            new NodeAttachmentOptions
            {
                Name = TeammatePlayerStateAttachment.AttachmentNodeName,
                Order = 20,
                DuplicatePolicy = NodeAttachmentDuplicatePolicy.ReuseExistingByName,
                SetupTiming = NodeAttachmentSetupTiming.AfterAdd
            });

        var patcher = RitsuLibFramework.CreatePatcher(ModId, "core-patches");
        patcher.RegisterPatch<CardPlayPatch>();
        patcher.RegisterPatch<ItemUseStartedPatch>();
        patcher.RegisterPatch<PlayerStateHitboxPatch>();
        patcher.RegisterPatch<SuppressVanillaPotionObtainedAnimPatch>();
        patcher.RegisterPatch<PlayerSyncPatch>();
        if (!patcher.PatchAll())
        {
            Logger.Warn("Some non-critical patches failed to apply.");
        }

#if CARDREMINDER_TEST
        CardReminderTestHarness.RegisterIfEnabled();
#endif

        Logger.Info("CardReminder initialized with RitsuLib.");
    }
}
