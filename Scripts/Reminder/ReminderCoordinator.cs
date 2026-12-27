using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

internal sealed class ReminderCoordinator
{
    private sealed record PlayContext(
        CardModel Card,
        PlayedCardFacts? PlayedFacts,
        Creature? Target,
        Player Owner,
        ICombatState Combat,
        int Round,
        int Turn,
        bool PausePlay,
        TeammateDebuffSummary? Snapshot = null);

    private sealed record ActiveReminder(
        PlayCardDebuffReminder View, PlayContext Play, HashSet<(ulong PlayerId, string PowerId)> Keys, string? Language);

    public static ReminderCoordinator Instance { get; } = new();

    private readonly ReminderRuleEngine _rules = ReminderRuleEngine.Default;
    private readonly ReminderTurnTracker _turn = new();
    private ActiveReminder? _active;
    private bool _refreshQueued;

    private ReminderCoordinator()
    {
        RunEventHub.TurnScopeChanged += ResetTurn;
        RunEventHub.CombatStateChanged += OnCombatStateChanged;
        RunEventHub.PlayerTurnReadinessChanged += OnPlayerReadinessChanged;
        RunEventHub.PlayerConnectivityChanged += OnPlayerConnectivityChanged;
        RunEventHub.HudOcclusionChanged += OnHudOcclusionChanged;
        RunEventHub.LocaleChanged += QueueRefresh;
        CardReminderSettings.SettingsAreaChanged += OnSettingsChanged;
    }

    public event Action? OverlayVisibilityChanged;

    public bool IsShowing => _active is { View: var view } && GodotObject.IsInstanceValid(view) && view.IsShowing;

    public bool IsBlocking => IsShowing && _active!.Play.PausePlay;

    public bool TryPausePlay(CardModel card, Creature? target)
    {
        if (!CardReminderSettings.InterceptFirstPlayOnReminder)
        {
            return false;
        }

        try
        {
            return CapturePlay(card, target, pausePlay: true, out var context) is { } play && TryShow(play, context);
        }
        catch (Exception ex)
        {
            Entry.Logger.Error($"[ReminderCoordinator] Error checking teammate synergies: {ex}");
            return false;
        }
    }

    public void OnCardPlayed(CardModel card, Creature? target)
    {
        if (CardReminderSettings.InterceptFirstPlayOnReminder)
        {
            return;
        }

        try
        {
            if (CapturePlay(card, target, pausePlay: false, out var context) is { } play)
            {
                if (CardReminderSettings.ImportantRemindersOnly)
                {
                    if (!_rules.AllowsTrigger(play.PlayedFacts, CardReminderSettings.TriggerScope)) return;
                    // Freeze the opportunity before the queued action consumes energy or changes the target.
                    var best = _rules.BestMissedPlay(play.Combat, play.Owner, target, card, play.PlayedFacts,
                        context, CardReminderSettings.ReminderOnlyPlayableDebuffs);
                    if (best == null) return;
                    play = play with { Snapshot = best };
                }
                // Never build the notification UI on the game's action enqueue path.
                Callable.From(() => ShowPassive(play)).CallDeferred();
            }
        }
        catch (Exception ex)
        {
            Entry.Logger.Error($"[ReminderCoordinator] Error checking teammate synergies: {ex}");
        }
    }

    private void ShowPassive(PlayContext play)
    {
        try
        {
            TryShow(play);
        }
        catch (Exception ex)
        {
            Entry.Logger.Error($"[ReminderCoordinator] Error checking teammate synergies: {ex}");
        }
    }

    private static PlayContext? CapturePlay(CardModel card, Creature? target, bool pausePlay,
        out CombatSynergyContext combatContext)
    {
        combatContext = default;
        if (!CardReminderSettings.EnablePlayCardReminder || !CombatManager.Instance.IsInProgress
            || !LocalContext.IsMine(card)
            || card.Owner is not { PlayerCombatState: { } state } owner
            || (card.CombatState ?? owner.Creature.CombatState) is not { } combat
            || combat.Players.Count <= 1)
        {
            return null;
        }

        combatContext = CardDebuffInspector.ResolveCombatContext(combat);
        PlayedCardFacts? playedFacts = CardDebuffInspector.BuildPlayedCardFacts(card, combatContext);
        return new PlayContext(card, playedFacts, target, owner, combat, combat.RoundNumber, state.TurnNumber, pausePlay);
    }

    private static bool IsCurrent(PlayContext play)
        => CardReminderSettings.EnablePlayCardReminder
            && CombatManager.Instance.IsInProgress
            && play.PausePlay == CardReminderSettings.InterceptFirstPlayOnReminder
            && (play.PausePlay || CardReminderSettings.ImportantRemindersOnly == (play.Snapshot != null))
            && ReferenceEquals(play.Owner.Creature.CombatState, play.Combat)
            && play.Combat.CurrentSide == CombatSide.Player
            && play.Combat.RoundNumber == play.Round
            && play.Owner.PlayerCombatState?.TurnNumber == play.Turn
            && !CombatManager.Instance.IsPlayerReadyToEndTurn(play.Owner);

