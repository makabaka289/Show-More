using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Settings;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Data;
using STS2RitsuLib.Scaffolding.Godot.NodeAttachments;
using STS2RitsuLib.Settings;
using STS2RitsuLib.Utils.Persistence;

namespace CardReminder.Scripts;

/// <summary>
/// Opt-in real-game multiplayer regression test harness.
/// Completely inactive during normal gameplay — only attaches when launched with:
///   --cardreminder-test=&lt;outputDir&gt;
/// See TESTING.md and test-mp.ps1 for the standardized test workflow.
/// </summary>
public sealed partial class CardReminderTestHarness : Node
{
    private const string CliTestDirArg = "cardreminder-test";
    private const string CliRoleArg = "cardreminder-test-role";
    private const string CliPlayersArg = "cardreminder-test-players";
    private const string AttachmentId = "card_reminder_test_harness";

    private static readonly FieldInfo? DevConsoleField =
        typeof(NDevConsole).GetField("_devConsole", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? CharSelectLobbyField =
        typeof(NCharacterSelectScreen).GetField("_lobby", BindingFlags.Instance | BindingFlags.NonPublic);

    private readonly List<TestCaseResult> _results = [];
    private readonly List<GoldSample> _goldSamples = [];

    private string _outputDir = string.Empty;
    private string _ipcDir = string.Empty;
    private string _screenshotDir = string.Empty;
    private bool _isHost;
    private int _expectedPlayers = 2;

    private bool _embarkTriggered;
    private bool _suiteStarted;
    private bool _finished;
    private int _clientCmdSeq;
    private int _lastProcessedClientCmd;
    private int _clientPlaySelfRetrySeq;
    private int _clientPlaySelfRetries;
    private double _clientPollAccum;
    private double _goldSampleAccum;
    private string _currentPhase = "startup";

    private sealed record TestCaseResult(string Id, string Name, bool Passed, string Details);
    private sealed record GoldSample(string Phase, double TimeSec, float ResourceBarX, float GoldIconGlobalX);

    public static void RegisterIfEnabled()
    {
        if (!CommandLineHelper.HasArg(CliTestDirArg))
        {
            return;
        }

        string? outputDir = CommandLineHelper.GetValue(CliTestDirArg);
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return;
        }

        string? roleArg = CommandLineHelper.GetValue(CliRoleArg);
        bool isHost = string.Equals(roleArg, "host", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(roleArg)
                && (CommandLineHelper.GetValue("fastmp")?.StartsWith("host", StringComparison.OrdinalIgnoreCase) ?? false));

        int expectedPlayers = 2;
        if (int.TryParse(CommandLineHelper.GetValue(CliPlayersArg), out int parsed) && parsed >= 2)
        {
            expectedPlayers = parsed;
        }

        Directory.CreateDirectory(outputDir);
        Directory.CreateDirectory(Path.Combine(outputDir, "ipc"));
        Directory.CreateDirectory(Path.Combine(outputDir, "screenshots"));

        ModNodeAttachmentRegistry.For(Entry.ModId)
            .RegisterReadyChild<NGame, CardReminderTestHarness>(
                AttachmentId,
                _ => new CardReminderTestHarness
                {
                    _outputDir = outputDir,
                    _ipcDir = Path.Combine(outputDir, "ipc"),
                    _screenshotDir = Path.Combine(outputDir, "screenshots"),
                    _isHost = isHost,
                    _expectedPlayers = expectedPlayers
                },
                static (_, _) => { },
                new NodeAttachmentOptions
                {
                    Name = "CardReminderTestHarness",
                    Order = 999,
                    DuplicatePolicy = NodeAttachmentDuplicatePolicy.ReuseExistingByName,
                    SetupTiming = NodeAttachmentSetupTiming.AfterAdd
                });

        Entry.Logger.Info($"[TestHarness] Enabled (role={(isHost ? "host" : "client")}, players={expectedPlayers}, out={outputDir})");
    }

    public override void _Process(double delta)
    {
        if (_finished)
        {
            return;
        }

        if (!_embarkTriggered)
        {
            TryAutoEmbarkLobby();
        }

        if (_isHost)
        {
            _goldSampleAccum += delta;
            if (_goldSampleAccum >= 0.05)
            {
                _goldSampleAccum = 0.0;
                SampleTeammateGoldIconPosition();
            }

            if (!_suiteStarted && IsRunHudReady())
            {
                _suiteStarted = true;
                TaskHelper.RunSafely(RunHostSuiteAsync());
            }
        }
        else
        {
            _clientPollAccum += delta;
            if (_clientPollAccum >= 0.10)
            {
                _clientPollAccum = 0.0;
                PollClientIpcCommands();
            }
        }
    }

    private void TryAutoEmbarkLobby()
    {
        NGame? game = NGame.Instance;
        if (game == null || !GodotObject.IsInstanceValid(game))
        {
            return;
        }

        NCharacterSelectScreen? screen = FindNodeOfType<NCharacterSelectScreen>(game);
        if (screen == null || !screen.IsVisibleInTree())
        {
            return;
        }

        if (CharSelectLobbyField?.GetValue(screen) is not StartRunLobby lobby)
        {
            return;
        }

        if (lobby.Players.Count < _expectedPlayers)
        {
            return;
        }

        _embarkTriggered = true;
        Entry.Logger.Info($"[TestHarness] Lobby ready ({lobby.Players.Count}/{_expectedPlayers}), setting local readiness.");
        // Go through the lobby for automated runs so fresh client IDs do not wait on the tutorial dialog.
        lobby.SetReady(true);
    }

    private bool IsRunHudReady()
    {
        if (RunManager.Instance is not { IsInProgress: true } run || run.DebugOnlyGetState()?.CurrentRoom == null)
        {
            return false;
        }

        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null || !GodotObject.IsInstanceValid(container) || !container.IsInsideTree())
        {
            return false;
        }

