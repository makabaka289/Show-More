using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace CardReminder.Scripts;

/// <summary>Alt + right-click drafts a plan. Only releasing Alt commits it.</summary>
public sealed partial class ManualMarkOverlay : Control
{
    private const double Lifetime = 10;
    private static ManualMarkOverlay? _picker;
    private static ManualMarkOverlay? _display;
    internal static bool IsPicking => _picker != null;
    internal static bool HasMark => IsPicking || _display?.IsShowing == true;
    internal static bool BannerActive => _display != null;
    internal static event Action? PickingStarted;
    internal static event Action? BannerChanged;

    private readonly ManualMarkService _service = new();
    private ManualMarkSteps<AbstractModel>? _steps;
    private readonly ManualMarkBanner _banner = new();
    private readonly ManualMarkGuide _guide = new();
    private bool _guideSeen;
    private AbstractModel? _guideCandidate;
    private Tween? _guideDelay;
    private ManualMarkMotion _motion;
    private MarkDisplayItem? _firstDisplay;
    private MarkDisplayItem? _secondDisplay;
    private MarkDisplayTarget? _targetDisplay;
    private Creature? _hoveredEnemy;
    private string _sender = "";
    private Vector2 _pointer;
    private bool _consumeRightRelease;
    private bool _consumeEscapeRelease;
    private bool _validationQueued;
    private int _sent;
    private IReadOnlyList<MarkPeer> _audience = [];
    private Tween? _audienceRefresh;
    private Tween? _timeout;
    private Tween? _pulse;
    private ulong _presentedAt;

    internal AbstractModel? First => _steps?.First;
    internal AbstractModel? Second => _steps?.Second;
    internal Creature? Target { get; private set; }
    internal bool IsSelecting => ReferenceEquals(_picker, this);
    internal int CompletedSteps => _steps?.Completed ?? 0;
    internal bool IsShowing => _steps != null && !IsSelecting;
    internal ulong SenderId { get; private set; }

#if CARDREMINDER_TEST
    internal bool GuideVisible => _guide.IsVisibleInTree();
    internal IReadOnlyList<MarkPeer> DraftPeers => _audience;
    internal bool EnemyLockActive => _motion.EnemyLock(Time.GetTicksMsec()) < 1;
    internal bool ConnectorSweepActive => _motion.Sweep(Time.GetTicksMsec()) < 1;
    internal bool HandoffActive => _motion.Handoff(Time.GetTicksMsec()) < 1;

