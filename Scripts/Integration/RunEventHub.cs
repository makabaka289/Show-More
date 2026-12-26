using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Multiplayer.Game.PeerInput;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib;

namespace CardReminder.Scripts;

internal enum CombatLifecycleChange
{
    SetUp,
    Ended,
    TurnStarted
}

/// <summary>Owns one set of native event subscriptions for the active run scene.</summary>
public sealed partial class RunEventHub : Node
{
    internal static event Action<CombatState>? CombatStateChanged;
    internal static event Action<CombatLifecycleChange>? CombatLifecycleChanged;
    internal static event Action? TurnScopeChanged;
    internal static event Action<Player>? PlayerTurnReadinessChanged;
    internal static event Action<ulong>? PlayerConnectivityChanged;
    internal static event Action<ulong>? PlayerRejoined;
    internal static event Action<Player>? PlayerSynced;
    internal static event Action? RoomEntered;
    internal static event Action? HudOcclusionChanged;
    internal static event Action? ViewportResized;
    internal static event Action? LocaleChanged;
    internal static event Action<CardModel?>? LocalCardHovered;
    internal static event Action? TargetingBegan;

    private readonly List<(GodotObject Source, StringName Signal, Callable Callback)> _hudSignals = [];
    private readonly List<IDisposable> _lifecycleSubscriptions = [];
    private CombatManager? _combatManager;
    private ActiveScreenContext? _screenContext;
    private RunManager? _runManager;
    private RunLobby? _lobby;
    private HoveredModelTracker? _hoverTracker;
    private LocManager? _locale;
    private bool _hudObscuredOrHidden;

    public override void _Ready()
    {
        if (GetParent() is not NRun { GlobalUi: { } ui })
        {
            return;
        }

        _combatManager = CombatManager.Instance;
        _combatManager.StateTracker.CombatStateChanged += OnCombatStateChanged;
        _combatManager.CombatSetUp += OnCombatSetUp;
        _combatManager.CombatEnded += OnCombatEnded;
        _combatManager.TurnStarted += OnTurnStarted;
        _combatManager.PlayerEndedTurn += OnPlayerEndedTurn;
        _combatManager.PlayerUnendedTurn += OnPlayerUnendedTurn;

        _lifecycleSubscriptions.Add(RitsuLibFramework.SubscribeLifecycle<CombatStartingEvent>(static _ => NotifyTurnScopeChanged()));
        _lifecycleSubscriptions.Add(RitsuLibFramework.SubscribeLifecycle<CombatEndedEvent>(static _ => NotifyTurnScopeChanged()));
        _lifecycleSubscriptions.Add(RitsuLibFramework.SubscribeLifecycle<RunEndedEvent>(static _ => NotifyTurnScopeChanged()));
        _lifecycleSubscriptions.Add(RitsuLibFramework.SubscribeLifecycle<SideTurnStartedEvent>(static evt =>
        {
            if (evt.Side == CombatSide.Player)
            {
                NotifyTurnScopeChanged();
            }
        }));

        _runManager = RunManager.Instance;
        _runManager.RoomEntered += OnRoomEntered;
        PlayerSyncPatch.PlayerSynced += OnPlayerSynced;
        _lobby = _runManager.RunLobby;
        if (_lobby != null)
        {
            _lobby.RemotePlayerDisconnected += OnRemotePlayerDisconnected;
            _lobby.PlayerRejoined += OnPlayerRejoined;
            _hoverTracker = _runManager.HoveredModelTracker;
            _hoverTracker.HoverChanged += OnHoverChanged;
        }

        _screenContext = ActiveScreenContext.Instance;
        _screenContext.Updated += OnScreenChanged;
        _locale = LocManager.Instance;
        _locale?.SubscribeToLocaleChange(OnLocaleChanged);

        Callable screenChanged = Callable.From(OnScreenChanged);
        ConnectHudSignal(ui.MapScreen, NMapScreen.SignalName.Opened, screenChanged);
        ConnectHudSignal(ui.MapScreen, NMapScreen.SignalName.Closed, screenChanged);
        ConnectHudSignal(ui.CapstoneContainer, NCapstoneContainer.SignalName.Changed, screenChanged);
        ConnectHudSignal(ui.Overlays, NOverlayStack.SignalName.Changed, screenChanged);
        ConnectHudSignal(ui.TargetManager, NTargetManager.SignalName.TargetingBegan,
            Callable.From(static () => TargetingBegan?.Invoke()));

        Callable visibilityChanged = Callable.From(OnHudTransformChanged);
        ConnectHudSignal(ui.MultiplayerPlayerContainer, CanvasItem.SignalName.VisibilityChanged, visibilityChanged);
        ConnectHudSignal(ui.MultiplayerPlayerContainer, CanvasItem.SignalName.ItemRectChanged, visibilityChanged);
        ConnectHudSignal(GetViewport(), Viewport.SignalName.SizeChanged,
            Callable.From(static () => ViewportResized?.Invoke()));
        OnScreenChanged();
    }