        return GetTeammatePlayerState() != null;
    }

    private async Task RunHostSuiteAsync()
    {
        var restoreSettings = new Stack<Action>();
        void UseDefault<T>(IModSettingsValueBinding<T> binding)
        {
            T original = binding.Read();
            restoreSettings.Push(() => binding.Write(original));
            binding.Write(((IDefaultModSettingsValueBinding<T>)binding).CreateDefaultValue());
        }

        try
        {
            Entry.Logger.Info($"[TestHarness] Starting automated {_expectedPlayers}P regression suite (TC-01 ~ TC-17)...");
            // Establish the documented baseline in memory. Persistence checks restore the file separately.
            UseDefault(GetToggleBinding("show_gold_potions"));
            UseDefault(GetToggleBinding("show_teammate_cards"));
            UseDefault(GetToggleBinding("show_own_cards"));
            UseDefault(GetIntSliderBinding("card_scale"));
            UseDefault(GetToggleBinding("hover_zoom"));
            UseDefault(GetHoverDelaySlider().Binding);
            UseDefault(GetToggleBinding("intercept_first_play"));
            UseDefault(GetToggleBinding("only_playable_debuffs"));
            UseDefault(GetChoiceBinding("trigger_scope"));

            _currentPhase = "initial_room";
            await DelaySeconds(1.2);
            await CaptureScreenshotAsync("01_initial_room.png");

            // TC-01: Mod initialization & multiplayer UI attachment
            RunTc01AttachmentCheck();

            // TC-12: In-run non-combat settings menu availability (RunPause)
            _currentPhase = "settings_run_pause";
            await RunInRunSettingsUiCheckAsync(
                caseId: "TC-12",
                caseName: "局内非战斗设置菜单可用性 (RunPause)",
                expectedSurface: ModSettingsHostSurface.RunPause,
                screenshotName: "07_settings_in_run_non_combat.png",
                checkCombatTrayOcclusion: false);

            // TC-06 part A: Trigger Client Map open/close to test LocationContainer show + 0.4s fade-out
            _currentPhase = "client_map_open";
            await SendClientCommandAsync("MAP:OPEN");
            await DelaySeconds(0.6);
            _currentPhase = "client_map_close";
            await SendClientCommandAsync("MAP:CLOSE");
            await DelaySeconds(0.8);

            // TC-02 & TC-03 (Part A): Client acquires 2 potions in current room -> test drop-in & settled size + no white border
            _currentPhase = "potion_acquire";
            await SendClientCommandAsync("CMD:potion FIRE_POTION");
            await DelaySeconds(0.4);
            await SendClientCommandAsync("CMD:potion BLOCK_POTION");
            bool gotPotions = await WaitUntilAsync(() => GetTeammatePlayer()?.Potions.Count() >= 2, timeoutSec: 6.0);
            await DelaySeconds(1.3); // Let 1.0s drop-in tween finish completely
            await CaptureScreenshotAsync("02_potion_added_in_room.png");
            (bool tc02BeforeRoomOk, string tc02BeforeRoomDetail) = InspectPotionSizing("before_room_transition", expectedCount: 2);
            RunTc03NoWhiteBorderCheck();

            // TC-06 part B: Transition to Monster Combat Room
            _currentPhase = "enter_combat_1";
            ExecuteLocalConsole("room MONSTER");
            bool inCombat = await WaitUntilAsync(() => IsPlayPhase() && (GetTeammatePlayer()?.PlayerCombatState?.Hand.Cards.Count ?? 0) > 0, timeoutSec: 12.0);
            await DelaySeconds(1.2);

            if (!inCombat)
            {
                RecordResult("TC-04", "敌方卡牌异常纯图标无汉字", false, "Failed to enter MONSTER combat room within timeout.");
                RecordResult("TC-05", "卡牌 Debuff 竖直排列", false, "Skipped: combat did not start.");
                RecordResult("TC-07", "非阻塞提醒与回合去重", false, "Skipped: combat did not start.");
                RecordResult("TC-09", "手牌悬停延迟与取消", false, "Skipped: combat did not start.");
                RecordResult("TC-10", "游戏语言与英文回退", false, "Skipped: combat did not start.");
                RecordResult("TC-11", "可选确认及过期机会清理", false, "Skipped: combat did not start.");
                RecordResult("TC-13", "局内战斗设置菜单可用性与遮挡守卫 (CombatPause)", false, "Skipped: combat did not start.");
                RecordResult("TC-14", "局内显示设置实时生效与持久化", false, "Skipped: combat did not start.");
                RecordResult("TC-15", "局内提醒设置实时生效与持久化", false, "Skipped: combat did not start.");
                RecordResult("TC-16", "通用协同提醒与跟踪虚弱联动", false, "Skipped: combat did not start.");
                RecordResult("TC-08", "模态界面遮挡守卫", false, "Skipped: combat did not start.");
            }
            else
            {
                await SendClientCommandAsync("WAIT_PLAY_PHASE", timeoutSec: 12);
                CloseCombatTutorial();

                // Gold change in combat to verify zero horizontal shift during gold animation
                _currentPhase = "combat_gold_change";
                await SendClientCommandAsync("CMD:gold 123");
                await DelaySeconds(0.6);

                // TC-04 & TC-05: Spawn SHOCKWAVE (Vulnerable + Weak, cost 2 <= starter 3 energy) and apply multiple enemy Afflictions on Client's hand
                _currentPhase = "combat_afflictions";
                await SendClientCommandAsync("CMD:card SHOCKWAVE");
                await DelaySeconds(0.6);

                Player? teammate = GetTeammatePlayer();
                int handCount = teammate?.PlayerCombatState?.Hand.Cards.Count ?? 0;
                int shockwaveIndex = -1;
                if (teammate?.PlayerCombatState != null)
                {
                    for (int i = 0; i < teammate.PlayerCombatState.Hand.Cards.Count; i++)
                    {
                        if (string.Equals(teammate.PlayerCombatState.Hand.Cards[i].Id.Entry, "SHOCKWAVE", StringComparison.OrdinalIgnoreCase))
                        {
                            shockwaveIndex = i;
                            break;
                        }
                    }
                }

                // Apply 5 distinct enemy afflictions across teammate's hand (including on SHOCKWAVE itself for 3 vertical icons!)
                string[] afflictions = ["ENTANGLED", "BOUND", "HEXED", "RINGING", "SMOG"];
                for (int i = 0; i < Math.Min(handCount, afflictions.Length); i++)
                {
                    await SendClientCommandAsync($"CMD:afflict {afflictions[i]} 1 {i}");
                    await DelaySeconds(0.25);
                }

                // If Shockwave wasn't among indices 0..4, also afflict Shockwave specifically with GALVANIZED
                if (shockwaveIndex >= afflictions.Length)
                {
                    await SendClientCommandAsync($"CMD:afflict GALVANIZED 1 {shockwaveIndex}");
                    await DelaySeconds(0.3);
                }

                await DelaySeconds(0.8);
                await CaptureScreenshotAsync("03_combat_afflictions_and_vertical_debuffs.png");

                RunTc04AfflictionIconNoTextCheck();
                RunTc05VerticalDebuffLayoutCheck();

                // TC-07: Local player plays an Attack card while teammate holds playable SHOCKWAVE
                _currentPhase = "play_card_reminder";
                await RunTc07PlayCardReminderCheckAsync();

                await RunTc09HoverDelayCheckAsync();
                RunTc10LocalizationCheck();
                await RunTc11OptInAndInvalidationCheckAsync();

                // TC-13: In-run combat settings menu availability & tray occlusion (CombatPause)
                _currentPhase = "settings_combat_pause";
                await RunInRunSettingsUiCheckAsync(
                    caseId: "TC-13",
                    caseName: "局内战斗设置菜单可用性与遮挡守卫 (CombatPause)",
                    expectedSurface: ModSettingsHostSurface.CombatPause,
                    screenshotName: "08_settings_in_combat.png",
                    checkCombatTrayOcclusion: true);

                // TC-14: Live reactivity & persistence of display settings in combat
                _currentPhase = "settings_display_reactivity";
                await RunTc14DisplaySettingsReactivityCheckAsync();

                // TC-08: Open & close Map in combat -> verify tray hidden & restored (run before TC-15 plays multiple attacks)
                _currentPhase = "hud_occlusion";
                await RunTc08HudOcclusionCheckAsync();

                // TC-15: Live reactivity & persistence of reminder settings in combat
                _currentPhase = "settings_reminder_reactivity";
                await RunTc15ReminderSettingsReactivityCheckAsync();
            }

            // TC-02 (Part B) & TC-06 (Part C): Cleanly win combat (hiding Energy/Card containers) then enter SHOP & 2nd MONSTER
            _currentPhase = "combat_win_transition";
            if (CombatManager.Instance.IsInProgress)
            {
                ExecuteLocalConsole("win");
                // Leaving too early skips reward ID allocation on slower peers, desyncing the next fight.
                await WaitForAllPlayersAsync("WAIT_REWARDS", IsRewardScreenReady);
                await DelaySeconds(0.8);
            }

            _currentPhase = "enter_shop";
            ExecuteLocalConsole("room SHOP");
            if (!await WaitUntilAsync(() => RunManager.Instance.DebugOnlyGetState()?.CurrentRoom is MerchantRoom
                && !RunManager.Instance.ActionExecutor.IsRunning, timeoutSec: 12))
            {
                throw new TimeoutException("Merchant room did not finish loading.");
            }
            await DelaySeconds(1.4);
            await CaptureScreenshotAsync("05_after_room_transition_shop.png");

            (bool tc02AfterRoomOk, string tc02AfterRoomDetail) = InspectPotionSizing("after_room_transition", expectedCount: 2);
            RecordResult(
                "TC-02",
                "新加入药水尺寸正常（跨房间前后一致）",
                gotPotions && tc02BeforeRoomOk && tc02AfterRoomOk,
                $"gotPotions={gotPotions}; {tc02BeforeRoomDetail}; {tc02AfterRoomDetail}");

            _currentPhase = "enter_combat_2";
            ExecuteLocalConsole("room MONSTER");
            await WaitForAllPlayersAsync("WAIT_PLAY_PHASE", IsPlayPhase);
            CloseCombatTutorial();
            await DelaySeconds(1.2);
            await CaptureScreenshotAsync("06_combat_after_shop.png");

            // TC-16: Universal synergy cards, non-Concoct poison exclusion, and Tracking-gated Weak in fresh 2nd combat
            _currentPhase = "synergy_and_tracking";
            await RunTc16SynergyAndTrackingCheckAsync();

            _currentPhase = "card_changes_115";
            await RunTc17CardChangesAsync();

            // TC-06: Evaluate gold icon X drift across all scenes & transitions
            RunTc06GoldDriftCheck();
        }
        catch (Exception ex)
        {
            Entry.Logger.Error($"[TestHarness] Unhandled suite error: {ex}");
            RecordResult("TC-ERR", "Test Harness Exception", false, ex.ToString());
        }
        finally
        {
            foreach (Action restore in restoreSettings)
            {
                restore();
            }
            await FinishAndExitAsync();
        }
    }

    private void RunTc01AttachmentCheck()
    {
        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null)
        {
            RecordResult("TC-01", "Mod 加载与多人 UI 挂载", false, "MultiplayerPlayerContainer is null.");
            return;
        }

        List<NMultiplayerPlayerState> states = container.GetChildren().OfType<NMultiplayerPlayerState>().ToList();
        NMultiplayerPlayerState? localState = states.FirstOrDefault(s => LocalContext.IsMe(s.Player));
        NMultiplayerPlayerState? remoteState = states.FirstOrDefault(s => !LocalContext.IsMe(s.Player));

        bool localHasVisibleBar = localState?.GetNodeOrNull<TeammateResourceBar>("CardReminderResourceBar")?.Visible == true;
        TeammateResourceBar? remoteBar = remoteState?.GetNodeOrNull<TeammateResourceBar>("CardReminderResourceBar");
        TeammateCardTray? remoteTray = remoteState?.GetNodeOrNull<TeammateCardTray>("CardReminderCardTray");

        bool passed = localState != null
            && remoteState != null
            && !localHasVisibleBar
            && remoteBar != null
            && remoteBar.Visible
            && remoteTray != null;

        RecordResult(
            "TC-01",
            "Mod 加载与多人 UI 挂载",
            passed,
            $"states={states.Count}, localHasVisibleBar={localHasVisibleBar}, remoteBarVisible={remoteBar?.Visible}, remoteTrayFound={remoteTray != null}");
    }

    private (bool Passed, string Detail) InspectPotionSizing(string stage, int expectedCount)
    {
        TeammateResourceBar? bar = GetTeammateResourceBar();
        if (bar == null)
        {
            return (false, $"{stage}: resource bar missing");
        }

        HBoxContainer? row = bar.GetNodeOrNull<HBoxContainer>("DedicatedPotionZone/OwnedPotionsRow");
        if (row == null)
        {
            return (false, $"{stage}: OwnedPotionsRow missing");
        }

        List<Control> holders = row.GetChildren().OfType<Control>().ToList();
        if (holders.Count < expectedCount)
        {
            return (false, $"{stage}: expected >= {expectedCount} potions, found {holders.Count}");
        }

        var parts = new List<string>();
        bool allOk = true;
        foreach (Control holder in holders)
        {
            Control? visual = holder.GetNodeOrNull<Control>("PotionVisual") ?? holder.GetChildren().OfType<Control>().FirstOrDefault();
            TextureRect? image = visual?.GetNodeOrNull<TextureRect>("PotionImage") ?? visual?.GetChildren().OfType<TextureRect>().FirstOrDefault();

            bool holderOk = IsApproxSize(holder.Size, 26f, 0.5f);
            bool visualOk = visual != null && IsApproxSize(visual.Size, 26f, 0.5f) && IsApproxVec(visual.Scale, Vector2.One, 0.05f);
            bool imageOk = image != null && IsApproxSize(image.Size, 26f, 0.5f);

            if (!holderOk || !visualOk || !imageOk)
            {
                allOk = false;
            }

            parts.Add($"[holder={Fmt(holder.Size)}, visual={Fmt(visual?.Size)} scale={Fmt(visual?.Scale)}, image={Fmt(image?.Size)}]");
        }

        return (allOk, $"{stage}: count={holders.Count} {string.Join(" ", parts)}");
    }

    private void RunTc03NoWhiteBorderCheck()
    {
        TeammateResourceBar? bar = GetTeammateResourceBar();
        HBoxContainer? row = bar?.GetNodeOrNull<HBoxContainer>("DedicatedPotionZone/OwnedPotionsRow");
        if (row == null)
        {
            RecordResult("TC-03", "药水无白边", false, "OwnedPotionsRow missing.");
            return;
        }

        List<Control> holders = row.GetChildren().OfType<Control>().ToList();
        if (holders.Count == 0)
        {
            RecordResult("TC-03", "药水无白边", false, "No potion holders found.");
            return;
        }

        bool allSingleTexture = true;
        var counts = new List<int>();
        foreach (Control holder in holders)
        {
            Control? visual = holder.GetNodeOrNull<Control>("PotionVisual") ?? holder.GetChildren().OfType<Control>().FirstOrDefault();
            int texCount = visual?.GetChildren().OfType<TextureRect>().Count() ?? 0;
            counts.Add(texCount);
            if (texCount != 1)
            {
                allSingleTexture = false;
            }
        }

        RecordResult(
            "TC-03",
            "药水无白边",
            allSingleTexture,
            $"potionCount={holders.Count}, textureRectCountsPerPotion=[{string.Join(",", counts)}] (expected all 1, zero Outline layers)");
    }

    private void RunTc04AfflictionIconNoTextCheck()
    {
        TeammateCardTray? tray = GetTeammateCardTray();
        HBoxContainer? row = tray?.GetNodeOrNull<HBoxContainer>("CardRow");
        if (row == null)
        {
            RecordResult("TC-04", "敌方卡牌异常纯图标无汉字", false, "TeammateCardTray/CardRow missing.");
            return;
        }

        List<TeammateCardSlot> slots = row.GetChildren().OfType<TeammateCardSlot>().ToList();
        int afflictedCardsSeen = 0;
        int totalBadges = 0;
        int iconBadges = 0;
        int textLabelsFound = 0;
        int nullTexturesFound = 0;

        foreach (TeammateCardSlot slot in slots)
        {
            if (slot.CardModel?.Affliction != null)
            {
                afflictedCardsSeen++;
            }

            Control? badgeCol = slot.GetNodeOrNull<Control>("VisualRoot/DebuffBadgeColumn");
            if (badgeCol == null || !badgeCol.Visible)
            {
                continue;
            }

            foreach (PanelContainer badge in badgeCol.GetChildren().OfType<PanelContainer>())
            {
                totalBadges++;
                List<Label> labels = FindAllNodesOfType<Label>(badge);
                textLabelsFound += labels.Count;

                List<TextureRect> icons = FindAllNodesOfType<TextureRect>(badge);
                if (icons.Count > 0)
                {
                    iconBadges++;
                    if (icons.Any(static i => i.Texture == null))
                    {
                        nullTexturesFound++;
                    }
                }
            }
        }

        // Also assert CollectTeammateDebuffs does NOT include any IsCardAffliction entries
        int afflictionReminders = 0;
        Player? localPlayer = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        ICombatState? combatState = localPlayer?.Creature?.CombatState;
        if (localPlayer != null && combatState != null)
        {
            List<TeammateDebuffSummary> summaries = ReminderRuleEngine.Default.CollectTeammateDebuffs(combatState, localPlayer, null, onlyPlayable: false);
            afflictionReminders = summaries.Sum(s => s.Debuffs.Count(d => d.IsCardAffliction));
        }

        bool passed = afflictedCardsSeen >= 3
            && totalBadges >= afflictedCardsSeen
            && iconBadges == totalBadges
            && textLabelsFound == 0
            && nullTexturesFound == 0
            && afflictionReminders == 0;

        RecordResult(
            "TC-04",
            "敌方卡牌异常纯图标无汉字",
            passed,
            $"slots={slots.Count}, afflictedCards={afflictedCardsSeen}, totalBadges={totalBadges}, iconBadges={iconBadges}, labels={textLabelsFound}, nullTextures={nullTexturesFound}, falseAfflictionReminders={afflictionReminders}");
    }

    private void RunTc05VerticalDebuffLayoutCheck()
    {
        TeammateCardTray? tray = GetTeammateCardTray();
        HBoxContainer? row = tray?.GetNodeOrNull<HBoxContainer>("CardRow");
        if (row == null)
        {
            RecordResult("TC-05", "卡牌 Debuff 竖直排列", false, "TeammateCardTray/CardRow missing.");
            return;
        }

        List<TeammateCardSlot> slots = row.GetChildren().OfType<TeammateCardSlot>().ToList();
        bool foundMultiBadge = false;
        bool allVertical = true;
        var details = new List<string>();

        foreach (TeammateCardSlot slot in slots)
        {
            Node? badgeContainer = slot.GetNodeOrNull("VisualRoot/DebuffBadgeColumn");
            if (badgeContainer is not VBoxContainer vbox)
            {
                allVertical = false;
                details.Add($"card={slot.CardModel?.Id.Entry}: not VBoxContainer ({badgeContainer?.GetType().Name})");
                continue;
            }

            if (!vbox.Visible)
            {
                continue;
            }

            List<Control> badges = vbox.GetChildren().OfType<Control>().ToList();
            if (badges.Count < 2)
            {
                continue;
            }

            foundMultiBadge = true;
            for (int i = 0; i < badges.Count - 1; i++)
            {
                Vector2 a = badges[i].GlobalPosition;
                Vector2 b = badges[i + 1].GlobalPosition;
                float dx = MathF.Abs(b.X - a.X);
                float dy = b.Y - a.Y;
                if (dx > 1.5f || dy <= 5f)
                {
                    allVertical = false;
                }
                details.Add($"{slot.CardModel?.Id.Entry}[{i}->{i + 1}]: dX={dx:F1}, dY={dy:F1}");
            }
        }

        bool passed = foundMultiBadge && allVertical;
        RecordResult(
            "TC-05",
            "卡牌 Debuff 竖直排列",
            passed,
            $"foundMultiDebuffCard={foundMultiBadge}, allVertical={allVertical}, pairs=[{string.Join("; ", details)}]");
    }

    private async Task RunTc07PlayCardReminderCheckAsync()
    {
        Player? localPlayer = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        ICombatState? combatState = localPlayer?.Creature?.CombatState;
        if (localPlayer?.PlayerCombatState == null || combatState == null)
        {
            RecordResult("TC-07", "出牌 Debuff 提醒弹窗与防误出", false, "Local PlayerCombatState/CombatState unavailable.");
            return;
        }

        ExecuteLocalConsole("energy 5");
        ExecuteLocalConsole("card STRIKE_IRONCLAD");
        await DelaySeconds(0.4);

        CardModel? attackCard = localPlayer.PlayerCombatState.Hand.Cards
            .FirstOrDefault(c => c.Id.Entry == "STRIKE_IRONCLAD" && c.CanPlay());
        Creature? targetEnemy = combatState.HittableEnemies.Where(e => e.IsAlive).OrderByDescending(e => e.CurrentHp).FirstOrDefault();

        if (attackCard == null || targetEnemy == null)
        {
            RecordResult("TC-07", "出牌 Debuff 提醒弹窗与防误出", false, $"attackCard={attackCard?.Id.Entry}, enemy={targetEnemy?.Name}");
            return;
        }

        ReminderCoordinator.Instance.ResetTurn();
        bool firstPlayAllowed = attackCard.TryManualPlay(targetEnemy);
        await DelaySeconds(0.3);
        PlayCardDebuffReminder? hint = FindNodeOfType<PlayCardDebuffReminder>(NGame.Instance!);
        string? teammateName = GetTeammatePlayer() is { } remote ? MultiplayerPlayerInfo.GetPlayerDisplayName(remote) : null;
        bool passiveHint = ReminderCoordinator.Instance.IsShowing
            && hint?.MouseFilter == Control.MouseFilterEnum.Ignore
            && !hint.IsProcessingInput()
            && GetTeammateCardTray() is { Visible: true, IsObscured: false };
        bool nameVisible = hint != null
            && FindAllNodesOfType<Label>(hint).Any(l => l.Text == teammateName && l.Size.X > 10f);
        bool noHeaderTitle = hint != null
            && !FindAllNodesOfType<Label>(hint).Any(l => l.Text == ShowMoreText.Get("hint_title"));
        List<PanelContainer> effectPills = hint != null
            ? FindAllNodesOfType<PanelContainer>(hint).Where(p => p.HasMeta("power_id")).ToList()
            : [];
        bool iconOnlyPills = effectPills.Count > 0
            && effectPills.All(p => FindAllNodesOfType<Label>(p).Count == 0
                && FindAllNodesOfType<TextureRect>(p).Any(t => t.Texture != null));
        await CaptureScreenshotAsync("04_play_card_reminder.png");

        ReminderCoordinator.Instance.DismissActive();
        await DelaySeconds(0.2);
        CardModel? nextAttack = localPlayer.PlayerCombatState.Hand.Cards.FirstOrDefault(
            c => c != attackCard && c.Id.Entry == "STRIKE_IRONCLAD" && c.CanPlay());
        bool secondPlayAllowed = nextAttack?.TryManualPlay(targetEnemy) == true;
        await DelaySeconds(0.2);
        bool duplicateSuppressed = !ReminderCoordinator.Instance.IsShowing;
        RecordResult("TC-07", "非阻塞提醒与回合去重",
            firstPlayAllowed && passiveHint && nameVisible && noHeaderTitle && iconOnlyPills && secondPlayAllowed && duplicateSuppressed,
            $"firstPlayAllowed={firstPlayAllowed}, passive={passiveHint}, nameVisible={nameVisible}, noHeaderTitle={noHeaderTitle}, iconOnlyPills={iconOnlyPills}(count={effectPills.Count}), secondPlayAllowed={secondPlayAllowed}, duplicateSuppressed={duplicateSuppressed}");
    }

    private async Task RunTc09HoverDelayCheckAsync()
    {
        TeammateCardSlot? slot = GetTeammateCardTray() is { } tray ? FindNodeOfType<TeammateCardSlot>(tray) : null;
        Control? visual = slot?.GetNodeOrNull<Control>("VisualRoot");
        if (slot == null || visual == null)
        {
            RecordResult("TC-09", "手牌悬停延迟与取消", false, "No teammate card slot.");
            return;
        }

        SliderModSettingsEntryDefinition slider = GetHoverDelaySlider();
        IModSettingsValueBinding<double> binding = slider.Binding;
        double previousDelay = binding.Read();
        string settingsPath = ProjectSettings.GlobalizePath(
            ProfileManager.Instance.GetFilePath("settings.json", SaveScope.Global, Entry.ModId));
        byte[] previousSettingsFile = File.ReadAllBytes(settingsPath);
        bool stayedSmall = false;
        bool canceled = false;
        bool enlarged = false;
        bool shrunk = false;
        bool targetingCanceled = false;
        bool adjustedDelay = false;
        bool persisted = false;
        try
        {
            binding.Write(CardReminderConfig.DefaultHoverZoomDelaySeconds);
            slot.ForceClearHover();
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.2);
            stayedSmall = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
            slot.EmitSignal(Control.SignalName.MouseExited);
            await DelaySeconds(0.5);
            canceled = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.75);
            enlarged = IsApproxVec(visual.Scale, Vector2.One * 3f, 0.01f);
            slot.EmitSignal(Control.SignalName.MouseExited);
            await DelaySeconds(0.22);
            shrunk = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.1);
            NRun.Instance?.GlobalUi?.TargetManager.EmitSignal(NTargetManager.SignalName.TargetingBegan);
            await DelaySeconds(0.65);
            targetingCanceled = IsApproxVec(visual.Scale, Vector2.One, 0.01f);

            binding.Write(0.9);
            binding.Save();
            var saved = JsonSerializer.Deserialize<CardReminderConfig>(File.ReadAllBytes(settingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            persisted = saved?.HoverZoomDelaySeconds == 0.9;
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.70);
            bool waitedForAdjustedDelay = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
            await DelaySeconds(0.45);
            adjustedDelay = waitedForAdjustedDelay && IsApproxVec(visual.Scale, Vector2.One * 3f, 0.01f);
        }
        finally
        {
            binding.Write(previousDelay);
            File.WriteAllBytes(settingsPath, previousSettingsFile);
            slot.ForceClearHover();
        }
        RecordResult("TC-09", "手牌悬停延迟与取消", stayedSmall && canceled && enlarged && shrunk && targetingCanceled && adjustedDelay && persisted,
            $"stayedSmall={stayedSmall}, canceled={canceled}, enlarged={enlarged}, shrunk={shrunk}, targetingCanceled={targetingCanceled}, adjustedDelay={adjustedDelay}, persisted={persisted}");
    }

    private static SliderModSettingsEntryDefinition GetHoverDelaySlider()
        => ModSettingsRegistry.GetPages().Single(page => page.ModId == Entry.ModId)
            .Sections.SelectMany(section => section.Entries)
            .OfType<SliderModSettingsEntryDefinition>().Single(entry => entry.Id == "hover_zoom_delay");

    private void RunTc10LocalizationCheck()
    {
        LocManager manager = LocManager.Instance;
        string originalLanguage = manager.Language;
        try
        {
            ModSettingsText settingsText = GetHoverDelaySlider().Label;
            manager.SetLanguage("eng");
            bool english = settingsText.Resolve() == "Hover zoom delay"
                && ShowMoreText.Seconds(0.5) == "0.5 s"
                && ShowMoreText.Get("skill_cards") == "Skills only"
                && ShowMoreText.Get("no_reminders") == "Off";
            string englishPower = ShowMoreText.PowerName(ModelDb.Power<WeakPower>().Title, "");
            manager.SetLanguage("zhs");
            bool chinese = settingsText.Resolve() == "悬停放大延迟"
                && ShowMoreText.Get("skill_cards") == "仅技能牌提醒"
                && ShowMoreText.Get("no_reminders") == "不提醒";
            manager.SetLanguage("zht");
            bool traditional = settingsText.Resolve() == "手牌放大延遲"
                && ShowMoreText.Get("skill_cards") == "僅技能牌提醒";
            manager.SetLanguage("fra");
            bool fallback = settingsText.Resolve() == "Hover zoom delay" && ShowMoreText.Seconds(0.5) == "0.5 s" && englishPower == "Weak"
                && ShowMoreText.PowerName(ModelDb.Power<WeakPower>().Title, "") == englishPower;
            var legacy = JsonSerializer.Deserialize<CardReminderConfig>("""{"InterceptFirstPlayOnReminder":true}""")!;
            var legacyDisabled = JsonSerializer.Deserialize<CardReminderConfig>("""{"SchemaVersion":1,"EnablePlayCardReminder":false,"ReminderTriggerScope":"all"}""")!;
            bool migrated = !legacy.PauseFirstPlayOnReminder
                && legacy.HoverZoomDelaySeconds == 0.5
                && CardReminderConfig.ResolveEffectiveTriggerScope(legacyDisabled) == "none";
            RecordResult("TC-10", "游戏语言与英文回退", english && chinese && traditional && fallback && migrated,
                $"english={english}, chinese={chinese}, traditional={traditional}, fallback={fallback}, migrated={migrated}");
        }
        finally
        {
            manager.SetLanguage(originalLanguage);
        }
    }

    private async Task RunTc11OptInAndInvalidationCheckAsync()
    {
        Player? local = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        ICombatState? combat = local?.Creature.CombatState;
        ExecuteLocalConsole("energy 5");
        ExecuteLocalConsole("card STRIKE_IRONCLAD");
        await DelaySeconds(0.5);
        Creature? enemy = combat?.HittableEnemies.Where(e => e.IsAlive)
            .OrderBy(e => e.Powers.Any(power => power is VulnerablePower))
            .ThenByDescending(e => e.CurrentHp).FirstOrDefault();
        CardModel? attack = local?.PlayerCombatState?.Hand.Cards
            .FirstOrDefault(c => c.Id.Entry == "STRIKE_IRONCLAD" && c.CanPlayTargeting(enemy));
        if (attack == null || enemy == null || combat == null)
        {
            RecordResult("TC-11", "可选确认及过期机会清理", false, "No valid attack and target.");
            return;
        }

        var config = ModDataStore.For(Entry.ModId).Get<CardReminderConfig>("settings");
        bool previousMode = config.PauseFirstPlayOnReminder;
        try
        {
            config.PauseFirstPlayOnReminder = true;
            ReminderCoordinator.Instance.ResetTurn();
            bool pausedFirstPlay = !attack.TryManualPlay(enemy) && ReminderCoordinator.Instance.IsBlocking;
            await DelaySeconds(0.25);
            await CaptureScreenshotAsync("09_opt_in_confirmation.png");
            bool ShowsVulnerable() => FindNodeOfType<PlayCardDebuffReminder>(NGame.Instance!) is { } active
                && FindAllNodesOfType<PanelContainer>(active).Any(p =>
                    p.HasMeta("power_id")
                    && string.Equals(p.GetMeta("power_id").AsString(), SynergyCatalog.VulnerablePowerId, StringComparison.OrdinalIgnoreCase)
                    && FindAllNodesOfType<TextureRect>(p).Any(t => t.Texture != null));
            bool vulnerableWasShown = ShowsVulnerable();
            int targetIndex = combat.Creatures.ToList().IndexOf(enemy);
            string powerId = ModelDb.Power<VulnerablePower>().Id.Entry;
            ExecuteLocalConsole($"power {powerId} 2 {targetIndex}");
            bool applied = await WaitUntilAsync(() => enemy.Powers.Any(power => power is VulnerablePower { Amount: > 0 }), timeoutSec: 2);
            bool lostVulnerable = await WaitUntilAsync(() => !ShowsVulnerable(), timeoutSec: 2);
            bool retried = attack.TryManualPlay(enemy);
            await DelaySeconds(0.2);
            RecordResult("TC-11", "可选确认及过期机会清理", pausedFirstPlay && vulnerableWasShown && applied && lostVulnerable && retried,
                $"pausedFirstPlay={pausedFirstPlay}, vulnerableWasShown={vulnerableWasShown}, applied={applied}, lostVulnerable={lostVulnerable}, secondPlayAllowed={retried}");
        }
        finally
        {
            config.PauseFirstPlayOnReminder = previousMode;
            ReminderCoordinator.Instance.ResetTurn();
        }
    }

    private async Task RunInRunSettingsUiCheckAsync(
        string caseId,
        string caseName,
        ModSettingsHostSurface expectedSurface,
        string screenshotName,
        bool checkCombatTrayOcclusion)
    {
        NCapstoneSubmenuStack? submenuStack = NRun.Instance?.GlobalUi?.SubmenuStack;
        NCapstoneContainer? capstone = NCapstoneContainer.Instance;
        ModSettingsPage? page = ModSettingsRegistry.GetPages().FirstOrDefault(p => p.ModId == Entry.ModId);
        if (submenuStack == null || capstone == null || page == null)
        {
            RecordResult(caseId, caseName, false,
                $"submenuStack={submenuStack != null}, capstone={capstone != null}, page={page != null}");
            return;
        }

        TeammateCardTray? tray = checkCombatTrayOcclusion ? GetTeammateCardTray() : null;
        bool trayVisibleBefore = !checkCombatTrayOcclusion || (tray?.Visible == true);

        ModSettingsHostSurface resolvedSurface = ModSettingsHostSurfaceResolver.ResolveCurrent();
        bool surfaceMatches = resolvedSurface == expectedSurface;
        bool pageVisibleOnHost = ModSettingsHostSurfaceResolver.IsVisibleOnCurrentHost(page.VisibleOnHostSurfaces);
        bool pageEditableOnHost = !ModSettingsHostSurfaceResolver.IsReadOnlyOnCurrentHost(page.ReadOnlyOnHostSurfaces);

        bool ritsuRowVisibleInSettings = false;
        bool submenuOpened = false;
        bool trayObscuredWhileOpen = !checkCombatTrayOcclusion;
        bool trayRestoredAfterClose = !checkCombatTrayOcclusion;
        int matchedEntries = 0;
        int expectedEntries = 0;
        int enabledInteractiveControls = 0;
        string missingLabels = string.Empty;

        try
        {
            // Step 1: Open native in-run Settings screen via Capstone submenu stack (same path as Pause -> Settings)
            NSubmenu settingsSubmenu = submenuStack.ShowScreen(CapstoneSubmenuType.Settings);
            await DelaySeconds(0.45);

            Node? ritsuRow = FindNodeByName(settingsSubmenu, "RitsuLibModSettings");
            ritsuRowVisibleInSettings = ritsuRow is Control c && c.IsVisibleInTree();

            // Step 2: Push RitsuLib Mod Settings submenu onto the in-run stack and select ShowMore
            RitsuModSettingsSubmenu modSettings = submenuStack.Stack.PushSubmenuType<RitsuModSettingsSubmenu>();
            submenuOpened = GodotObject.IsInstanceValid(modSettings) && modSettings.IsInsideTree();

            await DelaySeconds(0.45);
            modSettings.SelectMod(Entry.ModId);
            await DelaySeconds(0.45);

            List<string> expectedTexts = page.Sections
                .SelectMany(section => section.Entries)
                .Select(entry => entry.Label.Resolve())
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .ToList();
            expectedEntries = expectedTexts.Count;

            await WaitUntilAsync(() =>
            {
                HashSet<string> visibleTexts = CollectVisibleTexts(modSettings);
                return expectedTexts.All(t => visibleTexts.Contains(t));
            }, timeoutSec: 4.0);

            HashSet<string> renderedTexts = CollectVisibleTexts(modSettings);
            List<string> missing = expectedTexts.Where(t => !renderedTexts.Contains(t)).ToList();
            matchedEntries = expectedEntries - missing.Count;
            missingLabels = missing.Count > 0 ? string.Join(", ", missing) : "none";

            enabledInteractiveControls =
                FindAllNodesOfType<BaseButton>(modSettings).Count(b => b.IsVisibleInTree() && !b.Disabled)
                + FindAllNodesOfType<Slider>(modSettings).Count(s => s.IsVisibleInTree() && s.Editable);

            if (checkCombatTrayOcclusion && tray != null)
            {
                trayObscuredWhileOpen = tray.IsObscured && !tray.Visible;
            }

            await CaptureScreenshotAsync(screenshotName);
        }
        finally
        {
            if (GodotObject.IsInstanceValid(capstone) && capstone.InUse)
            {
                capstone.Close();
            }
            await DelaySeconds(0.40);
        }

        if (checkCombatTrayOcclusion && tray != null)
        {
            trayRestoredAfterClose = !tray.IsObscured && tray.Visible;
        }

        bool closedCleanly = !capstone.InUse;
        bool passed = surfaceMatches
            && pageVisibleOnHost
            && pageEditableOnHost
            && ritsuRowVisibleInSettings
            && submenuOpened
            && expectedEntries == 9
            && matchedEntries == expectedEntries
            && enabledInteractiveControls >= 6
            && trayVisibleBefore
            && trayObscuredWhileOpen
            && trayRestoredAfterClose
            && closedCleanly;

        RecordResult(
            caseId,
            caseName,
            passed,
            $"surface={resolvedSurface}(expected={expectedSurface}), pageVisible={pageVisibleOnHost}, editable={pageEditableOnHost}, ritsuRowInSettings={ritsuRowVisibleInSettings}, submenuOpened={submenuOpened}, entries={matchedEntries}/{expectedEntries} (missing={missingLabels}), enabledControls={enabledInteractiveControls}, trayOcclusion=({trayVisibleBefore}->{trayObscuredWhileOpen}->{trayRestoredAfterClose}), closed={closedCleanly}");
    }

    private async Task RunTc14DisplaySettingsReactivityCheckAsync()
    {
        TeammateResourceBar? remoteBar = GetTeammateResourceBar();
        TeammateCardTray? remoteTray = GetTeammateCardTray();
        TeammateCardTray? localTray = GetLocalCardTray();
        if (remoteBar == null || remoteTray == null || localTray == null)
        {
            RecordResult("TC-14", "局内显示设置实时生效与持久化", false,
                $"remoteBar={remoteBar != null}, remoteTray={remoteTray != null}, localTray={localTray != null}");
            return;
        }

        IModSettingsValueBinding<bool> goldPotionsBinding = GetToggleBinding("show_gold_potions");
        IModSettingsValueBinding<bool> teammateCardsBinding = GetToggleBinding("show_teammate_cards");
        IModSettingsValueBinding<bool> ownCardsBinding = GetToggleBinding("show_own_cards");
        IModSettingsValueBinding<int> cardScaleBinding = GetIntSliderBinding("card_scale");
        IModSettingsValueBinding<bool> hoverZoomBinding = GetToggleBinding("hover_zoom");

        string settingsPath = GetGlobalSettingsFilePath();
        byte[] previousSettingsFile = File.ReadAllBytes(settingsPath);
        bool prevGold = goldPotionsBinding.Read();
        bool prevTeammate = teammateCardsBinding.Read();
        bool prevOwn = ownCardsBinding.Read();
        int prevScale = cardScaleBinding.Read();
        bool prevZoom = hoverZoomBinding.Read();

        try
        {
            // Verify all registered bindings provide default values (enables RitsuLib reset-to-default)
            ModSettingsPage page = ModSettingsRegistry.GetPages().Single(p => p.ModId == Entry.ModId);
            List<ModSettingsEntryDefinition> entries = page.Sections.SelectMany(s => s.Entries).ToList();
            bool allSupportDefaults = entries.All(entry => entry switch
            {
                ToggleModSettingsEntryDefinition t => t.Binding is IDefaultModSettingsValueBinding<bool>,
                IntSliderModSettingsEntryDefinition i => i.Binding is IDefaultModSettingsValueBinding<int>,
                SliderModSettingsEntryDefinition s => s.Binding is IDefaultModSettingsValueBinding<double>,
                ChoiceModSettingsEntryDefinition<string> c => c.Binding is IDefaultModSettingsValueBinding<string>,
                _ => false
            });

            // 1. Toggle ShowGoldAndPotions OFF -> bar hides and tray shifts left; ON -> restores
            float trayXWithBar = remoteTray.Position.X;
            goldPotionsBinding.Write(false);
            await DelaySeconds(0.30);
            bool goldHidden = !remoteBar.Visible;
            bool trayShiftedLeft = remoteTray.Position.X < trayXWithBar - 10f;

            goldPotionsBinding.Write(true);
            await DelaySeconds(0.35);
            bool goldRestored = remoteBar.Visible && remoteTray.Position.X >= trayXWithBar - 2f;

            // 2. Toggle ShowOwnHandCards ON + ShowTeammateHandCards OFF -> own cards remain visible independently!
            ownCardsBinding.Write(true);
            await DelaySeconds(0.35);
            bool ownCardsShown = localTray.Visible && FindAllNodesOfType<TeammateCardSlot>(localTray).Count > 0;

            teammateCardsBinding.Write(false);
            await DelaySeconds(0.35);
            bool teammateHiddenWhileOwnVisible = !remoteTray.Visible && localTray.Visible;

            teammateCardsBinding.Write(true);
            ownCardsBinding.Write(false);
            await DelaySeconds(0.35);
            bool handsRestored = remoteTray.Visible && !localTray.Visible;

            // 3. CardScale live resize + boundary clamp + JSON persistence
            TeammateCardSlot? sampleSlot = FindNodeOfType<TeammateCardSlot>(remoteTray);
            float widthAt26 = sampleSlot?.Size.X ?? 0f;
            cardScaleBinding.Write(36);
            cardScaleBinding.Save();
            await DelaySeconds(0.30);
            sampleSlot = FindNodeOfType<TeammateCardSlot>(remoteTray);
            float widthAt36 = sampleSlot?.Size.X ?? 0f;
            bool scaleGrew = widthAt26 > 10f && widthAt36 > widthAt26 * 1.25f;

            var savedAfterScale = JsonSerializer.Deserialize<CardReminderConfig>(
                File.ReadAllBytes(settingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            bool scalePersisted = savedAfterScale?.CardScalePercent == 36;

            cardScaleBinding.Write(99);
            bool clampedHigh = cardScaleBinding.Read() == 42;
            cardScaleBinding.Write(5);
            bool clampedLow = cardScaleBinding.Read() == 18;
            cardScaleBinding.Write(prevScale);
            await DelaySeconds(0.30);

            // 4. HoverZoomEnabled OFF -> hovering does NOT zoom visual root to 3x
            TeammateCardSlot? zoomSlot = FindNodeOfType<TeammateCardSlot>(remoteTray);
            Control? visual = zoomSlot?.GetNodeOrNull<Control>("VisualRoot");
            bool hoverZoomDisabledOk = false;
            if (zoomSlot != null && visual != null)
            {
                zoomSlot.ForceClearHover();
                hoverZoomBinding.Write(false);
                zoomSlot.EmitSignal(Control.SignalName.MouseEntered);
                await DelaySeconds(0.25);
                hoverZoomDisabledOk = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
                zoomSlot.EmitSignal(Control.SignalName.MouseExited);
                zoomSlot.ForceClearHover();
            }

            bool passed = allSupportDefaults
                && goldHidden
                && trayShiftedLeft
                && goldRestored
                && ownCardsShown
                && teammateHiddenWhileOwnVisible
                && handsRestored
                && scaleGrew
                && scalePersisted
                && clampedHigh
                && clampedLow
                && hoverZoomDisabledOk;

            RecordResult(
                "TC-14",
                "局内显示设置实时生效与持久化",
                passed,
                $"defaults={allSupportDefaults}, gold=({goldHidden},{trayShiftedLeft},{goldRestored}), ownAndTeammate=({ownCardsShown},{teammateHiddenWhileOwnVisible},{handsRestored}), scale=({widthAt26:F1}->{widthAt36:F1}, persisted={scalePersisted}, clamp={clampedHigh}/{clampedLow}), hoverZoomOff={hoverZoomDisabledOk}");
        }
        finally
        {
            goldPotionsBinding.Write(prevGold);
            teammateCardsBinding.Write(prevTeammate);
            ownCardsBinding.Write(prevOwn);
            cardScaleBinding.Write(prevScale);
            hoverZoomBinding.Write(prevZoom);
            File.WriteAllBytes(settingsPath, previousSettingsFile);
            await DelaySeconds(0.35);
        }
    }

    private async Task RunTc15ReminderSettingsReactivityCheckAsync()
    {
        Player? localPlayer = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        Player? teammate = GetTeammatePlayer();
        ICombatState? combat = localPlayer?.Creature?.CombatState;
        if (localPlayer?.PlayerCombatState == null || teammate?.PlayerCombatState == null || combat == null)
        {
            RecordResult("TC-15", "局内提醒设置实时生效与持久化", false, "Combat state unavailable.");
            return;
        }

        IModSettingsValueBinding<bool> interceptBinding = GetToggleBinding("intercept_first_play");
        IModSettingsValueBinding<bool> onlyPlayableBinding = GetToggleBinding("only_playable_debuffs");
        IModSettingsValueBinding<string> triggerScopeBinding = GetChoiceBinding("trigger_scope");

        string settingsPath = GetGlobalSettingsFilePath();
        byte[] previousSettingsFile = File.ReadAllBytes(settingsPath);
        bool prevIntercept = interceptBinding.Read();
        bool prevOnlyPlayable = onlyPlayableBinding.Read();
        string prevScope = triggerScopeBinding.Read();

        try
        {
            // Ensure local player has Attack + Skill(Block) cards and energy, and teammate holds 1-cost ENRAPTURE
            // (provides both Vigor and Stretch in one slot, leaving room for a 3-cost card).
            ExecuteLocalConsole("energy 8");
            ExecuteLocalConsole("card STRIKE_IRONCLAD");
            ExecuteLocalConsole("card STRIKE_IRONCLAD");
            ExecuteLocalConsole("card STRIKE_IRONCLAD");
            ExecuteLocalConsole("card DEFEND_IRONCLAD");
            ExecuteLocalConsole("card DEFEND_IRONCLAD");
            ExecuteLocalConsole("card DEFEND_IRONCLAD");
            if (!teammate.PlayerCombatState.Hand.Cards.Any(c => string.Equals(c.Id.Entry, "ENRAPTURE", StringComparison.OrdinalIgnoreCase)))
            {
                await SendClientCommandAsync("CMD:card ENRAPTURE");
            }
            await DelaySeconds(0.5);

            Creature? enemy = combat.HittableEnemies
                .Where(e => e.IsAlive)
                .OrderByDescending(e => e.CurrentHp)
                .FirstOrDefault();

            if (enemy == null)
            {
                RecordResult("TC-15", "局内提醒设置实时生效与持久化", false, "No alive enemy found.");
                return;
            }

            CardModel? NextCard(string entryId) => localPlayer.PlayerCombatState.Hand.Cards
                .FirstOrDefault(c => c.Id.Entry == entryId && c.CanPlay());

            // 1. trigger_scope = "none" suppresses reminder completely
            interceptBinding.Write(false);
            onlyPlayableBinding.Write(true);
            triggerScopeBinding.Write("none");
            ReminderCoordinator.Instance.ResetTurn();

            CardModel? strike1 = NextCard("STRIKE_IRONCLAD");
            bool strike1Played = strike1?.TryManualPlay(enemy) == true;
            await DelaySeconds(0.25);
            bool suppressedWhenDisabled = strike1Played && !ReminderCoordinator.Instance.IsShowing;

            // 2. trigger_scope = "attack" skips Defend (Skill) and triggers on Strike (Attack), + immediate dismiss on "none" + JSON persist
            triggerScopeBinding.Write("attack");
            triggerScopeBinding.Save();
            var savedScope = JsonSerializer.Deserialize<CardReminderConfig>(
                File.ReadAllBytes(settingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            bool scopePersisted = string.Equals(savedScope?.ReminderTriggerScope, "attack", StringComparison.OrdinalIgnoreCase);

            ReminderCoordinator.Instance.ResetTurn();
            CardModel? defend1 = NextCard("DEFEND_IRONCLAD");
            bool defend1Played = defend1?.TryManualPlay(null) == true;
            await DelaySeconds(0.25);
            bool skillSkippedInAttackMode = defend1Played && !ReminderCoordinator.Instance.IsShowing;

            CardModel? strike2 = NextCard("STRIKE_IRONCLAD");
            bool strike2Played = strike2?.TryManualPlay(enemy) == true;
            await DelaySeconds(0.25);
            bool attackTriggeredInAttackMode = strike2Played && ReminderCoordinator.Instance.IsShowing;

            // Switching trigger_scope to "none" while hint is visible dismisses it immediately
            triggerScopeBinding.Write("none");
            bool dismissedImmediatelyOnDisable = !ReminderCoordinator.Instance.IsShowing;

            // 3. trigger_scope = "skill" skips Strike (Attack) and triggers on Defend (Skill -> YOGA Stretch)
            triggerScopeBinding.Write("skill");
            ReminderCoordinator.Instance.ResetTurn();
            CardModel? strike3 = NextCard("STRIKE_IRONCLAD");
            bool strike3Played = strike3?.TryManualPlay(enemy) == true;
            await DelaySeconds(0.25);
            bool attackSkippedInSkillMode = strike3Played && !ReminderCoordinator.Instance.IsShowing;

            CardModel? defend2 = NextCard("DEFEND_IRONCLAD");
            bool defend2Played = defend2?.TryManualPlay(null) == true;
            await DelaySeconds(0.25);
            bool skillTriggeredInSkillMode = defend2Played && ReminderCoordinator.Instance.IsShowing;
            ReminderCoordinator.Instance.DismissActive();

            // 4. trigger_scope = "all" triggers on Defend (Skill -> YOGA Stretch)
            triggerScopeBinding.Write("all");
            ReminderCoordinator.Instance.ResetTurn();
            CardModel? defend3 = NextCard("DEFEND_IRONCLAD");
            bool defend3Played = defend3?.TryManualPlay(null) == true;
            await DelaySeconds(0.25);
            bool skillTriggeredInAllMode = defend3Played && ReminderCoordinator.Instance.IsShowing;
            ReminderCoordinator.Instance.DismissActive();

            // Ensemble makes other players' next cards free, including other clients' energy sinks.
            string spendCard = _expectedPlayers == 2 ? "ENSEMBLE" : "DEMON_FORM";
            Player[] remotes = combat.Players.Where(p => p != localPlayer).ToArray();
            await SendClientCommandAsync($"CMD:card {spendCard}");
            if (!await WaitUntilAsync(() => remotes.Length == _expectedPlayers - 1
                && remotes.All(p => p.PlayerCombatState?.Hand.Cards.Any(c => c.Id.Entry == spendCard) == true), timeoutSec: 6))
            {
                RecordResult("TC-15", "局内提醒设置实时生效与持久化", false, $"Missing {spendCard} on a client.");
                return;
            }
            await SendClientCommandAsync($"PLAY_SELF:{spendCard}");
            bool drainedToZero = await WaitUntilAsync(
                () => remotes.All(p => p.PlayerCombatState is { Energy: 0 } state
                    && state.Hand.Cards.Any(c => c.Id.Entry == "ENRAPTURE" && !c.CanPlay())),
                timeoutSec: 6);
            await DelaySeconds(0.25);

            ExecuteLocalConsole("card DEFEND_IRONCLAD");
            ExecuteLocalConsole("card DEFEND_IRONCLAD");
            await DelaySeconds(0.35);

            onlyPlayableBinding.Write(true);
            ReminderCoordinator.Instance.ResetTurn();
            CardModel? defend4 = NextCard("DEFEND_IRONCLAD");
            bool defend4Played = defend4?.TryManualPlay(null) == true;
            await DelaySeconds(0.25);
            bool unplayableSkippedWhenOnlyPlayable = drainedToZero && defend4Played && !ReminderCoordinator.Instance.IsShowing;

            onlyPlayableBinding.Write(false);
            onlyPlayableBinding.Save();
            var savedOnlyPlayable = JsonSerializer.Deserialize<CardReminderConfig>(
                File.ReadAllBytes(settingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            bool onlyPlayablePersisted = savedOnlyPlayable?.ReminderOnlyPlayableDebuffs == false;

            ReminderCoordinator.Instance.ResetTurn();
            CardModel? defend5 = NextCard("DEFEND_IRONCLAD");
            bool defend5Played = defend5?.TryManualPlay(null) == true;
            await DelaySeconds(0.25);
            bool unplayableShownWhenAllowed = drainedToZero && defend5Played && ReminderCoordinator.Instance.IsShowing;

            await SendClientCommandAsync("CMD:energy 5");
            await DelaySeconds(0.25);

            bool passed = suppressedWhenDisabled
                && scopePersisted
                && skillSkippedInAttackMode
                && attackTriggeredInAttackMode
                && dismissedImmediatelyOnDisable
                && attackSkippedInSkillMode
                && skillTriggeredInSkillMode
                && skillTriggeredInAllMode
                && unplayableSkippedWhenOnlyPlayable
                && onlyPlayablePersisted
                && unplayableShownWhenAllowed;

            RecordResult(
                "TC-15",
                "局内提醒设置实时生效与持久化",
                passed,
                $"disabledSuppress={suppressedWhenDisabled}, immediateDismiss={dismissedImmediatelyOnDisable}, scopeAttack=({skillSkippedInAttackMode},{attackTriggeredInAttackMode},persisted={scopePersisted}), scopeSkill=({attackSkippedInSkillMode},{skillTriggeredInSkillMode}), scopeAll={skillTriggeredInAllMode}, onlyPlayable=({unplayableSkippedWhenOnlyPlayable},{unplayableShownWhenAllowed},persisted={onlyPlayablePersisted})");
        }
        finally
        {
            interceptBinding.Write(prevIntercept);
            onlyPlayableBinding.Write(prevOnlyPlayable);
            triggerScopeBinding.Write(prevScope);
            File.WriteAllBytes(settingsPath, previousSettingsFile);
            ReminderCoordinator.Instance.ResetTurn();
            await DelaySeconds(0.25);
        }
    }

    private async Task RunTc16SynergyAndTrackingCheckAsync()
    {
        Player? localPlayer = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        Player? teammate = GetTeammatePlayer();
        ICombatState? combat = localPlayer?.Creature?.CombatState;
        if (localPlayer?.PlayerCombatState == null || teammate?.PlayerCombatState == null || combat == null)
        {
            RecordResult("TC-16", "通用协同提醒与跟踪虚弱联动", false, "Combat state unavailable in 2nd combat.");
            return;
        }

        // 1. Verify all 9 catalog cards resolve non-null official Power icons via CardDebuffInspector,
        // Concoct specifically resolves PoisonPower's icon, and regular Poison cards do not.
        string[] planCardEntries =
        [
            "COORDINATE", "BLAZE", "KNOCKDOWN", "TAG_TEAM", "FLANKING",
            "CONCOCT", "ONE_FOR_ALL", "ENRAPTURE", "YOGA"
        ];
        Texture2D? poisonIcon = DebuffVisualCatalog.ResolvePowerIcon(ModelDb.Power<PoisonPower>(), null);
        bool allNineResolve = true;
        bool concoctUsesPoisonIcon = false;
        bool enraptureHasTwoEffects = false;
        foreach (string entry in planCardEntries)
        {
            CardModel? model = ModelDb.AllCards.FirstOrDefault(c => string.Equals(c.Id.Entry, entry, StringComparison.OrdinalIgnoreCase));
            if (model == null)
            {
                allNineResolve = false;
                continue;
            }

            CardDebuffAnalysis analysis = CardDebuffInspector.AnalyzeCard(model, new CombatSynergyContext(AnyPlayerHasTracking: false));
            if (!analysis.HasSynergyEffect || analysis.Debuffs.Any(d => d.Icon == null))
            {
                allNineResolve = false;
            }

            if (entry == "CONCOCT")
            {
                concoctUsesPoisonIcon = analysis.Debuffs.Count == 1
                    && string.Equals(analysis.Debuffs[0].PowerId, SynergyCatalog.ConcoctPowerId, StringComparison.OrdinalIgnoreCase)
                    && ReferenceEquals(analysis.Debuffs[0].Icon, poisonIcon);
            }
            else if (entry == "ENRAPTURE")
            {
                enraptureHasTwoEffects = analysis.Debuffs.Count == 2
                    && analysis.Debuffs.Any(d => d.PowerId == SynergyCatalog.VigorPowerId)
                    && analysis.Debuffs.Any(d => d.PowerId == SynergyCatalog.StretchPowerId);
            }
        }

        // 2. Live 2P hand verification: free hand space on Silent (starts with 7 cards) before adding 5 test cards (max hand = 10).
        ExecuteLocalConsole("energy 8");
        ExecuteLocalConsole("card ANGER");
        ExecuteLocalConsole("card STRIKE_IRONCLAD");
        ExecuteLocalConsole("card DEFEND_IRONCLAD");
        await SendClientCommandAsync("CMD:energy 8");
        for (int trim = 0; trim < 3; trim++)
        {
            await SendClientCommandAsync("PLAY_SELF:DEFEND_SILENT");
            await DelaySeconds(0.2);
        }
        await SendClientCommandAsync("CMD:card DEADLY_POISON");
        await SendClientCommandAsync("CMD:card NEUTRALIZE");
        await SendClientCommandAsync("CMD:card CONCOCT");
        await SendClientCommandAsync("CMD:card ONE_FOR_ALL");
        await SendClientCommandAsync("CMD:card ENRAPTURE");
        await DelaySeconds(0.8);

        TeammateCardSlot? FindTeammateSlot(string cardEntry)
        {
            TeammateCardTray? tray = GetTeammateCardTray();
            HBoxContainer? row = tray?.GetNodeOrNull<HBoxContainer>("CardRow");
            return row?.GetChildren().OfType<TeammateCardSlot>()
                .FirstOrDefault(s => string.Equals(s.CardModel?.Id.Entry, cardEntry, StringComparison.OrdinalIgnoreCase));
        }

        int GetSlotBadgeCount(string cardEntry)
        {
            TeammateCardSlot? slot = FindTeammateSlot(cardEntry);
            Control? col = slot?.GetNodeOrNull<Control>("VisualRoot/DebuffBadgeColumn");
            return col is { Visible: true } ? col.GetChildren().OfType<PanelContainer>().Count() : 0;
        }

        bool regularPoisonHiddenOnCard = FindTeammateSlot("DEADLY_POISON") != null && GetSlotBadgeCount("DEADLY_POISON") == 0;
        bool concoctHasBadgeOnCard = GetSlotBadgeCount("CONCOCT") == 1;
        bool enraptureHasTwoBadgesOnCard = GetSlotBadgeCount("ENRAPTURE") == 2;
        bool oneForAllHasBadgeOnCard = GetSlotBadgeCount("ONE_FOR_ALL") == 1;
        bool weakHiddenBeforeTracking = FindTeammateSlot("NEUTRALIZE") != null && GetSlotBadgeCount("NEUTRALIZE") == 0;

        Creature? enemy = combat.HittableEnemies.Where(e => e.IsAlive).OrderByDescending(e => e.CurrentHp).FirstOrDefault();
        CardModel? strike = localPlayer.PlayerCombatState.Hand.Cards.FirstOrDefault(c => c.Id.Entry == "STRIKE_IRONCLAD");
        CardModel? anger = localPlayer.PlayerCombatState.Hand.Cards.FirstOrDefault(c => c.Id.Entry == "ANGER");
        CardModel? defend = localPlayer.PlayerCombatState.Hand.Cards.FirstOrDefault(c => c.Id.Entry == "DEFEND_IRONCLAD");

        HashSet<string> CollectPowerIds(CardModel? played, Creature? target)
            => ReminderRuleEngine.Default
                .CollectTeammateDebuffs(combat, localPlayer, target, onlyPlayable: true, played, ReminderTriggerScope.All)
                .SelectMany(s => s.Debuffs.Select(d => d.PowerId))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        HashSet<string> onStrikeBefore = CollectPowerIds(strike, enemy);
        HashSet<string> onAngerBefore = CollectPowerIds(anger, enemy);
        HashSet<string> onDefendBefore = CollectPowerIds(defend, null);

        bool noRegularPoisonReminder = !onStrikeBefore.Contains(SynergyCatalog.PoisonPowerId) && !onDefendBefore.Contains(SynergyCatalog.PoisonPowerId);
        bool concoctRemindsOnAttack = onStrikeBefore.Contains(SynergyCatalog.ConcoctPowerId) && !onDefendBefore.Contains(SynergyCatalog.ConcoctPowerId);
        bool oneForAllZeroCostOnly = !onStrikeBefore.Contains(SynergyCatalog.OneForAllPowerId) && onAngerBefore.Contains(SynergyCatalog.OneForAllPowerId);
        bool enraptureSplit = onStrikeBefore.Contains(SynergyCatalog.VigorPowerId)
            && !onStrikeBefore.Contains(SynergyCatalog.StretchPowerId)
            && onDefendBefore.Contains(SynergyCatalog.StretchPowerId)
            && !onDefendBefore.Contains(SynergyCatalog.VigorPowerId);
        bool weakSuppressedBeforeTracking = !onStrikeBefore.Contains(SynergyCatalog.WeakPowerId);

        // 3. Apply TrackingPower to teammate -> verify NEUTRALIZE dynamically lights up on hand slot AND Weak reminder activates!
        int teammateCreatureIdx = combat.Creatures.ToList().IndexOf(teammate.Creature);
        string trackingEntry = ModelDb.Power<TrackingPower>().Id.Entry;
        ExecuteLocalConsole($"power {trackingEntry} 1 {teammateCreatureIdx}");
        bool trackingApplied = await WaitUntilAsync(
            () => teammate.Creature.Powers.Any(p => p is TrackingPower { Amount: > 0 }),
            timeoutSec: 3.0);
        bool weakBadgeLitAfterTracking = await WaitUntilAsync(() => GetSlotBadgeCount("NEUTRALIZE") == 1, timeoutSec: 2.0);
        await DelaySeconds(0.4);
        await CaptureScreenshotAsync("10_synergy_cards_and_tracking.png");

        HashSet<string> onStrikeAfter = CollectPowerIds(strike, enemy);
        bool weakActiveAfterTracking = trackingApplied && weakBadgeLitAfterTracking && onStrikeAfter.Contains(SynergyCatalog.WeakPowerId);

        // Trigger live reminder toast with Anger (0-cost attack) so screenshot shows multiple synergy icons in the new icon-only format
        ReminderCoordinator.Instance.ResetTurn();
        if (anger != null && enemy != null && anger.CanPlayTargeting(enemy))
        {
            anger.TryManualPlay(enemy);
            await DelaySeconds(0.35);
            await CaptureScreenshotAsync("11_icon_only_synergy_reminder.png");
            ReminderCoordinator.Instance.DismissActive();
        }

        bool passed = allNineResolve
            && concoctUsesPoisonIcon
            && enraptureHasTwoEffects
            && regularPoisonHiddenOnCard
            && concoctHasBadgeOnCard
            && enraptureHasTwoBadgesOnCard
            && oneForAllHasBadgeOnCard
            && weakHiddenBeforeTracking
            && noRegularPoisonReminder
            && concoctRemindsOnAttack
            && oneForAllZeroCostOnly
            && enraptureSplit
            && weakSuppressedBeforeTracking
            && weakActiveAfterTracking;

        RecordResult(
            "TC-16",
            "通用协同提醒与跟踪虚弱联动",
            passed,
            $"allNine={allNineResolve}, concoctPoisonIcon={concoctUsesPoisonIcon}, enrapture2={enraptureHasTwoEffects}/{enraptureHasTwoBadgesOnCard}, regularPoisonOff=({regularPoisonHiddenOnCard},{noRegularPoisonReminder}), concoct=({concoctHasBadgeOnCard},{concoctRemindsOnAttack}), oneForAll=({oneForAllHasBadgeOnCard},{oneForAllZeroCostOnly}), enraptureSplit={enraptureSplit}, weakTracking=({weakHiddenBeforeTracking},{weakSuppressedBeforeTracking}->{weakActiveAfterTracking})");
    }

    private async Task RunTc17CardChangesAsync()
    {
        Player? local = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        ICombatState? combat = local?.Creature.CombatState;
        Creature? enemy = combat?.HittableEnemies.FirstOrDefault(e => e.IsAlive);
        if (local?.PlayerCombatState == null || combat == null || enemy == null)
        {
            RecordResult("TC-17", "0.115 卡牌类型与费用联动", false, "Missing combat or target.");
            return;
        }

        CardModel? FindCard(string entry) => local.PlayerCombatState.Hand.Cards.FirstOrDefault(c => c.Id.Entry == entry);
        ExecuteLocalConsole("card FEAR");
        ExecuteLocalConsole("card DEATH_MARCH");
        await WaitUntilAsync(() => FindCard("FEAR") != null && FindCard("DEATH_MARCH") != null, timeoutSec: 3);

        ReminderRuleEngine engine = ReminderRuleEngine.Default;
        PlayedCardFacts? fear = CardDebuffInspector.BuildPlayedCardFacts(FindCard("FEAR"));
        bool fearIsSkill = fear is { IsSkill: true, IsAttack: false, TargetsSingleEnemy: true }
            && engine.AllowsTrigger(fear, ReminderTriggerScope.Skill)
            && !engine.AllowsTrigger(fear, ReminderTriggerScope.Attack);
        bool appliesVulnerable = fear?.AppliedPowerIds?.Contains(SynergyCatalog.VulnerablePowerId) == true;

        CardModel? march = FindCard("DEATH_MARCH");
        bool zeroCostAttack = CardDebuffInspector.BuildPlayedCardFacts(march)
            is { IsAttack: true, CostsX: false, ResolvedEnergyCost: 0 };
        bool oneForAll = zeroCostAttack && engine
            .CollectTeammateDebuffs(combat, local, enemy, onlyPlayable: true, march, ReminderTriggerScope.Attack)
            .Any(summary => summary.Debuffs.Any(d => d.PowerId == SynergyCatalog.OneForAllPowerId));
        RecordResult("TC-17", "0.115 卡牌类型与费用联动",
            fearIsSkill && appliesVulnerable && zeroCostAttack && oneForAll,
            $"fearSkill={fearIsSkill}, vulnerable={appliesVulnerable}, zeroCostAttack={zeroCostAttack}, oneForAll={oneForAll}");
    }

    private static string GetGlobalSettingsFilePath() => ProjectSettings.GlobalizePath(
        ProfileManager.Instance.GetFilePath("settings.json", SaveScope.Global, Entry.ModId));

    private static IEnumerable<ModSettingsEntryDefinition> GetModSettingsEntries()
        => ModSettingsRegistry.GetPages().Single(page => page.ModId == Entry.ModId)
            .Sections.SelectMany(section => section.Entries);

    private static IModSettingsValueBinding<bool> GetToggleBinding(string entryId)
        => GetModSettingsEntries().OfType<ToggleModSettingsEntryDefinition>().Single(e => e.Id == entryId).Binding;

    private static IModSettingsValueBinding<int> GetIntSliderBinding(string entryId)
        => GetModSettingsEntries().OfType<IntSliderModSettingsEntryDefinition>().Single(e => e.Id == entryId).Binding;

    private static IModSettingsValueBinding<string> GetChoiceBinding(string entryId)
        => GetModSettingsEntries().OfType<ChoiceModSettingsEntryDefinition<string>>().Single(e => e.Id == entryId).Binding;

    private static HashSet<string> CollectVisibleTexts(Node root)
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (Label label in FindAllNodesOfType<Label>(root))
        {
            if (label.IsVisibleInTree() && !string.IsNullOrWhiteSpace(label.Text))
            {
                texts.Add(label.Text.Trim());
            }
        }
        foreach (RichTextLabel rtl in FindAllNodesOfType<RichTextLabel>(root))
        {
            if (rtl.IsVisibleInTree() && !string.IsNullOrWhiteSpace(rtl.Text))
            {
                texts.Add(rtl.GetParsedText().Trim());
            }
        }
        return texts;
    }

    private static Node? FindNodeByName(Node root, string targetName)
    {
        if (string.Equals(root.Name, targetName, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (Node child in root.GetChildren())
        {
            Node? found = FindNodeByName(child, targetName);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private async Task RunTc08HudOcclusionCheckAsync()
    {
        TeammateCardTray? tray = GetTeammateCardTray();
        NMapScreen? mapScreen = NMapScreen.Instance;
        if (tray == null || mapScreen == null)
        {
            RecordResult("TC-08", "模态界面遮挡守卫", false, $"tray={tray != null}, mapScreen={mapScreen != null}");
            return;
        }

        bool visibleBefore = tray.Visible;
        mapScreen.Open();
        await DelaySeconds(0.4);
        bool obscuredWhileOpen = tray.IsObscured && !tray.Visible;

        mapScreen.Close(animateOut: false);
        await DelaySeconds(0.4);
        bool restoredAfterClose = !tray.IsObscured && tray.Visible;

        bool passed = visibleBefore && obscuredWhileOpen && restoredAfterClose;
        RecordResult(
            "TC-08",
            "模态界面遮挡守卫",
            passed,
            $"visibleBefore={visibleBefore}, obscuredWhileMapOpen={obscuredWhileOpen}, restoredAfterClose={restoredAfterClose}");
    }

    private void RunTc06GoldDriftCheck()
    {
        if (_goldSamples.Count < 10)
        {
            RecordResult("TC-06", "场景切换时金币 Icon 水平零偏移", false, $"Too few gold samples collected: {_goldSamples.Count}");
            return;
        }

        float minGlobalX = _goldSamples.Min(static s => s.GoldIconGlobalX);
        float maxGlobalX = _goldSamples.Max(static s => s.GoldIconGlobalX);
        float driftGlobalX = maxGlobalX - minGlobalX;

        float minBarX = _goldSamples.Min(static s => s.ResourceBarX);
        float maxBarX = _goldSamples.Max(static s => s.ResourceBarX);
        float driftBarX = maxBarX - minBarX;

        var perPhase = _goldSamples
            .GroupBy(static s => s.Phase)
            .Select(g => $"{g.Key}:[{g.Min(static x => x.GoldIconGlobalX):F1}..{g.Max(static x => x.GoldIconGlobalX):F1}]")
            .ToList();

        bool passed = driftGlobalX < 0.5f && driftBarX < 0.5f;
        RecordResult(
            "TC-06",
            "场景切换时金币 Icon 水平零偏移",
            passed,
            $"samples={_goldSamples.Count}, goldIconX=[{minGlobalX:F2}..{maxGlobalX:F2}] (drift={driftGlobalX:F2}px), barX=[{minBarX:F2}..{maxBarX:F2}] (drift={driftBarX:F2}px), phases={string.Join(", ", perPhase)}");
    }

    private void SampleTeammateGoldIconPosition()
    {
        if (MultiplayerHudGuard.IsHudObscuredOrHidden())
        {
            return;
        }

        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null || !GodotObject.IsInstanceValid(container) || !container.IsVisibleInTree() || container.Position.X < -1f)
        {
            return;
        }

        TeammateResourceBar? bar = GetTeammateResourceBar();
        if (bar == null || !bar.Visible || !bar.IsVisibleInTree())
        {
            return;
        }

        Control? goldIcon = bar.GetNodeOrNull<Control>("GoldBox/GoldIcon");
        if (goldIcon == null || !GodotObject.IsInstanceValid(goldIcon) || !goldIcon.IsVisibleInTree())
        {
            return;
        }

        _goldSamples.Add(new GoldSample(
            _currentPhase,
            Time.GetTicksMsec() / 1000.0,
            bar.Position.X,
            goldIcon.GlobalPosition.X));
    }

    private static bool IsPlayPhase() => CombatManager.Instance.IsInProgress
        && RunManager.Instance.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase;

    private static void CloseCombatTutorial()
    {
        // Fresh test clients otherwise carry this modal into the next combat. Leave FTUE progress intact.
        FindNodeOfType<NCombatRulesFtue>(NGame.Instance!)?.Call(NFtue.MethodName.CloseFtue);
    }

    private static bool IsRewardScreenReady() => !CombatManager.Instance.IsInProgress
        && NGame.Instance is { } game && FindNodeOfType<NRewardsScreen>(game)?.IsVisibleInTree() == true;

    private async Task WaitForAllPlayersAsync(string command, Func<bool> ready)
    {
        if (!await WaitUntilAsync(ready, timeoutSec: 12))
        {
            throw new TimeoutException($"Host did not reach {command}.");
        }
        await SendClientCommandAsync(command, timeoutSec: 12);
    }

    private void PollClientIpcCommands()
    {
        if (File.Exists(Path.Combine(_ipcDir, "DONE.txt")))
        {
            _finished = true;
            Entry.Logger.Info("[TestHarness-Client] Received DONE signal, quitting cleanly.");
            GetTree().Quit(0);
            return;
        }

        int nextSeq = _lastProcessedClientCmd + 1;
        string cmdPath = Path.Combine(_ipcDir, $"client_cmd_{nextSeq}.txt");
        if (!File.Exists(cmdPath) || !IsRunHudReady() || RunManager.Instance.NetService is not { } netService)
        {
            return;
        }

        string raw = File.ReadAllText(cmdPath, Encoding.UTF8).Trim();
        if (raw is "WAIT_PLAY_PHASE" or "WAIT_REWARDS")
        {
            if (raw == "WAIT_PLAY_PHASE" ? IsPlayPhase() : IsRewardScreenReady())
            {
                if (raw == "WAIT_PLAY_PHASE")
                {
                    CloseCombatTutorial();
                }
                WriteIpcMessage(ClientAckPath(nextSeq, netService.NetId), raw);
                _lastProcessedClientCmd = nextSeq;
            }
            return;
        }
        if (raw.StartsWith("PLAY_SELF:", StringComparison.Ordinal))
        {
            string cardEntry = raw["PLAY_SELF:".Length..].Trim();
            Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
            bool cardInHand = me?.PlayerCombatState?.Hand.Cards
                .Any(c => string.Equals(c.Id.Entry, cardEntry, StringComparison.OrdinalIgnoreCase)) == true;
            if (_clientPlaySelfRetrySeq != nextSeq)
            {
                _clientPlaySelfRetrySeq = nextSeq;
                _clientPlaySelfRetries = 0;
            }

            if ((RunManager.Instance.ActionExecutor.IsRunning || !cardInHand) && _clientPlaySelfRetries < 25)
            {
                _clientPlaySelfRetries++;
                return;
            }
        }

        _lastProcessedClientCmd = nextSeq;
        string ackMsg;
        try
        {
            if (raw.StartsWith("CMD:", StringComparison.Ordinal))
            {
                string cmd = raw[4..].Trim();
                ackMsg = ExecuteLocalConsole(cmd);
            }
            else if (string.Equals(raw, "MAP:OPEN", StringComparison.Ordinal))
            {
                NMapScreen.Instance?.Open();
                ackMsg = "Map opened";
            }
            else if (string.Equals(raw, "MAP:CLOSE", StringComparison.Ordinal))
            {
                NMapScreen.Instance?.Close(animateOut: false);
                ackMsg = "Map closed";
            }
            else if (raw.StartsWith("PLAY_SELF:", StringComparison.Ordinal))
            {
                string cardEntry = raw["PLAY_SELF:".Length..].Trim();
                Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
                CardModel? targetCard = me?.PlayerCombatState?.Hand.Cards
                    .FirstOrDefault(c => string.Equals(c.Id.Entry, cardEntry, StringComparison.OrdinalIgnoreCase) && c.CanPlay());
                if (targetCard != null)
                {
                    bool played = targetCard.TryManualPlay(null);
                    ackMsg = $"PLAY_SELF {cardEntry} -> {played}";
                }
                else
                {
                    CardModel? matching = me?.PlayerCombatState?.Hand.Cards
                        .FirstOrDefault(c => string.Equals(c.Id.Entry, cardEntry, StringComparison.OrdinalIgnoreCase));
                    if (matching != null)
                    {
                        matching.CanPlay(out UnplayableReason reason, out AbstractModel? preventer);
                        ackMsg = $"PLAY_SELF {cardEntry} -> unplayable (reason={reason}, preventer={preventer?.Id})";
                    }
                    else
                    {
                        ackMsg = $"PLAY_SELF {cardEntry} -> not found (handCount={me?.PlayerCombatState?.Hand.Cards.Count ?? -1})";
                    }
                }
            }
            else if (string.Equals(raw, "TURN:END", StringComparison.Ordinal))
            {
                Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
                int round = me?.Creature?.CombatState?.RoundNumber ?? 1;
                if (me != null)
                {
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new EndPlayerTurnAction(me, round));
                    ackMsg = $"Enqueued EndPlayerTurnAction(round={round})";
                }
                else
                {
                    ackMsg = "No local player";
                }
            }
            else if (string.Equals(raw, "TURN:UNDO", StringComparison.Ordinal))
            {
                Player? me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
                int round = me?.Creature?.CombatState?.RoundNumber ?? 1;
                if (me != null)
                {
                    RunManager.Instance.ActionQueueSynchronizer.RequestEnqueue(new UndoEndPlayerTurnAction(me, round));
                    ackMsg = $"Enqueued UndoEndPlayerTurnAction(round={round})";
                }
                else
                {
                    ackMsg = "No local player";
                }
            }
            else
            {
                ackMsg = $"Unknown IPC instruction: {raw}";
            }
        }
        catch (Exception ex)
        {
            ackMsg = $"ERROR: {ex.Message}";
            Entry.Logger.Error($"[TestHarness-Client] IPC '{raw}' failed: {ex}");
        }

        WriteIpcMessage(ClientAckPath(nextSeq, netService.NetId), ackMsg);
    }

    private async Task SendClientCommandAsync(string instruction, double timeoutSec = 8.0)
    {
        int seq = ++_clientCmdSeq;
        ulong hostId = RunManager.Instance.NetService.NetId;
        var clientIds = RunManager.Instance.DebugOnlyGetState()!.Players
            .Select(player => player.NetId).Where(id => id != hostId).ToArray();
        string[] ackPaths = clientIds.Select(id => ClientAckPath(seq, id)).ToArray();
        string cmdPath = Path.Combine(_ipcDir, $"client_cmd_{seq}.txt");
        WriteIpcMessage(cmdPath, instruction);

        if (!await WaitUntilAsync(() => ackPaths.All(File.Exists), timeoutSec))
        {
            throw new TimeoutException($"Clients did not acknowledge command #{seq} ({instruction}).");
        }
    }

    private string ClientAckPath(int seq, ulong clientId) => Path.Combine(_ipcDir, $"client_ack_{seq}_{clientId}.txt");

    private static void WriteIpcMessage(string path, string content)
    {
        string temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, content, Encoding.UTF8);
        File.Move(temporaryPath, path);
    }

    private static string ExecuteLocalConsole(string cmd)
    {
        DevConsole? console = null;
        if (NDevConsole.InstanceOrNull is { } devConsoleNode && DevConsoleField != null)
        {
            console = DevConsoleField.GetValue(devConsoleNode) as DevConsole;
        }
        console ??= new DevConsole(shouldAllowDebugCommands: true);

        CmdResult result = console.ProcessCommand(cmd);
        Entry.Logger.Info($"[TestHarness] Console `{cmd}` -> success={result.success}: {result.msg}");
        return $"success={result.success}: {result.msg}";
    }

    private async Task CaptureScreenshotAsync(string fileName)
    {
        try
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Image? img = GetViewport()?.GetTexture()?.GetImage();
            if (img != null)
            {
                string fullPath = Path.Combine(_screenshotDir, fileName);
                img.SavePng(fullPath);
                Entry.Logger.Info($"[TestHarness] Saved screenshot: {fullPath}");
            }
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[TestHarness] Screenshot {fileName} failed: {ex.Message}");
        }
    }

    private async Task FinishAndExitAsync()
    {
        _finished = true;
        bool allPassed = _results.Count > 0 && _results.All(static r => r.Passed);

        try
        {
            var payload = new
            {
                timestamp = DateTimeOffset.Now.ToString("O"),
                allPassed,
                passedCount = _results.Count(static r => r.Passed),
                totalCount = _results.Count,
                results = _results,
                goldSampleCount = _goldSamples.Count
            };

            string jsonPath = Path.Combine(_outputDir, "report.json");
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);

            var sb = new StringBuilder();
            sb.AppendLine("# CardReminder Real-Machine Test Report");
            sb.AppendLine();
            sb.AppendLine($"- **Result**: {(allPassed ? "PASS" : "FAIL")} ({_results.Count(static r => r.Passed)}/{_results.Count})");
            sb.AppendLine($"- **Timestamp**: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
            sb.AppendLine();
            sb.AppendLine("| Case | Name | Status | Details |");
            sb.AppendLine("| --- | --- | --- | --- |");
            foreach (TestCaseResult r in _results)
            {
                sb.AppendLine($"| {r.Id} | {r.Name} | {(r.Passed ? "PASS" : "FAIL")} | {r.Details.Replace("|", "\\|")} |");
            }

            File.WriteAllText(Path.Combine(_outputDir, "report.md"), sb.ToString(), Encoding.UTF8);
            File.WriteAllText(Path.Combine(_ipcDir, "DONE.txt"), allPassed ? "PASS" : "FAIL", Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Entry.Logger.Error($"[TestHarness] Failed writing report: {ex}");
        }

        await DelaySeconds(0.5);
        GetTree().Quit(allPassed ? 0 : 1);
    }

    private void RecordResult(string id, string name, bool passed, string details)
    {
        _results.Add(new TestCaseResult(id, name, passed, details));
        Entry.Logger.Info($"[TestHarness] {(passed ? "PASS" : "FAIL")} {id} ({name}): {details}");
    }

    private NMultiplayerPlayerState? GetTeammatePlayerState()
    {
        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null || !GodotObject.IsInstanceValid(container))
        {
            return null;
        }

        return container.GetChildren()
            .OfType<NMultiplayerPlayerState>()
            .FirstOrDefault(s => !LocalContext.IsMe(s.Player));
    }

    private NMultiplayerPlayerState? GetLocalPlayerState()
    {
        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null || !GodotObject.IsInstanceValid(container))
        {
            return null;
        }

        return container.GetChildren()
            .OfType<NMultiplayerPlayerState>()
            .FirstOrDefault(s => LocalContext.IsMe(s.Player));
    }

    private TeammateCardTray? GetLocalCardTray() =>
        GetLocalPlayerState()?.GetNodeOrNull<TeammateCardTray>("CardReminderCardTray");

    private Player? GetTeammatePlayer() => GetTeammatePlayerState()?.Player;

    private TeammateResourceBar? GetTeammateResourceBar() =>
        GetTeammatePlayerState()?.GetNodeOrNull<TeammateResourceBar>("CardReminderResourceBar");

    private TeammateCardTray? GetTeammateCardTray() =>
        GetTeammatePlayerState()?.GetNodeOrNull<TeammateCardTray>("CardReminderCardTray");

    private async Task DelaySeconds(double seconds)
    {
        SceneTreeTimer timer = GetTree().CreateTimer(seconds);
        await ToSignal(timer, SceneTreeTimer.SignalName.Timeout);
    }

    private async Task<bool> WaitUntilAsync(Func<bool> predicate, double timeoutSec)
    {
        ulong deadline = Time.GetTicksMsec() + (ulong)(timeoutSec * 1000.0);
        while (Time.GetTicksMsec() < deadline)
        {
            if (predicate())
            {
                return true;
            }
            await DelaySeconds(0.10);
        }
        return predicate();
    }

    private static bool IsApproxSize(Vector2 size, float expected, float tolerance) =>
        MathF.Abs(size.X - expected) <= tolerance && MathF.Abs(size.Y - expected) <= tolerance;

    private static bool IsApproxVec(Vector2 v, Vector2 expected, float tolerance) =>
        MathF.Abs(v.X - expected.X) <= tolerance && MathF.Abs(v.Y - expected.Y) <= tolerance;

    private static string Fmt(Vector2? v) => v.HasValue ? $"({v.Value.X:F1},{v.Value.Y:F1})" : "null";

    private static T? FindNodeOfType<T>(Node root) where T : Node
    {
        if (root is T match)
        {
            return match;
        }

        foreach (Node child in root.GetChildren())
        {
            T? found = FindNodeOfType<T>(child);
            if (found != null)
            {
                return found;
            }
        }

        return null;
    }

    private static List<T> FindAllNodesOfType<T>(Node root) where T : Node
    {
        var results = new List<T>();
        Collect(root, results);
        return results;

        static void Collect(Node node, List<T> list)
        {
            if (node is T match)
            {
                list.Add(match);
            }

            foreach (Node child in node.GetChildren())
            {
                Collect(child, list);
            }
        }
    }
}
