using System;
using System.Linq;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.ScreenContext;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace CardReminder.Scripts;

/// <summary>
/// Attached to each NMultiplayerPlayerState via RitsuLib's ModNodeAttachmentRegistry.
/// Adds Gold + Potion slots to the right of teammate Player IDs and places the live Hand Card tray
/// to the right of the player entry with smooth height stability across turns.
/// </summary>
public sealed partial class TeammatePlayerStateAttachment : Node
{
    public const string AttachmentId = "teammate_player_state_ui";
    public const string AttachmentNodeName = "CardReminderPlayerStateAttachment";

    private const float ResourceBarGapRight = 8f;
    private const float CardTrayGapRight = 14f;
    private const float MinCardScale = 0.18f;

    private NMultiplayerPlayerState? _playerState;
    private Player? _player;
    private NHealthBar? _healthBar;
    private HBoxContainer? _topContainer;
    private Control? _starContainer;
    private Control? _selectionReticle;

    private TeammateResourceBar? _resourceBar;
    private TeammateCardTray? _cardTray;

    private PlayerCombatState? _subscribedCombatState;
    private RunLobby? _subscribedLobby;
    private NMapScreen? _subscribedMapScreen;
    private NCapstoneContainer? _subscribedCapstone;
    private NOverlayStack? _subscribedOverlayStack;

    private Vector2 _baseMinSize;
    private float _headerHeight;
    private float _lockedResourceBarRightEdge;
    private bool _reserveStarSlot;
    private bool _subscribedTopContainerResized;
    private bool _subscribedResourceBarResized;
    private bool _refreshQueued;
    private bool _isCardHovered;
    private Tween? _trayPosTween;

    public float HeaderHeight => _headerHeight > 0f ? _headerHeight : 64f;

    public void Bind(NMultiplayerPlayerState playerState)
    {
        if (_playerState == playerState)
        {
            QueueRefresh();
            return;
        }

        CleanupSubscriptions();

        _playerState = playerState;
        _player = playerState.Player;
        _topContainer = playerState.GetNodeOrNull<HBoxContainer>("TopInfoContainer");
        _starContainer = playerState.GetNodeOrNull<Control>("%StarCountContainer")
            ?? _topContainer?.GetNodeOrNull<Control>("StarCountContainer");
        _healthBar = playerState.GetNodeOrNull<NHealthBar>("%HealthBar")
            ?? playerState.GetNodeOrNull<NHealthBar>("HealthBar");
        _selectionReticle = playerState.GetNodeOrNull<Control>("SelectionReticle")
            ?? playerState.GetNodeOrNull<Control>("%SelectionReticle");
        _lockedResourceBarRightEdge = 0f;
        _reserveStarSlot = _player?.Character is Regent
            || (_starContainer != null && GodotObject.IsInstanceValid(_starContainer) && _starContainer.Visible);

        _baseMinSize = playerState.CustomMinimumSize;
        if (_baseMinSize.Y < 24f)
        {
            _baseMinSize = new Vector2(_baseMinSize.X, 64f);
        }

        _headerHeight = ResolveHeaderHeight(playerState);

        SetupResourceBar();
        SetupCardTray();
        SubscribeGlobalEvents();

        if (CombatManager.Instance.IsInProgress)
        {
            BindCombatState();
        }

        SyncHudOcclusionState();
        QueueRefresh();
    }

    public override void _ExitTree()
    {
        CleanupSubscriptions();
        _trayPosTween?.Kill();

        if (_resourceBar != null && GodotObject.IsInstanceValid(_resourceBar))
        {
            _resourceBar.QueueFree();
        }
        _resourceBar = null;

        if (_cardTray != null && GodotObject.IsInstanceValid(_cardTray))
        {
            _cardTray.TrayHeightChanged -= OnTrayHeightChanged;
            _cardTray.AnyCardHoverChanged -= OnAnyCardHoverChanged;
            _cardTray.QueueFree();
        }
        _cardTray = null;

        if (_playerState != null && GodotObject.IsInstanceValid(_playerState))
        {
            _playerState.ZIndex = 0;
            _playerState.CustomMinimumSize = _baseMinSize;
        }

        base._ExitTree();
    }

