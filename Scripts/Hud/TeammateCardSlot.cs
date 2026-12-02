using System;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.HoverTips;

namespace CardReminder.Scripts;

/// <summary>
/// Displays a real scaled NCard with live art/numbers, vanilla playable edge highlight for normal cards,
/// bright debuff outer border for playable debuff cards, darkened face + colored border for unplayable debuff cards,
/// top-right debuff icon badges, smooth sequential transitions, and 3x in-place hover zoom.
/// </summary>
public sealed partial class TeammateCardSlot : Control
{
    private const float HoverZoomFactor = 3.0f;
    private const float DebuffBadgeIconSize = 17f;
    private const float DebuffBadgeColumnWidth = 23f;
    private static readonly Color UnplayableDebuffTint = new(0.48f, 0.48f, 0.52f, 1.0f);

    private Control _visualRoot = null!;
    private Panel _highlightFrame = null!;
    private VBoxContainer _debuffBadgeColumn = null!;
    private NCard? _cardNode;
    private CardModel? _cardModel;
    private CardDebuffAnalysis _debuffAnalysis = CardDebuffAnalysis.None;
    private float _baseScale = 0.26f;
    private bool _isHovered;
    private bool _isExiting;
    private bool _isReparenting;
    private bool _isInteractable = true;
    private bool _isPlayable;
    private bool _vanillaHighlightShown;
    private bool _hasVisualStateCache;
    private bool _cachedHasDebuff;
    private bool _cachedIsPlayable;
    private Color? _cachedPrimaryColor;
    private string _cachedDebuffSignature = string.Empty;
    private int _cachedVanillaGlowState;
    private Tween? _hoverDelayTween;
    private Tween? _zoomTween;
    private Tween? _pulseTween;
    private Tween? _transitionTween;

    public Action<bool>? HoverStateChanged { get; set; }

    public CardModel? CardModel => _cardModel;

    public bool IsExiting => _isExiting;

    public override void _Ready()
    {
        MouseFilter = _isInteractable ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        MouseDefaultCursorShape = CursorShape.PointingHand;
        ClipContents = false;

        _visualRoot = new Control
        {
            Name = "VisualRoot",
            MouseFilter = MouseFilterEnum.Ignore,
            ClipContents = false
        };
        AddChild(_visualRoot);

        _highlightFrame = new Panel
        {
            Name = "DebuffHighlightFrame",
            Visible = false,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 0
        };
        _visualRoot.AddChild(_highlightFrame);

        _debuffBadgeColumn = new VBoxContainer
        {
            Name = "DebuffBadgeColumn",
            Visible = false,
            Alignment = BoxContainer.AlignmentMode.Begin,
            MouseFilter = MouseFilterEnum.Ignore,
            ZIndex = 0
        };
        _debuffBadgeColumn.AddThemeConstantOverride("separation", 2);
        _visualRoot.AddChild(_debuffBadgeColumn);

        MouseEntered += OnMouseEntered;
        MouseExited += OnMouseExited;

        ApplyScaleLayout();

        if (_cardModel != null)
        {
            AttachOrUpdateCard(_cardModel);
        }
    }

    public override void _ExitTree()
    {
        if (_isReparenting)
        {
            base._ExitTree();
            return;
        }

        MouseEntered -= OnMouseEntered;
        MouseExited -= OnMouseExited;
        CancelPendingHover();
        _zoomTween?.Kill();
        _pulseTween?.Kill();
        _transitionTween?.Kill();
        NHoverTipSet.Remove(this);

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
        {
            _cardNode.QueueFreeSafely();
        }
        _cardNode = null;
        _hasVisualStateCache = false;

        base._ExitTree();
    }

    public void SetInteractable(bool interactable)
    {
        _isInteractable = interactable;
        if (!_isExiting)
        {
            MouseFilter = interactable ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        }

        if (!interactable)
        {
            ForceClearHover();
        }
    }

    public void ClearHoverBeforeDetach()
    {
        CancelPendingHover();
        NHoverTipSet.Remove(this);
        if (_isHovered)
        {
            _isHovered = false;
            HoverStateChanged?.Invoke(false);
        }
    }

    public void ForceClearHover()
    {
        ClearHoverBeforeDetach();

        if (!IsNodeReady() || _isExiting)
        {
            return;
        }

        _zoomTween?.Kill();
        _zoomTween = null;
        _visualRoot.Scale = Vector2.One;
        _visualRoot.Position = GetRestVisualPosition();
        ZIndex = 0;
    }