    public override void _ExitTree()
    {
        if (_combatManager != null)
        {
            _combatManager.StateTracker.CombatStateChanged -= OnCombatStateChanged;
            _combatManager.CombatSetUp -= OnCombatSetUp;
            _combatManager.CombatEnded -= OnCombatEnded;
            _combatManager.TurnStarted -= OnTurnStarted;
            _combatManager.PlayerEndedTurn -= OnPlayerEndedTurn;
            _combatManager.PlayerUnendedTurn -= OnPlayerUnendedTurn;
            _combatManager = null;
        }

        if (_hoverTracker != null)
        {
            _hoverTracker.HoverChanged -= OnHoverChanged;
            _hoverTracker = null;
        }

        if (_runManager != null)
        {
            _runManager.RoomEntered -= OnRoomEntered;
            PlayerSyncPatch.PlayerSynced -= OnPlayerSynced;
            _runManager = null;
        }

        if (_lobby != null)
        {
            _lobby.RemotePlayerDisconnected -= OnRemotePlayerDisconnected;
            _lobby.PlayerRejoined -= OnPlayerRejoined;
            _lobby = null;
        }

        if (_screenContext != null)
        {
            _screenContext.Updated -= OnScreenChanged;
            _screenContext = null;
        }

        _locale?.UnsubscribeToLocaleChange(OnLocaleChanged);
        _locale = null;

        foreach (var (source, signal, callback) in _hudSignals)
        {
            if (GodotObject.IsInstanceValid(source) && source.IsConnected(signal, callback))
            {
                source.Disconnect(signal, callback);
            }
        }
        _hudSignals.Clear();

        foreach (IDisposable subscription in _lifecycleSubscriptions)
        {
            subscription.Dispose();
        }
        _lifecycleSubscriptions.Clear();

        NotifyTurnScopeChanged();
        base._ExitTree();
    }

    private void ConnectHudSignal(GodotObject? source, StringName signal, Callable callback)
    {
        if (source != null && GodotObject.IsInstanceValid(source) && source.Connect(signal, callback) == Error.Ok)
        {
            _hudSignals.Add((source, signal, callback));
        }
    }

    private static void OnCombatStateChanged(CombatState state) => CombatStateChanged?.Invoke(state);

    private static void OnCombatSetUp(CombatState _) => CombatLifecycleChanged?.Invoke(CombatLifecycleChange.SetUp);

    private static void OnCombatEnded(CombatRoom _) => CombatLifecycleChanged?.Invoke(CombatLifecycleChange.Ended);

    private static void OnTurnStarted(CombatState _) => CombatLifecycleChanged?.Invoke(CombatLifecycleChange.TurnStarted);

    private static void NotifyTurnScopeChanged() => TurnScopeChanged?.Invoke();

    private static void OnPlayerEndedTurn(Player player, bool _) => PlayerTurnReadinessChanged?.Invoke(player);

    private static void OnPlayerUnendedTurn(Player player) => PlayerTurnReadinessChanged?.Invoke(player);

    private static void OnRemotePlayerDisconnected(ulong playerId) => PlayerConnectivityChanged?.Invoke(playerId);

    private static void OnPlayerRejoined(RunLobbyPlayer player)
    {
        PlayerRejoined?.Invoke(player.id);
        PlayerConnectivityChanged?.Invoke(player.id);
    }

    private static void OnPlayerSynced(Player player) => PlayerSynced?.Invoke(player);

    private static void OnRoomEntered() => RoomEntered?.Invoke();

    private static void OnLocaleChanged() => LocaleChanged?.Invoke();

    private void OnHoverChanged(ulong playerId)
    {
        if (playerId == _runManager?.NetService.NetId)
        {
            LocalCardHovered?.Invoke(_hoverTracker?.GetHoveredModel(playerId) as CardModel);
        }
    }

    private void OnScreenChanged()
    {
        _hudObscuredOrHidden = MultiplayerHudGuard.IsHudObscuredOrHidden(includeReminder: false);
        HudOcclusionChanged?.Invoke();
    }

    private void OnHudTransformChanged()
    {
        bool obscuredOrHidden = MultiplayerHudGuard.IsHudObscuredOrHidden(includeReminder: false);
        if (obscuredOrHidden != _hudObscuredOrHidden)
        {
            _hudObscuredOrHidden = obscuredOrHidden;
            HudOcclusionChanged?.Invoke();
        }
    }
}