    private bool TryShow(PlayContext play, CombatSynergyContext? combatContext = null)
    {
        if (!IsCurrent(play) || !_rules.AllowsTrigger(play.PlayedFacts, CardReminderSettings.TriggerScope))
        {
            return false;
        }

        if (_turn.BeginTurn(play.Round, play.Turn))
        {
            DismissActive();
        }

        if (MultiplayerHudGuard.IsHudObscuredOrHidden()
            || (play.PausePlay && (_turn.PausedPlay || !play.Card.CanPlayTargeting(play.Target))))
        {
            return false;
        }

        // Only the synchronous pause path can reuse the context captured before play.
        List<TeammateDebuffSummary> current = CollectCurrent(play, combatContext);
        List<TeammateDebuffSummary> opportunities = FilterDebuffs(current, (id, power) => !_turn.HasShown(id, power));
        if (opportunities.Count == 0)
        {
            return false;
        }

        var opportunityKeys = GetKeys(opportunities);
        if (IsShowing && _active is { } active)
        {
            if (play.PausePlay || active.Play.PausePlay)
            {
                return false;
            }

            active.Keys.UnionWith(opportunityKeys);
            UpdateRows(active with { Play = play }, current, force: true);
            active.View.RestartToastLifetime();
        }
        else
        {
            DismissActive();
            if (PlayCardDebuffReminder.Create(opportunities, play.PausePlay) is not { } view)
            {
                return false;
            }

            view.Closed += OnViewClosed;
            _active = new ActiveReminder(view, play, opportunityKeys, ShowMoreText.CurrentLanguage);
            if (play.PausePlay)
            {
                OverlayVisibilityChanged?.Invoke();
            }
        }

        _turn.MarkShown(opportunityKeys, play.PausePlay);
        return true;
    }

    public void ResetTurn()
    {
        _turn.Reset();
        DismissActive();
    }

    public void DismissActive()
    {
        if (_active is not { } active)
        {
            return;
        }

        _active = null;
        active.View.Closed -= OnViewClosed;
        if (GodotObject.IsInstanceValid(active.View))
        {
            active.View.Dismiss();
        }

        if (active.Play.PausePlay)
        {
            OverlayVisibilityChanged?.Invoke();
        }
    }

    private void OnViewClosed(PlayCardDebuffReminder view)
    {
        if (_active is { } active && ReferenceEquals(active.View, view))
        {
            _active = null;
            view.Closed -= OnViewClosed;
            if (active.Play.PausePlay)
            {
                OverlayVisibilityChanged?.Invoke();
            }
        }
    }

    private void OnCombatStateChanged(CombatState _) => QueueRefresh();

    private void OnPlayerReadinessChanged(Player _) => QueueRefresh();

    private void OnPlayerConnectivityChanged(ulong _) => QueueRefresh();

    private void OnSettingsChanged(CardReminderSettings.SettingsArea area)
    {
        if ((area & CardReminderSettings.SettingsArea.Reminder) == 0 || _active is not { } active)
        {
            return;
        }

        if (!IsCurrent(active.Play)
            || !_rules.AllowsTrigger(active.Play.PlayedFacts, CardReminderSettings.TriggerScope))
        {
            DismissActive();
            return;
        }

        QueueRefresh();
    }

    private void OnHudOcclusionChanged()
    {
        if (_active != null && MultiplayerHudGuard.IsHudObscuredOrHidden(includeReminder: false))
        {
            DismissActive();
        }
    }

    private void QueueRefresh()
    {
        if (!IsShowing || _refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        Callable.From(RefreshActive).CallDeferred();
    }

    private void RefreshActive()
    {
        _refreshQueued = false;
        if (!IsShowing || _active is not { } active)
        {
            return;
        }

        try
        {
            if (!IsCurrent(active.Play) || MultiplayerHudGuard.IsHudObscuredOrHidden(includeReminder: false))
            {
                DismissActive();
                return;
            }

            UpdateRows(active, CollectCurrent(active.Play));
        }
        catch (Exception ex)
        {
            DismissActive();
            Entry.Logger.Warn($"[ReminderCoordinator] Could not refresh reminder: {ex.Message}");
        }
    }

    private List<TeammateDebuffSummary> CollectCurrent(PlayContext play, CombatSynergyContext? combatContext = null)
    {
        if (play.Snapshot is { Missed: { } missed } summary)
            return _rules.StillAvailable(missed, CardReminderSettings.ReminderOnlyPlayableDebuffs)
                ? [summary] : [];
        return _rules.CollectTeammateDebuffs(
            play.Combat,
            play.Owner,
            play.Target,
            play.PausePlay || CardReminderSettings.ReminderOnlyPlayableDebuffs,
            play.Card,
            CardReminderSettings.TriggerScope,
            play.PlayedFacts,
            combatContext);
    }

    private void UpdateRows(ActiveReminder active, IReadOnlyList<TeammateDebuffSummary> current, bool force = false)
    {
        List<TeammateDebuffSummary> visible = FilterDebuffs(current, (id, power) => active.Keys.Contains((id, power)));
        if (visible.Count == 0)
        {
            DismissActive();
            return;
        }

        var keys = GetKeys(visible);
        string? language = ShowMoreText.CurrentLanguage;
        if (force || !keys.SetEquals(active.Keys) || language != active.Language)
        {
            active.View.RenderRows(visible);
            _active = active with { Keys = keys, Language = language };
        }
    }

    private static List<TeammateDebuffSummary> FilterDebuffs(
        IEnumerable<TeammateDebuffSummary> teammates, Func<ulong, string, bool> include)
        => teammates.Select(teammate => teammate with
            {
                Debuffs = teammate.Debuffs.Where(debuff => include(teammate.Player.NetId, debuff.PowerId)).ToArray()
            })
            .Where(teammate => teammate.Debuffs.Count > 0)
            .ToList();

    private static HashSet<(ulong PlayerId, string PowerId)> GetKeys(IEnumerable<TeammateDebuffSummary> teammates)
        => teammates.SelectMany(teammate => teammate.Debuffs.Select(debuff => (teammate.Player.NetId, debuff.PowerId))).ToHashSet();
}
