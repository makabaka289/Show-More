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
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.DevConsole;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.MonsterMoves.Intents;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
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
    private readonly List<ulong> _comboPingSenders = [];
    private readonly List<ulong> _markSenders = [];
    private ulong _markReadDeadline;
    private ManualMarkOverlay? _wrongEnemyWatch;
    private bool _wrongEnemyCompleted;
    private ManualMarkOverlay? _handoffWatch;
    private bool _unexpectedHandoff;
    private readonly ComboPingService _clientPings = new();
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

    public override void _Ready()
    {
        RunEventHub.ComboPingReceived += TrackComboPing;
        RunEventHub.ManualMarkReceived += TrackMark;
    }

    public override void _ExitTree()
    {
        RunEventHub.ComboPingReceived -= TrackComboPing;
        RunEventHub.ManualMarkReceived -= TrackMark;
        base._ExitTree();
    }

    private void TrackComboPing(ulong sender, byte[] _) => _comboPingSenders.Add(sender);
    private void TrackMark(ulong sender, byte[] _) => _markSenders.Add(sender);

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

        if (_wrongEnemyWatch is { CompletedSteps: > 0 }) _wrongEnemyCompleted = true;
        if (_handoffWatch is { HandoffActive: true }) _unexpectedHandoff = true;

        if (!_suiteStarted && IsRunHudReady())
        {
            _suiteStarted = true;
            // Only TC-49 may consume the one-time guide. Leave every test account's settings untouched.
            MarkOverlay?.ReloadGuideStateForTest(seen: true);
            if (_isHost) TaskHelper.RunSafely(RunHostSuiteAsync());
        }

        if (_isHost)
        {
            _goldSampleAccum += delta;
            if (_goldSampleAccum >= 0.05)
            {
                _goldSampleAccum = 0.0;
                SampleTeammateGoldIconPosition();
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
            Entry.Logger.Info($"[TestHarness] Starting automated {_expectedPlayers}P regression suite (TC-01 ~ TC-39, TC-41 ~ TC-67)...");
            // Establish the documented baseline in memory. Persistence checks restore the file separately.
            UseDefault(GetToggleBinding("show_gold_potions"));
            UseDefault(GetToggleBinding("show_teammate_cards"));
            UseDefault(GetToggleBinding("show_own_cards"));
            UseDefault(GetIntSliderBinding("card_scale"));
            UseDefault(GetToggleBinding("hover_zoom"));
            UseDefault(GetHoverDelaySlider().Binding);
            UseDefault(GetToggleBinding("show_combo_preview"));
            UseDefault(GetChoiceBinding("combo_preview_style"));
            UseDefault(GetToggleBinding("intercept_first_play"));
            UseDefault(GetToggleBinding("only_playable_debuffs"));
            UseDefault(GetToggleBinding("important_only"));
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
                RecordResult("TC-37", DualBadgeCase, false, "Skipped: combat did not start.");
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
                await RunTc37DualBadgesAsync();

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
                await RunTc34PotionHoverAsync();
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

            _currentPhase = "ordered_pairs";
            await RunTc20OrderedPairsAsync();
            await RunTc23BothOrdersAsync();

            _currentPhase = "ally_block";
            await RunTc25AllyBlockAsync();
            _currentPhase = "body_slam_damage";
            await RunTc52BodySlamDamageAsync();
            _currentPhase = "direct_power_sources";
            await RunTc26DirectPowerSourcesAsync();
            _currentPhase = "exhaust_discount";
            await RunTc27ExhaustDiscountAsync();

            _currentPhase = "manual_marks";
            await RunManualMarksAsync();

            _currentPhase = "enemy_marks";
            await RunEnemyMarksAsync();
            _currentPhase = "live_targets";
            await RunTc54LiveTargetsAsync();
            _currentPhase = "block_benefit";
            await RunTc58BlockBenefitAsync();
            _currentPhase = "decisive_combos";
            await RunDecisiveCombosAsync();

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

    private const string DualBadgeCase = "无跟踪时易伤与虚弱双角标";

    private static Texture2D?[] BadgeTextures(TeammateCardSlot slot)
        => slot.GetNodeOrNull<Control>("VisualRoot/DebuffBadgeColumn") is { Visible: true } column
            ? FindAllNodesOfType<TextureRect>(column).Where(icon => icon.IsVisibleInTree()).Select(icon => icon.Texture).ToArray()
            : [];

    private async Task RunTc37DualBadgesAsync()
    {
        var slots = VisibleRemoteSlots("SHOCKWAVE");
        var vulnerable = DebuffVisualCatalog.ResolvePowerIcon(ModelDb.Power<VulnerablePower>(), null);
        var weak = DebuffVisualCatalog.ResolvePowerIcon(ModelDb.Power<WeakPower>(), null);
        bool official = vulnerable != null && weak != null && !ReferenceEquals(vulnerable, weak)
            && !ReferenceEquals(vulnerable, DebuffVisualCatalog.ResolveMissingDebuffIcon())
            && !ReferenceEquals(weak, DebuffVisualCatalog.ResolveMissingDebuffIcon());
        bool Dual(IEnumerable<Texture2D?> icons) => icons.SequenceEqual([vulnerable, weak]);
        bool live = slots.Length == _expectedPlayers - 1 && slots.All(slot =>
            slot.CardModel is { } card && !CardDebuffInspector.ResolveCombatContext(card.CombatState).AnyPlayerHasTracking
            && Dual(BadgeTextures(slot))
            && CardDebuffInspector.AnalyzeCard(card, default(CombatSynergyContext)).Debuffs
                .Select(d => d.PowerId).SequenceEqual([SynergyCatalog.VulnerablePowerId]));
        CardDebuffAnalysis? Hand(string entry) => ModelDb.AllCards.FirstOrDefault(c => c.Id.Entry == entry) is { } model
            ? CardDebuffInspector.AnalyzeHandCard(model, default) : null;
        string[] peers = ["UPPERCUT", "COMET", "FALLING_STAR"];
        var failures = peers.Where(entry => Hand(entry) is not { } hand || !Dual(hand.Debuffs.Select(d => d.Icon)));
        string[] missing = failures.ToArray();
        bool consumerExcluded = Hand("DEBILITATE") is { HasAnyDebuff: false };
        if (slots.FirstOrDefault() is { } shockwave)
        {
            try
            {
                shockwave.EmitSignal(Control.SignalName.MouseEntered);
                await DelaySeconds(0.8);
                await CaptureScreenshotAsync("30_shockwave_badges.png");
            }
            finally
            {
                shockwave.ForceClearHover();
            }
        }
        RecordResult("TC-37", DualBadgeCase, official && live && missing.Length == 0 && consumerExcluded,
            $"official={official}, live={live}, slots={slots.Length}, missing=[{string.Join(",", missing)}], consumerExcluded={consumerExcluded}");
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
        bool shockwaveWithAffliction = false;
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
            if (slot.CardModel?.Id.Entry == "SHOCKWAVE" && slot.CardModel.Affliction != null)
            {
                shockwaveWithAffliction = badges.Count == 3 && BadgeTextures(slot).Length == 3;
            }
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

        bool passed = foundMultiBadge && allVertical && shockwaveWithAffliction;
        RecordResult(
            "TC-05",
            "卡牌 Debuff 竖直排列",
            passed,
            $"foundMultiDebuffCard={foundMultiBadge}, allVertical={allVertical}, shockwaveWithAffliction={shockwaveWithAffliction}, pairs=[{string.Join("; ", details)}]");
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
        bool important = CardReminderSettings.ImportantRemindersOnly && passiveHint && effectPills.Count == 1
            && hint != null && FindNodeByName(hint, "MissedCardTitle") is Label { Text.Length: > 0 }
            && FindNodeByName(hint, "MissedBenefit") is Label { Text.Length: > 0 };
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
        var binding = GetToggleBinding("important_only");
        CardReminderSettings.SettingsArea? area = null;
        void RecordArea(CardReminderSettings.SettingsArea update) => area = update;
        CardReminderSettings.SettingsAreaChanged += RecordArea;
        try
        {
            binding.Write(false);
            bool off = !CardReminderSettings.ImportantRemindersOnly && area == CardReminderSettings.SettingsArea.Reminder;
            binding.Write(((IDefaultModSettingsValueBinding<bool>)binding).CreateDefaultValue());
            bool restored = CardReminderSettings.ImportantRemindersOnly;
            RecordResult("TC-59", "高收益轻提示与独立设置", important && off && restored,
                $"single={important}, off={off}, restored={restored}, notified={area}");
        }
        finally
        {
            CardReminderSettings.SettingsAreaChanged -= RecordArea;
            binding.Write(true);
        }
    }

    // Derive the expected size from the actual render target, independently of the HUD transform.
    private (float Height, float PixelsPerUnit, string Metrics) HoverTarget(TeammateCardSlot slot, Rect2 viewport)
    {
        // The slot can belong to a downsampled subviewport. Measure the same image saved by
        // CaptureScreenshotAsync, rather than relying on the intermediate texture's dimensions.
        using Image output = GetViewport().GetTexture().GetImage();
        int pixels = output.GetHeight();
        float pixelsPerUnit = pixels / viewport.Size.Y;
        float targetPixels = Math.Min(pixels * 0.50f, Math.Max(pixels * 0.30f, 270f));
        float screenScale = (slot.GetViewport().GetScreenTransform() * slot.GetCanvasTransform()).Y.Length();
        string metrics = $"viewport={Fmt(viewport.Size)}, slotTexture={slot.GetViewport().GetTexture().GetHeight()}, pixels={pixels}, pixelsPerUnit={pixelsPerUnit:F5}, screenScale={screenScale:F5}";
        return (targetPixels / pixelsPerUnit, pixelsPerUnit, metrics);
    }

    private async Task RunTc09HoverDelayCheckAsync()
    {
        TeammateCardSlot? slot = GetTeammateCardTray() is { } tray ? FindNodeOfType<TeammateCardSlot>(tray) : null;
        Control? visual = slot?.GetNodeOrNull<Control>("VisualRoot");
        if (slot == null || visual == null || FindNodeOfType<NCard>(visual) is not { } card)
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
        Rect2 viewport = slot.GetCanvasTransform().AffineInverse() * slot.GetViewportRect();
        float restHeight = NCard.defaultSize.Y * card.Scale.Y * slot.GetGlobalTransform().Scale.Y;
        var (target, pixelsPerUnit, metrics) = HoverTarget(slot, viewport);
        float expectedZoom = Mathf.Clamp(target / restHeight, 1f, 7f / Math.Min(pixelsPerUnit, 1f));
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
            enlarged = expectedZoom > 1f && IsApproxVec(visual.Scale, Vector2.One * expectedZoom, 0.01f);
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
            adjustedDelay = waitedForAdjustedDelay && IsApproxVec(visual.Scale, Vector2.One * expectedZoom, 0.01f);
        }
        finally
        {
            binding.Write(previousDelay);
            File.WriteAllBytes(settingsPath, previousSettingsFile);
            slot.ForceClearHover();
        }
        RecordResult("TC-09", "手牌悬停延迟与取消", stayedSmall && canceled && enlarged && shrunk && targetingCanceled && adjustedDelay && persisted,
            $"stayedSmall={stayedSmall}, canceled={canceled}, {metrics}, expectedZoom={expectedZoom:F3}, enlarged={enlarged}, shrunk={shrunk}, targetingCanceled={targetingCanceled}, adjustedDelay={adjustedDelay}, persisted={persisted}");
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
            bool english = settingsText.Resolve() == "Zoom and combo preview delay"
                && ShowMoreText.Seconds(0.5) == "0.5 s"
                && ShowMoreText.Get("skill_cards") == "Skills only"
                && ShowMoreText.Get("no_reminders") == "Off";
            string englishPower = ShowMoreText.PowerName(ModelDb.Power<WeakPower>().Title, "");
            manager.SetLanguage("zhs");
            bool chinese = settingsText.Resolve() == "放大与配合预览延迟"
                && ShowMoreText.Get("skill_cards") == "仅技能牌提醒"
                && ShowMoreText.Get("no_reminders") == "不提醒";
            manager.SetLanguage("zht");
            bool traditional = settingsText.Resolve() == "放大與配合預覽延遲"
                && ShowMoreText.Get("skill_cards") == "僅技能牌提醒";
            manager.SetLanguage("fra");
            bool fallback = settingsText.Resolve() == "Zoom and combo preview delay" && ShowMoreText.Seconds(0.5) == "0.5 s" && englishPower == "Weak"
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
            && expectedEntries == 12
            && page.Sections.SelectMany(section => section.Entries).Any(e => e.Id == "important_only")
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
        IModSettingsValueBinding<bool> comboPreviewBinding = GetToggleBinding("show_combo_preview");

        string settingsPath = GetGlobalSettingsFilePath();
        byte[] previousSettingsFile = File.ReadAllBytes(settingsPath);
        bool prevGold = goldPotionsBinding.Read();
        bool prevTeammate = teammateCardsBinding.Read();
        bool prevOwn = ownCardsBinding.Read();
        int prevScale = cardScaleBinding.Read();
        bool prevZoom = hoverZoomBinding.Read();
        bool prevComboPreview = comboPreviewBinding.Read();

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
            // Multiple combat notifications must not reset a fade already in progress.
            teammateCardsBinding.Write(false);
            await DelaySeconds(0.10);
            teammateCardsBinding.Write(false);
            await DelaySeconds(0.10);
            teammateCardsBinding.Write(false);
            await DelaySeconds(0.15);
            bool settledOnce = !remoteTray.Visible && remoteTray.ActiveSlots.Count == 0;
            teammateCardsBinding.Write(true);
            await DelaySeconds(0.35);
            bool visibleAgain = remoteTray.Visible && remoteTray.ActiveSlots.Count > 0;
            RecordResult("TC-64", "重复刷新不会重启托盘淡出", settledOnce && visibleAgain,
                $"hiddenAfter350ms={settledOnce}, restored={visibleAgain}");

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

            // 4. HoverZoomEnabled OFF keeps the visual at its resting scale.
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

            // 5. Preview toggles independently of zoom and only notifies hover listeners.
            CardReminderSettings.SettingsArea notified = CardReminderSettings.SettingsArea.None;
            void TrackPreviewArea(CardReminderSettings.SettingsArea area) => notified |= area;
            bool previewDisabled;
            bool previewPersisted;
            CardReminderSettings.SettingsAreaChanged += TrackPreviewArea;
            try
            {
                comboPreviewBinding.Write(false);
                previewDisabled = !CardReminderSettings.ShowComboPreview;
                comboPreviewBinding.Save();
                var savedAfterPreview = JsonSerializer.Deserialize<CardReminderConfig>(
                    File.ReadAllBytes(settingsPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                previewPersisted = savedAfterPreview?.ShowComboPreview == false;
                comboPreviewBinding.Write(((IDefaultModSettingsValueBinding<bool>)comboPreviewBinding).CreateDefaultValue());
            }
            finally
            {
                CardReminderSettings.SettingsAreaChanged -= TrackPreviewArea;
            }
            bool previewRestored = prevComboPreview && CardReminderSettings.ShowComboPreview
                && !CardReminderSettings.HoverZoomEnabled;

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
                && hoverZoomDisabledOk
                && previewDisabled
                && previewPersisted
                && previewRestored
                && notified == CardReminderSettings.SettingsArea.Hover;

            RecordResult(
                "TC-14",
                "局内显示设置实时生效与持久化",
                passed,
                $"defaults={allSupportDefaults}, gold=({goldHidden},{trayShiftedLeft},{goldRestored}), ownAndTeammate=({ownCardsShown},{teammateHiddenWhileOwnVisible},{handsRestored}), scale=({widthAt26:F1}->{widthAt36:F1}, persisted={scalePersisted}, clamp={clampedHigh}/{clampedLow}), hoverZoomOff={hoverZoomDisabledOk}, preview=(off={previewDisabled}, persisted={previewPersisted}, reset={previewRestored}, area={notified})");
        }
        finally
        {
            goldPotionsBinding.Write(prevGold);
            teammateCardsBinding.Write(prevTeammate);
            ownCardsBinding.Write(prevOwn);
            cardScaleBinding.Write(prevScale);
            hoverZoomBinding.Write(prevZoom);
            comboPreviewBinding.Write(prevComboPreview);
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
            var important = GetToggleBinding("important_only");
            important.Write(false);
            important.Save();
            ReminderCoordinator.Instance.ResetTurn();
            CardModel? defend3 = NextCard("DEFEND_IRONCLAD");
            bool defend3Played = defend3?.TryManualPlay(null) == true;
            await DelaySeconds(0.25);
            bool skillTriggeredInAllMode = defend3Played && ReminderCoordinator.Instance.IsShowing;
            var fullToast = FindNodeOfType<PlayCardDebuffReminder>(NGame.Instance!);
            bool full = skillTriggeredInAllMode && fullToast != null
                && FindNodeByName(fullToast, "MissedBenefit") == null
                && FindAllNodesOfType<PanelContainer>(fullToast).Any(p => p.HasMeta("power_id"))
                && fullToast.MouseFilter == Control.MouseFilterEnum.Ignore && !fullToast.IsProcessingInput();
            bool savedMode = JsonSerializer.Deserialize<CardReminderConfig>(File.ReadAllBytes(settingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.ImportantRemindersOnly == false;
            await CaptureScreenshotAsync("81_full_passive.png");
            important.Write(true);
            bool removedOnChange = !ReminderCoordinator.Instance.IsShowing;
            RecordResult("TC-65", "完整图标轻提示可恢复并即时切换", full && savedMode && removedOnChange,
                $"full={full}, persisted={savedMode}, immediateClear={removedOnChange}");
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

            ReminderCoordinator.Instance.DismissActive();
            await RunTc19EnergyPreviewAsync(localPlayer, remotes);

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

    private static bool HasEnergyIcon(string expected)
        => NRun.Instance?.GlobalUi is { } ui && FindNodeOfType<HandComboPreview>(ui) is { } panel
            && FindAllNodesOfType<TextureRect>(panel).Any(icon => icon.Name == "ComboEffectIcon"
                && icon.IsVisibleInTree() && icon.Texture != null && icon.GetChildren().OfType<Label>()
                    .Any(label => label.IsVisibleInTree() && label.Text == expected));

    private async Task RunTc19EnergyPreviewAsync(Player local, Player[] remotes)
    {
        // TC-15 left every teammate with no energy and an otherwise playable Enrapture.
        ExecuteLocalConsole("card BELIEVE_IN_YOU");
        CardModel? Gift() => local.PlayerCombatState?.Hand.Cards.FirstOrDefault(c => c.Id.Entry == "BELIEVE_IN_YOU");
        await WaitUntilAsync(() => Gift() != null, timeoutSec: 2);
        CardModel? gift = Gift();
        var tracker = RunManager.Instance.HoveredModelTracker;
        bool paired = false;
        bool rendered = false;
        bool cleared;
        bool PreviewVisible() => NRun.Instance?.GlobalUi is { } ui
            && FindNodeByName(ui, "CardReminderComboPreview") is Control panel && panel.IsVisibleInTree();
        try
        {
            if (gift != null)
            {
                CardModel? enrapture = remotes.First().PlayerCombatState?.Hand.Cards.FirstOrDefault(c => c.Id.Entry == "ENRAPTURE");
                IReadOnlyList<HandCombo> matches = enrapture == null ? [] : ReminderRuleEngine.Default.CollectHandCombos(enrapture);
                paired = matches.Any(m => m.First == gift && m.Second.Id.Entry == "ENRAPTURE"
                    && m.Reason == "combo_energy" && m.EnergyGift == 2 && m.EnergyGap == 1);
                tracker.OnLocalCardHovered(gift);
                await DelaySeconds(0.8);
                var suggestions = ReminderRuleEngine.Default.CollectHandCombos(gift);
                rendered = PreviewVisible() && suggestions.Count > 0 && HasEnergyIcon("+2")
                    && suggestions.All(m => m.EnergyGap > 0 && m.EnergyGift >= m.EnergyGap)
                    && suggestions.DistinctBy(m => (m.Teammate.NetId, m.EnergyGap)).Count() == suggestions.Count;
                _tc55TeammateSecond = rendered && CheckTc55Icons(suggestions, teammateFirst: false);
                await CaptureScreenshotAsync("14_energy_preview.png");
            }

            await SendClientCommandAsync("CMD:energy 5");
            cleared = await WaitUntilAsync(() => remotes.All(p => p.PlayerCombatState is { Energy: >= 5 })
                && !PreviewVisible() && HighlightsCleared() && gift != null
                && ReminderRuleEngine.Default.CollectHandCombos(gift).Count == 0, timeoutSec: 3);
        }
        finally
        {
            tracker.OnLocalCardUnhovered();
        }
        RecordResult("TC-19", "补能配合与悬停中实时失效", paired && rendered && cleared,
            $"paired={paired}, rendered={rendered}, clearedAfterGain={cleared}");
    }

    private async Task RunTc16SynergyAndTrackingCheckAsync()
    {
        Player? localPlayer = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        Player? teammate = GetTeammatePlayer();
        ICombatState? combat = localPlayer?.Creature?.CombatState;
        if (localPlayer?.PlayerCombatState == null || teammate?.PlayerCombatState == null || combat == null)
        {
            RecordResult("TC-16", "通用协同提醒与跟踪虚弱联动", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-18", "双向悬停配合预览与配合牌识别", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-21", "队友先出牌的双向联动高亮", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-24", "按人数缩放队友手牌", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-28", "关闭放大时的双向预览延迟", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-29", "无配合时关键词提示不让位", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-30", "悬停按视口高度自适应放大", false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-36", PreviewStyleCase, false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-55", CharacterIconCase, false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-38", PingCase, false, "Combat state unavailable in 2nd combat.");
            RecordResult("TC-39", ClientPingCase, false, "Combat state unavailable in 2nd combat.");
            RecordMissingHoverTransitionCases("Combat state unavailable in 2nd combat.");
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
        // A seven-card Silent opener can have only one Defend. Reserve all five
        // test slots even in that case, without changing anyone's deck.
        int LargestRemoteHand() => combat.Players.Where(p => p != localPlayer)
            .Max(p => p.PlayerCombatState?.Hand.Cards.Count ?? 0);
        for (int trim = 0; trim < 2 && LargestRemoteHand() > 5; trim++)
        {
            int before = LargestRemoteHand();
            await SendClientCommandAsync("CMD:remove_card STRIKE_SILENT Hand");
            if (!await WaitUntilAsync(() => LargestRemoteHand() < before && RunManager.Instance?.ActionExecutor.IsRunning == false, 3))
                throw new TimeoutException("Could not reserve all five TC-16 hand slots.");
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
        Texture2D? weakIcon = DebuffVisualCatalog.ResolvePowerIcon(ModelDb.Power<WeakPower>(), null);
        bool WeakBadgeWithFrame(bool visible) => weakIcon != null
            && FindTeammateSlot("NEUTRALIZE") is { } slot && GetSlotBadgeCount("NEUTRALIZE") == 1
            && BadgeTextures(slot).SequenceEqual([weakIcon])
            && slot.GetNodeOrNull<Control>("VisualRoot/DebuffHighlightFrame")?.Visible == visible;
        bool weakInactiveBeforeTracking = WeakBadgeWithFrame(false)
            && CardDebuffInspector.AnalyzeCard(FindTeammateSlot("NEUTRALIZE")?.CardModel).Debuffs.Count == 0;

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

        _currentPhase = "compact_hands";
        await RunTc24CompactHandsAsync();

        // TC-18 needs both real cards in hand before Anger is played and the Tracking effect is applied.
        _currentPhase = "combo_preview";
        await RunTc18ComboPreviewAsync(anger, FindTeammateSlot("ONE_FOR_ALL"));
        _currentPhase = "hover_layout";
        await RunTc29And30HoverLayoutAsync(FindTeammateSlot("DEADLY_POISON"));
        _currentPhase = "synergy_and_tracking";

        // 3. Apply TrackingPower to teammate -> verify NEUTRALIZE dynamically lights up on hand slot AND Weak reminder activates!
        int teammateCreatureIdx = combat.Creatures.ToList().IndexOf(teammate.Creature);
        string trackingEntry = ModelDb.Power<TrackingPower>().Id.Entry;
        ExecuteLocalConsole($"power {trackingEntry} 1 {teammateCreatureIdx}");
        bool trackingApplied = await WaitUntilAsync(
            () => teammate.Creature.Powers.Any(p => p is TrackingPower { Amount: > 0 }),
            timeoutSec: 3.0);
        bool weakBadgeLitAfterTracking = await WaitUntilAsync(() => WeakBadgeWithFrame(true), timeoutSec: 2.0);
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
            && weakInactiveBeforeTracking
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
            $"allNine={allNineResolve}, concoctPoisonIcon={concoctUsesPoisonIcon}, enrapture2={enraptureHasTwoEffects}/{enraptureHasTwoBadgesOnCard}, regularPoisonOff=({regularPoisonHiddenOnCard},{noRegularPoisonReminder}), concoct=({concoctHasBadgeOnCard},{concoctRemindsOnAttack}), oneForAll=({oneForAllHasBadgeOnCard},{oneForAllZeroCostOnly}), enraptureSplit={enraptureSplit}, weakTracking=({weakInactiveBeforeTracking},{weakSuppressedBeforeTracking}->{weakActiveAfterTracking})");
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

    private async Task RunTc24CompactHandsAsync()
    {
        const string caseName = "按人数缩放队友手牌";
        // Allow the last staggered entrance to settle before measuring the unhovered hands.
        await DelaySeconds(0.25);
        if (NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is not { } container)
        {
            RecordResult("TC-24", caseName, false, "Missing multiplayer HUD.");
            return;
        }

        float expectedWidth = _expectedPlayers switch { 2 => 78f, 3 => 66f, 4 => 54f, _ => 0f };
        var states = container.GetChildren().OfType<NMultiplayerPlayerState>()
            .Where(s => !LocalContext.IsMe(s.Player)).ToArray();
        bool passed = GetIntSliderBinding("card_scale").Read() == 26
            && states.Length == _expectedPlayers - 1
            && states.Select(s => s.Player.NetId).Distinct().Count() == states.Length;
        var rows = new List<string>();
        Rect2? bounds = null;
        foreach (var state in states)
        {
            var hand = state.Player.PlayerCombatState?.Hand.Cards;
            var row = state.GetNodeOrNull<HBoxContainer>("CardReminderCardTray/CardRow");
            if (hand == null || hand.Count == 0 || row == null || !row.IsVisibleInTree())
            {
                rows.Add($"{state.Player.NetId}: missing hand or row");
                passed = false;
                continue;
            }

            var slots = row.GetChildren().OfType<TeammateCardSlot>().Where(s => !s.IsExiting).ToArray();
            bool ordered = slots.Length == hand.Count;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                ordered &= i < hand.Count && ReferenceEquals(slot.CardModel, hand[i])
                    && (i == 0 || (slot.Position.X > slots[i - 1].Position.X && Math.Abs(slot.Position.Y - slots[0].Position.Y) < 0.5f));
                passed &= slot.IsVisibleInTree() && Math.Abs(slot.Size.X - expectedWidth) < 0.5f;
                Rect2 rect = slot.GetGlobalRect();
                bounds = bounds?.Merge(rect) ?? rect;
            }
            passed &= ordered;
            rows.Add($"{state.Player.NetId}: slots={slots.Length}/{hand.Count}, width={slots.FirstOrDefault()?.Size.X:F1}, ordered={ordered}");
        }

        Rect2 viewport = container.GetCanvasTransform().AffineInverse() * container.GetViewportRect();
        Vector2 extent = bounds?.Size ?? Vector2.Zero;
        float coverage = 100f * extent.X * extent.Y / (viewport.Size.X * viewport.Size.Y);
        await CaptureScreenshotAsync("18_compact_hands.png");
        RecordResult("TC-24", caseName, passed && bounds.HasValue && HighlightsCleared(),
            $"{_expectedPlayers}P expectedWidth={expectedWidth:F0}, bounds={Fmt(extent)}, viewport={Fmt(viewport.Size)}, coverage={coverage:F2}%, {string.Join("; ", rows)}");
    }

    private static NHandCardHolder? HandHolder(CardModel? model) => model == null ? null
        : NPlayerHand.Instance?.ActiveHolders.FirstOrDefault(h => ReferenceEquals(h.CardModel, model));

    private static bool HighlightsCleared()
        => NPlayerHand.Instance is { } hand && NRun.Instance?.GlobalUi is { } ui
            && !FindAllNodesOfType<ComboCardHighlight>(hand).Any(h => h.IsVisibleInTree())
            && !FindAllNodesOfType<ComboCardHighlight>(ui).Any(h => h.IsVisibleInTree());

    private static bool HasHighlight(Control host, ComboRole expected)
    {
        var highlight = FindNodeOfType<ComboCardHighlight>(host);
        return highlight is { MouseFilter: Control.MouseFilterEnum.Ignore } && highlight.IsVisibleInTree()
            && highlight.Role == expected;
    }

    private static void SetComboHover(NHandCardHolder holder, TeammateCardSlot slot, bool local, bool enter)
    {
        // Native OnFocus emits HolderFocused, which updates both the hover tracker and hand layout.
        if (local)
            holder.Call(enter ? NHandCardHolder.MethodName.OnFocus : NHandCardHolder.MethodName.OnUnfocus);
        else
            slot.EmitSignal(enter ? Control.SignalName.MouseEntered : Control.SignalName.MouseExited);
    }

    private static bool CheckLinkedPair(NHandCardHolder holder, TeammateCardSlot slot, ComboRole localRole)
    {
        static string Describe(Control host)
        {
            var frame = FindNodeOfType<ComboCardHighlight>(host);
            return $"host={host.GetGlobalRect()}, role={frame?.Role}, visible={frame?.IsVisibleInTree()}, frame={frame?.GetGlobalRect()}";
        }

        Entry.Logger.Info($"[TestHarness] {holder.CardModel?.Id.Entry} ({Describe(holder)}) / {slot.CardModel?.Id.Entry} ({Describe(slot)})");
        return HasHighlight(holder, localRole)
            && HasHighlight(slot, localRole == ComboRole.First ? ComboRole.Second : ComboRole.First);
    }

    private const string ContrastCase = "四人局区分普通牌和配合牌并还原亮度";

    private bool CheckTc53Contrast(bool preview)
    {
        // Each peer holds both cards in TC-18. Sample the actual Godot nodes and leave
        // highlight alpha out of the comparison because the game's pulse animates it.
        bool fullParty = _expectedPlayers == 4;
        var ordinary = VisibleRemoteSlots("DEADLY_POISON");
        var linked = VisibleRemoteSlots("ONE_FOR_ALL");
        bool normalOk = ordinary.All(slot =>
        {
            if (FindNodeOfType<NCard>(slot) is not { CardHighlight: { } glow } card) return false;
            float intensity = glow.Modulate.G / NCardHighlight.playableColor.G;
            return (fullParty ? intensity is > 0.15f and < 0.65f : Mathf.IsEqualApprox(intensity, 1f))
                && (fullParty && preview ? card.Modulate.R is > 0.55f and < 0.9f : card.Modulate == Colors.White);
        });
        bool linkedOk = linked.All(slot =>
            FindNodeOfType<NCard>(slot)?.Modulate == Colors.White
            && slot.GetNodeOrNull<Control>("VisualRoot/DebuffBadgeColumn") is { Visible: true } icons
            && icons.Modulate == Colors.White && icons.SelfModulate == Colors.White
            && slot.GetNodeOrNull<Control>("VisualRoot/DebuffHighlightFrame") is { Visible: true } frame
            && (fullParty && preview ? frame.SelfModulate.A is > 0f and < 0.5f : frame.SelfModulate == Colors.White)
            && HasHighlight(slot, ComboRole.First) == preview);
        Entry.Logger.Info($"[TestHarness] TC-53 preview={preview}, ordinary={ordinary.Length}/{normalOk}, linked={linked.Length}/{linkedOk}");
        return ordinary.Length == _expectedPlayers - 1 && linked.Length == _expectedPlayers - 1 && normalOk && linkedOk;
    }

    private async Task RunTc18ComboPreviewAsync(CardModel? anger, TeammateCardSlot? oneForAllSlot)
    {
        const string caseName = "双向悬停配合预览与配合牌识别";
        if (anger == null || oneForAllSlot?.CardModel is not { } oneForAll
            || NRun.Instance?.GlobalUi is not { } ui || RunManager.Instance?.HoveredModelTracker == null
            || HandHolder(anger) is not { } angerHolder)
        {
            const string missing = "Missing ANGER holder, teammate ONE_FOR_ALL slot, GlobalUi or hover tracker.";
            RecordResult("TC-18", caseName, false, missing);
            RecordResult("TC-21", "队友先出牌的双向联动高亮", false, missing);
            RecordResult("TC-28", "关闭放大时的双向预览延迟", false, missing);
            RecordResult("TC-36", PreviewStyleCase, false, missing);
            RecordResult("TC-55", CharacterIconCase, false, missing);
            RecordResult("TC-38", PingCase, false, missing);
            RecordResult("TC-39", ClientPingCase, false, missing);
            RecordResult("TC-53", ContrastCase, false, missing);
            RecordMissingHoverTransitionCases(missing);
            return;
        }

        static CardDebuffAnalysis? Inspect(string entry)
            => ModelDb.AllCards.FirstOrDefault(card => card.Id.Entry == entry) is { } model
                ? CardDebuffInspector.AnalyzeCard(model, new CombatSynergyContext(AnyPlayerHasTracking: false))
                : null;

        static bool HasOfficialIcon(string entry, string effectId, PowerModel iconPower)
        {
            Texture2D? expected = DebuffVisualCatalog.ResolvePowerIcon(iconPower, null);
            return expected != null && !ReferenceEquals(expected, DebuffVisualCatalog.ResolveMissingDebuffIcon())
                && Inspect(entry)?.Debuffs.Any(effect => effect.PowerId == effectId
                    && ReferenceEquals(effect.Icon, expected)) == true;
        }

        bool fade = HasOfficialIcon("FADE", SynergyCatalog.FadePowerId, ModelDb.Power<DexterityPower>());
        bool underworld = HasOfficialIcon("UNDERWORLD", SynergyCatalog.UnderworldPowerId, ModelDb.Power<DoomPower>());
        bool imitation = HasOfficialIcon("IMITATION_LEARNING", SynergyCatalog.ImitationLearningPowerId, ModelDb.Power<ImitationLearningPower>());
        string[] consumers = ["DISMANTLE", "BULLY", "MOLTEN_FIST"];
        string[] invalidConsumers = consumers.Where(entry => Inspect(entry) is not { } analysis
            || analysis.Debuffs.Any(effect => effect.PowerId == SynergyCatalog.VulnerablePowerId)).ToArray();

        Control? VisiblePreview() => FindNodeByName(ui, "CardReminderComboPreview") is Control panel
            && panel.IsVisibleInTree() ? panel : null;

        bool HasExpectedCombo()
        {
            if (VisiblePreview() is not { MouseFilter: Control.MouseFilterEnum.Ignore } panel)
            {
                return false;
            }

            string[] lines = FindAllNodesOfType<Label>(panel)
                .Where(label => label.IsVisibleInTree() && label.Size.X > 0)
                .Select(label => label.Text).ToArray();
            return lines.Any(text => text.Contains(anger.Title, StringComparison.Ordinal))
                && lines.Any(text => text.Contains(oneForAll.Title, StringComparison.Ordinal))
                && lines.Contains(ShowMoreText.Get("combo_zero_cost"));
        }

        var checks = new List<bool>();
        bool activeContrast = false;
        async Task<bool> ProbeHoverAsync(bool local, bool enabled)
        {
            bool correct;
            try
            {
                SetComboHover(angerHolder, oneForAllSlot, local, enter: true);
                await DelaySeconds(0.8);
                correct = enabled ? HasExpectedCombo() : VisiblePreview() == null;
                bool linked = enabled ? CheckLinkedPair(angerHolder, oneForAllSlot, ComboRole.Second) : HighlightsCleared();
                if (enabled && local)
                {
                    activeContrast = CheckTc53Contrast(preview: true);
                    // Even with the text preview capped at three, include every eligible teammate card.
                    var slots = FindAllNodesOfType<TeammateCardSlot>(ui)
                        .Where(s => s.IsVisibleInTree() && !s.IsExiting).ToList();
                    var matches = slots.Where(s => s.CardModel?.Id.Entry is "ONE_FOR_ALL" or "CONCOCT" or "ENRAPTURE").ToList();
                    linked &= matches.Count >= 3 && matches.All(s => HasHighlight(s, ComboRole.First))
                        && slots.Where(s => s.CardModel?.Id.Entry == "DEADLY_POISON")
                            .All(s => FindNodeOfType<ComboCardHighlight>(s)?.IsVisibleInTree() != true);
                }
                checks.Add(linked);
                if (enabled)
                    await CaptureScreenshotAsync(local ? "12_combo_local.png" : "13_combo_teammate.png");
            }
            finally
            {
                SetComboHover(angerHolder, oneForAllSlot, local, enter: false);
            }

            bool cleared = await WaitUntilAsync(() => VisiblePreview() == null, timeoutSec: 1.0);
            checks.Add(await WaitUntilAsync(HighlightsCleared, timeoutSec: 1.0));
            return correct && cleared;
        }

        IModSettingsValueBinding<bool> binding = GetToggleBinding("show_combo_preview");
        var style = GetChoiceBinding("combo_preview_style");
        string originalStyle = style.Read();
        bool original = binding.Read();
        try
        {
            oneForAllSlot.ForceClearHover();
            style.Write("details");
            bool restingContrast = CheckTc53Contrast(preview: false);
            bool local = await ProbeHoverAsync(local: true, enabled: true);
            bool restoredContrast = CheckTc53Contrast(preview: false);
            RecordResult("TC-53", ContrastCase, restingContrast && activeContrast && restoredContrast,
                $"{_expectedPlayers}P idle={restingContrast}, active={activeContrast}, restored={restoredContrast}");
            bool remote = await ProbeHoverAsync(local: false, enabled: true);
            binding.Write(false);
            bool localOff = await ProbeHoverAsync(local: true, enabled: false);
            bool remoteOff = await ProbeHoverAsync(local: false, enabled: false);
            RecordResult("TC-18", caseName, fade && underworld && imitation && invalidConsumers.Length == 0
                && local && remote && localOff && remoteOff,
                $"icons=(fade={fade}, underworld={underworld}, imitation={imitation}), invalidConsumers=[{string.Join(",", invalidConsumers)}], local={local}, remote={remote}, localOff={localOff}, remoteOff={remoteOff}");
            RecordResult("TC-21", "队友先出牌的双向联动高亮", checks.Count == 8 && checks.All(ok => ok),
                $"local, remote, localOff, remoteOff (hover/clear): {string.Join(", ", checks)}");
            binding.Write(original);
            await RunTc28PreviewDelayAsync(angerHolder, oneForAllSlot, HasExpectedCombo);
        }
        finally
        {
            oneForAllSlot.ForceClearHover();
            binding.Write(original);
            style.Write(originalStyle);
        }

        await RunTc61ComboGuideAsync(angerHolder);
        await RunTc36PreviewStyleAsync(angerHolder, oneForAllSlot, HasExpectedCombo);
        await RunTc31To33HoverTransitionsAsync(angerHolder, oneForAllSlot);
        await RunTc38ComboPingAsync(anger, oneForAllSlot);
        await RunTc39ClientPingsAsync(oneForAll);
        await RunTc62ApproachAsync(angerHolder, anger);
        if (ulong.TryParse(CommandLineHelper.GetValue("cardreminder-test-unsupported-peer"), out ulong peer))
        {
            await CheckLocalOnlyPreviewAsync(peer, angerHolder);
        }
    }

    private async Task RunTc61ComboGuideAsync(NHandCardHolder holder)
    {
        const string name = "首次配合讲解颜色且只记一次";
        if (NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<ComboOrderGuide>(ui) is not { } guide)
        {
            RecordResult("TC-61", name, false, "Missing combo guide.");
            return;
        }
        var config = ModDataStore.For(Entry.ModId).Get<CardReminderConfig>("settings");
        bool previous = config.ComboGuideSeen;
        bool manualSeen = config.ManualMarkGuideSeen;
        string path = GetGlobalSettingsFilePath();
        var saved = File.ReadAllBytes(path);
        try
        {
            config.ComboGuideSeen = false;
            GetToggleBinding("show_combo_preview").Save();
            guide.ReloadForTest(false);
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            bool visible = await WaitUntilAsync(guide.IsVisibleInTree, 2);
            await DelaySeconds(0.2);
            var texts = CollectVisibleTexts(guide);
            bool labels = new[] { "combo_guide_first", "combo_guide_second", "combo_guide_both" }
                .All(key => texts.Contains(ShowMoreText.Get(key)));
            bool passive = FindAllNodesOfType<Control>(guide).All(c => c.MouseFilter == Control.MouseFilterEnum.Ignore);
            await CaptureScreenshotAsync("79_combo_guide.png");
            bool seen = await WaitUntilAsync(() => CardReminderSettings.ComboGuideSeen, 2);
            var disk = JsonSerializer.Deserialize<CardReminderConfig>(File.ReadAllBytes(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            bool persisted = disk is { ComboGuideSeen: true } && disk.ManualMarkGuideSeen == manualSeen;
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            bool hidden = await WaitUntilAsync(() => !guide.IsVisibleInTree(), 1.5);
            guide.ReloadForTest(CardReminderSettings.ComboGuideSeen);
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            await DelaySeconds(0.8);
            bool once = !guide.IsVisibleInTree() && HandComboPreview.ActiveRoles != null;
            RecordResult("TC-61", name, visible && labels && passive && seen && persisted && hidden && once,
                $"visible={visible}, labels={labels}, passive={passive}, seen={seen}, saved={persisted}, hidden={hidden}, once={once}");
        }
        finally
        {
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            guide.ReloadForTest(true);
            config.ComboGuideSeen = previous;
            File.WriteAllBytes(path, saved);
            await WaitUntilAsync(HighlightsCleared, 1.5);
        }
    }

    private async Task RunTc62ApproachAsync(NHandCardHolder holder, CardModel anger)
    {
        const string name = "靠近建议时延时收起并单独高亮一对牌";
        if (NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } panel)
        {
            RecordResult("TC-62", name, false, "Missing preview.");
            return;
        }
        var viewport = panel.GetViewport();
        void Move(Vector2 point) => viewport.PushInput(new InputEventMouseMotion { Position = point, GlobalPosition = point }, true);
        Vector2 start = panel.GetGlobalTransformWithCanvas() * (panel.Size * new Vector2(0.23f, 0.5f));
        Move(start);
        holder.Call(NHandCardHolder.MethodName.OnFocus);
        try
        {
            await DelaySeconds(0.8);
            var rows = ReminderRuleEngine.Default.CollectHandCombos(anger);
            int index = rows.ToList().FindIndex(c => c.First.Id.Entry == "ENRAPTURE" && RunEventHub.CanPing(c.Teammate.NetId));
            var button = FindAllNodesOfType<Button>(panel).FirstOrDefault(b => b.Name == "ComboPingButton" && b.IsVisibleInTree()
                && index >= 0 && FindAllNodesOfType<Label>(b.GetParent()).Any(l => l.Text.Contains(rows[index].First.Title)));
            if (index < 0 || button == null)
            {
                RecordResult("TC-62", name, false, "Missing Enrapture row.");
                return;
            }
            var combo = rows[index];
            var point = button.GetGlobalTransformWithCanvas() * (button.Size * 0.5f);
            var before = HandComboPreview.ActiveRoles;
            bool all = before != null && rows.Count == 3 && rows.All(c => before[c.First] == ComboRole.First);
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            for (int step = 1; step <= 5; ++step)
            {
                await DelaySeconds(0.2);
                Move(start.Lerp(point, step / 5f));
            }
            await DelaySeconds(0.15);
            bool reached = panel.IsVisibleInTree() && viewport.GuiGetHoveredControl() == button;
            var active = HandComboPreview.ActiveRoles;
            bool focused = active != null && active[combo.First] == ComboRole.First && active[anger] == ComboRole.Second
                && rows.Where(c => c != combo).All(c => active[c.First] == ComboRole.None);
            await CaptureScreenshotAsync("80_combo_focus.png");
            Move(Vector2.One);
            bool restored = HandComboPreview.ActiveRoles is { } restoredRoles && rows.All(c => restoredRoles[c.First] == ComboRole.First);
            bool closed = await WaitUntilAsync(() => HighlightsCleared() && !panel.IsVisibleInTree(), 1.5);
            RecordResult("TC-62", name, all && reached && focused && restored && closed,
                $"all={all}, reachedAfter1s={reached}, pair={focused}, restored={restored}, closed={closed}");
        }
        finally
        {
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            Move(Vector2.One);
        }
    }

    private async Task CheckLocalOnlyPreviewAsync(ulong peer, NHandCardHolder holder)
    {
        const string caseName = "不兼容队友保留本地预览且不可发送";
        var slot = VisibleRemoteSlots("ONE_FOR_ALL").FirstOrDefault(s => s.CardModel?.Owner.NetId == peer);
        if (slot?.CardModel is not { } card || holder.CardModel is not { } anger
            || NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } preview)
        {
            RecordResult("TC-40", caseName, false, "Missing hand or preview.");
            return;
        }
        try
        {
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.85);
            bool local = preview.IsVisibleInTree() && CheckLinkedPair(holder, slot, ComboRole.Second)
                && FindAllNodesOfType<Label>(preview).Any(l => l.Text.Contains(card.Title, StringComparison.Ordinal));
            bool noButton = !FindAllNodesOfType<Button>(preview).Any(b => b.IsVisibleInTree());
            bool blocked = !RunEventHub.CanPing(peer)
                && ReminderRuleEngine.Default.FindHandCombo(card, anger) is { } pair
                && !new ComboPingService().TrySend(pair);
            await CaptureScreenshotAsync("35_combo_local_only.png");
            var row = FindAllNodesOfType<TextureRect>(preview).FirstOrDefault(i => i.Name == "ComboEffectIcon" && i.IsVisibleInTree())
                ?.GetParent() as HBoxContainer;
            bool hover = false;
            if (row != null && FindNodeOfType<ComboTargetOverlay>(preview) is { } targets)
            {
                slot.EmitSignal(Control.SignalName.MouseExited);
                await DelaySeconds(0.15);
                var point = row.GetGlobalTransformWithCanvas() * (row.Size * 0.5f);
                var viewport = preview.GetViewport();
                viewport.PushInput(new InputEventMouseMotion { Position = point, GlobalPosition = point }, true);
                hover = await WaitUntilAsync(() => targets.DrawnTargets.Count > 0 && preview.IsVisibleInTree(), 1);
                viewport.PushInput(new InputEventMouseMotion { Position = Vector2.One, GlobalPosition = Vector2.One }, true);
                hover &= await WaitUntilAsync(() => HighlightsCleared() && !preview.IsVisibleInTree(), 1);
            }
            RecordResult("TC-40", caseName, local && noButton && blocked && hover,
                $"peer={peer}, local={local}, noButton={noButton}, blocked={blocked}, hover={hover}");
        }
        finally
        {
            slot.ForceClearHover();
        }
    }

    private const string PingCase = "点击建议后仅指定队友收到配合提醒";

    private async Task RunTc38ComboPingAsync(CardModel anger, TeammateCardSlot slot)
    {
        if (slot.CardModel is not { } oneForAll || NRun.Instance?.GlobalUi is not { } ui
            || FindNodeOfType<HandComboPreview>(ui) is not { } preview
            || !await WaitUntilAsync(() => RunEventHub.CanPing(oneForAll.Owner.NetId), timeoutSec: 3))
        {
            RecordResult("TC-38", PingCase, false, "Missing ONE_FOR_ALL, preview or negotiated peer.");
            return;
        }

        ulong target = oneForAll.Owner.NetId;
        ulong host = RunManager.Instance.NetService.NetId;
        var peers = RunManager.Instance.DebugOnlyGetState()!.Players.Select(p => p.NetId).Where(id => id != host).ToArray();
        int round = anger.CombatState!.RoundNumber;

        Task<bool> ClientsMatch(string phase) => CheckPingClientsAsync(peers, $"PING_CHECK:{phase}:{host}:{target}");

        slot.ForceClearHover();
        slot.EmitSignal(Control.SignalName.MouseEntered);
        try
        {
            await DelaySeconds(0.8);
            var button = FindAllNodesOfType<Button>(preview).FirstOrDefault(b =>
                b.Name == "ComboPingButton" && b.IsVisibleInTree() && !b.Disabled);
            if (button == null)
            {
                RecordResult("TC-38", PingCase, false, "Negotiated but missing clickable combo row.");
                return;
            }
            bool quiet = await ClientsMatch("before");
            slot.EmitSignal(Control.SignalName.MouseExited);
            await DelaySeconds(0.15);
            var viewport = preview.GetViewport();
            if (!GodotObject.IsInstanceValid(button) || !button.IsVisibleInTree())
            {
                RecordResult("TC-38", PingCase, false, "Suggestion vanished before reaching the row.");
                return;
            }
            Vector2 point = button.GetGlobalTransformWithCanvas() * (button.Size * 0.5f);
            viewport.NotifyMouseEntered();
            viewport.PushInput(new InputEventMouseMotion { Position = point, GlobalPosition = point }, true);
            await DelaySeconds(0.8);
            bool held = GodotObject.IsInstanceValid(button) && button.IsVisibleInTree()
                && viewport.GuiGetHoveredControl() == button;
            if (!held)
            {
                RecordResult("TC-38", PingCase, false, $"Preview closed or missed at {Fmt(point)}. Hovered={viewport.GuiGetHoveredControl()?.Name}.");
                return;
            }
            // Trigger two clicks in quick succession. The receiver should count exactly one.
            for (int i = 0; i < 2 && viewport.GuiGetHoveredControl() == button; i++)
            {
                foreach (bool pressed in new[] { true, false })
                {
                    viewport.PushInput(new InputEventMouseButton
                    {
                        ButtonIndex = MouseButton.Left, Pressed = pressed, Position = point, GlobalPosition = point
                    }, true);
                }
            }
            await DelaySeconds(0.35);
            await CaptureScreenshotAsync("31_combo_ping_sender.png");
            bool sent = GodotObject.IsInstanceValid(button) && button.Text == ShowMoreText.Get("combo_ping_sent");
            bool received = await ClientsMatch("shown");
            viewport.PushInput(new InputEventMouseMotion { Position = Vector2.One, GlobalPosition = Vector2.One }, true);
            await DelaySeconds(3.6);
            bool cleared = await ClientsMatch("expired");
            bool noPlay = IsPlayPhase() && anger.CombatState?.RoundNumber == round
                && anger.Owner.PlayerCombatState?.Hand.Cards.Contains(anger) == true
                && oneForAll.Owner.PlayerCombatState?.Hand.Cards.Contains(oneForAll) == true;
            RecordResult("TC-38", PingCase, quiet && held && sent && received && cleared && noPlay && _comboPingSenders.Count == 0,
                $"target={target}, peers={peers.Length}, quiet={quiet}, held={held}, sent={sent}, receivedOnce={received}, expired={cleared}, noPlay={noPlay}, loopback={_comboPingSenders.Count}");
        }
        finally
        {
            slot.ForceClearHover();
        }
    }

    // IPC selects the test action and reads observations. Only the mod's actual channel delivers a ping.
    private async Task<bool> CheckPingClientsAsync(ulong[] peers, string instruction)
    {
        await SendClientCommandAsync(instruction);
        var replies = peers.Select(id => File.ReadAllText(ClientAckPath(_clientCmdSeq, id))).ToArray();
        Entry.Logger.Info($"[TestHarness] {instruction}: {string.Join(", ", replies)}");
        return peers.Length == _expectedPlayers - 1 && replies.All(r => r == "OK");
    }

    private const string ClientPingCase = "客户端提醒主机与另一名客户端";

    private async Task RunTc39ClientPingsAsync(CardModel oneForAll)
    {
        ulong host = RunManager.Instance.NetService.NetId;
        ulong sender = oneForAll.Owner.NetId;
        var peers = RunManager.Instance.DebugOnlyGetState()!.Players.Select(p => p.NetId).Where(id => id != host).ToArray();
        int round = oneForAll.CombatState!.RoundNumber;

        async Task<bool> CheckRoute(ulong target, string stage, string attack)
        {
            if (PingHandCard(target, attack) is not { } followUp)
                return false;
            _comboPingSenders.Clear();
            await SendClientCommandAsync("PING_RESET");
            bool sent = await CheckPingClientsAsync(peers, $"PING_SEND:{sender}:{target}:{attack}");
            await DelaySeconds(0.5);
            string check = $"PING_CHECK:{stage}:{sender}:{target}";
            string hostResult = InspectComboPing(check, host);
            bool clientsOk = await CheckPingClientsAsync(peers, check);
            Entry.Logger.Info($"[TestHarness] TC-39 {stage} host={hostResult}");
            // The previous target must be clear before we inspect it as a bystander on the next route.
            if (sent) await DelaySeconds(3.5);
            return sent && hostResult == "OK" && clientsOk && IsPlayPhase()
                && oneForAll.CombatState?.RoundNumber == round
                && oneForAll.Owner.PlayerCombatState?.Hand.Cards.Contains(oneForAll) == true
                && followUp.Owner.PlayerCombatState?.Hand.Cards.Contains(followUp) == true;
        }

        // Every remote hand already has NEUTRALIZE, a zero-cost attack, from TC-16.
        ulong other = peers.FirstOrDefault(id => id != sender && RunEventHub.CanPing(id));
        bool relay = _expectedPlayers == 2 || (other != 0 && await CheckRoute(other, "relay", "NEUTRALIZE"));
        bool direct = await CheckRoute(host, "direct", "ANGER");
        RecordResult("TC-39", ClientPingCase, relay && direct,
            $"sender={sender}, toHost={direct}, relayTarget={other}, relay={(_expectedPlayers == 2 ? "n/a" : relay.ToString())}");
    }

    private static CardModel? PingHandCard(ulong playerId, string entry)
        => RunManager.Instance.DebugOnlyGetState()?.Players.FirstOrDefault(p => p.NetId == playerId)
            ?.PlayerCombatState?.Hand.Cards.FirstOrDefault(c => c.Id.Entry == entry);

    private string SendClientPing(string instruction, ulong localId)
    {
        string[] fields = instruction.Split(':');
        if (localId != ulong.Parse(fields[1])) return "OK";
        ulong target = ulong.Parse(fields[2]);
        if (!RunEventHub.CanPing(target)) return $"No route to {target}";
        if (LocalHandCard("ONE_FOR_ALL") is not { } first || PingHandCard(target, fields[3]) is not { } second
            || ReminderRuleEngine.Default.FindHandCombo(first, second) is not { Reason: "combo_zero_cost" } combo)
            return $"No valid pair with {fields[3]}";
        return _clientPings.TrySend(combo) ? "OK" : $"Send to {target} failed";
    }

    private string InspectComboPing(string instruction, ulong localId)
    {
        string[] fields = instruction.Split(':');
        ulong sender = ulong.Parse(fields[2]);
        bool targeted = localId == ulong.Parse(fields[3]);
        bool follow = fields[1] is "direct" or "relay";
        bool shouldShow = targeted && (follow || fields[1] == "shown");
        bool shouldReceive = targeted && fields[1] != "before";
        bool countOk = shouldReceive ? _comboPingSenders.Count == 1 && _comboPingSenders[0] == sender
            : _comboPingSenders.Count == 0;
        var toast = NRun.Instance?.GlobalUi is { } ui ? FindNodeByName(ui, "CardReminderComboPingToast") as Control : null;
        bool visible = toast?.IsVisibleInTree() == true;
        bool content = !shouldShow;
        if (shouldShow && toast is { MouseFilter: Control.MouseFilterEnum.Ignore } && visible)
        {
            var first = PingHandCard(follow ? sender : localId, "ONE_FOR_ALL");
            var second = PingHandCard(follow ? localId : sender, fields[1] == "relay" ? "NEUTRALIZE" : "ANGER");
            string text = string.Join(" ", FindAllNodesOfType<Label>(toast).Where(l => l.IsVisibleInTree()).Select(l => l.Text));
            content = first != null && second != null
                && text.Contains(ShowMoreText.Get(follow ? "combo_ping_follow" : "combo_ping_lead"), StringComparison.Ordinal)
                && FindAllNodesOfType<Control>(toast).All(c => c.MouseFilter == Control.MouseFilterEnum.Ignore)
                && text.Contains(first.Title, StringComparison.Ordinal)
                && text.IndexOf(first.Title, StringComparison.Ordinal) < text.IndexOf(second.Title, StringComparison.Ordinal);
            TaskHelper.RunSafely(CaptureScreenshotAsync(fields[1] switch
            {
                "relay" => "33_combo_ping_relay.png",
                "direct" => "34_combo_ping_host.png",
                _ => "32_combo_ping_receiver.png"
            }));
        }
        return countOk && visible == shouldShow && content ? "OK"
            : $"client={localId} count={_comboPingSenders.Count} visible={visible} content={content}";
    }

    private const string PreviewStyleCase = "配合预览图标、说明与仅描边";
    private const string CharacterIconCase = "配合建议中队友头像与先后手对应";
    private bool _tc55TeammateSecond;
    private const string BenefitCase = "配合收益值与实际目标伤害增量一致";
    private int _tc56Icons, _tc56Details;

    // Use the two known single-hit fixtures, not the mod's benefit calculator.
    // Account for the selected enemy's powers, damage cap, HP and remaining block.
    private static int CheckTc56Damage(HandCombo? combo, int baseDamage, int addedDamage)
    {
        if (combo is not { Benefit: { Kind: ComboBenefitKind.Damage } benefit }
            || combo.Targets.FirstOrDefault() is not { } target
            || NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } panel)
            return 0;
        var card = combo.Second;
        var vars = card.DynamicVars.Values;
        var props = vars.OfType<DamageVar>().FirstOrDefault()?.Props
            ?? vars.OfType<CalculatedDamageVar>().FirstOrDefault()?.Props;
        if (props is not { } damageProps) return 0;
        int Damage(int raw)
        {
            var owner = card.Owner;
            decimal amount = Hook.ModifyDamage(owner.RunState, card.CombatState, target, owner.Creature, raw,
                damageProps, card, null, ModifyDamageHookType.All, CardPreviewMode.Normal, out _);
            var result = CreatureCmd.GetDamageResultsPreview(owner.RunState, card.CombatState, target, amount,
                damageProps, owner.Creature, card, DamagePreviewTiming.Immediate).FirstOrDefault(r => r.Receiver == target);
            return Math.Min(result?.TotalDamage ?? 0, target.CurrentHp + target.Block);
        }
        int expected = Damage(baseDamage + addedDamage) - Damage(baseDamage);
        string text = string.Format(ShowMoreText.Get("combo_gain_damage"), expected);
        var labels = FindAllNodesOfType<Label>(panel).Where(l => l.Name == "ComboBenefit" && l.IsVisibleInTree()).ToArray();
        Entry.Logger.Info($"[TestHarness] TC-56 {combo.Reason}: target={target.CombatId}, expected={expected}, "
            + $"model={benefit.Amount}, labels=[{string.Join(",", labels.Select(l => l.Text))}]");
        return expected > 0 && benefit.Amount == expected && labels.Any(l => l.Text == text && l.Size.X > 0
            && l.Size.Y > 0 && l.MouseFilter == Control.MouseFilterEnum.Ignore) ? expected : 0;
    }

    private static bool CheckTc55Icons(IReadOnlyList<HandCombo> suggestions, bool teammateFirst)
    {
        if (suggestions.Count == 0 || NRun.Instance?.GlobalUi is not { } ui
            || FindNodeOfType<HandComboPreview>(ui) is not { } panel || !panel.IsVisibleInTree()) return false;

        var textures = FindAllNodesOfType<TextureRect>(panel).Where(t => t.IsVisibleInTree()).ToArray();
        var effects = textures.Where(t => t.Name == "ComboEffectIcon").ToArray();
        if (effects.Length != suggestions.Count
            || textures.Count(t => t.Name == "ComboCharacterIcon") != suggestions.Count) return false;

        for (int i = 0; i < effects.Length; i++)
        {
            var combo = suggestions[i];
            var effect = effects[i];
            if (effect.Texture == null || !ReferenceEquals(effect.Texture, DebuffVisualCatalog.ResolveComboIcon(combo))
                || effect.GetParent() is not HBoxContainer row
                || (combo.First.Owner == combo.Teammate) != teammateFirst) return false;

            var steps = row.GetChildren().OfType<HBoxContainer>().ToArray();
            if (steps.Length != 2 || steps[teammateFirst ? 0 : 1].GetChildren().ToArray() is not [TextureRect icon, Label id]
                || steps[teammateFirst ? 1 : 0].GetChildren().ToArray() is not [Label local]) return false;
            var teammate = combo.Teammate;
            string name = MultiplayerPlayerInfo.GetPlayerDisplayName(teammate);
            string format = ShowMoreText.Get("combo_step");
            float gap = id.GetGlobalRect().Position.X - icon.GetGlobalRect().End.X;
            if (icon.Name != "ComboCharacterIcon" || icon.Texture == null || !icon.IsVisibleInTree()
                || !ReferenceEquals(icon.Texture, teammate.Character.IconTexture)
                || icon.MouseFilter != Control.MouseFilterEnum.Ignore || icon.Size.X <= 0 || icon.Size.Y <= 0
                || gap is < -0.5f or > 10f || !id.IsVisibleInTree() || !local.IsVisibleInTree()
                || id.Text != string.Format(format, name, (teammateFirst ? combo.First : combo.Second).Title)
                || local.Text != string.Format(format, ShowMoreText.Get("combo_you"), (teammateFirst ? combo.Second : combo.First).Title))
                return false;
        }
        return true;
    }

    private async Task RunTc36PreviewStyleAsync(NHandCardHolder holder, TeammateCardSlot slot, Func<bool> hasDetails)
    {
        if (NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } panel
            || holder.CardModel is not { } anger || slot.CardModel is not { } oneForAll)
        {
            RecordResult("TC-36", PreviewStyleCase, false, "Missing combo preview, ANGER or ONE_FOR_ALL.");
            RecordResult("TC-55", CharacterIconCase, false, "Missing combo preview, ANGER or ONE_FOR_ALL.");
            return;
        }

        var style = GetChoiceBinding("combo_preview_style");
        var enabled = GetToggleBinding("show_combo_preview");
        string original = style.Read();
        bool wasEnabled = enabled.Read();
        string path = GetGlobalSettingsFilePath();
        byte[] previousFile = File.ReadAllBytes(path);
        var expected = CardDebuffInspector.AnalyzeCard(oneForAll).Debuffs
            .FirstOrDefault(d => d.PowerId == SynergyCatalog.OneForAllPowerId)?.Icon;
        bool HasIcons(bool local)
        {
            var icons = FindAllNodesOfType<TextureRect>(panel)
                .Where(i => i.Name == "ComboEffectIcon" && i.IsVisibleInTree()).ToList();
            string[] labels = FindAllNodesOfType<Label>(panel).Where(l => l.IsVisibleInTree()).Select(l => l.Text).ToArray();
            return panel.IsVisibleInTree() && expected != null && icons.Any(i => ReferenceEquals(i.Texture, expected))
                && (local ? icons.Count == 3 : icons.Count > 0)
                && icons.All(i => i.Texture != null && !ReferenceEquals(i.Texture, DebuffVisualCatalog.ResolveMissingDebuffIcon())
                    && i.Size.X > 0 && i.Size.Y > 0 && i.MouseFilter == Control.MouseFilterEnum.Ignore)
                && labels.Any(l => l.Contains(anger.Title, StringComparison.Ordinal))
                && labels.Any(l => l.Contains(oneForAll.Title, StringComparison.Ordinal))
                && labels.Contains(ShowMoreText.Get("combo_arrow"))
                && CheckLinkedPair(holder, slot, ComboRole.Second);
        }

        CardReminderSettings.SettingsArea notified = CardReminderSettings.SettingsArea.None;
        void TrackStyle(CardReminderSettings.SettingsArea area) => notified |= area;
        try
        {
            SetComboHover(holder, slot, local: true, enter: true);
            await DelaySeconds(0.8);
            bool localIcons = original == "icons" && HasIcons(local: true) && !hasDetails();
            var ordered = ReminderRuleEngine.Default.CollectHandCombos(anger);
            bool ownHover = localIcons && CheckTc55Icons(ordered, teammateFirst: true);
            bool ranked = ordered.Count == 3 && ordered[0].First.Id.Entry == "ENRAPTURE"
                && ordered[0].Benefit is { Kind: ComboBenefitKind.Damage, Amount: >= 6 }
                && ordered[0].Rank.CompareTo(ordered[1].Rank) >= 0 && ordered[1].Rank.CompareTo(ordered[2].Rank) >= 0;
            int distinctPlayers = ordered.DistinctBy(c => c.Teammate.NetId).Count();
            RecordResult("TC-60", "按战斗收益排序并分散相近的配合", ownHover && ranked
                && (_expectedPlayers == 2 || distinctPlayers >= 2),
                $"ranked={ranked}, peers={distinctPlayers}, rows={string.Join(", ", ordered.Select(c => $"{c.Teammate.NetId}/{c.Reason}/{c.Benefit?.Amount}"))}");
            await CaptureScreenshotAsync("26_combo_icons_local.png");
            SetComboHover(holder, slot, local: true, enter: false);
            await WaitUntilAsync(HighlightsCleared, timeoutSec: 1);

            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.8);
            bool icons = HasIcons(local: false) && !hasDetails();
            var teammateRows = ReminderRuleEngine.Default.CollectHandCombos(oneForAll);
            bool peerHover = icons && CheckTc55Icons(teammateRows, teammateFirst: true);
            var zeroCost = teammateRows.FirstOrDefault(c => c.First == oneForAll && c.Second == anger
                && c.Reason == "combo_zero_cost");
            _tc56Icons = CheckTc56Damage(zeroCost, baseDamage: 6, addedDamage: 3);
            await CaptureScreenshotAsync("27_combo_icons_teammate.png");
            CardReminderSettings.SettingsAreaChanged += TrackStyle;
            style.Write("details");
            await DelaySeconds(0.15);
            bool details = HasIcons(local: false) && hasDetails();
            bool detailed = details && CheckTc55Icons(teammateRows, teammateFirst: true);
            _tc56Details = CheckTc56Damage(zeroCost, baseDamage: 6, addedDamage: 3);
            RecordResult("TC-55", CharacterIconCase, _tc55TeammateSecond && ownHover && peerHover && detailed,
                $"teammateSecond={_tc55TeammateSecond}, ownHover={ownHover}, peerHover={peerHover}, details={detailed}");
            await CaptureScreenshotAsync("28_combo_details.png");
            style.Write("outline");
            style.Save();
            await DelaySeconds(0.15);
            bool persisted = JsonSerializer.Deserialize<CardReminderConfig>(File.ReadAllBytes(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.ComboPreviewStyle == "outline";
            bool outline = !panel.IsVisibleInTree() && slot.HoverTipReserveWidth == 0f
                && CheckLinkedPair(holder, slot, ComboRole.Second) && VisibleHoverTips() != null;
            await CaptureScreenshotAsync("29_combo_outline.png");
            style.Write(((IDefaultModSettingsValueBinding<string>)style).CreateDefaultValue());
            await DelaySeconds(0.15);
            bool restored = CardReminderSettings.ComboPreviewStyle == "icons" && HasIcons(local: false)
                && !hasDetails() && slot.HoverTipReserveWidth == HandComboPreview.ReservedWidth;
            style.Write("outline");
            await DelaySeconds(0.15);
            CardReminderSettings.SettingsAreaChanged -= TrackStyle;
            enabled.Write(false);
            await DelaySeconds(0.15);
            bool off = HighlightsCleared() && !panel.IsVisibleInTree() && slot.HoverTipReserveWidth == 0f;
            RecordResult("TC-36", PreviewStyleCase, localIcons && icons && details && persisted && outline
                && restored && off && notified == CardReminderSettings.SettingsArea.Hover,
                $"local={localIcons}, icons={icons}, details={details}, persisted={persisted}, outline={outline}, reset={restored}, off={off}, area={notified}");
        }
        finally
        {
            CardReminderSettings.SettingsAreaChanged -= TrackStyle;
            slot.ForceClearHover();
            style.Write(original);
            enabled.Write(wasEnabled);
            File.WriteAllBytes(path, previousFile);
        }
    }

    private NHoverTipSet? VisibleHoverTips() => FindAllNodesOfType<NHoverTipSet>(GetTree().Root)
        .FirstOrDefault(tips => tips.IsVisibleInTree() && !tips.IsQueuedForDeletion());

    private static int EffectiveZ(CanvasItem item)
        => item.ZIndex + (item.ZAsRelative && item.GetParent() is CanvasItem parent ? EffectiveZ(parent) : 0);

    private static float? KeywordLeft(NHoverTipSet tips)
        => FindAllNodesOfType<Control>(tips)
            .Where(c => (c is Label or RichTextLabel) && c.IsVisibleInTree() && c.Size.X > 0)
            .Select(c => (float?)c.GetGlobalRect().Position.X).Min();

    private async Task RunTc28PreviewDelayAsync(NHandCardHolder holder, TeammateCardSlot slot, Func<bool> expectedCombo)
    {
        const string caseName = "关闭放大时的双向预览延迟";
        if (slot.GetNodeOrNull<Control>("VisualRoot") is not { } visual
            || NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } preview)
        {
            RecordResult("TC-28", caseName, false, "Missing card visual or preview.");
            return;
        }

        var zoom = GetToggleBinding("hover_zoom");
        var combo = GetToggleBinding("show_combo_preview");
        var delay = GetHoverDelaySlider().Binding;
        bool originalZoom = zoom.Read();
        bool originalCombo = combo.Read();
        double originalDelay = delay.Read();
        bool Clear() => !preview.IsVisibleInTree() && HighlightsCleared() && slot.HoverTipReserveWidth == 0f;
        try
        {
            zoom.Write(false);
            delay.Write(0.8);
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.25);
            bool keywordOnly = VisibleHoverTips() != null && Clear();
            slot.EmitSignal(Control.SignalName.MouseExited);
            await DelaySeconds(0.7);
            bool canceled = Clear();
            bool released = false;

            async Task<bool> ProbeAsync(bool local)
            {
                SetComboHover(holder, slot, local, enter: true);
                try
                {
                    await DelaySeconds(0.5);
                    bool waited = Clear();
                    await DelaySeconds(0.55);
                    bool shown = expectedCombo() && CheckLinkedPair(holder, slot, ComboRole.Second)
                        && IsApproxVec(visual.Scale, Vector2.One, 0.01f)
                        && slot.HoverTipReserveWidth == (local ? 0f : HandComboPreview.ReservedWidth);
                    if (!local)
                    {
                        await CaptureScreenshotAsync("21_delayed_preview_no_zoom.png");
                        combo.Write(false);
                        await DelaySeconds(0.15);
                        released = Clear() && VisibleHoverTips() is { } tips && KeywordLeft(tips) > slot.HoverBounds.End.X;
                    }
                    return waited && shown;
                }
                finally
                {
                    SetComboHover(holder, slot, local, enter: false);
                }
            }

            bool local = await ProbeAsync(local: true);
            bool clearedLocal = await WaitUntilAsync(Clear, timeoutSec: 1);
            bool remote = await ProbeAsync(local: false);
            bool clearedRemote = await WaitUntilAsync(Clear, timeoutSec: 1);
            RecordResult("TC-28", caseName, keywordOnly && canceled && local && remote && released && clearedLocal && clearedRemote,
                $"keywordOnly={keywordOnly}, canceled={canceled}, local={local}, remote={remote}, released={released}, cleared={clearedLocal}/{clearedRemote}");
        }
        finally
        {
            slot.ForceClearHover();
            zoom.Write(originalZoom);
            combo.Write(originalCombo);
            delay.Write(originalDelay);
        }
    }

    private async Task RunTc29And30HoverLayoutAsync(TeammateCardSlot? slot)
    {
        const string tipName = "无配合时关键词提示不让位";
        const string zoomName = "悬停按视口高度自适应放大";
        if (slot?.CardModel is not { } poison || slot.GetNodeOrNull<Control>("VisualRoot") is not { } visual
            || FindNodeOfType<NCard>(visual) is not { } card || NRun.Instance?.GlobalUi is not { } ui
            || FindNodeOfType<HandComboPreview>(ui) is not { } preview)
        {
            RecordResult("TC-29", tipName, false, "Missing DEADLY_POISON slot, card or preview.");
            RecordResult("TC-30", zoomName, false, "Missing DEADLY_POISON slot, card or preview.");
            return;
        }

        var scale = GetIntSliderBinding("card_scale");
        var delay = GetHoverDelaySlider().Binding;
        int originalScale = scale.Read();
        double originalDelay = delay.Read();
        try
        {
            delay.Write(0);
            Rect2 viewport = slot.GetCanvasTransform().AffineInverse() * slot.GetViewportRect();
            var (target, pixelsPerUnit, metrics) = HoverTarget(slot, viewport);
            var samples = new List<string>();
            bool fits = true;
            float smallZoom = 0;
            foreach (int percent in new[] { 18, 42 })
            {
                slot.ForceClearHover();
                scale.Write(percent);
                await DelaySeconds(0.3);
                float rest = NCard.defaultSize.Y * card.GetGlobalTransform().Scale.Y;
                slot.EmitSignal(Control.SignalName.MouseEntered);
                await DelaySeconds(0.3);
                float height = NCard.defaultSize.Y * card.GetGlobalTransform().Scale.Y;
                // CanvasItem.GetScreenTransform omits the embedder's scale in this game.
                float actualPixels = NCard.defaultSize.Y
                    * (card.GetViewport().GetScreenTransform() * card.GetGlobalTransformWithCanvas()).Y.Length();
                Rect2 bounds = slot.HoverBounds;
                bool within = bounds.Position.Y >= viewport.Position.Y + 78f - 0.5f
                    && bounds.End.Y <= viewport.End.Y - 14f + 0.5f
                    && bounds.Position.X >= viewport.Position.X + 14f - 0.5f
                    && bounds.End.X <= viewport.End.X - 14f + 0.5f;
                fits &= rest > 0f && height > rest && Math.Abs(height - target) < 0.5f
                    && Math.Abs(actualPixels - target * pixelsPerUnit) < 0.5f
                    && Math.Abs(bounds.Size.Y - height) < 0.5f && within;
                samples.Add($"{percent}%: rest={rest:F2}, zoom={visual.Scale.Y:F3}, height={height:F2}, actualPixels={actualPixels:F2}, within={within}");
                if (percent == 18)
                {
                    smallZoom = visual.Scale.Y;
                    await CaptureScreenshotAsync("22_zoom_small_tray.png");
                }
            }
            await CaptureScreenshotAsync("23_zoom_large_tray_no_combo.png");
            RecordResult("TC-30", zoomName, fits && smallZoom > visual.Scale.Y,
                $"{metrics}, target={target:F2}, {string.Join("; ", samples)}");

            // Keyword text gives the actual side of the vanilla tooltip, independent of its container's pivot.
            var tips = VisibleHoverTips();
            float? textX = tips == null ? null : KeywordLeft(tips);
            bool aboveHand = tips != null && EffectiveZ(tips) > EffectiveZ(card);
            bool noCombo = CardReminderSettings.ShowComboPreview && !preview.IsVisibleInTree() && HighlightsCleared()
                && ReminderRuleEngine.Default.CollectHandCombos(poison).Count == 0;
            float right = slot.HoverBounds.End.X;
            RecordResult("TC-29", tipName, noCombo && slot.HoverTipReserveWidth == 0f && textX > right && aboveHand,
                $"noCombo={noCombo}, reserve={slot.HoverTipReserveWidth:F1}, cardRight={right:F1}, keywordX={textX:F1}, aboveHand={aboveHand}");
        }
        finally
        {
            slot.ForceClearHover();
            scale.Write(originalScale);
            delay.Write(originalDelay);
        }
    }

    private const string FirstAlignmentCase = "配合牌关键词首帧对齐";
    private const string MovingHoverCase = "悬停跟随手牌位置与缩放";
    private const string ShrinkRimCase = "快速换牌时缩回描边同步";

    private void RecordMissingHoverTransitionCases(string detail)
    {
        RecordResult("TC-31", FirstAlignmentCase, false, detail);
        RecordResult("TC-32", MovingHoverCase, false, detail);
        RecordResult("TC-33", ShrinkRimCase, false, detail);
    }

    private async Task RunTc31To33HoverTransitionsAsync(NHandCardHolder holder, TeammateCardSlot slot)
    {
        if (slot.GetParent() is not HBoxContainer row || slot.GetNodeOrNull<Control>("VisualRoot") is not { } visual
            || FindNodeOfType<NCard>(visual) is not { } card || NRun.Instance?.GlobalUi is not { } ui
            || FindNodeOfType<HandComboPreview>(ui) is not { } preview || FindNodeOfType<PanelContainer>(preview) is not { } panel)
        {
            RecordMissingHoverTransitionCases("Missing card row, card visual or preview panel.");
            return;
        }

        var delay = GetHoverDelaySlider().Binding;
        var scale = GetIntSliderBinding("card_scale");
        double originalDelay = delay.Read();
        int originalScale = scale.Read();
        Vector2 originalPos = row.Position;
        try
        {
            delay.Write(0);
            scale.Write(28);
            await DelaySeconds(0.3);
            slot.ForceClearHover();
            slot.EmitSignal(Control.SignalName.MouseEntered);
            // Inspect the vanilla flow before even the first deferred layout pass. Its labels
            // can have zero size until Godot finishes arranging children.
            float? FlowX() => VisibleHoverTips() is { } set ? FindNodeOfType<VFlowContainer>(set)?.GlobalPosition.X : null;
            float? firstX = FlowX();
            bool reserved = slot.HoverTipReserveWidth == HandComboPreview.ReservedWidth;
            Rect2 viewport = slot.GetCanvasTransform().AffineInverse() * slot.GetViewportRect();
            float rightSpace = viewport.End.X - slot.HoverBounds.End.X - 12f;
            float required = NHoverTipSet.hoverTipWidth + 16f;
            bool contested = rightSpace >= required && rightSpace < required + HandComboPreview.ReservedWidth;
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            float? nextX = FlowX();
            await DelaySeconds(0.25);
            float? finalX = FlowX();
            bool stayedLeft = firstX is { } start && start < slot.HoverBounds.Position.X
                && nextX is { } next && Math.Abs(next - start) < 0.5f
                && finalX is { } end && Math.Abs(end - start) < 0.5f
                && VisibleHoverTips() is { } tips && KeywordLeft(tips) < slot.HoverBounds.Position.X;
            RecordResult("TC-31", FirstAlignmentCase, contested && reserved && stayedLeft && panel.IsVisibleInTree(),
                $"rightSpace={rightSpace:F1}, contested={contested}, reserved={reserved}, flowX={firstX:F1}/{nextX:F1}/{finalX:F1}");

            Rect2 before = slot.HoverBounds;
            float originalTop = panel.GlobalPosition.Y;
            // Move the parent only, as happens when the tray is repositioned independently of the card.
            float shift = viewport.End.X - 160f - before.End.X;
            row.Position = originalPos + Vector2.Right * shift;
            await DelaySeconds(0.25);
            float? movedX = FlowX();
            bool translated = shift > 10f && Math.Abs(slot.HoverBounds.Position.X - before.Position.X - shift) < 0.5f
                && finalX is { } x && movedX is { } moved && Math.Abs(moved - x - shift) < 0.5f;
            bool below = panel.IsVisibleInTree() && panel.GlobalPosition.Y >= slot.HoverBounds.End.Y + 13f
                && panel.GlobalPosition.Y > originalTop;
            await CaptureScreenshotAsync("24_hover_row_shift.png");
            row.Position = originalPos;
            scale.Write(18);
            await DelaySeconds(0.35);
            Rect2 after = slot.HoverBounds;
            float actualHeight = NCard.defaultSize.Y * card.GetGlobalTransform().Scale.Y;
            float expectedCenter = slot.GlobalPosition.X + NCard.defaultSize.X * card.Scale.X * slot.GetGlobalTransform().Scale.X / 2f;
            bool resized = Math.Abs(expectedCenter - before.GetCenter().X) > 10f
                && Math.Abs(after.GetCenter().X - expectedCenter) < 0.5f
                && IsApproxVec(visual.GlobalPosition, after.GetCenter(), 0.5f)
                && Math.Abs(after.Size.Y - actualHeight) < 0.5f && Math.Abs(before.Size.Y - actualHeight) < 0.5f;
            bool roomOnRight = viewport.End.X - after.End.X - 12f >= required + HandComboPreview.ReservedWidth;
            bool restored = panel.IsVisibleInTree() && Math.Abs(panel.GlobalPosition.Y - originalTop) < 0.5f
                && VisibleHoverTips() is { } restoredTips && KeywordLeft(restoredTips) is { } textX
                && (roomOnRight ? textX > after.End.X : textX < after.Position.X);
            RecordResult("TC-32", MovingHoverCase, translated && below && resized && restored,
                $"shift={shift:F1}, movedX={movedX:F1}, translated={translated}, below={below}, resized={resized}, restored={restored}, center={after.GetCenter().X:F1}/{expectedCenter:F1}");

            float full = visual.Scale.X;
            slot.EmitSignal(Control.SignalName.MouseExited);
            bool synced = full > 1f && Math.Abs(slot.HoverZoomFactor - full) < 0.01f;
            int linkedFrames = 0;
            SetComboHover(holder, slot, local: true, enter: true);
            try
            {
                ulong deadline = Time.GetTicksMsec() + 700;
                while (visual.Scale.X > 1.001f && Time.GetTicksMsec() < deadline)
                {
                    await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                    float current = visual.Scale.X;
                    synced &= Math.Abs(slot.HoverZoomFactor - current) < 0.01f;
                    if (current > 1.01f && current < full - 0.01f && HasHighlight(slot, ComboRole.First))
                    {
                        linkedFrames++;
                    }
                }
                bool settled = IsApproxVec(visual.Scale, Vector2.One, 0.01f) && CheckLinkedPair(holder, slot, ComboRole.Second);
                RecordResult("TC-33", ShrinkRimCase, synced && linkedFrames > 0 && settled,
                    $"full={full:F3}, synced={synced}, linkedFrames={linkedFrames}, settled={settled}");
            }
            finally
            {
                SetComboHover(holder, slot, local: true, enter: false);
            }
        }
        finally
        {
            slot.ForceClearHover();
            row.Position = originalPos;
            scale.Write(originalScale);
            delay.Write(originalDelay);
        }
    }

    private async Task RunTc34PotionHoverAsync()
    {
        const string caseName = "药水详情位于放大手牌上方";
        var potions = GetTeammateResourceBar()?.GetNodeOrNull<HBoxContainer>("DedicatedPotionZone/OwnedPotionsRow");
        if (potions == null || potions.GetChildren().OfType<Control>().FirstOrDefault() is not { } potion
            || GetTeammateCardTray() is not { } tray || FindNodeOfType<TeammateCardSlot>(tray) is not { } slot)
        {
            RecordResult("TC-34", caseName, false, "Missing potion or card slot.");
            return;
        }

        var delay = GetHoverDelaySlider().Binding;
        double original = delay.Read();
        try
        {
            delay.Write(0);
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.25);
            int cardZ = EffectiveZ(slot);
            bool enlarged = slot.HoverZoomFactor > 1f;
            slot.EmitSignal(Control.SignalName.MouseExited);
            potion.EmitSignal(Control.SignalName.MouseEntered);
            await CaptureScreenshotAsync("25_potion_over_cards.png");
            var tips = VisibleHoverTips();
            bool above = tips is { ZAsRelative: false, ZIndex: 220 } && EffectiveZ(tips) > cardZ;
            bool right = tips != null && KeywordLeft(tips) > potions.GetGlobalRect().End.X;
            potion.EmitSignal(Control.SignalName.MouseExited);
            bool cleared = await WaitUntilAsync(() => VisibleHoverTips() == null, timeoutSec: 1);
            RecordResult("TC-34", caseName, enlarged && above && right && cleared,
                $"enlarged={enlarged}, cardZ={cardZ}, above={above}, right={right}, cleared={cleared}");
        }
        finally
        {
            potion.EmitSignal(Control.SignalName.MouseExited);
            slot.ForceClearHover();
            delay.Write(original);
        }
    }

    private async Task RunTc35RemoveHoveredCardAsync()
    {
        const string caseName = "悬停卡槽销毁时清空预览";
        var slot = GetTeammateCardTray()?.GetNodeOrNull<HBoxContainer>("CardRow")?.GetChildren()
            .OfType<TeammateCardSlot>().FirstOrDefault(s => !s.IsExiting && s.CardModel?.Id.Entry == "CONCOCT");
        var preview = NRun.Instance?.GlobalUi is { } ui ? FindNodeOfType<HandComboPreview>(ui) : null;
        try
        {
            slot?.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.8);
            bool active = slot != null && preview?.IsVisibleInTree() == true && HasHighlight(slot, ComboRole.First);
            await SendClientCommandAsync("CMD:remove_card CONCOCT");
            bool freed = slot != null && await WaitUntilAsync(() => !GodotObject.IsInstanceValid(slot), timeoutSec: 2);
            bool cleared = preview?.IsVisibleInTree() == false && HighlightsCleared() && VisibleHoverTips() == null;
            RecordResult("TC-35", caseName, active && freed && cleared, $"active={active}, freed={freed}, cleared={cleared}");
        }
        finally
        {
            if (GodotObject.IsInstanceValid(slot))
            {
                slot!.ForceClearHover();
            }
        }
    }

    private async Task RunTc20OrderedPairsAsync()
    {
        Player? local = LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState());
        CardModel? Find(string entry) => local?.PlayerCombatState?.Hand.Cards.FirstOrDefault(c => c.Id.Entry == entry);

        // Free slots using only the cards added in TC-16 and TC-17.
        await RunTc35RemoveHoveredCardAsync();
        await SendClientCommandAsync("CMD:card DISMANTLE");
        ExecuteLocalConsole("remove_card DEATH_MARCH");
        ExecuteLocalConsole("card MIRAGE");
        bool loaded = await WaitUntilAsync(() => Find("MIRAGE") != null
            && GetTeammatePlayer()?.PlayerCombatState?.Hand.Cards.Any(c => c.Id.Entry == "DISMANTLE") == true,
            timeoutSec: 3);

        IReadOnlyList<HandCombo> Preview(string entry) => Find(entry) is { } card
            ? ReminderRuleEngine.Default.CollectHandCombos(card) : [];
        bool vulnerability = Preview("FEAR").Any(pair => pair.First == Find("FEAR")
            && pair.Second.Id.Entry == "DISMANTLE" && pair.Reason == "combo_dismantle");
        bool poison = Preview("MIRAGE").Any(pair => pair.First.Id.Entry == "DEADLY_POISON"
            && pair.Second == Find("MIRAGE") && pair.Reason == "combo_mirage");
        await RunTc22LocalFirstAsync(Find("FEAR"));

        ExecuteLocalConsole("remove_card MIRAGE");
        ExecuteLocalConsole("card GANG_UP");
        await WaitUntilAsync(() => Find("GANG_UP") != null, timeoutSec: 3);
        bool hits = Preview("GANG_UP").Any(pair => pair.First.Type == CardType.Attack
            && pair.Second == Find("GANG_UP") && pair.Reason == "combo_gang_up");
        RecordResult("TC-20", "跨手牌出牌顺序与特殊收益", loaded && vulnerability && poison && hits,
            $"loaded={loaded}, fearBeforeDismantle={vulnerability}, poisonBeforeMirage={poison}, attackBeforeGangUp={hits}");
    }

    private async Task RunTc22LocalFirstAsync(CardModel? fear)
    {
        const string caseName = "自己先出牌的双向联动高亮";
        await DelaySeconds(0.5);
        var dismantle = GetTeammateCardTray()?.GetNodeOrNull<HBoxContainer>("CardRow")?.GetChildren()
            .OfType<TeammateCardSlot>().FirstOrDefault(s => !s.IsExiting && s.CardModel?.Id.Entry == "DISMANTLE");
        if (HandHolder(fear) is not { } holder || dismantle == null)
        {
            RecordResult("TC-22", caseName, false, "Missing FEAR holder or teammate DISMANTLE slot.");
            return;
        }

        async Task<bool> ProbeAsync(bool local)
        {
            bool linked;
            try
            {
                SetComboHover(holder, dismantle, local, enter: true);
                await DelaySeconds(0.8);
                linked = CheckLinkedPair(holder, dismantle, ComboRole.First);
                await CaptureScreenshotAsync(local ? "15_combo_fear_first.png" : "16_combo_dismantle_second.png");
            }
            finally
            {
                SetComboHover(holder, dismantle, local, enter: false);
            }
            bool cleared = await WaitUntilAsync(HighlightsCleared, timeoutSec: 1.0);
            return linked && cleared;
        }

        dismantle.ForceClearHover();
        bool localHover = await ProbeAsync(local: true);
        bool remoteHover = await ProbeAsync(local: false);
        RecordResult("TC-22", caseName, localHover && remoteHover, $"local={localHover}, remote={remoteHover}");
    }

    private async Task RunTc23BothOrdersAsync()
    {
        const string caseName = "同一张牌可先可后与选目标清理";
        ExecuteLocalConsole("remove_card GANG_UP");
        ExecuteLocalConsole("card KNOCKDOWN");
        NHandCardHolder? Knockdown() => NPlayerHand.Instance?.ActiveHolders
            .FirstOrDefault(h => h.CardModel?.Id.Entry == "KNOCKDOWN");
        await WaitUntilAsync(() => Knockdown() != null, timeoutSec: 3);
        if (Knockdown() is not { } holder || NRun.Instance?.GlobalUi is not { } ui)
        {
            RecordResult("TC-23", caseName, false, "Missing KNOCKDOWN holder or GlobalUi.");
            return;
        }

        try
        {
            await DelaySeconds(0.4);
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            await DelaySeconds(0.8);
            var slots = FindAllNodesOfType<TeammateCardSlot>(ui).Where(s => !s.IsExiting && s.IsVisibleInTree()).ToArray();
            bool first = slots.Any(s => s.CardModel?.Id.Entry == "ENRAPTURE" && HasHighlight(s, ComboRole.First));
            bool both = HasHighlight(holder, ComboRole.Both);
            bool second = slots.Any(s => s.CardModel?.Id.Entry == "DISMANTLE" && HasHighlight(s, ComboRole.Second));
            var steps = FindNodeByName(ui, "CardReminderComboPreview") is Control panel
                ? FindAllNodesOfType<Label>(panel).Where(l => l.IsVisibleInTree()
                    && l.Text.Contains(holder.CardModel!.Title, StringComparison.Ordinal)).ToList() : [];
            bool bothListed = steps.Any(l => l.GetThemeColor("font_color") == ComboCardHighlight.FirstColor)
                && steps.Any(l => l.GetThemeColor("font_color") == ComboCardHighlight.SecondColor);
            await CaptureScreenshotAsync("17_combo_both_orders.png");
            ui.TargetManager.EmitSignal(NTargetManager.SignalName.TargetingBegan);
            bool cleared = await WaitUntilAsync(HighlightsCleared, timeoutSec: 1);
            RecordResult("TC-23", caseName, first && both && second && bothListed && cleared,
                $"first={first}, both={both}, second={second}, bothListed={bothListed}, clearedOnTargeting={cleared}");
        }
        finally
        {
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
        }
    }

    private static CardModel? LocalHandCard(string entry)
        => LocalContext.GetMe(RunManager.Instance?.DebugOnlyGetState())?.PlayerCombatState?.Hand.Cards
            .FirstOrDefault(card => card.Id.Entry == entry);

    private static TeammateCardSlot[] VisibleRemoteSlots(string entry)
        => NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer is { } container
            ? container.GetChildren().OfType<NMultiplayerPlayerState>()
                .Where(state => !LocalContext.IsMe(state.Player))
                .Select(state => state.GetNodeOrNull<HBoxContainer>("CardReminderCardTray/CardRow"))
                .OfType<HBoxContainer>()
                .SelectMany(row => row.GetChildren().OfType<TeammateCardSlot>())
                .Where(slot => !slot.IsExiting && slot.IsVisibleInTree() && slot.CardModel?.Id.Entry == entry)
                .ToArray()
            : [];

    private async Task RunTc25AllyBlockAsync()
    {
        const string caseName = "队友格挡供给与全身撞击";
        // Remove only cards added by the preceding tests, so each peer has space even at ten cards.
        ExecuteLocalConsole("remove_card KNOCKDOWN");
        ExecuteLocalConsole("card BODY_SLAM");
        await SendClientCommandAsync("CMD:remove_card ENRAPTURE");
        await SendClientCommandAsync("CMD:remove_card ONE_FOR_ALL");
        await SendClientCommandAsync("CMD:card LIFT");
        await SendClientCommandAsync("CMD:card INTERCEPT");
        int remoteCount = _expectedPlayers - 1;
        if (!await WaitUntilAsync(() => HandHolder(LocalHandCard("BODY_SLAM")) != null
                && VisibleRemoteSlots("LIFT").Length == remoteCount
                && VisibleRemoteSlots("INTERCEPT").Length == remoteCount, timeoutSec: 4)
            || HandHolder(LocalHandCard("BODY_SLAM")) is not { } holder
            || NRun.Instance?.GlobalUi is not { } ui)
        {
            RecordResult("TC-25", caseName, false, "Missing BODY_SLAM holder, LIFT or INTERCEPT on a peer.");
            return;
        }

        var lifts = VisibleRemoteSlots("LIFT");
        var intercepts = VisibleRemoteSlots("INTERCEPT");
        bool inputs = lifts.All(slot => CardDebuffInspector.ReadComboInputs(slot.CardModel!).GrantsAllyBlock)
            && intercepts.All(slot => !CardDebuffInspector.ReadComboInputs(slot.CardModel!).GrantsAllyBlock);
        bool linked;
        bool explained;
        var style = GetChoiceBinding("combo_preview_style");
        string originalStyle = style.Read();
        try
        {
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            await DelaySeconds(0.8);
            linked = HasHighlight(holder, ComboRole.Second)
                && lifts.All(slot => HasHighlight(slot, ComboRole.First))
                && intercepts.All(slot => FindNodeOfType<ComboCardHighlight>(slot)?.IsVisibleInTree() != true);
            await CaptureScreenshotAsync("19_combo_ally_block.png");
            style.Write("details");
            await DelaySeconds(0.15);
            explained = FindNodeByName(ui, "CardReminderComboPreview") is Control preview
                && FindAllNodesOfType<Label>(preview).Any(label => label.IsVisibleInTree()
                    && label.Text == ShowMoreText.Get("combo_block_damage"));
        }
        finally
        {
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            style.Write(originalStyle);
        }
        bool cleared = await WaitUntilAsync(HighlightsCleared, timeoutSec: 1);
        RecordResult("TC-25", caseName, inputs && linked && explained && cleared,
            $"inputs={inputs}, linked={linked}, explained={explained}, cleared={cleared}, peers={lifts.Length}");
    }

    private async Task RunTc52BodySlamDamageAsync()
    {
        const string caseName = "全身撞击按实时格挡筛选易伤";
        // Add a guaranteed Vulnerable source on each peer even if nobody drew Bash.
        // A potion changes actual block without consuming the Energy needed for TC-27.
        await SendClientCommandAsync("CMD:remove_card DISMANTLE");
        await SendClientCommandAsync("CMD:card BASH");
        ExecuteLocalConsole("potion BLOCK_POTION");
        var me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        int peers = _expectedPlayers - 1;
        if (me?.Creature.CombatState is not { } combat || LocalHandCard("BODY_SLAM") is not { } slam
            || HandHolder(slam) is not { } holder || combat.HittableEnemies.FirstOrDefault(enemy =>
                enemy.IsAlive && !enemy.HasPower<ArtifactPower>() && !enemy.HasPower<VulnerablePower>()) is not { } target
            || !await WaitUntilAsync(() => me.Potions.Any(p => p.Id.Entry == "BLOCK_POTION")
                && VisibleRemoteSlots("BASH").Select(s => s.CardModel!.Owner.NetId).Distinct().Count() == peers
                && VisibleRemoteSlots("LIFT").Length == peers && !RunManager.Instance.ActionExecutor.IsRunning, timeoutSec: 4))
        {
            RecordResult("TC-52", caseName, false, "Missing BODY_SLAM, BASH, LIFT, potion or susceptible enemy.");
            RecordResult("TC-56", BenefitCase, false, "Missing the LIFT and BODY_SLAM fixture.");
            return;
        }

        var potion = me.Potions.First(p => p.Id.Entry == "BLOCK_POTION");
        var bashes = VisibleRemoteSlots("BASH");
        var lifts = VisibleRemoteSlots("LIFT");
        var engine = ReminderRuleEngine.Default;
        int VulnerableReminders() => engine.CollectTeammateDebuffs(combat, me, target, onlyPlayable: true, playedCard: slam)
            .Count(row => row.Debuffs.Any(effect => effect.PowerId == SynergyCatalog.VulnerablePowerId));
        try
        {
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            await DelaySeconds(0.8);
            var before = me.Creature.Block;
            bool allyBlock = HasHighlight(holder, ComboRole.Second) && lifts.All(s => HasHighlight(s, ComboRole.First))
                && engine.CollectHandCombos(slam).Any(c => c.First.Id.Entry == "LIFT" && c.Reason == "combo_block_damage");
            var lift = engine.CollectHandCombos(slam).FirstOrDefault(c => c.First.Id.Entry == "LIFT"
                && c.Second == slam && c.Reason == "combo_block_damage");
            int gain = CheckTc56Damage(lift, baseDamage: 0, addedDamage: 11);
            RecordResult("TC-56", BenefitCase, before == 0 && gain > 0 && _tc56Icons > 0 && _tc56Icons == _tc56Details,
                $"oneForAll={_tc56Icons}, details={_tc56Details}, lift={gain}, startingBlock={before}");
            bool excluded = bashes.All(s => FindNodeOfType<ComboCardHighlight>(s)?.IsVisibleInTree() != true
                && engine.FindHandCombo(s.CardModel!, slam) == null);
            int remindersBefore = VulnerableReminders();
            await CaptureScreenshotAsync("72_body_slam_no_block.png");

            if (me.CanUseOrRemovePotions && potion.IsValidTarget(me.Creature))
                potion.EnqueueManualUse(me.Creature);
            bool applied = await WaitUntilAsync(() => !me.Potions.Contains(potion) && me.Creature.Block > before
                && !RunManager.Instance.ActionExecutor.IsRunning, timeoutSec: 4);
            bool refreshed = await WaitUntilAsync(() => HasHighlight(holder, ComboRole.Second)
                && lifts.All(s => HasHighlight(s, ComboRole.First))
                && bashes.All(s => HasHighlight(s, ComboRole.First)), timeoutSec: 2);
            bool matched = bashes.All(s => engine.FindHandCombo(s.CardModel!, slam) is { Reason: "combo_vulnerable" });
            int remindersAfter = VulnerableReminders();
            await CaptureScreenshotAsync("73_body_slam_with_block.png");
            RecordResult("TC-52", caseName, before == 0 && allyBlock && excluded && remindersBefore == 0
                && applied && refreshed && matched && remindersAfter == peers,
                $"block={before}->{me.Creature.Block}, lift={allyBlock}, bashExcluded={excluded}, potion={applied}, "
                + $"refreshed={refreshed}, bashMatched={matched}, reminders={remindersBefore}->{remindersAfter}/{peers}");
        }
        finally
        {
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
        }
    }

    private async Task RunTc26DirectPowerSourcesAsync()
    {
        const string caseName = "直接中毒与灾厄来源识别";
        ExecuteLocalConsole("remove_card BODY_SLAM");
        ExecuteLocalConsole("remove_card FEAR");
        ExecuteLocalConsole("card MIRAGE");
        ExecuteLocalConsole("card TIMES_UP");
        foreach (string oldCard in new[] { "LIFT", "INTERCEPT", "DEADLY_POISON" })
            await SendClientCommandAsync($"CMD:remove_card {oldCard}");
        string[] sources = ["SNAKEBITE", "DEATH", "OBLIVION"];
        foreach (string entry in sources)
            await SendClientCommandAsync($"CMD:card {entry}");

        if (!await WaitUntilAsync(() => LocalHandCard("MIRAGE") != null && LocalHandCard("TIMES_UP") != null
                && sources.All(entry => VisibleRemoteSlots(entry).Length == _expectedPlayers - 1), timeoutSec: 4)
            || LocalHandCard("MIRAGE") is not { } mirage || LocalHandCard("TIMES_UP") is not { } timesUp)
        {
            RecordResult("TC-26", caseName, false, "Missing MIRAGE, TIMES_UP or a remote source card.");
            return;
        }

        // Inspect each source separately so the three-row display limit cannot hide a peer.
        static bool Matches(CardModel source, CardModel payoff, string reason)
            => ReminderRuleEngine.Default.CollectHandCombos(source).Any(pair =>
                ReferenceEquals(pair.First, source) && ReferenceEquals(pair.Second, payoff) && pair.Reason == reason);
        bool poison = VisibleRemoteSlots("SNAKEBITE").All(slot => slot.CardModel is { } card
            && CardDebuffInspector.ReadComboInputs(card).Poison == 7 && Matches(card, mirage, "combo_mirage"));
        bool doom = VisibleRemoteSlots("DEATH").All(slot => slot.CardModel is { } card
            && CardDebuffInspector.ReadComboInputs(card).Doom == 66 && Matches(card, timesUp, "combo_doom"));
        bool indirectExcluded = VisibleRemoteSlots("OBLIVION").All(slot => slot.CardModel is { } card
            && CardDebuffInspector.ReadComboInputs(card).Doom == 0 && !Matches(card, timesUp, "combo_doom"));
        bool noBadges = sources.SelectMany(VisibleRemoteSlots).All(slot =>
            slot.GetNodeOrNull<Control>("VisualRoot/DebuffBadgeColumn") is { Visible: false });
        RecordResult("TC-26", caseName, poison && doom && indirectExcluded && noBadges,
            $"snakebite={poison}, death={doom}, oblivionExcluded={indirectExcluded}, noBadges={noBadges}");
    }

    private async Task RunTc27ExhaustDiscountAsync()
    {
        const string caseName = "队友消耗让午夜可打出";
        // The second combat starts at 3 Energy, TC-16 grants 8, and Anger costs 0.
        ExecuteLocalConsole("remove_card TIMES_UP");
        ExecuteLocalConsole("card MIDNIGHT");
        await SendClientCommandAsync("CMD:remove_card OBLIVION");
        await SendClientCommandAsync("CMD:card SHOCKWAVE");
        if (!await WaitUntilAsync(() => LocalHandCard("MIDNIGHT") != null
                && VisibleRemoteSlots("SHOCKWAVE").Length == _expectedPlayers - 1, timeoutSec: 4)
            || LocalHandCard("MIDNIGHT") is not { } midnight || HandHolder(midnight) is not { } holder)
        {
            RecordResult("TC-27", caseName, false, "Missing MIDNIGHT or SHOCKWAVE.");
            return;
        }
        int price = midnight.EnergyCost.GetAmountToSpend();
        int energy = midnight.Owner.PlayerCombatState!.Energy;
        bool shortOne = !midnight.CanPlay() && price == energy + 1;
        bool matched = ReminderRuleEngine.Default.CollectHandCombos(midnight).Any(pair =>
            pair.First.Id.Entry == "SHOCKWAVE" && pair.Second == midnight && pair.Reason == "combo_exhaust_discount");
        bool linked;
        try
        {
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            await DelaySeconds(0.8);
            linked = HasHighlight(holder, ComboRole.Second) && HasEnergyIcon("-1")
                && VisibleRemoteSlots("SHOCKWAVE").All(slot => HasHighlight(slot, ComboRole.First));
            await CaptureScreenshotAsync("20_combo_exhaust.png");
        }
        finally
        {
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
        }
        await SendClientCommandAsync("PLAY_SELF:SHOCKWAVE");
        bool playable = await WaitUntilAsync(() => midnight.EnergyCost.GetAmountToSpend() < price
            && midnight.CanPlay() && VisibleRemoteSlots("SHOCKWAVE").Length == 0, timeoutSec: 6);
        RecordResult("TC-27", caseName, shortOne && matched && linked && playable,
            $"energy={energy}, price={price}->{midnight.EnergyCost.GetAmountToSpend()}, shortOne={shortOne}, matched={matched}, linked={linked}, playable={playable}");
    }

    // Send input to the same game viewport as real mouse events. Never invoke the overlay's
    // select, submit or advance methods. IPC reads the remote state and drives actual plays.
    private static ManualMarkOverlay? MarkOverlay => NRun.Instance?.GlobalUi is { } ui
        ? FindNodeOfType<ManualMarkOverlay>(ui) : null;

    private static string MarkKey(AbstractModel? item) => item switch
    {
        CardModel card => $"{card.Owner.NetId}/{card.Id.Entry}",
        PotionModel potion => $"{potion.Owner.NetId}/{potion.Id.Entry}",
        _ => "-"
    };

    private static bool MarkMatches(ManualMarkOverlay overlay, ulong sender, string first, string second, int step,
        uint? targetId = null)
    {
        if (!overlay.IsShowing || overlay.IsSelecting || overlay.SenderId != sender || overlay.CompletedSteps != step
            || MarkKey(overlay.First) != first || MarkKey(overlay.Second) != second
            || FindNodeOfType<ManualMarkBanner>(overlay) is not { } banner || !banner.IsVisibleInTree()) return false;
        string[] labels = FindAllNodesOfType<Label>(banner).Where(label => label.IsVisibleInTree()).Select(l => l.Text).ToArray();
        if (overlay.MouseFilter != Control.MouseFilterEnum.Ignore
            || FindAllNodesOfType<Control>(banner).Any(c => c.MouseFilter != Control.MouseFilterEnum.Ignore)
            || labels.Count(l => l == ShowMoreText.Get("mark_done")) != step) return false;
        int art = FindAllNodesOfType<TextureRect>(banner).Count(t => t.IsVisibleInTree() && t.Texture != null);
        if (targetId is { } id)
        {
            // In the fixed two-enemy encounter, derive the expected ordinal from this
            // viewport's hitboxes independently of the banner and the combat ID order.
            if (overlay.Second != null || overlay.Target is not { } enemy || enemy.CombatId != id
                || enemy.CombatState?.HittableEnemies.FirstOrDefault(e => e.Name == enemy.Name
                    && !ReferenceEquals(e, enemy)) is not { } other
                || !VanillaMarkAdapter.TryGetEnemyBounds(enemy, out var targetBox)
                || !VanillaMarkAdapter.TryGetEnemyBounds(other, out var otherBox)) return false;
            int rank = targetBox.GetCenter().X < otherBox.GetCenter().X ? 1 : 2;
            bool area = overlay.First is CardModel { TargetType: TargetType.AllEnemies };
            return art == 1 && labels.Contains(ShowMoreText.Get("combo_arrow"))
                && labels.Contains(ShowMoreText.Get(area ? "mark_enemy_area" : "mark_enemy"))
                && FindNodeByName(banner, "MarkedEnemyName") is Label label && label.IsVisibleInTree()
                && label.Text == string.Format(ShowMoreText.Get("mark_enemy_rank"), enemy.Name, rank);
        }
        int expected = second == "-" ? 1 : 2;
        return overlay.Target == null && art == expected
            && labels.Contains(ShowMoreText.Get("combo_arrow")) == (expected == 2);
    }

    private string? InspectManualMark(string instruction, ulong localId)
    {
        // A bystander can still have their own previous plan on screen. Count only new deliveries.
        string[] fields = instruction.Split(':');
        ulong sender = ulong.Parse(fields[1]);
        bool targeted = fields[2].Split(',').Contains(localId.ToString());
        int step = int.Parse(fields[5]);
        bool expected = targeted && step == 0;
        bool countOk = expected ? _markSenders.Count == 1 && _markSenders[0] == sender : _markSenders.Count == 0;
        int count = _markSenders.Count;
        var overlay = MarkOverlay;
        uint? enemy = fields.Length > 7 ? uint.Parse(fields[7]) : null;
        bool stateOk = !targeted || (overlay != null && (step < 0
            ? !overlay.IsShowing && !overlay.IsSelecting
            : MarkMatches(overlay, sender, fields[3], fields[4], step, enemy)));
        // The file-system probe can arrive before this peer finishes the actual action.
        // Wait for its own view to reach the requested step without repeating any input.
        if (!stateOk && Time.GetTicksMsec() < _markReadDeadline) return null;
        // TC-44/51: only the host owns step two. Remember even a short cue between IPC checks.
        if (targeted && fields[4] != "-")
        {
            if (step == 0)
            {
                _handoffWatch = overlay;
                _unexpectedHandoff = false;
            }
            else if (step == 1)
            {
                _handoffWatch = null;
                if (_unexpectedHandoff || overlay?.HandoffActive == true)
                    return $"Unexpected handoff on first player {localId}.";
            }
        }
        _markSenders.Clear();
        if (targeted && enemy.HasValue && fields.Length > 8 && fields[8] == "wrong")
        {
            if (step == 0)
            {
                _wrongEnemyCompleted = false;
                _wrongEnemyWatch = overlay;
            }
            else
            {
                stateOk &= !_wrongEnemyCompleted && _wrongEnemyWatch != null;
                _wrongEnemyWatch = null;
            }
        }
        if (targeted && localId.ToString() == fields[2].Split(',')[0] && int.TryParse(fields[6], out int shot) && shot > 0)
        {
            TaskHelper.RunSafely(CaptureScreenshotAsync($"{shot}_manual_receiver.png"));
        }
        return countOk && stateOk ? "OK"
            : $"peer={localId}, count={count}, targeted={targeted}, visible={overlay?.IsShowing}, step={overlay?.CompletedSteps}, items={MarkKey(overlay?.First)}->{MarkKey(overlay?.Second)}, target={overlay?.Target?.CombatId}";
    }

    private static string UseMarkedItem(string instruction, ulong localId)
    {
        string[] fields = instruction.Split(':');
        if (localId != ulong.Parse(fields[1])) return "OK";
        var run = RunManager.Instance.DebugOnlyGetState();
        var me = LocalContext.GetMe(run);
        if (fields[3] == "FIRE_POTION")
        {
            if (me is not { CanUseOrRemovePotions: true } || !IsPlayPhase()
                || me.Potions.FirstOrDefault(p => p.Id.Entry == fields[3]) is not { } fire
                || me.Creature.CombatState?.HittableEnemies.FirstOrDefault(c => c.CombatId == uint.Parse(fields[2])) is not { } enemy
                || !fire.IsValidTarget(enemy)) return "No usable fire potion or enemy";
            fire.EnqueueManualUse(enemy);
            return "OK";
        }
        if (fields[3] == "BASH")
        {
            var enemy = me?.Creature.CombatState?.GetCreature(uint.Parse(fields[2]));
            return enemy is { IsEnemy: true } && LocalHandCard("BASH") is { } bash
                && bash.CanPlayTargeting(enemy) && bash.TryManualPlay(enemy) ? "OK" : "Cannot play Bash";
        }
        var recipient = run?.Players.FirstOrDefault(p => p.NetId == ulong.Parse(fields[2]));
        if (me == null || recipient == null || !IsPlayPhase()) return "Not in play phase";
        if (fields[3] == "BLOCK_POTION" && me.Potions.FirstOrDefault(p => p.Id.Entry == fields[3]) is { } potion
            && me.CanUseOrRemovePotions && potion.IsValidTarget(recipient.Creature))
        {
            potion.EnqueueManualUse(recipient.Creature);
            return "OK";
        }
        if (fields[3] == "LIFT")
            return LocalHandCard("LIFT") is { } lift && lift.CanPlayTargeting(recipient.Creature)
                && lift.TryManualPlay(recipient.Creature) ? "OK" : "Cannot play Lift";
        return fields[3] == "DEFLECT" && LocalHandCard("DEFLECT") is { } card && card.CanPlay()
            && card.TryManualPlay(null) ? "OK" : $"Cannot play {fields[3]}";
    }

    private sealed class MarkInput(ManualMarkOverlay overlay)
    {
        private readonly Viewport _viewport = overlay.GetViewport();
        public void KeyEvent(Key key, bool down) => _viewport.PushInput(new InputEventKey
        {
            Keycode = key, PhysicalKeycode = key, Pressed = down, AltPressed = key != Key.Alt || down
        }, true);

        public void Move(Vector2 point, bool alt) => _viewport.PushInput(new InputEventMouseMotion
        {
            Position = point, GlobalPosition = point, AltPressed = alt
        }, true);

        public bool Click(AbstractModel? item, bool alt = true)
        {
            if (item == null)
                return ClickAt(_viewport.GetVisibleRect().Size * new Vector2(0.05f, 0.63f), alt);
            if (ManualMarkOverlay.TryGetBounds(item, out var bounds)) return ClickBounds(bounds, alt);
            Entry.Logger.Warn($"[TestHarness] Missing bounds for {MarkKey(item)}");
            return false;
        }

        public bool ClickEnemy(Creature enemy)
            => VanillaMarkAdapter.TryGetEnemyBounds(enemy, out var bounds) && ClickBounds(bounds, true);

        public bool Hover(AbstractModel item)
        {
            if (!ManualMarkOverlay.TryGetBounds(item, out var bounds)) return false;
            var rect = (overlay.GetCanvasTransform() * bounds).Intersection(_viewport.GetVisibleRect());
            if (!rect.HasArea()) return false;
            Move(rect.GetCenter(), false);
            return true;
        }

        private bool ClickBounds(Rect2 bounds, bool alt)
        {
            var rect = (overlay.GetCanvasTransform() * bounds).Intersection(_viewport.GetVisibleRect());
            return rect.HasArea() && ClickAt(rect.GetCenter(), alt);
        }

        private bool ClickAt(Vector2 point, bool alt)
        {
            Move(point, alt);
            foreach (bool down in new[] { true, false })
            {
                _viewport.PushInput(new InputEventMouseButton
                {
                    ButtonIndex = MouseButton.Right, Pressed = down, AltPressed = alt,
                    Position = point, GlobalPosition = point
                }, true);
            }
            return true;
        }
    }

    private const string GuideCase = "首次标记按键引导与持久化";
    private const string HandoffCase = "第一步完成后仅本机接力动效";

    private async Task RunTc49GuideAsync(ManualMarkOverlay overlay, MarkInput input, AbstractModel item)
    {
        var config = ModDataStore.For(Entry.ModId).Get<CardReminderConfig>("settings");
        bool previous = config.ManualMarkGuideSeen;
        string path = GetGlobalSettingsFilePath();
        byte[] originalFile = File.ReadAllBytes(path);
        bool? SavedFlag() => JsonSerializer.Deserialize<CardReminderConfig>(File.ReadAllBytes(path),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.ManualMarkGuideSeen;
        bool Showing(string key) => overlay.GuideVisible && FindNodeByName(overlay, "GuideAction") is Label label
            && label.IsVisibleInTree() && label.Text == ShowMoreText.Get(key);
        try
        {
            // Start with an unseen guide even on a previously used account. Save the entire shared
            // settings object through RitsuLib so an old true value cannot satisfy the persistence check.
            config.ManualMarkGuideSeen = false;
            GetToggleBinding("hover_zoom").Save();
            overlay.ReloadGuideStateForTest();
            bool fresh = SavedFlag() == false && !CardReminderSettings.ManualMarkGuideSeen;
            bool entered = input.Hover(item);
            await DelaySeconds(0.12);
            input.Move(Vector2.One, false);
            await DelaySeconds(0.65);
            bool cancelled = !overlay.GuideVisible && !CardReminderSettings.ManualMarkGuideSeen;
            bool hold = input.Hover(item) && await WaitUntilAsync(() => Showing("mark_guide_hold"), 1.8);
            bool passive = ManualMarkOverlay.BannerActive && !overlay.IsSelecting && !overlay.IsShowing
                && FindNodeOfType<ManualMarkGuide>(overlay) is { } guide
                && FindAllNodesOfType<Control>(guide).All(n => n.MouseFilter == Control.MouseFilterEnum.Ignore);
            await DelaySeconds(0.28);
            await CaptureScreenshotAsync("65_mark_guide_hold.png");
            bool click = await WaitUntilAsync(() => Showing("mark_guide_click"), 1.6);
            await DelaySeconds(0.49);
            await CaptureScreenshotAsync("66_mark_guide_click.png");
            bool release = await WaitUntilAsync(() => Showing("mark_guide_release"), 1.6);
            await DelaySeconds(0.74);
            await CaptureScreenshotAsync("67_mark_guide_release.png");
            bool closed = await WaitUntilAsync(() => !overlay.GuideVisible && !ManualMarkOverlay.BannerActive, 1.8);
            bool saved = CardReminderSettings.ManualMarkGuideSeen && SavedFlag() == true;
            input.Move(Vector2.One, false);
            overlay.ReloadGuideStateForTest();
            bool again = input.Hover(item);
            await DelaySeconds(0.85);
            bool once = again && !overlay.GuideVisible && !overlay.IsSelecting && !overlay.IsShowing;
            RecordResult("TC-49", GuideCase, fresh && entered && cancelled && hold && click && release
                && passive && closed && saved && once,
                $"fresh={fresh}, entered={entered}, cancelled={cancelled}, hold={hold}, click={click}, release={release}, passive={passive}, closed={closed}, saved={saved}, once={once}");
        }
        finally
        {
            input.Move(Vector2.One, false);
            overlay.ReloadGuideStateForTest(seen: true);
            config.ManualMarkGuideSeen = previous;
            File.WriteAllBytes(path, originalFile);
        }
    }

    private async Task RunManualMarksAsync()
    {
        string[] names = ["手动标记取消与普通右键", "单卡与单药水标记", "双卡与双药水连线", "用药与出牌推进配合进度"];
        var run = RunManager.Instance.DebugOnlyGetState();
        var me = LocalContext.GetMe(run);
        var teammate = run?.Players.FirstOrDefault(p => p != me && RunEventHub.CanPing(p.NetId));
        var overlay = MarkOverlay;
        if (me == null || teammate == null || overlay == null || !IsPlayPhase())
        {
            Missing("Missing mark overlay, compatible teammate or combat.");
            return;
        }
        void Missing(string reason)
        {
            for (int i = 0; i < names.Length; i++) RecordResult($"TC-{41 + i}", names[i], false, reason);
            RecordResult("TC-49", GuideCase, false, reason);
            RecordResult("TC-51", HandoffCase, false, reason);
            RecordResult("TC-63", AudienceCase, false, reason);
        }

        // TC-27 has already resolved. Reuse its vacated client slot and the potion from TC-02.
        ExecuteLocalConsole("remove_card MIDNIGHT");
        ExecuteLocalConsole("card ENTRENCH");
        ExecuteLocalConsole("potion BLOCK_POTION");
        await SendClientCommandAsync("CMD:card DEFLECT");
        await DelaySeconds(1.3);
        if (LocalHandCard("ENTRENCH") is not { } mine || PingHandCard(teammate.NetId, "DEFLECT") is not { } theirs
            || me.Potions.FirstOrDefault(p => p.Id.Entry == "BLOCK_POTION") is not { } myPotion
            || teammate.Potions.FirstOrDefault(p => p.Id.Entry == "BLOCK_POTION") is not { } theirPotion)
        {
            Missing("Missing ENTRENCH, DEFLECT or BLOCK_POTION.");
            return;
        }

        ulong host = me.NetId;
        ulong other = teammate.NetId;
        ulong[] peers = run!.Players.Select(p => p.NetId).Where(id => id != host).ToArray();
        string compatible = string.Join(",", peers.Where(RunEventHub.CanPing));
        var input = new MarkInput(overlay);
        async Task<bool> Check(AbstractModel? first, AbstractModel? second, int step, int shot = 0)
        {
            string audience = (first == myPotion && second == null) ? compatible : other.ToString();
            bool local = step < 0 ? !overlay.IsShowing && !overlay.IsSelecting
                : MarkMatches(overlay, host, MarkKey(first), MarkKey(second), step)
                  && ReferenceEquals(overlay.First, first) && ReferenceEquals(overlay.Second, second);
            bool remote = await CheckPingClientsAsync(peers,
                $"MARK_CHECK:{host}:{audience}:{MarkKey(first)}:{MarkKey(second)}:{step}:{shot}");
            return local && remote && _markSenders.Count == 0;
        }

        ulong nextSend = 0;
        async Task<bool> Send(AbstractModel first, AbstractModel? second, int shot, int receiverShot = 0)
        {
            ulong now = Time.GetTicksMsec();
            if (now < nextSend) await DelaySeconds((nextSend - now) / 1000.0);
            input.KeyEvent(Key.Alt, true);
            bool picked = input.Click(first) && overlay.IsSelecting && ReferenceEquals(overlay.First, first);
            if (second != null)
            {
                if (first == theirPotion && second == mine)
                {
                    input.Move(overlay.GetViewport().GetVisibleRect().Size * new Vector2(0.53f, 0.53f), true);
                    await CaptureScreenshotAsync("40_manual_pointer.png");
                }
                picked &= input.Click(second) && ReferenceEquals(overlay.Second, second);
            }
            await CaptureScreenshotAsync($"{shot}_manual_selection.png");
            input.KeyEvent(Key.Alt, false);
            nextSend = Time.GetTicksMsec() + 1700;
            input.Move(Vector2.One, false);
            await DelaySeconds(0.35);
            bool received = await Check(first, second, 0, receiverShot);
            Entry.Logger.Info($"[TestHarness] Mark {MarkKey(first)}->{MarkKey(second)} picked={picked}, received={received}, local={MarkKey(overlay.First)}->{MarkKey(overlay.Second)}");
            return picked && received;
        }

        try
        {
            await RunTc49GuideAsync(overlay, input, theirPotion);
            await RunTc63AudienceAsync(overlay, input, mine, theirs, other, peers);
            bool ordinary = input.Click(theirs, false) && !overlay.IsShowing && !overlay.IsSelecting;
            input.KeyEvent(Key.Alt, true);
            bool escape = input.Click(theirs) && overlay.IsSelecting && ReferenceEquals(overlay.First, theirs);
            input.KeyEvent(Key.Escape, true);
            input.KeyEvent(Key.Escape, false);
            input.KeyEvent(Key.Alt, false);
            escape &= !overlay.IsSelecting && !overlay.IsShowing && !MultiplayerHudGuard.IsScreenObscuringHud();
            input.KeyEvent(Key.Alt, true);
            bool blank = input.Click(myPotion) && overlay.IsSelecting && ReferenceEquals(overlay.First, myPotion);
            input.Click(null);
            input.KeyEvent(Key.Alt, false);
            await DelaySeconds(0.25);
            bool quiet = await Check(null, null, -1);
            RecordResult("TC-41", names[0], ordinary && escape && blank && quiet,
                $"ordinary={ordinary}, escape={escape}, blank={blank}, noSend={quiet}");

            bool singleCard = await Send(theirs, null, 36, 37);
            bool singlePotion = await Send(myPotion, null, 38, 39);
            RecordResult("TC-42", names[1], singleCard && singlePotion,
                $"card={singleCard}, potion={singlePotion}, compatible={compatible}");

            bool cards = await Send(theirs, mine, 46);
            bool potions = await Send(theirPotion, myPotion, 47);
            bool unchanged = me.Potions.Contains(myPotion) && teammate.Potions.Contains(theirPotion)
                && me.PlayerCombatState!.Hand.Cards.Contains(mine) && teammate.PlayerCombatState!.Hand.Cards.Contains(theirs);
            RecordResult("TC-43", names[2], cards && potions && unchanged,
                $"cards={cards}, potions={potions}, noPlay={unchanged}");

            bool handoffCard = false, handoffPotion = false;
            async Task<bool> Progress(AbstractModel first, AbstractModel second, int selection, int receiver)
            {
                bool accepted = await Send(first, second, selection, receiver);
                bool waiting = !overlay.HandoffActive && overlay.CompletedSteps == 0;
                var blockBefore = me.Creature.Block;
                bool used = await CheckPingClientsAsync(peers, $"MARK_USE:{other}:{host}:{first.Id.Entry}");
                // Observe the pulse before waiting for all clients and the action queue to settle.
                bool pulse = await WaitUntilAsync(() => overlay.HandoffActive, timeoutSec: 3)
                    && overlay.CompletedSteps == 1 && ReferenceEquals(overlay.Second, second)
                    && ManualMarkOverlay.TryGetBounds(second, out _)
                    && CollectVisibleTexts(overlay).Contains(ShowMoreText.Get("mark_your_turn"));
                await DelaySeconds(0.09);
                await CaptureScreenshotAsync(second == mine ? "70_mark_handoff_card.png" : "71_mark_handoff_potion.png");
                bool advanced = await WaitUntilAsync(() => overlay.CompletedSteps == 1
                    && !RunManager.Instance.ActionExecutor.IsRunning, timeoutSec: 4);
                bool confirmed = await Check(first, second, 1, receiver + 2);
                await CaptureScreenshotAsync($"{receiver + 1}_manual_progress.png");
                bool firstApplied = first == theirPotion
                    ? !teammate.Potions.Contains(theirPotion) && me.Creature.Block > blockBefore
                    : !teammate.PlayerCombatState!.Hand.Cards.Contains(theirs);
                bool settled = await WaitUntilAsync(() => !overlay.HandoffActive, timeoutSec: 1.5)
                    && overlay.IsShowing && overlay.CompletedSteps == 1;
                bool handoff = waiting && pulse && settled && firstApplied && confirmed;
                if (second == mine) handoffCard = handoff;
                else handoffPotion = handoff;
                Entry.Logger.Info($"[TestHarness] TC-51 {second.Id.Entry}: waiting={waiting}, pulse={pulse}, settled={settled}, firstApplied={firstApplied}, remote={confirmed}");
                var blockAfterFirst = me.Creature.Block;
                bool played = false;
                if (second == mine && mine.CanPlay()) played = mine.TryManualPlay(null);
                else if (second == myPotion && me.Potions.Contains(myPotion) && myPotion.IsValidTarget(me.Creature))
                {
                    myPotion.EnqueueManualUse(me.Creature);
                    played = true;
                }
                bool completed = await WaitUntilAsync(() => overlay.CompletedSteps == 2, timeoutSec: 4);
                var screenshot = CaptureScreenshotAsync($"{receiver + 3}_manual_complete.png");
                bool bothDone = await Check(first, second, 2);
                await screenshot;
                bool closed = await WaitUntilAsync(() => !overlay.IsShowing, timeoutSec: 2);
                await DelaySeconds(0.25);
                bool cleared = await Check(null, null, -1);
                bool secondApplied = me.Creature.Block > blockAfterFirst
                    && (second == mine ? !me.PlayerCombatState!.Hand.Cards.Contains(mine) : !me.Potions.Contains(myPotion));
                Entry.Logger.Info($"[TestHarness] TC-44 {first.Id.Entry}: accepted={accepted}, used={used}, advanced={advanced}, remote={confirmed}, first={firstApplied}, played={played}, completed={completed}, bothDone={bothDone}, closed={closed}, cleared={cleared}, second={secondApplied}");
                return accepted && used && advanced && confirmed && firstApplied && played
                    && completed && bothDone && closed && cleared && secondApplied;
            }
            bool potionFirst = await Progress(theirPotion, mine, 41, 42);
            bool cardFirst = await Progress(theirs, myPotion, 48, 49);
            RecordResult("TC-44", names[3], potionFirst && cardFirst && IsPlayPhase(),
                $"potionFirst={potionFirst}, cardFirst={cardFirst}");
            RecordResult("TC-51", HandoffCase, handoffCard && handoffPotion,
                $"toCard={handoffCard}, toPotion={handoffPotion}");
        }
        finally
        {
            input.KeyEvent(Key.Alt, false);
            input.Move(Vector2.One, false);
        }
    }

    private const string AudienceCase = "松开 Alt 前预告实际收件人";

    private async Task RunTc63AudienceAsync(ManualMarkOverlay overlay, MarkInput input, CardModel mine, CardModel theirs,
        ulong teammate, ulong[] peers)
    {
        bool Audience(params ulong[] expected) =>
            overlay.DraftPeers.Where(p => p.CanReceive).Select(p => p.Player.NetId).ToHashSet().SetEquals(expected);
        void Cancel()
        {
            input.KeyEvent(Key.Escape, true);
            input.KeyEvent(Key.Escape, false);
            input.KeyEvent(Key.Alt, false);
            input.Move(Vector2.One, false);
        }
        bool incompatible = true;
        try
        {
            var compatible = peers.Where(RunEventHub.CanPing).ToArray();
            input.KeyEvent(Key.Alt, true);
            await DelaySeconds(0.18);
            bool initial = overlay.IsSelecting && overlay.DraftPeers.Count == peers.Length && Audience(compatible)
                && FindNodeByName(overlay, "MarkAudience") is Control { MouseFilter: Control.MouseFilterEnum.Ignore }
                && CollectVisibleTexts(overlay).Contains(ShowMoreText.Get("mark_can_send"));
            await CaptureScreenshotAsync("82_mark_connections.png");
            bool broadcast = input.Click(mine) && Audience(compatible);
            bool directed = input.Click(theirs) && Audience(teammate)
                && CollectVisibleTexts(overlay).Contains(ShowMoreText.Get("mark_will_send"));
            await CaptureScreenshotAsync("83_mark_directed.png");
            Cancel();
            if (ulong.TryParse(CommandLineHelper.GetValue("cardreminder-test-unsupported-peer"), out ulong unready))
            {
                input.KeyEvent(Key.Alt, true);
                incompatible = PingHandCard(unready, "DEFLECT") is { } rejected && input.Click(rejected)
                    && Audience() && overlay.DraftPeers.Any(p => p.Player.NetId == unready && p.Intended
                        && p.Connection == MarkConnection.Mismatch)
                    && CollectVisibleTexts(overlay).Contains(ShowMoreText.Get("mark_draft_local"));
                await CaptureScreenshotAsync("84_mark_local_only.png");
                Cancel();
            }
            bool cleared = !overlay.IsSelecting && !overlay.IsShowing && overlay.DraftPeers.Count == 0;
            RecordResult("TC-63", AudienceCase, initial && broadcast && directed && incompatible && cleared,
                $"initial={initial}, ready={compatible.Length}/{peers.Length}, broadcast={broadcast}, directed={directed}, mismatch={incompatible}, cleared={cleared}");
        }
        finally
        {
            if (overlay.IsSelecting) Cancel();
        }
    }

    private async Task RunEnemyMarksAsync()
    {
        const string cardCase = "手牌指向指定敌人";
        const string potionCase = "队友火焰药水指向指定敌人";
        const string wrongCase = "命中另一只同名敌人不算完成";
        const string areaCase = "群攻标记重点目标仍命中全体";
        const string lockCase = "敌人改选重新锁定与发送流光";
        void Missing(string why)
        {
            RecordResult("TC-45", cardCase, false, why);
            RecordResult("TC-46", potionCase, false, why);
            RecordResult("TC-47", wrongCase, false, why);
            RecordResult("TC-48", areaCase, false, why);
            RecordResult("TC-50", lockCase, false, why);
        }

        // Use the game's networked fight command to guarantee two enemies with the same name.
        ExecuteLocalConsole("win");
        await WaitForAllPlayersAsync("WAIT_REWARDS", IsRewardScreenReady);
        await DelaySeconds(0.8);
        ExecuteLocalConsole("fight TOADPOLES_WEAK 45");
        await WaitForAllPlayersAsync("WAIT_PLAY_PHASE", IsPlayPhase);
        CloseCombatTutorial();
        // Let the first-turn announcement fade before photographing the first connection.
        await DelaySeconds(3.2);
        var run = RunManager.Instance.DebugOnlyGetState();
        var me = LocalContext.GetMe(run);
        var teammate = run?.Players.FirstOrDefault(p => p != me && RunEventHub.CanPing(p.NetId));
        if (me?.PlayerCombatState == null || me.Creature.CombatState is not { } combat
            || teammate?.Potions.FirstOrDefault(p => p.Id.Entry == "FIRE_POTION") is not { } fire
            || MarkOverlay is not { } overlay)
        {
            Missing("Missing local combat, compatible peer, FIRE_POTION or manual overlay.");
            return;
        }
        var enemies = combat.HittableEnemies.Where(e => e.IsAlive).OrderBy(e => e.CombatId).ToArray();
        if (enemies.Length != 2 || enemies[0].Name != enemies[1].Name || enemies.Any(e => e.CombatId == null)
            || enemies[0].CombatId == enemies[1].CombatId)
        {
            Missing("Expected two same-name enemies with distinct combat IDs.");
            return;
        }
        var peers = run!.Players.Select(p => p.NetId).Where(id => id != me.NetId).ToArray();
        string compatible = string.Join(",", peers.Where(RunEventHub.CanPing));
        var input = new MarkInput(overlay);
        ulong nextSend = 0;

        async Task Exercise(string id, string name, uint hostShot, string entry, Creature marked, Creature? actualTarget)
        {
            bool potion = entry == "FIRE_POTION";
            bool area = actualTarget == null;
            bool wrong = !area && !ReferenceEquals(marked, actualTarget);
            Creature hit = actualTarget ?? marked;
            AbstractModel item;
            if (potion)
            {
                item = fire;
            }
            else
            {
                // The newly added card is on the exposed edge of the native hand.
                ExecuteLocalConsole($"card {entry}");
                await DelaySeconds(0.65);
                if (me.PlayerCombatState.Hand.Cards.LastOrDefault(c => c.Id.Entry == entry
                    && (area ? c.TargetType == TargetType.AllEnemies && c.CanPlay() : c.CanPlayTargeting(hit)))
                    is not { } attack)
                {
                    RecordResult(id, name, false, $"No playable {entry}.");
                    return;
                }
                item = attack;
            }

            string key = MarkKey(item);
            string audience = potion ? teammate.NetId.ToString() : compatible;
            Task<bool> CheckClients(int step, uint shot = 0) => CheckPingClientsAsync(peers,
                $"MARK_CHECK:{me.NetId}:{audience}:{key}:-:{step}:{shot}:{marked.CombatId}:{(wrong ? "wrong" : "hit")}");
            ulong now = Time.GetTicksMsec();
            if (now < nextSend) await DelaySeconds((nextSend - now) / 1000.0);
            int hp = hit.CurrentHp;
            Creature other = enemies.Single(e => !ReferenceEquals(e, hit));
            int otherHp = other.CurrentHp;
            input.KeyEvent(Key.Alt, true);
            bool picked = input.Click(item) && overlay.IsSelecting && ReferenceEquals(overlay.First, item);
            bool initialLock = false, firstSettled = false;
            if (potion)
            {
                // Change the draft target without releasing Alt. Only the final choice should be sent.
                picked &= input.ClickEnemy(other) && ReferenceEquals(overlay.Target, other)
                    && overlay.IsSelecting && ReferenceEquals(overlay.First, item) && overlay.Second == null;
                initialLock = overlay.EnemyLockActive && !overlay.ConnectorSweepActive;
                firstSettled = await WaitUntilAsync(() => !overlay.EnemyLockActive, 0.85);
            }
            picked &= input.ClickEnemy(marked) && ReferenceEquals(overlay.Target, marked) && overlay.Second == null;
            bool relocked = overlay.EnemyLockActive && !overlay.ConnectorSweepActive;
            // Move off the monster so its native intent tooltip doesn't hide its neighbour.
            input.Move(overlay.GetViewport().GetVisibleRect().Size * new Vector2(0.52f, 0.4f), true);
            if (potion) await CaptureScreenshotAsync("68_mark_enemy_lock.png");
            await DelaySeconds(0.25);
            await CaptureScreenshotAsync($"{hostShot}_enemy_selection.png");
            input.KeyEvent(Key.Alt, false);
            bool sweeping = overlay.ConnectorSweepActive && !overlay.IsSelecting;
            nextSend = Time.GetTicksMsec() + 1700;
            input.Move(Vector2.One, false);
            if (potion)
            {
                await DelaySeconds(0.24);
                await CaptureScreenshotAsync("69_mark_enemy_sweep.png");
            }
            await DelaySeconds(0.35);
            bool displayed = MarkMatches(overlay, me.NetId, key, "-", 0, marked.CombatId)
                && ReferenceEquals(overlay.First, item) && ReferenceEquals(overlay.Target, marked);
            bool received = await CheckClients(0, hostShot + 1);
            await DelaySeconds(0.15);
            bool noPlay = hit.CurrentHp == hp && other.CurrentHp == otherHp
                && (potion ? teammate.Potions.Contains(fire) : me.PlayerCombatState.Hand.Cards.Contains((CardModel)item));
            if (potion)
            {
                bool settledMotion = !overlay.EnemyLockActive && !overlay.ConnectorSweepActive
                    && overlay.IsShowing && ReferenceEquals(overlay.Target, marked);
                RecordResult("TC-50", lockCase, picked && initialLock && firstSettled && relocked && sweeping
                    && settledMotion && received && noPlay,
                    $"initialLock={initialLock}, firstSettled={firstSettled}, relocked={relocked}, sweeping={sweeping}, settled={settledMotion}, received={received}, noPlay={noPlay}");
            }
            _wrongEnemyCompleted = false;
            _wrongEnemyWatch = wrong ? overlay : null;
            bool used = potion
                ? await CheckPingClientsAsync(peers, $"MARK_USE:{teammate.NetId}:{hit.CombatId}:FIRE_POTION")
                : ((CardModel)item).TryManualPlay(actualTarget);
            bool settled = await WaitUntilAsync(() => hit.CurrentHp < hp && (!area || other.CurrentHp < otherHp) && (wrong
                ? !overlay.IsShowing
                : MarkMatches(overlay, me.NetId, key, "-", 1, marked.CombatId)), timeoutSec: 4);
            var screenshot = CaptureScreenshotAsync($"{hostShot + 2}_enemy_result.png");
            bool confirmed = await CheckClients(wrong ? -1 : 1);
            await screenshot;
            bool closed = await WaitUntilAsync(() => !overlay.IsShowing && !RunManager.Instance.ActionExecutor.IsRunning, timeoutSec: 3);
            bool correct = hit.CurrentHp < hp && (area ? other.CurrentHp < otherHp : other.CurrentHp == otherHp)
                && !_wrongEnemyCompleted
                && (potion ? !teammate.Potions.Contains(fire) : !me.PlayerCombatState.Hand.Cards.Contains((CardModel)item));
            _wrongEnemyWatch = null;
            RecordResult(id, name, picked && displayed && received && noPlay && used && settled && confirmed
                && closed && correct && _markSenders.Count == 0,
                $"item={key}, target={marked.CombatId}, actual={actualTarget?.CombatId?.ToString() ?? "all"}, sameName=True, picked={picked}, displayed={displayed}, received={received}, noPlay={noPlay}, used={used}, settled={settled}, confirmed={confirmed}, closed={closed}, correct={correct}, hp={hp}->{hit.CurrentHp}, other={otherHp}->{other.CurrentHp}");
        }

        try
        {
            await Exercise("TC-45", cardCase, 53, "STRIKE_IRONCLAD", enemies[0], enemies[0]);
            await Exercise("TC-46", potionCase, 56, "FIRE_POTION", enemies[1], enemies[1]);
            await Exercise("TC-47", wrongCase, 59, "STRIKE_IRONCLAD", enemies[0], enemies[1]);
            await Exercise("TC-48", areaCase, 62, "THUNDERCLAP", enemies[0], null);
        }
        finally
        {
            _wrongEnemyWatch = null;
            input.KeyEvent(Key.Alt, false);
            input.Move(Vector2.One, false);
        }
    }

    private const string TargetHoverCase = "悬停配合建议仅标出有效敌人，移开即清除";

    private async Task<bool> CheckTc57TargetHoverAsync(CardModel strike, Creature[] expected, string shot)
    {
        bool Missing(string why)
        {
            Entry.Logger.Warn($"[TestHarness] TC-57 {shot}: {why}");
            return false;
        }
        if (HandHolder(strike) is not { } holder || NRun.Instance?.GlobalUi is not { } ui
            || FindNodeOfType<HandComboPreview>(ui) is not { } panel
            || FindNodeOfType<ComboTargetOverlay>(panel) is not { } overlay)
            return Missing("Missing Strike holder, preview or target overlay.");
        var viewport = panel.GetViewport();
        void Move(Vector2 point) => viewport.PushInput(
            new InputEventMouseMotion { Position = point, GlobalPosition = point }, true);
        bool Clear() => !overlay.IsVisibleInTree() && overlay.DrawnTargets.Count == 0;
        bool focused = true;
        try
        {
            holder.Call(NHandCardHolder.MethodName.OnFocus);
            await DelaySeconds(0.8);
            var combo = ReminderRuleEngine.Default.CollectHandCombos(strike).FirstOrDefault(c =>
                c.Reason == "combo_tracking" && c.First.Id.Entry == "NEUTRALIZE"
                && c.Second == strike && RunEventHub.CanPing(c.Teammate.NetId));
            if (combo == null) return Missing("No compatible Neutralize -> Strike suggestion.");
            if (!Clear() || combo.Targets.Count != expected.Length || !combo.Targets.ToHashSet().SetEquals(expected))
                return Missing($"before hover: clear={Clear()}, expected={expected.Length}, model={combo.Targets.Count}");

            // Match both rendered step labels, not the first clickable suggestion.
            string format = ShowMoreText.Get("combo_step");
            string first = string.Format(format, MultiplayerPlayerInfo.GetPlayerDisplayName(combo.Teammate), combo.First.Title);
            string second = string.Format(format, ShowMoreText.Get("combo_you"), strike.Title);
            var button = FindAllNodesOfType<Button>(panel).FirstOrDefault(b =>
            {
                if (b.Name != "ComboPingButton" || !b.IsVisibleInTree() || b.Disabled) return false;
                var labels = FindAllNodesOfType<Label>(b.GetParent()).Where(l => l.IsVisibleInTree()).Select(l => l.Text);
                return labels.Contains(first) && labels.Contains(second);
            });
            if (button == null) return Missing($"Missing row {first} -> {second}.");
            holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            focused = false;
            await DelaySeconds(0.1);
            if (!GodotObject.IsInstanceValid(button) || !button.IsVisibleInTree())
                return Missing("Suggestion closed before cursor reached it.");
            // TC-38 has already entered this viewport. Send the movement without a second entry.
            Move(button.GetGlobalTransformWithCanvas() * (button.Size * 0.5f));
            bool drawn = await WaitUntilAsync(() => viewport.GuiGetHoveredControl() == button
                && overlay.IsVisibleInTree() && overlay.MouseFilter == Control.MouseFilterEnum.Ignore
                && overlay.DrawnTargets.SequenceEqual(combo.Targets), timeoutSec: 1.2);
            await CaptureScreenshotAsync(shot);
            string ids = string.Join(",", overlay.DrawnTargets.Select(e => e.CombatId));
            Move(Vector2.One);
            bool cleared = await WaitUntilAsync(() => Clear() && !panel.IsVisibleInTree() && HighlightsCleared(), 1.5);
            if (expected.Length == 1) await CaptureScreenshotAsync("76_combo_targets_cleared.png");
            Entry.Logger.Info($"[TestHarness] TC-57 {first} -> {second}, expected={expected.Length}, "
                + $"drawn={drawn} [{ids}], cleared={cleared}");
            return drawn && cleared && IsPlayPhase() && strike.Owner.PlayerCombatState!.Hand.Cards.Contains(strike)
                && combo.First.Owner.PlayerCombatState!.Hand.Cards.Contains(combo.First);
        }
        finally
        {
            if (focused) holder.Call(NHandCardHolder.MethodName.OnUnfocus);
            Move(Vector2.One);
        }
    }

    private async Task RunTc54LiveTargetsAsync()
    {
        const string name = "两个目标分别有神器和虚弱，力量可让零格挡撞击受益";
        var me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState());
        if (me?.Creature.CombatState is not { } combat
            // TC-46 and TC-47 may leave one enemy with only 16 HP. Reserve the
            // healthier enemy for the positive check so overkill cannot mask Tracking.
            || combat.HittableEnemies.Where(e => e.IsAlive).OrderBy(e => e.CurrentHp).ToArray()
                is not [var wounded, var healthy])
        {
            RecordResult("TC-54", name, false, "Need the two living enemies from TC-48.");
            RecordResult("TC-57", TargetHoverCase, false, "Need the two living enemies from TC-48.");
            return;
        }

        int Index(Creature creature) => combat.Creatures.ToList().IndexOf(creature);
        ExecuteLocalConsole("energy 5");
        ExecuteLocalConsole("card BODY_SLAM");
        ExecuteLocalConsole("card STRIKE_IRONCLAD");
        ExecuteLocalConsole($"power {ModelDb.Power<TrackingPower>().Id.Entry} 50 {Index(me.Creature)}");
        await SendClientCommandAsync("CMD:card NEUTRALIZE");
        if (!await WaitUntilAsync(() => me.Creature.HasPower<TrackingPower>()
                && VisibleRemoteSlots("NEUTRALIZE").Length > 0 && !RunManager.Instance.ActionExecutor.IsRunning, 4)
            || LocalHandCard("STRIKE_IRONCLAD") is not { } strike || LocalHandCard("BODY_SLAM") is not { } slam
            || VisibleRemoteSlots("NEUTRALIZE")[0].CardModel is not { } weak)
        {
            RecordResult("TC-54", name, false, "Missing Tracking, Strike, Body Slam or Neutralize.");
            RecordResult("TC-57", TargetHoverCase, false, "Missing Tracking, Strike, Body Slam or Neutralize.");
            return;
        }

        var engine = ReminderRuleEngine.Default;
        bool Pair(CardModel attack) => engine.FindHandCombo(weak, attack)?.Reason == "combo_tracking";
        bool Reminder(Creature target) => engine.CollectTeammateDebuffs(combat, me, target, true, strike)
            .Any(row => row.Debuffs.Any(effect => effect.PowerId == SynergyCatalog.WeakPowerId));
        bool start = me.Creature.Block == 0 && Pair(strike) && !Pair(slam);
        // At base Strength even the less healthy enemy survives the unboosted 4 + 9 damage.
        bool both = await CheckTc57TargetHoverAsync(strike, [wounded, healthy], "74_combo_targets_both.png");
        ExecuteLocalConsole($"power {ModelDb.Power<StrengthPower>().Id.Entry} 4 {Index(me.Creature)}");
        bool powered = await WaitUntilAsync(() => me.Creature.GetPowerAmount<StrengthPower>() == 4
            && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        // Both targets are Vulnerable from Thunderclap. Neutralize hits for 4,
        // then Strike for 15 before Tracking. An already lethal pair has no gain.
        bool lethalCheck = powered && healthy.CurrentHp > 19 && Reminder(healthy)
            && (wounded.CurrentHp > 19 || !Reminder(wounded));
        ExecuteLocalConsole($"power {ModelDb.Power<ArtifactPower>().Id.Entry} 1 {Index(wounded)}");
        bool ready = await WaitUntilAsync(() => me.Creature.GetPowerAmount<StrengthPower>() == 4
            && wounded.HasPower<ArtifactPower>() && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        bool strength = ready && me.Creature.Block == 0 && Pair(slam);
        bool oneTarget = Pair(strike) && !Reminder(wounded) && Reminder(healthy);
        bool filtered = await CheckTc57TargetHoverAsync(strike, [healthy], "75_combo_targets_valid.png");
        RecordResult("TC-57", TargetHoverCase, both && filtered,
            $"bothAndCleared={both}, eligibleOnlyAndCleared={filtered}, eligible={healthy.CombatId}, artifact={wounded.CombatId}");
        ExecuteLocalConsole($"power {ModelDb.Power<WeakPower>().Id.Entry} 2 {Index(healthy)}");
        bool covered = await WaitUntilAsync(() => healthy.HasPower<WeakPower>()
            && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        bool noTarget = covered && !Pair(strike) && !Pair(slam) && !Reminder(wounded) && !Reminder(healthy);
        RecordResult("TC-54", name, start && strength && lethalCheck && oneTarget && noTarget,
            $"initial={start}, strength={strength}, hp={wounded.CurrentHp}/{healthy.CurrentHp}, "
            + $"lethalCheck={lethalCheck}, oneTarget={oneTarget}, noTarget={noTarget}");
    }

    private async Task RunTc58BlockBenefitAsync()
    {
        const string name = "托举接巩固的格挡预测与实际结算";
        ExecuteLocalConsole("card ENTRENCH");
        await SendClientCommandAsync("CMD:card LIFT");
        if (!await WaitUntilAsync(() => HandHolder(LocalHandCard("ENTRENCH")) != null
                && VisibleRemoteSlots("LIFT").Length == _expectedPlayers - 1 && !RunManager.Instance.ActionExecutor.IsRunning, 4)
            || LocalHandCard("ENTRENCH") is not { } card || HandHolder(card) is not { } holder
            || NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } panel)
        {
            RecordResult("TC-58", name, false, "Missing Entrench or Lift.");
            return;
        }
        var me = card.Owner;
        int initial = me.Creature.Block;
        var pair = ReminderRuleEngine.Default.CollectHandCombos(card).FirstOrDefault(c => c.First.Id.Entry == "LIFT");
        if (pair?.Benefit is not { Kind: ComboBenefitKind.Block, Amount: 22 } gain || pair.Targets.Count != 0)
        {
            RecordResult("TC-58", name, false, $"Unexpected prediction {pair?.Benefit}, targets={pair?.Targets.Count}.");
            return;
        }
        holder.Call(NHandCardHolder.MethodName.OnFocus);
        await DelaySeconds(0.85);
        bool visible = FindAllNodesOfType<Label>(panel).Any(label => label.Name == "ComboBenefit"
            && label.IsVisibleInTree() && label.Text == string.Format(ShowMoreText.Get("combo_gain_block"), 22));
        await CaptureScreenshotAsync("77_combo_block_gain.png");
        holder.Call(NHandCardHolder.MethodName.OnUnfocus);
        var peers = me.Creature.CombatState!.Players.Where(p => p != me).Select(p => p.NetId).ToArray();
        bool lifted = await CheckPingClientsAsync(peers, $"MARK_USE:{pair.First.Owner.NetId}:{me.NetId}:LIFT")
            && await WaitUntilAsync(() => me.Creature.Block == initial + 11 && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        bool doubled = lifted && card.TryManualPlay(null)
            && await WaitUntilAsync(() => me.Creature.Block == initial * 2 + gain.Amount
                && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        await CaptureScreenshotAsync("78_combo_block_resolved.png");
        RecordResult("TC-58", name, initial == 0 && visible && lifted && doubled,
            $"initial={initial}, displayed={visible}, lift={lifted}, prediction={gain.Amount}, final={me.Creature.Block}");
    }

    private async Task RunDecisiveCombosAsync()
    {
        const string killCase = "击杀优先于更高增伤，双方实际出牌击杀";
        const string guardCase = "以当回合攻击意图和后手生命值判断防致命";
        ExecuteLocalConsole("win");
        await WaitForAllPlayersAsync("WAIT_REWARDS", IsRewardScreenReady);
        await DelaySeconds(0.8);
        ExecuteLocalConsole("fight TOADPOLES_WEAK 45");
        await WaitForAllPlayersAsync("WAIT_PLAY_PHASE", IsPlayPhase);
        CloseCombatTutorial();
        await DelaySeconds(1);
        var me = LocalContext.GetMe(RunManager.Instance.DebugOnlyGetState())!;
        var combat = me.Creature.CombatState!;
        var enemies = combat.HittableEnemies.OrderBy(c => c.CombatId).ToArray();
        var victim = enemies[0];
        int Index(Creature c) => combat.Creatures.ToList().IndexOf(c);
        ExecuteLocalConsole($"damage {victim.CurrentHp - 15} {Index(victim)}");
        ExecuteLocalConsole("card ANGER");
        if (LocalHandCard("DEFEND_IRONCLAD") == null) ExecuteLocalConsole("card DEFEND_IRONCLAD");
        foreach (string entry in new[] { "BASH", "ONE_FOR_ALL", "ENRAPTURE" })
            await SendClientCommandAsync($"CMD:card {entry}");
        if (!await WaitUntilAsync(() => victim.CurrentHp == 15 && !RunManager.Instance.ActionExecutor.IsRunning
                && VisibleRemoteSlots("ENRAPTURE").Length == _expectedPlayers - 1
                && HandHolder(LocalHandCard("ANGER")) != null, 5)
            || LocalHandCard("ANGER") is not { } anger || HandHolder(anger) is not { } attack
            || LocalHandCard("DEFEND_IRONCLAD") is not { } defend || HandHolder(defend) is not { } defense
            || NRun.Instance?.GlobalUi is not { } ui || FindNodeOfType<HandComboPreview>(ui) is not { } panel)
        {
            RecordResult("TC-66", killCase, false, "Missing encounter, cards or panel.");
            RecordResult("TC-67", guardCase, false, "Missing encounter, cards or panel.");
            return;
        }
        await DelaySeconds(1.5);
        bool Outcome(string key) => FindAllNodesOfType<Label>(panel).Any(l =>
            l.Name == "ComboOutcome" && l.IsVisibleInTree() && l.Text == ShowMoreText.Get(key));
        // With 15 HP remaining, Bash (8) then Anger (6 -> 9) adds only 1 non-overkill
        // damage, yet beats the 6 extra damage from Enrapture which would leave 3 HP.
        attack.Call(NHandCardHolder.MethodName.OnFocus);
        await DelaySeconds(0.85);
        var matches = ReminderRuleEngine.Default.CollectHandCombos(anger);
        var kill = matches.FirstOrDefault();
        bool sorted = kill?.First.Id.Entry == "BASH" && kill.Benefit is { Amount: 1, EnablesKill: true }
            && ReferenceEquals(kill.Targets.FirstOrDefault(), victim) && Outcome("combo_kill")
            && matches.Any(c => c.Reason == "combo_vigor" && c.Benefit is { Amount: 6, EnablesKill: false });
        await CaptureScreenshotAsync("85_finishing_combo.png");
        attack.Call(NHandCardHolder.MethodName.OnUnfocus);
        await WaitUntilAsync(HighlightsCleared, 1.5);

        // Read the game's own intent display (the local player is the block recipient).
        int incoming = enemies.Sum(enemy => enemy.Monster!.NextMove.Intents.OfType<AttackIntent>()
            .Sum(intent => intent.GetTotalDamage(combat.Players.Select(p => p.Creature), enemy)));
        int hp = incoming - 5;
        bool healthy = ReminderRuleEngine.Default.CollectHandCombos(defend)
            .Any(c => c.Reason == "combo_stretch" && c.Benefit is { Amount: 6, PreventsDeath: false });
        bool critical = false;
        if (hp > 0 && hp < me.Creature.CurrentHp)
        {
            ExecuteLocalConsole($"damage {me.Creature.CurrentHp - hp} {Index(me.Creature)}");
            if (await WaitUntilAsync(() => me.Creature.CurrentHp == hp && !RunManager.Instance.ActionExecutor.IsRunning, 4))
            {
                defense.Call(NHandCardHolder.MethodName.OnFocus);
                await DelaySeconds(0.85);
                var save = ReminderRuleEngine.Default.CollectHandCombos(defend).FirstOrDefault();
                critical = save?.Benefit is { Amount: 6, PreventsDeath: true } && Outcome("combo_save");
                await CaptureScreenshotAsync("86_survival_combo.png");
                defense.Call(NHandCardHolder.MethodName.OnUnfocus);
                await WaitUntilAsync(HighlightsCleared, 1.5);
            }
        }
        RecordResult("TC-67", guardCase, healthy && critical,
            $"incoming={incoming}, hp={me.Creature.CurrentHp}, normal5WouldBeLethal={critical}, noFalseAlarm={healthy}");

        ulong[] peers = combat.Players.Where(p => p != me).Select(p => p.NetId).ToArray();
        bool bash = sorted && await CheckPingClientsAsync(peers,
            $"MARK_USE:{kill!.First.Owner.NetId}:{victim.CombatId}:BASH")
            && await WaitUntilAsync(() => victim.CurrentHp == 7 && victim.HasPower<VulnerablePower>()
                && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        bool finished = bash && anger.TryManualPlay(victim)
            && await WaitUntilAsync(() => !victim.IsAlive && !RunManager.Instance.ActionExecutor.IsRunning, 4);
        RecordResult("TC-66", killCase, sorted && bash && finished,
            $"first={kill?.Reason}, gain={kill?.Benefit?.Amount}, lethalRanked={sorted}, afterBash7={bash}, killed={finished}");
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

        string ackMsg;
        try
        {
            if (raw.StartsWith("MARK_CHECK:", StringComparison.Ordinal))
            {
                if (_markReadDeadline == 0) _markReadDeadline = Time.GetTicksMsec() + 1400;
                string? result = InspectManualMark(raw, netService.NetId);
                if (result == null) return;
                ackMsg = result;
            }
            else if (raw.StartsWith("MARK_USE:", StringComparison.Ordinal))
            {
                ackMsg = UseMarkedItem(raw, netService.NetId);
            }
            else if (raw == "PING_RESET")
            {
                _comboPingSenders.Clear();
                ackMsg = "OK";
            }
            else if (raw.StartsWith("PING_SEND:", StringComparison.Ordinal))
            {
                ackMsg = SendClientPing(raw, netService.NetId);
            }
            else if (raw.StartsWith("PING_CHECK:", StringComparison.Ordinal))
            {
                ackMsg = InspectComboPing(raw, netService.NetId);
            }
            else if (raw.StartsWith("CMD:", StringComparison.Ordinal))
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

        _markReadDeadline = 0;
        _lastProcessedClientCmd = nextSeq;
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