    internal void ReloadGuideStateForTest(bool? seen = null)
    {
        StopGuide();
        _guideSeen = seen ?? CardReminderSettings.ManualMarkGuideSeen;
    }
#endif

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        ZAsRelative = false;
        ZIndex = 235;
        AddChild(_banner);
        AddChild(_guide);
        _guideSeen = CardReminderSettings.ManualMarkGuideSeen;
        _guide.VisibilityChanged += OnGuideVisibilityChanged;
        RunEventHub.ManualMarkReceived += Receive;
        RunEventHub.ComboPeersChanged += OnPeersChanged;
        RunEventHub.ItemUseStarted += OnUseStarted;
        RunEventHub.ItemUsed += OnUsed;
        RunEventHub.CombatStateChanged += OnCombatChanged;
        RunEventHub.PlayerConnectivityChanged += OnConnectivityChanged;
        RunEventHub.TurnScopeChanged += Clear;
        RunEventHub.RoomEntered += Clear;
        RunEventHub.HudOcclusionChanged += OnOcclusion;
        RunEventHub.TargetingBegan += CancelSelection;
        RunEventHub.WindowFocusLost += OnFocusLost;
        RunEventHub.LocaleChanged += UpdateBanner;
        RunEventHub.LocaleChanged += _guide.RefreshLocale;
        ReminderCoordinator.Instance.OverlayVisibilityChanged += OnOcclusion;
    }

    public override void _ExitTree()
    {
        RunEventHub.ManualMarkReceived -= Receive;
        RunEventHub.ComboPeersChanged -= OnPeersChanged;
        RunEventHub.ItemUseStarted -= OnUseStarted;
        RunEventHub.ItemUsed -= OnUsed;
        RunEventHub.CombatStateChanged -= OnCombatChanged;
        RunEventHub.PlayerConnectivityChanged -= OnConnectivityChanged;
        RunEventHub.TurnScopeChanged -= Clear;
        RunEventHub.RoomEntered -= Clear;
        RunEventHub.HudOcclusionChanged -= OnOcclusion;
        RunEventHub.TargetingBegan -= CancelSelection;
        RunEventHub.WindowFocusLost -= OnFocusLost;
        RunEventHub.LocaleChanged -= UpdateBanner;
        RunEventHub.LocaleChanged -= _guide.RefreshLocale;
        ReminderCoordinator.Instance.OverlayVisibilityChanged -= OnOcclusion;
        _guide.VisibilityChanged -= OnGuideVisibilityChanged;
        _guideDelay?.Kill();
        _audienceRefresh?.Kill();
        _timeout?.Kill();
        _pulse?.Kill();
        if (IsSelecting) _picker = null;
        SetBannerActive(false);
        base._ExitTree();
    }

    private static bool CanSelect()
        => RunEventHub.CurrentCombat is { CurrentSide: CombatSide.Player, Players.Count: > 1 } combat
            && LocalContext.GetMe(combat) is { Creature.IsAlive: true } me
            && CombatManager.Instance.IsInProgress && CombatManager.Instance.IsPartOfPlayerTurn(me)
            && !CombatManager.Instance.IsPlayerReadyToEndTurn(me)
            && NPlayerHand.Instance is { CurrentMode: NPlayerHand.Mode.Play, InCardPlay: false }
            && NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection != true
            && !MultiplayerHudGuard.IsHudObscuredOrHidden();

    public override void _Input(InputEvent input)
    {
        if (input is InputEventKey key && !key.Echo)
        {
            if (key.Keycode == Key.Alt || key.PhysicalKeycode == Key.Alt)
            {
                // Alt alone (including Alt+Tab) must not replace a plan already in progress.
                if (key.Pressed && !IsSelecting && !IsShowing && CanSelect()) BeginSelection(GetGlobalMousePosition());
                else if (!key.Pressed && IsSelecting) Commit();
            }
            else if (key.Keycode == Key.Escape && (IsSelecting || _consumeEscapeRelease))
            {
                GetViewport().SetInputAsHandled();
                _consumeEscapeRelease = key.Pressed;
                CancelSelection();
            }
            return;
        }

        if (input is InputEventMouseMotion motion)
        {
            if (!IsSelecting)
            {
                if (!_guideSeen && !IsShowing) TrackGuideHover(motion);
                return;
            }
            _pointer = GetCanvasTransform().AffineInverse() * motion.Position;
            _hoveredEnemy = First is { } source && ManualMarkService.SupportsEnemyTarget(source)
                && HitTest(_pointer) == null ? VanillaMarkAdapter.HitTestEnemy(_pointer) : null;
            QueueRedraw();
            return;
        }
        if (input is not InputEventMouseButton mouse || mouse.ButtonIndex != MouseButton.Right) return;
        if (!mouse.Pressed)
        {
            if (_consumeRightRelease) GetViewport().SetInputAsHandled();
            _consumeRightRelease = false;
            return;
        }
        if (!mouse.AltPressed || !CanSelect()) return;
        GetViewport().SetInputAsHandled();
        _consumeRightRelease = true;
        _pointer = GetCanvasTransform().AffineInverse() * mouse.Position;
        if (!IsSelecting) BeginSelection(_pointer);
        var item = HitTest(_pointer);
        _hoveredEnemy = null;
        if (item != null && ManualMarkService.IsHeld(item))
        {
            Target = null;
            _steps = _steps?.Pick(item) ?? new ManualMarkSteps<AbstractModel>(item);
            _motion.Pick(Time.GetTicksMsec(), Second == null ? 1 : 2);
            // Someone who already knows the shortcut needn't see a tutorial later.
            RememberGuide();
        }
        else if (item == null && First is { } source && VanillaMarkAdapter.HitTestEnemy(_pointer) is { } enemy
            && ManualMarkService.CanTarget(source, enemy))
        {
            // An enemy is the destination of a single play, never another item to be played.
            Target = enemy;
            _steps = new ManualMarkSteps<AbstractModel>(source);
            _motion.LockEnemy(Time.GetTicksMsec());
        }
        else
        {
            CancelSelection();
            return;
        }
        SnapshotItems();
        UpdateBanner();
        QueueRedraw();
    }

    private void TrackGuideHover(InputEventMouseMotion motion)
    {
        _pointer = GetCanvasTransform().AffineInverse() * motion.Position;
        var item = !motion.AltPressed && motion.ButtonMask == 0
            && RunEventHub.CurrentCombat is { CurrentSide: CombatSide.Player, Players.Count: > 1 }
            ? HitTest(_pointer) : null;
        if (ReferenceEquals(item, _guideCandidate)) return;
        StopGuide();
        if (item == null || !CanSelect()) return;
        _guideCandidate = item;
        _guideDelay = CreateTween().SetIgnoreTimeScale();
        _guideDelay.TweenInterval(0.5);
        _guideDelay.TweenCallback(Callable.From(ShowGuideIfStillHovered));
    }

    private void ShowGuideIfStillHovered()
    {
        var candidate = _guideCandidate;
        _guideDelay = null;
        _guideCandidate = null;
        if (_guideSeen || candidate == null || ComboOrderGuide.IsTeaching || IsSelecting || IsShowing || !IsVisibleInTree()
            || !CanSelect() || !ReferenceEquals(HitTest(_pointer), candidate)
            || !ManualMarkService.IsHeld(candidate)) return;
        _guide.Start(!_service.Audience(candidate, null, null, out _).Any(p => p.CanReceive));
        RememberGuide();
    }

    private void RememberGuide()
    {
        if (_guideSeen) return;
        _guideSeen = true;
        CardReminderSettings.MarkGuideSeen();
    }

    private void StopGuide()
    {
        _guideDelay?.Kill();
        _guideDelay = null;
        _guideCandidate = null;
        if (_guide.Visible) _guide.Stop();
    }

    private void OnGuideVisibilityChanged() => SetBannerActive(_guide.IsVisibleInTree() || _banner.Visible);

    private void BeginSelection(Vector2 point)
    {
        Clear();
        _picker = this;
        _pointer = point;
        PickingStarted?.Invoke();
        UpdateBanner();
        AnimateMarkers();
    }

    private void Commit()
    {
        if (_steps == null || !CanSelect() || !StillPossible()
            || LocalContext.NetId is not { } id)
        {
            Clear();
            return;
        }
        _picker = null;
        _hoveredEnemy = null;
        SenderId = id;
        _sent = _service.Send(_steps.First, _steps.Second, Target);
        Present(received: false);
    }

    private void Receive(ulong sender, byte[] payload)
    {
        if (IsSelecting || MultiplayerHudGuard.IsHudObscuredOrHidden()) return;
        if (_service.TryReceive(sender, payload) is not { } mark) return;
        StopGuide();
        _steps = new ManualMarkSteps<AbstractModel>(mark.First, mark.Second);
        Target = mark.Target;
        SenderId = sender;
        _sender = MarkDisplayItem.ShortName(mark.Sender);
        SnapshotItems();
        Present(received: true);
    }

    private void SnapshotItems()
    {
        _firstDisplay = First is { } first ? MarkDisplayItem.Create(first) : null;
        _secondDisplay = Second is { } second ? MarkDisplayItem.Create(second) : null;
        _targetDisplay = Target != null && First != null
            ? MarkDisplayTarget.Create(Target, ManualMarkService.AffectsAllEnemies(First)) : null;
    }

    private void Present(bool received)
    {
        _presentedAt = Time.GetTicksMsec();
        _motion.Present(_presentedAt, received, _sent, Target != null, Second != null);
        RestartTimeout(Lifetime);
        UpdateBanner();
        AnimateMarkers();
    }

    private void AnimateMarkers()
    {
        // Redraw only the transient markers as animated hand holders move. All decisions
        // about playing, discarding and completing steps come from the run event hub.
        _pulse?.Kill();
        _pulse = CreateTween().SetIgnoreTimeScale().SetLoops();
        _pulse.TweenInterval(1.0 / 30);
        _pulse.TweenCallback(Callable.From(QueueRedraw));
        QueueRedraw();
    }

    private void RestartTimeout(double seconds)
    {
        _timeout?.Kill();
        _timeout = CreateTween().SetIgnoreTimeScale();
        _timeout.TweenInterval(seconds);
        _timeout.TweenCallback(Callable.From(Clear));
    }

    private void OnUseStarted(AbstractModel item)
    {
        if ((_guideDelay != null || _guide.Visible) && ManualMarkService.OwnerOf(item)?.NetId == LocalContext.NetId)
            StopGuide();
        if (IsShowing) _steps!.BeginUse(item);
    }

    private void OnUsed(AbstractModel item, Creature? actualTarget)
    {
        if (!IsShowing) return;
        bool correct = Target == null || ReferenceEquals(Target, actualTarget)
            || (_targetDisplay?.AllEnemies == true && actualTarget == null);
        switch (_steps!.Used(item, correct))
        {
            case MarkChange.Invalidated:
                Clear();
                break;
            case MarkChange.Advanced:
                _motion.Advance(Time.GetTicksMsec(), _secondDisplay!.OwnerId == LocalContext.NetId);
                RestartTimeout(Lifetime);
                UpdateBanner();
                QueueRedraw();
                break;
            case MarkChange.Completed:
                _motion = default;
                RestartTimeout(0.95);
                UpdateBanner();
                QueueRedraw();
                break;
        }
    }

    private bool StillPossible()
    {
        if (_steps == null || !_steps.StillPossible(ManualMarkService.IsHeld)) return false;
        // A killing blow can remove the enemy before the game's post-use event fires.
        return Target == null || _steps.InUse || _steps.Current == null
            || ManualMarkService.CanTarget(_steps.First, Target);
    }

    private void OnCombatChanged(CombatState combat)
    {
        if ((_guideDelay != null || _guide.Visible) && !CanSelect()) StopGuide();
        if (_steps == null || _validationQueued) return;
        _validationQueued = true;
        Callable.From(() =>
        {
            _validationQueued = false;
            if (GodotObject.IsInstanceValid(this) && IsInsideTree() && _steps != null
                && !StillPossible()) Clear();
        }).CallDeferred();
    }

    private void OnConnectivityChanged(ulong peer)
    {
        if (peer == SenderId || peer == _firstDisplay?.OwnerId || peer == _secondDisplay?.OwnerId) Clear();
        else OnPeersChanged();
    }

    private void OnPeersChanged()
    {
        if (IsSelecting) UpdateBanner();
    }

    private void OnFocusLost()
    {
        _consumeRightRelease = _consumeEscapeRelease = false;
        CancelSelection();
    }

    private void OnOcclusion()
    {
        bool hidden = MultiplayerHudGuard.IsHudObscuredOrHidden();
        if (hidden) CancelSelection();
        Visible = !hidden;
    }

    private void CancelSelection()
    {
        if (IsSelecting) Clear();
        else StopGuide();
    }

    private void Clear()
    {
        StopGuide();
        _motion = default;
        if (IsSelecting) _picker = null;
        _steps = null;
        _firstDisplay = _secondDisplay = null;
        Target = _hoveredEnemy = null;
        _targetDisplay = null;
        SenderId = 0;
        _sender = "";
        _sent = 0;
        _audienceRefresh?.Kill();
        _audienceRefresh = null;
        _audience = [];
        _timeout?.Kill();
        _timeout = null;
        _pulse?.Kill();
        _pulse = null;
        _banner.Hide();
        SetBannerActive(false);
        QueueRedraw();
    }

    private void SetBannerActive(bool active)
    {
        if (active == ReferenceEquals(_display, this)) return;
        _display = active ? this : null;
        BannerChanged?.Invoke();
    }

    private void UpdateBanner()
    {
        if (!IsSelecting && _steps == null) return;
        _audienceRefresh?.Kill();
        _audienceRefresh = null;
        _audience = [];
        if (IsSelecting)
        {
            _audience = _service.Audience(First, Second, Target, out long wait);
            if (wait > 0)
            {
                _audienceRefresh = CreateTween().SetIgnoreTimeScale();
                _audienceRefresh.TweenInterval((wait + 25) / 1000.0);
                _audienceRefresh.TweenCallback(Callable.From(OnPeersChanged));
            }
        }
        _banner.Present(Heading(), _firstDisplay, _secondDisplay, _targetDisplay, CompletedSteps, IsSelecting, _audience);
        QueueRedraw();
        SetBannerActive(true);
    }

    private string Heading()
    {
        if (IsSelecting)
        {
            if (Target != null) return ShowMoreText.Get("mark_enemy_ready");
            if (First != null && Second == null && ManualMarkService.SupportsEnemyTarget(First))
                return ShowMoreText.Get("mark_enemy_more");
            return ShowMoreText.Get(First == null ? "mark_hint" : Second == null ? "mark_more" : "mark_ready");
        }
        if (_steps!.Current == null)
            return ShowMoreText.Get(Second == null ? "mark_used" : "mark_complete");
        if (CompletedSteps > 0)
            return _secondDisplay!.OwnerId == LocalContext.NetId
                ? ShowMoreText.Get("mark_your_turn") : string.Format(ShowMoreText.Get("mark_next"), _secondDisplay.Owner);
        if (SenderId == LocalContext.NetId)
            return ShowMoreText.Get(_sent > 0 ? "mark_sent" : _sent < 0 ? "mark_limited" : "mark_local");

        bool localFirst = _firstDisplay!.OwnerId == LocalContext.NetId;
        if (Target != null)
            return string.Format(ShowMoreText.Get(localFirst ? "mark_enemy_request" : "mark_enemy_intent"), _sender);
        string key = (Second != null, localFirst, _firstDisplay.Potion) switch
        {
            (true, true, _) => "mark_request",
            (true, false, _) => "mark_intent",
            (false, true, false) => "mark_request_card",
            (false, true, true) => "mark_request_potion",
            (false, false, false) => "mark_intent_card",
            (false, false, true) => "mark_intent_potion"
        };
        return string.Format(ShowMoreText.Get(key), _sender);
    }
}
