using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;

namespace CardReminder.Scripts;

/// <summary>Mounts and updates the mod's resource bar and hand tray for one player.</summary>
public sealed partial class TeammatePlayerStateAttachment : Node
{
    public const string AttachmentId = "teammate_player_state_ui";
    public const string AttachmentNodeName = "CardReminderPlayerStateAttachment";

    private const float CardTrayGapRight = 14f;
    private TeammateResourceBar? _resourceBar;
    private TeammateCardTray? _cardTray;
    private PlayerCombatState? _subscribedCombatState;
    private Tween? _trayPosTween;
    private bool _showCards;
    private float _effectiveCardScale;

    internal Player? Player { get; private set; }
    internal TeammateResourceBar? ResourceBar => _resourceBar;
    internal TeammateCardTray? CardTray => _cardTray;
    internal VanillaPlayerStateAdapter? Vanilla { get; private set; }
    public float HeaderHeight => Vanilla?.HeaderHeight ?? 64f;

    public void Bind(NMultiplayerPlayerState playerState)
    {
        if (Vanilla?.Matches(playerState) == true)
        {
            QueueRefresh();
            return;
        }

        Unbind();
        Vanilla = new VanillaPlayerStateAdapter(playerState);
        Player = playerState.Player;
        if (Player is { } player && !LocalContext.IsMe(player))
        {
            MountResourceBar(Vanilla, player);
        }
        MountCardTray(Vanilla);

        RunEventHub.CombatLifecycleChanged += OnCombatLifecycleChanged;
        RunEventHub.CombatStateChanged += OnCombatStateChanged;
        RunEventHub.PlayerTurnReadinessChanged += OnPlayerTurnReadyChanged;
        RunEventHub.PlayerConnectivityChanged += OnPlayerConnectivityChanged;
        CardReminderSettings.SettingsAreaChanged += OnSettingsAreaChanged;
        if (CombatManager.Instance.IsInProgress)
        {
            BindCombatState();
        }

        TeammateHudCoordinator.Register(this);
    }

    public override void _ExitTree()
    {
        Unbind();
        base._ExitTree();
    }

    private void MountResourceBar(VanillaPlayerStateAdapter vanilla, Player player)
    {
        var bar = new TeammateResourceBar { Name = "CardReminderResourceBar" };
        _resourceBar = bar;
        bar.LayoutWidthChanged += OnResourceBarWidthChanged;
        bar.Resized += OnResourceBarWidthChanged;
        vanilla.Mount(bar);
        vanilla.WatchHeaderResize(OnHeaderResized);
        bar.Bind(player);
        PositionResourceBar();
    }

    private void MountCardTray(VanillaPlayerStateAdapter vanilla)
    {
        var tray = new TeammateCardTray { Name = "CardReminderCardTray", Visible = false, ZIndex = 0 };
        _cardTray = tray;
        tray.TrayHeightChanged += OnTrayHeightChanged;
        tray.AnyCardHoverChanged += OnAnyCardHoverChanged;
        vanilla.Mount(tray);
        PositionCardTray();
    }

    private void Unbind()
    {
        if (Vanilla == null)
        {
            return;
        }

        TeammateHudCoordinator.Unregister(this);
        RunEventHub.CombatLifecycleChanged -= OnCombatLifecycleChanged;
        RunEventHub.CombatStateChanged -= OnCombatStateChanged;
        RunEventHub.PlayerTurnReadinessChanged -= OnPlayerTurnReadyChanged;
        RunEventHub.PlayerConnectivityChanged -= OnPlayerConnectivityChanged;
        CardReminderSettings.SettingsAreaChanged -= OnSettingsAreaChanged;
        UnbindCombatState();
        _trayPosTween?.Kill();
        _trayPosTween = null;

        if (_resourceBar is { } bar && GodotObject.IsInstanceValid(bar))
        {
            bar.LayoutWidthChanged -= OnResourceBarWidthChanged;
            bar.Resized -= OnResourceBarWidthChanged;
            bar.QueueFree();
        }
        _resourceBar = null;
        if (_cardTray is { } tray && GodotObject.IsInstanceValid(tray))
        {
            tray.TrayHeightChanged -= OnTrayHeightChanged;
            tray.AnyCardHoverChanged -= OnAnyCardHoverChanged;
            tray.QueueFree();
        }
        _cardTray = null;

        Vanilla.Dispose();
        Vanilla = null;
        Player = null;
        _showCards = false;
    }

    private void BindCombatState()
    {
        PlayerCombatState? state = Player?.PlayerCombatState;
        if (ReferenceEquals(state, _subscribedCombatState))
        {
            return;
        }

        UnbindCombatState();
        if (state == null)
        {
            return;
        }

        _subscribedCombatState = state;
        state.Hand.CardAdded += OnHandCardChanged;
        state.Hand.CardRemoved += OnHandCardChanged;
        state.Hand.ContentsChanged += QueueRefresh;
        state.EnergyChanged += OnResourceChanged;
        state.StarsChanged += OnResourceChanged;
    }

    private void UnbindCombatState()
    {
        if (_subscribedCombatState is not { } state)
        {
            return;
        }

        state.Hand.CardAdded -= OnHandCardChanged;
        state.Hand.CardRemoved -= OnHandCardChanged;
        state.Hand.ContentsChanged -= QueueRefresh;
        state.EnergyChanged -= OnResourceChanged;
        state.StarsChanged -= OnResourceChanged;
        _subscribedCombatState = null;
    }

