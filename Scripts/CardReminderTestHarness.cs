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
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Debug;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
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
        try
        {
            Entry.Logger.Info("[TestHarness] Starting automated 2P regression suite (TC-01 ~ TC-11)...");
            _currentPhase = "initial_room";
            await DelaySeconds(1.2);
            await CaptureScreenshotAsync("01_initial_room.png");

            // TC-01: Mod initialization & multiplayer UI attachment
            RunTc01AttachmentCheck();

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
            bool inCombat = await WaitUntilAsync(() => CombatManager.Instance.IsInProgress && (GetTeammatePlayer()?.PlayerCombatState?.Hand.Cards.Count ?? 0) > 0, timeoutSec: 12.0);
            await DelaySeconds(1.2);

            if (!inCombat)
            {
                RecordResult("TC-04", "敌方卡牌异常纯图标无汉字", false, "Failed to enter MONSTER combat room within timeout.");
                RecordResult("TC-05", "卡牌 Debuff 竖直排列", false, "Skipped: combat did not start.");
                RecordResult("TC-07", "非阻塞提醒与回合去重", false, "Skipped: combat did not start.");
                RecordResult("TC-09", "手牌悬停延迟与取消", false, "Skipped: combat did not start.");
                RecordResult("TC-10", "游戏语言与英文回退", false, "Skipped: combat did not start.");
                RecordResult("TC-11", "可选确认及过期机会清理", false, "Skipped: combat did not start.");
                RecordResult("TC-08", "模态界面遮挡守卫", false, "Skipped: combat did not start.");
            }
            else
            {
                // Gold change in combat to verify zero horizontal shift during gold animation
                _currentPhase = "combat_gold_change";
                await SendClientCommandAsync("CMD:gold 123");
                await DelaySeconds(0.6);

                // TC-04 & TC-05: Spawn SHOCKWAVE (Vulnerable + Weak) and apply multiple enemy Afflictions on Client's hand
                _currentPhase = "combat_afflictions";
                await SendClientCommandAsync("CMD:energy 5");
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

                // TC-08: Open & close Map in combat -> verify tray hidden & restored
                _currentPhase = "hud_occlusion";
                await RunTc08HudOcclusionCheckAsync();
            }

            // TC-02 (Part B) & TC-06 (Part C): Cleanly win combat (hiding Energy/Card containers) then enter SHOP & 2nd MONSTER
            _currentPhase = "combat_win_transition";
            if (CombatManager.Instance.IsInProgress)
            {
                ExecuteLocalConsole("win");
                await WaitUntilAsync(() => !CombatManager.Instance.IsInProgress, timeoutSec: 8.0);
                await DelaySeconds(0.8);
            }

            _currentPhase = "enter_shop";
            ExecuteLocalConsole("room SHOP");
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
            await WaitUntilAsync(() => CombatManager.Instance.IsInProgress, timeoutSec: 10.0);
            await DelaySeconds(1.2);
            await CaptureScreenshotAsync("06_combat_after_shop.png");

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
            List<TeammateDebuffSummary> summaries = DebuffAnalyzer.CollectTeammateDebuffs(combatState, localPlayer, null, onlyPlayable: false);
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

        ReminderTurnState.Reset();
        bool firstPlayAllowed = attackCard.TryManualPlay(targetEnemy);
        await DelaySeconds(0.3);
        PlayCardDebuffReminder? hint = FindNodeOfType<PlayCardDebuffReminder>(NGame.Instance!);
        string? teammateName = GetTeammatePlayer() is { } remote ? DebuffAnalyzer.GetPlayerDisplayName(remote) : null;
        bool passiveHint = PlayCardDebuffReminder.IsShowing
            && hint?.MouseFilter == Control.MouseFilterEnum.Ignore
            && !hint.IsProcessingInput()
            && GetTeammateCardTray() is { Visible: true, IsObscured: false };
        bool nameVisible = hint != null
            && FindAllNodesOfType<Label>(hint).Any(l => l.Text == teammateName && l.Size.X > 10f);
        await CaptureScreenshotAsync("04_play_card_reminder.png");

        PlayCardDebuffReminder.DismissActive();
        await DelaySeconds(0.2);
        CardModel? nextAttack = localPlayer.PlayerCombatState.Hand.Cards.FirstOrDefault(
            c => c != attackCard && c.Id.Entry == "STRIKE_IRONCLAD" && c.CanPlay());
        bool secondPlayAllowed = nextAttack?.TryManualPlay(targetEnemy) == true;
        await DelaySeconds(0.2);
        bool duplicateSuppressed = !PlayCardDebuffReminder.IsShowing;
        RecordResult("TC-07", "非阻塞提醒与回合去重",
            firstPlayAllowed && passiveHint && nameVisible && secondPlayAllowed && duplicateSuppressed,
            $"firstPlayAllowed={firstPlayAllowed}, passive={passiveHint}, nameVisible={nameVisible}, secondPlayAllowed={secondPlayAllowed}, duplicateSuppressed={duplicateSuppressed}");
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

        slot.ForceClearHover();
        slot.EmitSignal(Control.SignalName.MouseEntered);
        await DelaySeconds(0.2);
        bool stayedSmall = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
        slot.EmitSignal(Control.SignalName.MouseExited);
        await DelaySeconds(0.5);
        bool canceled = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
        slot.EmitSignal(Control.SignalName.MouseEntered);
        await DelaySeconds(0.72);
        bool enlarged = IsApproxVec(visual.Scale, Vector2.One * 3f, 0.01f);
        slot.EmitSignal(Control.SignalName.MouseExited);
        await DelaySeconds(0.22);
        bool shrunk = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
        slot.EmitSignal(Control.SignalName.MouseEntered);
        await DelaySeconds(0.1);
        NRun.Instance?.GlobalUi?.TargetManager.EmitSignal(NTargetManager.SignalName.TargetingBegan);
        await DelaySeconds(0.65);
        bool targetingCanceled = IsApproxVec(visual.Scale, Vector2.One, 0.01f);

        SliderModSettingsEntryDefinition slider = GetHoverDelaySlider();
        IModSettingsValueBinding<double> binding = slider.Binding;
        double previousDelay = binding.Read();
        string settingsPath = ProjectSettings.GlobalizePath(
            ProfileManager.Instance.GetFilePath("settings.json", SaveScope.Global, Entry.ModId));
        byte[] previousSettingsFile = File.ReadAllBytes(settingsPath);
        bool adjustedDelay;
        bool persisted;
        try
        {
            binding.Write(0.9);
            binding.Save();
            var saved = JsonSerializer.Deserialize<CardReminderConfig>(File.ReadAllBytes(settingsPath),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            persisted = saved?.HoverZoomDelaySeconds == 0.9;
            slot.EmitSignal(Control.SignalName.MouseEntered);
            await DelaySeconds(0.70);
            bool waitedForAdjustedDelay = IsApproxVec(visual.Scale, Vector2.One, 0.01f);
            await DelaySeconds(0.42);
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
            bool english = settingsText.Resolve() == "Hover zoom delay" && ShowMoreText.Seconds(0.5) == "0.5 s";
            string englishPower = ShowMoreText.PowerName(ModelDb.Power<WeakPower>().Title, "");
            manager.SetLanguage("zhs");
            bool chinese = settingsText.Resolve() == "悬停放大延迟" && ShowMoreText.Get("hint_title") == "队友有减益卡牌";
            manager.SetLanguage("zht");
            bool traditional = settingsText.Resolve() == "手牌放大延遲";
            manager.SetLanguage("fra");
            bool fallback = settingsText.Resolve() == "Hover zoom delay" && ShowMoreText.Seconds(0.5) == "0.5 s" && englishPower == "Weak"
                && ShowMoreText.PowerName(ModelDb.Power<WeakPower>().Title, "") == englishPower;
            var legacy = JsonSerializer.Deserialize<CardReminderConfig>("""{"InterceptFirstPlayOnReminder":true}""")!;
            bool migrated = !legacy.PauseFirstPlayOnReminder && legacy.HoverZoomDelaySeconds == 0.5;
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
            ReminderTurnState.Reset();
            bool pausedFirstPlay = !attack.TryManualPlay(enemy) && PlayCardDebuffReminder.IsBlocking;
            await DelaySeconds(0.25);
            await CaptureScreenshotAsync("09_opt_in_confirmation.png");
            string vulnerableName = ShowMoreText.PowerName(ModelDb.Power<VulnerablePower>().Title, "");
            bool ShowsVulnerable() => FindNodeOfType<PlayCardDebuffReminder>(NGame.Instance!) is { } active
                && FindAllNodesOfType<Label>(active).Any(label => label.Text == vulnerableName);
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
            ReminderTurnState.Reset();
        }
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

        _lastProcessedClientCmd = nextSeq;
        string raw = File.ReadAllText(cmdPath, Encoding.UTF8).Trim();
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