    private void SetupResourceBar()
    {
        if (_playerState == null || _player == null)
        {
            return;
        }

        // Do not display gold/potions for the local player; only teammates
        if (LocalContext.IsMe(_player))
        {
            return;
        }

        _resourceBar = new TeammateResourceBar
        {
            Name = "CardReminderResourceBar"
        };
        _resourceBar.LayoutWidthChanged += OnResourceBarWidthChanged;
        _resourceBar.Resized += OnResourceBarWidthChanged;
        _subscribedResourceBarResized = true;

        // Place _resourceBar as a direct child of _playerState AFTER Hitbox and SelectionReticle
        // so vanilla UpdateSelectionReticleWidth() never stretches Hitbox over potions,
        // and potion icons always sit above Hitbox for mouse hover even when HealthBar is wider than PlayerName.
        _playerState.AddChild(_resourceBar);

        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer))
        {
            _topContainer.Resized += OnTopContainerResized;
            _subscribedTopContainerResized = true;
        }

        _resourceBar.Bind(_player);
        PositionResourceBar();
    }

    private void SetupCardTray()
    {
        if (_playerState == null)
        {
            return;
        }

        _cardTray = new TeammateCardTray
        {
            Name = "CardReminderCardTray",
            Visible = false,
            ZIndex = 0
        };
        _cardTray.TrayHeightChanged += OnTrayHeightChanged;
        _cardTray.AnyCardHoverChanged += OnAnyCardHoverChanged;

        // Add at the end of playerState so cards sit cleanly above Hitbox and receive hover reliably.
        _playerState.AddChild(_cardTray);
        PositionCardTray();
    }

    private void SubscribeGlobalEvents()
    {
        CombatManager.Instance.CombatSetUp += OnCombatSetUp;
        CombatManager.Instance.CombatEnded += OnCombatEnded;
        CombatManager.Instance.TurnStarted += OnTurnStarted;
        CombatManager.Instance.PlayerEndedTurn += OnPlayerTurnReadyChanged;
        CombatManager.Instance.PlayerUnendedTurn += OnPlayerTurnReadyChanged;
        CombatManager.Instance.StateTracker.CombatStateChanged += OnCombatStateChanged;
        CardReminderSettings.SettingsChanged += OnSettingsChanged;
        PlayCardDebuffReminder.OverlayVisibilityChanged += OnScreenOcclusionChanged;

        if (ActiveScreenContext.Instance != null)
        {
            ActiveScreenContext.Instance.Updated += OnScreenOcclusionChanged;
        }

        if (NMapScreen.Instance is { } mapScreen && GodotObject.IsInstanceValid(mapScreen))
        {
            _subscribedMapScreen = mapScreen;
            _subscribedMapScreen.Opened += OnScreenOcclusionChanged;
            _subscribedMapScreen.Closed += OnScreenOcclusionChanged;
        }

        if (NCapstoneContainer.Instance is { } capstone && GodotObject.IsInstanceValid(capstone))
        {
            _subscribedCapstone = capstone;
            _subscribedCapstone.Changed += OnScreenOcclusionChanged;
        }

        if (NOverlayStack.Instance is { } overlays && GodotObject.IsInstanceValid(overlays))
        {
            _subscribedOverlayStack = overlays;
            _subscribedOverlayStack.Changed += OnScreenOcclusionChanged;
        }

        if (RunManager.Instance?.RunLobby is { } lobby)
        {
            _subscribedLobby = lobby;
            _subscribedLobby.RemotePlayerDisconnected += OnRemotePlayerDisconnected;
            _subscribedLobby.PlayerRejoined += OnPlayerRejoined;
        }
    }

    private void CleanupSubscriptions()
    {
        CombatManager.Instance.CombatSetUp -= OnCombatSetUp;
        CombatManager.Instance.CombatEnded -= OnCombatEnded;
        CombatManager.Instance.TurnStarted -= OnTurnStarted;
        CombatManager.Instance.PlayerEndedTurn -= OnPlayerTurnReadyChanged;
        CombatManager.Instance.PlayerUnendedTurn -= OnPlayerTurnReadyChanged;
        CombatManager.Instance.StateTracker.CombatStateChanged -= OnCombatStateChanged;
        CardReminderSettings.SettingsChanged -= OnSettingsChanged;
        PlayCardDebuffReminder.OverlayVisibilityChanged -= OnScreenOcclusionChanged;

        if (ActiveScreenContext.Instance != null)
        {
            ActiveScreenContext.Instance.Updated -= OnScreenOcclusionChanged;
        }

        if (_subscribedMapScreen != null)
        {
            if (GodotObject.IsInstanceValid(_subscribedMapScreen))
            {
                _subscribedMapScreen.Opened -= OnScreenOcclusionChanged;
                _subscribedMapScreen.Closed -= OnScreenOcclusionChanged;
            }
            _subscribedMapScreen = null;
        }

        if (_subscribedCapstone != null)
        {
            if (GodotObject.IsInstanceValid(_subscribedCapstone))
            {
                _subscribedCapstone.Changed -= OnScreenOcclusionChanged;
            }
            _subscribedCapstone = null;
        }

        if (_subscribedOverlayStack != null)
        {
            if (GodotObject.IsInstanceValid(_subscribedOverlayStack))
            {
                _subscribedOverlayStack.Changed -= OnScreenOcclusionChanged;
            }
            _subscribedOverlayStack = null;
        }

        if (_subscribedLobby != null)
        {
            _subscribedLobby.RemotePlayerDisconnected -= OnRemotePlayerDisconnected;
            _subscribedLobby.PlayerRejoined -= OnPlayerRejoined;
            _subscribedLobby = null;
        }

        if (_subscribedTopContainerResized && _topContainer != null && GodotObject.IsInstanceValid(_topContainer))
        {
            _topContainer.Resized -= OnTopContainerResized;
        }
        _subscribedTopContainerResized = false;

        if (_subscribedResourceBarResized && _resourceBar != null && GodotObject.IsInstanceValid(_resourceBar))
        {
            _resourceBar.LayoutWidthChanged -= OnResourceBarWidthChanged;
            _resourceBar.Resized -= OnResourceBarWidthChanged;
        }
        _subscribedResourceBarResized = false;

        UnbindCombatState();
    }

    private void BindCombatState()
    {
        UnbindCombatState();

        PlayerCombatState? pcs = _player?.PlayerCombatState;
        if (pcs == null)
        {
            return;
        }

        _subscribedCombatState = pcs;
        pcs.Hand.CardAdded += OnHandCardChanged;
        pcs.Hand.CardRemoved += OnHandCardChanged;
        pcs.Hand.ContentsChanged += OnHandContentsChanged;
        pcs.EnergyChanged += OnResourceChanged;
        pcs.StarsChanged += OnResourceChanged;
    }

    private void UnbindCombatState()
    {
        if (_subscribedCombatState == null)
        {
            return;
        }

        _subscribedCombatState.Hand.CardAdded -= OnHandCardChanged;
        _subscribedCombatState.Hand.CardRemoved -= OnHandCardChanged;
        _subscribedCombatState.Hand.ContentsChanged -= OnHandContentsChanged;
        _subscribedCombatState.EnergyChanged -= OnResourceChanged;
        _subscribedCombatState.StarsChanged -= OnResourceChanged;
        _subscribedCombatState = null;
    }

    private void OnScreenOcclusionChanged()
    {
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }

        SyncHudOcclusionState();
        CallDeferred(nameof(SyncHudOcclusionState));
    }

    private void SyncHudOcclusionState()
    {
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }

        bool obscured = MultiplayerHudGuard.IsScreenObscuringHud();
        _cardTray?.SetObscured(obscured);
        _resourceBar?.SetInteractable(!obscured);
    }

    private void OnTopContainerResized()
    {
        if (GodotObject.IsInstanceValid(this) && IsInsideTree())
        {
            CallDeferred(nameof(RepositionHeaderAndTray));
        }
    }

    private void OnResourceBarWidthChanged()
    {
        if (GodotObject.IsInstanceValid(this) && IsInsideTree())
        {
            RepositionHeaderAndTray();
            CallDeferred(nameof(RepositionHeaderAndTray));
        }
    }

    private void RepositionHeaderAndTray()
    {
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }

        PositionResourceBar();
        float? targetGlobalX = PositionCardTray();
        if (targetGlobalX.HasValue)
        {
            _cardTray?.UpdateAvailableWidth(targetGlobalX.Value);
        }
    }

    private void OnRemotePlayerDisconnected(ulong playerId)
    {
        if (_player != null && _player.NetId == playerId)
        {
            QueueRefresh();
        }
    }

    private void OnPlayerRejoined(RunLobbyPlayer rejoined)
    {
        if (_player != null && _player.NetId == rejoined.id)
        {
            QueueRefresh();
        }
    }

    private void OnPlayerTurnReadyChanged(Player player)
    {
        if (player == _player)
        {
            QueueRefresh();
        }
    }

    private void OnPlayerTurnReadyChanged(Player player, bool _)
    {
        OnPlayerTurnReadyChanged(player);
    }

    private void OnCombatSetUp(CombatState _)
    {
        BindCombatState();
        QueueRefresh();
    }

    private void OnCombatEnded(CombatRoom _)
    {
        UnbindCombatState();
        QueueRefresh();
    }

    private void OnTurnStarted(CombatState _)
    {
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

    private void OnHandCardChanged(CardModel _)
    {
        QueueRefresh();
    }

    private void OnHandContentsChanged()
    {
        QueueRefresh();
    }

    private void OnResourceChanged(int _, int __)
    {
        QueueRefresh();
    }

    private void OnSettingsChanged()
    {
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }

        _resourceBar?.RefreshAll(animate: false);
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued || !GodotObject.IsInstanceValid(this) || !IsInsideTree())
        {
            return;
        }

        _refreshQueued = true;
        CallDeferred(nameof(PerformDeferredRefresh));
    }

    private void PerformDeferredRefresh()
    {
        _refreshQueued = false;

        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || _playerState == null || !GodotObject.IsInstanceValid(_playerState) || _player == null)
        {
            return;
        }

        SyncHudOcclusionState();

        bool shouldShowCards = ShouldShowCardsForPlayer(_player);
        if (shouldShowCards && _subscribedCombatState == null)
        {
            BindCombatState();
        }

        float measuredHeader = ResolveHeaderHeight(_playerState);
        if (measuredHeader > 30f)
        {
            _headerHeight = measuredHeader;
        }

        PositionResourceBar();
        float? targetTrayGlobalX = PositionCardTray();
        float effectiveScale = ComputeEffectiveCardScale();

        _cardTray?.UpdateCards(_player, shouldShowCards, effectiveScale, targetTrayGlobalX);
        ApplyPlayerStateHeight(shouldShowCards, effectiveScale);
    }

    private static bool ShouldShowCardsForPlayer(Player player)
    {
        if (!CombatManager.Instance.IsInProgress || !CardReminderSettings.ShowTeammateHandCards)
        {
            return false;
        }

        if (player.Creature != null && !player.Creature.IsAlive)
        {
            return false;
        }

        bool isLocalPlayer = LocalContext.IsMe(player);
        return !isLocalPlayer || CardReminderSettings.ShowOwnHandCards;
    }

    private void PositionResourceBar()
    {
        if (_resourceBar == null
            || !GodotObject.IsInstanceValid(_resourceBar)
            || _playerState == null
            || !GodotObject.IsInstanceValid(_playerState))
        {
            return;
        }

        float reservedTopRight = ResolveReservedTopRightEdge(_playerState);
        float barHeight = _resourceBar.GetCombinedMinimumSize().Y;
        if (!float.IsFinite(barHeight) || barHeight <= 0f)
        {
            barHeight = 30f;
        }

        float topPosY = 6f;
        float topHeight = 32f;
        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer))
        {
            topPosY = _topContainer.Position.Y;
            float minTopHeight = _topContainer.GetCombinedMinimumSize().Y;
            if (float.IsFinite(minTopHeight) && minTopHeight > topHeight)
            {
                topHeight = minTopHeight;
            }
        }

        float barY = topPosY + Math.Max(0f, (topHeight - barHeight) * 0.5f);
        Vector2 targetPos = new(MathF.Round(reservedTopRight + ResourceBarGapRight), MathF.Round(barY));
        if (!_resourceBar.Position.IsEqualApprox(targetPos))
        {
            _resourceBar.Position = targetPos;
        }
    }

    private float? PositionCardTray()
    {
        if (_cardTray == null
            || !GodotObject.IsInstanceValid(_cardTray)
            || _playerState == null
            || !GodotObject.IsInstanceValid(_playerState))
        {
            return null;
        }

        float rightEdge = ResolvePlayerInfoRightEdge(_playerState);
        float targetX = rightEdge + CardTrayGapRight;
        if (_cardTray.Visible && _cardTray.Position.X > 10f && MathF.Abs(_cardTray.Position.X - targetX) > 2f)
        {
            _trayPosTween?.Kill();
            _trayPosTween = _cardTray.CreateTween();
            _trayPosTween.TweenProperty(_cardTray, "position:x", targetX, 0.18)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
        }
        else
        {
            _trayPosTween?.Kill();
            _cardTray.Position = new Vector2(targetX, 0f);
        }

        return _playerState.GlobalPosition.X + targetX;
    }

    private float ComputeEffectiveCardScale()
    {
        float userScale = CardReminderSettings.CardScale;
        if (_playerState == null || !GodotObject.IsInstanceValid(_playerState) || !CombatManager.Instance.IsInProgress)
        {
            return userScale;
        }

        ICombatState? combatState = _player?.Creature?.CombatState;
        if (combatState == null || combatState.Players.Count <= 2)
        {
            return userScale;
        }

        int cardRows = 0;
        int compactRows = 0;
        foreach (Player p in combatState.Players)
        {
            if (ShouldShowCardsForPlayer(p))
            {
                cardRows++;
            }
            else
            {
                compactRows++;
            }
        }

        if (cardRows < 3)
        {
            return userScale;
        }

        NMultiplayerPlayerStateContainer? container = NRun.Instance?.GlobalUi?.MultiplayerPlayerContainer;
        if (container == null || !GodotObject.IsInstanceValid(container) || !container.IsInsideTree())
        {
            return userScale;
        }

        Rect2 visibleRect = container.GetCanvasTransform().AffineInverse() * container.GetViewportRect();
        float bottomSafeArea = Math.Max(230f, visibleRect.Size.Y * 0.235f);
        float containerTopY = Math.Max(visibleRect.Position.Y + 80f, container.GlobalPosition.Y);
        float availableHeight = visibleRect.End.Y - bottomSafeArea - containerTopY;

        int totalRows = cardRows + compactRows;
        float rowSeparation = _playerState.GetParent() is BoxContainer box
            ? box.GetThemeConstant("separation")
            : container.GetThemeConstant("separation");
        if (rowSeparation <= 0f)
        {
            rowSeparation = 8f;
        }

        float compactHeight = compactRows * Math.Max(64f, _baseMinSize.Y);
        float totalSeparations = Math.Max(0, totalRows - 1) * rowSeparation;
        float heightForCardRows = availableHeight - compactHeight - totalSeparations;
        if (heightForCardRows <= 0f)
        {
            return Math.Min(userScale, MinCardScale);
        }

        float maxRowHeight = heightForCardRows / cardRows;
        float maxScale = (maxRowHeight - 8f) / NCard.defaultSize.Y;
        return Math.Clamp(Math.Min(userScale, maxScale), MinCardScale, userScale);
    }

    private void OnTrayHeightChanged(float _)
    {
        if (_player == null)
        {
            return;
        }

        bool shouldShowCards = ShouldShowCardsForPlayer(_player);
        ApplyPlayerStateHeight(shouldShowCards, ComputeEffectiveCardScale());
    }

    private void ApplyPlayerStateHeight(bool inCombatWithCardsEnabled, float effectiveScale)
    {
        if (_playerState == null || !GodotObject.IsInstanceValid(_playerState))
        {
            return;
        }

        float trayHeight = _cardTray?.CurrentTrayHeight ?? 0f;
        float singleRowHeight = NCard.defaultSize.Y * effectiveScale + 4f;

        // Keep at least single-row height stable throughout combat so rows never jump when hand empties at turn end
        float desiredHeight = inCombatWithCardsEnabled
            ? Math.Max(_baseMinSize.Y, Math.Max(HeaderHeight, Math.Max(singleRowHeight, trayHeight) + 2f))
            : _baseMinSize.Y;

        Vector2 newMin = new(_baseMinSize.X, desiredHeight);
        if (!_playerState.CustomMinimumSize.IsEqualApprox(newMin))
        {
            _playerState.CustomMinimumSize = newMin;
        }

        ClampHitboxToHeader(_playerState);
    }

    public void ClampHitboxToHeader(NMultiplayerPlayerState playerState)
    {
        if (!GodotObject.IsInstanceValid(playerState) || !IsInsideTree())
        {
            return;
        }

        // Always enqueue unconditionally so this runs AFTER vanilla UpdateSelectionReticleWidth()'s queued SetDeferred calls.
        CallDeferred(nameof(ApplyClampedHitboxAndReticleDeferred));
    }

    private void ApplyClampedHitboxAndReticleDeferred()
    {
        if (_playerState == null || !GodotObject.IsInstanceValid(_playerState) || !_playerState.IsInsideTree())
        {
            return;
        }

        float headerHeight = HeaderHeight;
        float maxNativeWidth = ResolveNativeHeaderRightEdge(_playerState) + 6f;

        if (_playerState.Hitbox != null && GodotObject.IsInstanceValid(_playerState.Hitbox))
        {
            Vector2 hitboxSize = _playerState.Hitbox.Size;
            float targetWidth = hitboxSize.X > 1f
                ? Math.Min(hitboxSize.X, maxNativeWidth)
                : maxNativeWidth;
            _playerState.Hitbox.Size = new Vector2(targetWidth, headerHeight);
        }

        if (_selectionReticle != null && GodotObject.IsInstanceValid(_selectionReticle))
        {
            // Prevent anchor_bottom = 1.0 from stretching the reticle vertically across the card tray
            if (!Mathf.IsZeroApprox(_selectionReticle.AnchorBottom))
            {
                _selectionReticle.AnchorBottom = 0f;
            }
            _selectionReticle.OffsetTop = 0f;
            _selectionReticle.OffsetBottom = headerHeight;
            Vector2 reticleSize = _selectionReticle.Size;
            float targetReticleWidth = reticleSize.X > 1f
                ? Math.Min(reticleSize.X, maxNativeWidth + 6f)
                : maxNativeWidth;
            _selectionReticle.Size = new Vector2(targetReticleWidth, headerHeight);
        }
    }

    private void OnAnyCardHoverChanged(bool hovered)
    {
        _isCardHovered = hovered;
        if (_playerState != null && GodotObject.IsInstanceValid(_playerState))
        {
            _playerState.ZIndex = _isCardHovered ? 5 : 0;
        }
    }

    private float GetMaxAllowedRightEdge(NMultiplayerPlayerState playerState)
    {
        if (playerState.IsInsideTree())
        {
            Rect2 visibleRect = playerState.GetCanvasTransform().AffineInverse() * playerState.GetViewportRect();
            if (visibleRect.Size.X > 100f)
            {
                return Math.Max(640f, visibleRect.Size.X * 0.50f);
            }
        }

        return 840f;
    }

    /// <summary>
    /// Computes a deterministic, monotonically locked right edge for TopInfoContainer by reserving
    /// the full widths of native header icons (Nameplate, Energy, Card, optional Star, Spacers, Location)
    /// from GetCombinedMinimumSize() rather than transient child.Visible / child.Position.X states.
    /// This guarantees the Gold icon and Potions never shift horizontally at scene transitions
    /// (e.g. when LocationContainer fades out after 0.4s or Energy/Card containers toggle).
    /// </summary>
    private float ResolveReservedTopRightEdge(NMultiplayerPlayerState playerState)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge(playerState);

        if (_starContainer != null && GodotObject.IsInstanceValid(_starContainer) && _starContainer.Visible)
        {
            _reserveStarSlot = true;
        }

        float reservedRight = 150f;
        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer) && _topContainer.IsInsideTree())
        {
            float containerLocalX = _topContainer.Position.X;
            float separation = Math.Max(0f, _topContainer.GetThemeConstant("separation"));
            float totalWidth = 0f;
            int includedCount = 0;

            foreach (Control child in _topContainer.GetChildren().OfType<Control>())
            {
                if (ReferenceEquals(child, _resourceBar))
                {
                    continue;
                }

                string childName = child.Name;
                bool alwaysReserve = childName is "NameplateLabel"
                    or "Spacer1"
                    or "EnergyCountContainer"
                    or "CardCountContainer"
                    or "Spacer2"
                    or "LocationContainer";
                bool reserveStar = _reserveStarSlot && childName == "StarCountContainer";

                if (!alwaysReserve && !reserveStar && !child.Visible)
                {
                    continue;
                }

                float width = child.GetCombinedMinimumSize().X;
                if (!float.IsFinite(width) || width <= 0f)
                {
                    continue;
                }

                width = Math.Min(width, maxAllowedRight);

                if (includedCount > 0)
                {
                    totalWidth += separation;
                }

                totalWidth += width;
                includedCount++;
            }

            float right = containerLocalX + totalWidth;
            if (float.IsFinite(right))
            {
                reservedRight = Math.Clamp(right, 150f, maxAllowedRight);
            }
        }

        if (reservedRight > _lockedResourceBarRightEdge)
        {
            _lockedResourceBarRightEdge = reservedRight;
        }

        return _lockedResourceBarRightEdge > 0f ? _lockedResourceBarRightEdge : reservedRight;
    }

    private float ResolveNativeTopRightEdge(NMultiplayerPlayerState playerState)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge(playerState);
        float maxRight = 150f;

        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer) && _topContainer.IsInsideTree())
        {
            float containerLocalX = _topContainer.Position.X;
            float separation = Math.Max(0f, _topContainer.GetThemeConstant("separation"));
            float totalWidth = 0f;
            int visibleCount = 0;

            foreach (Control child in _topContainer.GetChildren().OfType<Control>())
            {
                if (!child.Visible || ReferenceEquals(child, _resourceBar))
                {
                    continue;
                }

                float width = child.GetCombinedMinimumSize().X;
                if (!float.IsFinite(width) || width <= 0f)
                {
                    continue;
                }

                width = Math.Min(width, maxAllowedRight);

                if (visibleCount > 0)
                {
                    totalWidth += separation;
                }

                totalWidth += width;
                visibleCount++;
            }

            float right = containerLocalX + totalWidth;
            if (float.IsFinite(right) && right > maxRight)
            {
                maxRight = Math.Min(right, maxAllowedRight);
            }
        }

        return maxRight;
    }

    private float ResolveNativeHeaderRightEdge(NMultiplayerPlayerState playerState)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge(playerState);
        float maxRight = Math.Max(190f, ResolveNativeTopRightEdge(playerState));

        Control? hpBarBox = _healthBar?.HpBarContainer ?? _healthBar;
        if (hpBarBox != null && GodotObject.IsInstanceValid(hpBarBox) && hpBarBox.IsInsideTree())
        {
            float hpWidth = hpBarBox.Size.X;
            if (float.IsFinite(hpWidth) && hpWidth > 0f)
            {
                float hpRight = hpBarBox.GlobalPosition.X - playerState.GlobalPosition.X + hpWidth;
                if (float.IsFinite(hpRight) && hpRight > maxRight)
                {
                    maxRight = Math.Min(hpRight, maxAllowedRight);
                }
            }
        }

        return maxRight;
    }

    private float ResolvePlayerInfoRightEdge(NMultiplayerPlayerState playerState)
    {
        float maxAllowedRight = GetMaxAllowedRightEdge(playerState);
        float maxRight = ResolveNativeHeaderRightEdge(playerState);

        if (_resourceBar != null && GodotObject.IsInstanceValid(_resourceBar) && _resourceBar.Visible)
        {
            float barRequiredWidth = _resourceBar.EstimateRequiredWidth();
            if (float.IsFinite(barRequiredWidth) && barRequiredWidth > 0f)
            {
                float barRight = _resourceBar.Position.X + barRequiredWidth;
                if (float.IsFinite(barRight) && barRight > maxRight)
                {
                    maxRight = Math.Min(barRight, maxAllowedRight);
                }
            }
        }

        return maxRight;
    }

    private float ResolveHeaderHeight(NMultiplayerPlayerState playerState)
    {
        float baseHeight = _baseMinSize.Y is > 24f and < 100f ? _baseMinSize.Y : 64f;
        float maxBottom = baseHeight;

        // Measure only HpBarContainer (fixed height ~15-16px), NEVER _healthBar.Size.Y which stretches with anchor_bottom=1.0
        Control? hpBarContainer = _healthBar?.HpBarContainer;
        if (hpBarContainer != null && GodotObject.IsInstanceValid(hpBarContainer) && hpBarContainer.IsInsideTree())
        {
            float hpHeight = hpBarContainer.Size.Y;
            if (hpHeight is > 4f and < 48f)
            {
                float hbBottom = hpBarContainer.GlobalPosition.Y - playerState.GlobalPosition.Y + hpHeight + 6f;
                if (hbBottom is > 24f and < 96f)
                {
                    maxBottom = Math.Max(maxBottom, hbBottom);
                }
            }
        }

        if (_topContainer != null && GodotObject.IsInstanceValid(_topContainer) && _topContainer.IsInsideTree())
        {
            float topHeight = Math.Max(_topContainer.Size.Y, _topContainer.GetCombinedMinimumSize().Y);
            if (topHeight is > 8f and < 64f)
            {
                float topBottom = _topContainer.Position.Y + topHeight + 4f;
                if (topBottom is > 24f and < 96f)
                {
                    maxBottom = Math.Max(maxBottom, topBottom);
                }
            }
        }

        return Math.Clamp(maxBottom, 64f, 84f);
    }
}