    private void OnCombatLifecycleChanged(CombatLifecycleChange change)
    {
        if (change == CombatLifecycleChange.SetUp)
        {
            BindCombatState();
        }
        else if (change == CombatLifecycleChange.Ended)
        {
            UnbindCombatState();
        }

        QueueRefresh();
    }

    private void OnCombatStateChanged(CombatState _)
    {
        if (_subscribedCombatState == null && CombatManager.Instance.IsInProgress)
        {
            BindCombatState();
        }

        QueueRefresh();
    }

    private void OnPlayerTurnReadyChanged(Player player)
    {
        if (player == Player)
        {
            QueueRefresh();
        }
    }

    private void OnPlayerConnectivityChanged(ulong playerId)
    {
        if (Player?.NetId == playerId)
        {
            QueueRefresh();
        }
    }

    private void OnSettingsAreaChanged(CardReminderSettings.SettingsArea area)
    {
        if ((area & (CardReminderSettings.SettingsArea.Display | CardReminderSettings.SettingsArea.Scale)) != 0)
        {
            QueueRefresh();
        }
    }

    private void OnHandCardChanged(CardModel _) => QueueRefresh();

    private void OnResourceChanged(int _, int __) => QueueRefresh();

    private void QueueRefresh() => TeammateHudCoordinator.QueueRefresh(this);

    internal void SetOccluded(bool obscured)
    {
        if (IsInsideTree())
        {
            _cardTray?.SetObscured(obscured);
            _resourceBar?.SetInteractable(!obscured);
        }
    }

    internal void Refresh(bool showCards, float effectiveScale, CombatSynergyContext combatContext)
    {
        if (!IsInsideTree() || Vanilla is not { IsAttached: true } vanilla)
        {
            return;
        }

        _showCards = showCards;
        _effectiveCardScale = effectiveScale;
        if (showCards && _subscribedCombatState == null)
        {
            BindCombatState();
        }

        vanilla.RefreshHeaderHeight();
        PositionResourceBar();
        float? targetTrayGlobalX = PositionCardTray();
        _cardTray?.UpdateCards(Player, showCards, effectiveScale, combatContext, targetTrayGlobalX);
        ApplyPlayerStateHeight();
    }

    private void OnHeaderResized() => CallDeferred(nameof(RepositionHeaderAndTray));

    private void OnResourceBarWidthChanged()
    {
        RepositionHeaderAndTray();
        CallDeferred(nameof(RepositionHeaderAndTray));
    }

    private void RepositionHeaderAndTray()
    {
        if (!IsInsideTree())
        {
            return;
        }

        PositionResourceBar();
        if (PositionCardTray() is { } targetGlobalX)
        {
            _cardTray?.UpdateAvailableWidth(targetGlobalX);
        }
    }

    private void PositionResourceBar()
    {
        if (Vanilla is { IsAttached: true } vanilla && _resourceBar is { } bar && GodotObject.IsInstanceValid(bar))
        {
            Vector2 target = vanilla.ResolveResourceBarPosition(bar);
            if (!bar.Position.IsEqualApprox(target))
            {
                bar.Position = target;
            }
        }
    }

    private float? PositionCardTray()
    {
        if (Vanilla is not { IsAttached: true } vanilla || _cardTray is not { } tray || !GodotObject.IsInstanceValid(tray))
        {
            return null;
        }

        TeammateResourceBar? bar = GodotObject.IsInstanceValid(_resourceBar) ? _resourceBar : null;
        float targetX = vanilla.ResolvePlayerInfoRightEdge(bar, bar?.EstimateRequiredWidth() ?? 0f) + CardTrayGapRight;
        _trayPosTween?.Kill();
        if (tray.Visible && tray.Position.X > 10f && MathF.Abs(tray.Position.X - targetX) > 2f)
        {
            _trayPosTween = tray.CreateTween();
            _trayPosTween.TweenProperty(tray, "position:x", targetX, 0.18)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
        }
        else
        {
            tray.Position = new Vector2(targetX, 0f);
        }

        return vanilla.ToGlobalX(targetX);
    }

    private void OnTrayHeightChanged(float _) => ApplyPlayerStateHeight();

    private void OnAnyCardHoverChanged(bool hovered) => Vanilla?.SetRaised(hovered);

    private void ApplyPlayerStateHeight()
    {
        if (Vanilla is not { IsAttached: true } vanilla)
        {
            return;
        }

        float trayHeight = _cardTray?.CurrentTrayHeight ?? 0f;
        float singleRowHeight = NCard.defaultSize.Y * _effectiveCardScale + 4f;

        // Keep a single row of space even when the hand empties during combat.
        float height = _showCards
            ? Math.Max(vanilla.BaseMinimumHeight, Math.Max(HeaderHeight, Math.Max(singleRowHeight, trayHeight) + 2f))
            : vanilla.BaseMinimumHeight;
        vanilla.SetMinimumHeight(height);
    }

    public void ClampHitboxToHeader(NMultiplayerPlayerState playerState)
    {
        if (Vanilla is { } vanilla && vanilla.Matches(playerState))
        {
            vanilla.ClampHitboxToHeader();
        }
    }
}