    public void ReparentPreservingCard(Node newParent)
    {
        if (!GodotObject.IsInstanceValid(newParent) || GetParent() == newParent)
        {
            return;
        }

        _isReparenting = true;
        try
        {
            Reparent(newParent, keepGlobalTransform: true);
        }
        finally
        {
            _isReparenting = false;
        }
    }

    public void SetCard(CardModel card, float baseScale)
    {
        bool scaleChanged = !Mathf.IsEqualApprox(_baseScale, baseScale);
        _baseScale = baseScale;
        _cardModel = card;

        if (!IsNodeReady())
        {
            return;
        }

        if (scaleChanged)
        {
            ApplyScaleLayout();
        }

        AttachOrUpdateCard(card);
    }

    /// <summary>
    /// Smoothly reveals the card sliding in from left to right with optional sequential stagger delay.
    /// </summary>
    public void PlayEnterAnimation(double delaySeconds = 0.0)
    {
        if (!IsNodeReady() || _isExiting)
        {
            return;
        }

        Vector2 restPos = GetRestVisualPosition();
        _transitionTween?.Kill();
        _visualRoot.Position = restPos + new Vector2(-20f, 4f);
        _visualRoot.Scale = new Vector2(0.84f, 0.84f);
        _visualRoot.Modulate = new Color(1f, 1f, 1f, 0f);

        _transitionTween = CreateTween().SetParallel();
        _transitionTween.TweenProperty(_visualRoot, "modulate:a", 1f, 0.24)
            .SetDelay(delaySeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _transitionTween.TweenProperty(_visualRoot, "position", restPos, 0.28)
            .SetDelay(delaySeconds)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _transitionTween.TweenProperty(_visualRoot, "scale", Vector2.One, 0.28)
            .SetDelay(delaySeconds)
            .SetTrans(Tween.TransitionType.Back)
            .SetEase(Tween.EaseType.Out);
    }

    public void PlayExitAndFree(Action? onFinished = null)
    {
        if (_isExiting)
        {
            return;
        }

        _isExiting = true;
        MouseFilter = MouseFilterEnum.Ignore;
        ClearHoverBeforeDetach();

        if (!IsNodeReady() || !IsInsideTree())
        {
            onFinished?.Invoke();
            QueueFree();
            return;
        }

        _zoomTween?.Kill();
        _pulseTween?.Kill();
        _transitionTween?.Kill();

        Vector2 targetPos = _visualRoot.Position + new Vector2(-10f, 10f);
        _transitionTween = CreateTween().SetParallel();
        _transitionTween.TweenProperty(_visualRoot, "modulate:a", 0f, 0.20)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);
        _transitionTween.TweenProperty(_visualRoot, "scale", new Vector2(0.76f, 0.76f), 0.20)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);
        _transitionTween.TweenProperty(_visualRoot, "position", targetPos, 0.20)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.In);
        _transitionTween.Chain().TweenCallback(Callable.From(() =>
        {
            onFinished?.Invoke();
            if (GodotObject.IsInstanceValid(this))
            {
                QueueFree();
            }
        }));
    }

    public void RefreshVisualsOnly()
    {
        if (!IsNodeReady() || _isExiting || _cardModel == null)
        {
            return;
        }

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode) && _cardNode.IsNodeReady())
        {
            _cardNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
        }

        ApplyCardHighlightAndState(_cardModel);
    }

    private Vector2 GetRestVisualPosition() => NCard.defaultSize * _baseScale * 0.5f;

    private void ApplyScaleLayout()
    {
        Vector2 slotSize = NCard.defaultSize * _baseScale;
        CustomMinimumSize = slotSize;
        Size = slotSize;

        if (!_isHovered)
        {
            _visualRoot.Position = slotSize * 0.5f;
            _visualRoot.Scale = Vector2.One;
        }
        _visualRoot.Size = Vector2.Zero;

        Vector2 framePadding = new(8f, 8f);
        Vector2 frameSize = slotSize + framePadding;
        _highlightFrame.Size = frameSize;
        _highlightFrame.Position = -frameSize * 0.5f;

        // Top-right corner of the card (vertical VBoxContainer stacking debuff icons downward along right edge)
        _debuffBadgeColumn.Size = new Vector2(DebuffBadgeColumnWidth, slotSize.Y);
        _debuffBadgeColumn.CustomMinimumSize = new Vector2(DebuffBadgeColumnWidth, 0f);
        _debuffBadgeColumn.Position = new Vector2(slotSize.X * 0.5f - DebuffBadgeColumnWidth + 5f, -slotSize.Y * 0.5f - 6f);

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
        {
            _cardNode.Scale = Vector2.One * _baseScale;
            _cardNode.Position = -_cardNode.Size * 0.5f * _baseScale;
        }
    }

    private void AttachOrUpdateCard(CardModel card)
    {
        if (_cardNode == null || !GodotObject.IsInstanceValid(_cardNode))
        {
            _cardNode = NCard.Create(card, ModelVisibility.Visible);
            _hasVisualStateCache = false;
            if (_cardNode != null)
            {
                _cardNode.Visible = true;
                _cardNode.Rotation = 0f;
                _cardNode.Modulate = Colors.White;
                _cardNode.SelfModulate = Colors.White;
                _cardNode.Scale = Vector2.One * _baseScale;
                _visualRoot.AddChild(_cardNode);
                _visualRoot.MoveChild(_cardNode, 0);
                _cardNode.Position = -_cardNode.Size * 0.5f * _baseScale;
                _cardNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                _cardNode.CardHighlight?.AnimHideInstantly();
                _vanillaHighlightShown = false;
                SetMouseIgnoreRecursive(_cardNode);
            }
        }
        else
        {
            bool modelChanged = _cardNode.Model != card;
            _cardNode.Visibility = ModelVisibility.Visible;
            if (modelChanged)
            {
                _cardNode.Model = card;
                _hasVisualStateCache = false;
            }
            _cardNode.Visible = true;
            _cardNode.Rotation = 0f;
            _cardNode.SelfModulate = Colors.White;
            _cardNode.Scale = Vector2.One * _baseScale;
            _cardNode.Position = -_cardNode.Size * 0.5f * _baseScale;
            _cardNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
            if (modelChanged)
            {
                SetMouseIgnoreRecursive(_cardNode);
            }
        }

        ApplyCardHighlightAndState(card);
    }

    private void ApplyCardHighlightAndState(CardModel card)
    {
        _debuffAnalysis = CardDebuffInspector.AnalyzeCard(card);
        _isPlayable = EvaluatePlayableByOwner(card);

        bool hasEnemyDebuff = _debuffAnalysis.HasEnemyDebuff && _debuffAnalysis.PrimaryHighlightColor.HasValue;
        bool hasAnyDebuff = _debuffAnalysis.HasAnyDebuff;
        Color? primaryColor = hasEnemyDebuff ? _debuffAnalysis.PrimaryHighlightColor : null;
        string debuffSignature = hasAnyDebuff ? BuildDebuffSignature(_debuffAnalysis) : string.Empty;

        int vanillaGlowState = 0;
        if (!hasEnemyDebuff)
        {
            bool shouldGlowRed = card.ShouldGlowRed;
            bool shouldGlowGold = _isPlayable && card.ShouldGlowGold;
            if (shouldGlowRed)
            {
                vanillaGlowState = 3;
            }
            else if (shouldGlowGold)
            {
                vanillaGlowState = 2;
            }
            else if (_isPlayable)
            {
                vanillaGlowState = 1;
            }
        }

        if (_hasVisualStateCache
            && _cachedHasDebuff == hasEnemyDebuff
            && _cachedIsPlayable == _isPlayable
            && Nullable.Equals(_cachedPrimaryColor, primaryColor)
            && string.Equals(_cachedDebuffSignature, debuffSignature, StringComparison.Ordinal)
            && _cachedVanillaGlowState == vanillaGlowState)
        {
            return;
        }

        _hasVisualStateCache = true;
        _cachedHasDebuff = hasEnemyDebuff;
        _cachedIsPlayable = _isPlayable;
        _cachedPrimaryColor = primaryColor;
        _cachedDebuffSignature = debuffSignature;
        _cachedVanillaGlowState = vanillaGlowState;

        ClearDebuffBadges();

        if (hasEnemyDebuff && primaryColor is Color debuffColor)
        {
            // Debuff card: hide vanilla cyan highlight so our debuff color border is unmistakable
            HideVanillaHighlight(instant: true);

            if (_isPlayable)
            {
                // Playable debuff card: keep original bright face + pulsing colored outer frame
                if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
                {
                    _cardNode.Modulate = Colors.White;
                }

                var style = new StyleBoxFlat
                {
                    DrawCenter = false,
                    BorderColor = debuffColor,
                    ShadowColor = new Color(debuffColor.R, debuffColor.G, debuffColor.B, 0.55f),
                    ShadowSize = 8
                };
                style.SetBorderWidthAll(3);
                style.SetCornerRadiusAll(8);
                _highlightFrame.AddThemeStyleboxOverride("panel", style);
                _highlightFrame.Visible = true;
                _highlightFrame.Modulate = Colors.White;

                _pulseTween?.Kill();
                _pulseTween = CreateTween().SetLoops();
                _pulseTween.TweenProperty(_highlightFrame, "modulate:a", 0.62f, 0.85)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.InOut);
                _pulseTween.TweenProperty(_highlightFrame, "modulate:a", 1.0f, 0.85)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.InOut);

                PopulateDebuffBadges(dimmed: false);
            }
            else
            {
                // Unplayable debuff card: darkened card face + static colored border matching debuff color
                if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
                {
                    _cardNode.Modulate = UnplayableDebuffTint;
                }

                Color mutedBorder = new(debuffColor.R * 0.82f, debuffColor.G * 0.82f, debuffColor.B * 0.82f, 0.85f);
                var style = new StyleBoxFlat
                {
                    DrawCenter = false,
                    BorderColor = mutedBorder,
                    ShadowColor = new Color(debuffColor.R, debuffColor.G, debuffColor.B, 0.25f),
                    ShadowSize = 4
                };
                style.SetBorderWidthAll(3);
                style.SetCornerRadiusAll(8);
                _highlightFrame.AddThemeStyleboxOverride("panel", style);
                _highlightFrame.Visible = true;
                _highlightFrame.Modulate = Colors.White;

                _pulseTween?.Kill();
                _pulseTween = null;

                PopulateDebuffBadges(dimmed: true);
            }

            return;
        }

        // Non-enemy-debuff card: restore normal tint, hide custom debuff frame, use vanilla NCardHighlight,
        // and still display any enemy-applied card affliction icon badges vertically.
        _highlightFrame.Visible = false;
        _pulseTween?.Kill();
        _pulseTween = null;

        if (hasAnyDebuff)
        {
            PopulateDebuffBadges(dimmed: !_isPlayable);
        }
        else
        {
            _debuffBadgeColumn.Visible = false;
        }

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
        {
            _cardNode.Modulate = Colors.White;

            if (vanillaGlowState > 0)
            {
                Color vanillaColor = vanillaGlowState switch
                {
                    3 => NCardHighlight.red,
                    2 => NCardHighlight.gold,
                    _ => NCardHighlight.playableColor
                };

                if (_cardNode.CardHighlight != null && GodotObject.IsInstanceValid(_cardNode.CardHighlight))
                {
                    _cardNode.CardHighlight.Modulate = vanillaColor;
                    if (!_vanillaHighlightShown)
                    {
                        _cardNode.CardHighlight.AnimShow();
                        _vanillaHighlightShown = true;
                    }
                }
            }
            else
            {
                HideVanillaHighlight(instant: false);
            }
        }
    }

    private static string BuildDebuffSignature(CardDebuffAnalysis analysis)
    {
        if (analysis.Debuffs.Count == 0)
        {
            return string.Empty;
        }

        if (analysis.Debuffs.Count == 1)
        {
            return analysis.Debuffs[0].PowerId;
        }

        string[] parts = new string[analysis.Debuffs.Count];
        for (int i = 0; i < analysis.Debuffs.Count; i++)
        {
            parts[i] = analysis.Debuffs[i].PowerId;
        }

        return string.Join(",", parts);
    }

    private void HideVanillaHighlight(bool instant)
    {
        if (_cardNode?.CardHighlight == null || !GodotObject.IsInstanceValid(_cardNode.CardHighlight))
        {
            _vanillaHighlightShown = false;
            return;
        }

        if (instant)
        {
            _cardNode.CardHighlight.AnimHideInstantly();
            _vanillaHighlightShown = false;
        }
        else if (_vanillaHighlightShown)
        {
            _cardNode.CardHighlight.AnimHide();
            _vanillaHighlightShown = false;
        }
    }

    private static bool EvaluatePlayableByOwner(CardModel card)
    {
        try
        {
            if (card.Owner == null || !CombatManager.Instance.IsInProgress)
            {
                return false;
            }

            if (MultiplayerPlayerInfo.IsPlayerDisconnected(card.Owner))
            {
                return false;
            }

            if (CombatManager.Instance.IsPlayerReadyToEndTurn(card.Owner))
            {
                return false;
            }

            return card.CanPlay();
        }
        catch
        {
            return false;
        }
    }

    private void PopulateDebuffBadges(bool dimmed)
    {
        bool addedIcon = false;
        foreach (DebuffInfo debuff in _debuffAnalysis.Debuffs)
        {
            Control badge = CreateDebuffMiniBadge(debuff, dimmed);
            _debuffBadgeColumn.AddChild(badge);
            addedIcon = true;
        }
        _debuffBadgeColumn.Visible = addedIcon;
    }

    private static Control CreateDebuffMiniBadge(DebuffInfo debuff, bool dimmed)
    {
        var panel = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd,
            SizeFlagsVertical = SizeFlags.ShrinkBegin,
            MouseFilter = MouseFilterEnum.Ignore,
            Modulate = dimmed ? new Color(0.75f, 0.75f, 0.78f, 0.92f) : Colors.White
        };

        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.08f, 0.10f, 0.90f),
            BorderColor = debuff.HighlightColor,
            ContentMarginLeft = 2,
            ContentMarginRight = 2,
            ContentMarginTop = 2,
            ContentMarginBottom = 2
        };
        style.SetBorderWidthAll(1);
        style.SetCornerRadiusAll(6);
        panel.AddThemeStyleboxOverride("panel", style);

        // Always render an icon badge — never fall back to Chinese/text labels on cards.
        Texture2D? iconTexture = debuff.Icon ?? DebuffVisualCatalog.ResolveMissingDebuffIcon();
        if (iconTexture != null)
        {
            var iconRect = new TextureRect
            {
                Texture = iconTexture,
                CustomMinimumSize = new Vector2(DebuffBadgeIconSize, DebuffBadgeIconSize),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore
            };
            panel.AddChild(iconRect);
        }
        else
        {
            var fallbackGlyph = new Panel
            {
                CustomMinimumSize = new Vector2(DebuffBadgeIconSize, DebuffBadgeIconSize),
                MouseFilter = MouseFilterEnum.Ignore
            };
            var dotStyle = new StyleBoxFlat { BgColor = debuff.HighlightColor };
            dotStyle.SetCornerRadiusAll(8);
            fallbackGlyph.AddThemeStyleboxOverride("panel", dotStyle);
            panel.AddChild(fallbackGlyph);
        }

        return panel;
    }

    private void ClearDebuffBadges()
    {
        foreach (Node child in _debuffBadgeColumn.GetChildren())
        {
            child.QueueFree();
        }
    }

    private bool CanShowHover()
        => !_isExiting && _isInteractable && IsVisibleInTree()
            && !NHoverTipSet.shouldBlockHoverTips
            && NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection != true
            && !MultiplayerHudGuard.IsHudObscuredOrHidden();

    private void OnMouseEntered()
    {
        if (_isHovered || _hoverDelayTween != null || !CanShowHover())
        {
            return;
        }

        double delay = CardReminderSettings.HoverZoomEnabled ? CardReminderSettings.HoverZoomDelaySeconds : 0;
        if (delay <= 0)
        {
            ShowHover();
            return;
        }

        _hoverDelayTween = CreateTween().SetIgnoreTimeScale();
        _hoverDelayTween.TweenInterval(delay);
        _hoverDelayTween.TweenCallback(Callable.From(() =>
        {
            _hoverDelayTween = null;
            if (CanShowHover())
            {
                ShowHover();
            }
        }));
    }

    private void CancelPendingHover()
    {
        _hoverDelayTween?.Kill();
        _hoverDelayTween = null;
    }

    private void ShowHover()
    {
        _isHovered = true;
        HoverStateChanged?.Invoke(true);

        Vector2 targetVisualPos = GetRestVisualPosition();
        if (CardReminderSettings.HoverZoomEnabled)
        {
            ZIndex = 10;
            targetVisualPos = ComputeClampedZoomCenter(HoverZoomFactor);

            _zoomTween?.Kill();
            _zoomTween = CreateTween().SetParallel();
            _zoomTween.TweenProperty(_visualRoot, "scale", Vector2.One * HoverZoomFactor, 0.14)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
            _zoomTween.TweenProperty(_visualRoot, "position", targetVisualPos, 0.14)
                .SetTrans(Tween.TransitionType.Cubic)
                .SetEase(Tween.EaseType.Out);
        }

        if (_cardModel != null)
        {
            NHoverTipSet? tips = NHoverTipSet.CreateAndShow(this, _cardModel.HoverTips, HoverTipAlignment.None);
            if (tips != null)
            {
                Vector2 zoomedHalf = Size * (CardReminderSettings.HoverZoomEnabled ? HoverZoomFactor * 0.5f : 0.5f);
                Vector2 cardCenterGlobal = GlobalPosition + targetVisualPos;
                const float tipGap = 12f;
                Rect2 zoomedRect = new(
                    new Vector2(cardCenterGlobal.X - zoomedHalf.X - tipGap, cardCenterGlobal.Y - zoomedHalf.Y),
                    new Vector2(zoomedHalf.X * 2f + tipGap * 2f, zoomedHalf.Y * 2f));

                HoverTipAlignment alignment = HoverTipAlignment.Right;
                if (IsInsideTree())
                {
                    Rect2 visibleRect = GetCanvasTransform().AffineInverse() * GetViewportRect();
                    float rightSpace = visibleRect.End.X - zoomedRect.End.X;
                    float leftSpace = zoomedRect.Position.X - visibleRect.Position.X;
                    if (rightSpace < NHoverTipSet.hoverTipWidth + 16f && leftSpace > rightSpace)
                    {
                        alignment = HoverTipAlignment.Left;
                    }
                }

                tips.SetAlignment(zoomedRect, alignment);
            }
        }
    }

    private void OnMouseExited()
    {
        bool hadActiveHover = _isHovered;
        ClearHoverBeforeDetach();
        if (!hadActiveHover || _isExiting || ZIndex == 0)
        {
            return;
        }

        _zoomTween?.Kill();
        _zoomTween = CreateTween().SetParallel();
        _zoomTween.TweenProperty(_visualRoot, "scale", Vector2.One, 0.16)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _zoomTween.TweenProperty(_visualRoot, "position", GetRestVisualPosition(), 0.16)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _zoomTween.Chain().TweenCallback(Callable.From(() =>
        {
            if (!_isHovered && GodotObject.IsInstanceValid(this))
            {
                ZIndex = 0;
            }
        }));
    }

    /// <summary>
    /// Keeps the 3x zoomed card centered in-place while leaving clearance below the TopBar
    /// (so local player's TopBar potion menu/icons are never covered) and within screen edges.
    /// </summary>
    private Vector2 ComputeClampedZoomCenter(float zoomFactor)
    {
        Vector2 restCenter = GetRestVisualPosition();
        if (!IsInsideTree())
        {
            return restCenter;
        }

        Rect2 visibleRect = GetCanvasTransform().AffineInverse() * GetViewportRect();
        Vector2 halfZoomed = Size * (zoomFactor * 0.5f);
        Vector2 globalCenter = GlobalPosition + restCenter;

        const float sideMargin = 14f;
        const float topBarSafeMargin = 78f;
        float clampedX = Mathf.Clamp(
            globalCenter.X,
            visibleRect.Position.X + halfZoomed.X + sideMargin,
            Mathf.Max(visibleRect.Position.X + halfZoomed.X + sideMargin, visibleRect.End.X - halfZoomed.X - sideMargin));
        float clampedY = Mathf.Clamp(
            globalCenter.Y,
            visibleRect.Position.Y + halfZoomed.Y + topBarSafeMargin,
            Mathf.Max(visibleRect.Position.Y + halfZoomed.Y + topBarSafeMargin, visibleRect.End.Y - halfZoomed.Y - sideMargin));

        return restCenter + new Vector2(clampedX - globalCenter.X, clampedY - globalCenter.Y);
    }

    private static void SetMouseIgnoreRecursive(Node root)
    {
        if (root is Control ctrl)
        {
            ctrl.MouseFilter = MouseFilterEnum.Ignore;
        }

        foreach (Node child in root.GetChildren())
        {
            SetMouseIgnoreRecursive(child);
        }
    }
}
