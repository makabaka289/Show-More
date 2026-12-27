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
/// top-right debuff icon badges, smooth sequential transitions, and viewport-relative hover zoom.
/// </summary>
public sealed partial class TeammateCardSlot : Control
{
    private const float DebuffBadgeIconSize = 17f;
    private const float DebuffBadgeColumnWidth = 23f;
    private const float BadgeOverhang = 6f;
    private static readonly Color UnplayableDebuffTint = new(0.48f, 0.48f, 0.52f, 1.0f);
    private static readonly Color QuietPlayableTint = new(0.4f, 0.4f, 0.4f);
    private static readonly Color BackgroundFaceTint = new(0.72f, 0.72f, 0.72f);
    private static readonly Color BackgroundFrameTint = new(1f, 1f, 1f, 0.25f);

    private Control _visualRoot = null!;
    private Panel _highlightFrame = null!;
    private ComboCardHighlight _comboHighlight = null!;
    private VBoxContainer _debuffBadgeColumn = null!;
    private NCard? _cardNode;
    private CardModel? _cardModel;
    private CombatSynergyContext _combatContext;
    private CardDebuffAnalysis _debuffAnalysis = CardDebuffAnalysis.None;
    private float _baseScale = 0.26f;
    private bool _isHovered;
    private bool _isExiting;
    private bool _isReparenting;
    private bool _isInteractable = true;
    private bool _isPlayable;
    private bool _fullParty;
    private (bool Preview, bool Background) _contrast;
    private bool _vanillaHighlightShown;
    private bool _hasVisualStateCache;
    private bool _cachedHasDebuff;
    private bool _cachedIsPlayable;
    private Color? _cachedPrimaryColor;
    private string _cachedDebuffSignature = string.Empty;
    private int _cachedVanillaGlowState;
    private Tween? _hoverDelayTween;
    private NHoverTipSet? _hoverTips;
    private HoverTipAlignment _tipSide;
    private Tween? _zoomTween;
    private Tween? _pulseTween;
    private Tween? _transitionTween;

    public Action<bool>? HoverStateChanged { get; set; }
    internal static event Action<TeammateCardSlot, bool>? PreviewHoverChanged;
    internal event Action? HoverBoundsChanged;

    public CardModel? CardModel => _cardModel;

    public bool IsExiting => _isExiting;
    internal Rect2 HoverBounds { get; private set; }
    internal float HoverTipReserveWidth { get; private set; }
    internal float HoverZoomFactor => _visualRoot?.Scale.X ?? 1f;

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

        _comboHighlight = new ComboCardHighlight { Name = ComboCardHighlight.NodeName, Slot = this };
        _visualRoot.AddChild(_comboHighlight);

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
        ClearHoverBeforeDetach();
        _zoomTween?.Kill();
        _pulseTween?.Kill();
        _transitionTween?.Kill();

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
        {
            // Do not carry tray-specific colors into the native card pool.
            if (_fullParty)
            {
                _cardNode.Modulate = Colors.White;
                if (_cardNode.CardHighlight is { } glow && GodotObject.IsInstanceValid(glow))
                {
                    glow.Modulate = NCardHighlight.playableColor;
                }
            }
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
        _hoverTips = null;
        HoverTipReserveWidth = 0f;
        NHoverTipSet.Remove(this);
        if (_isHovered)
        {
            _isHovered = false;
            RefreshPreviewContrast();
            SetNotifyTransform(false);
            RunEventHub.ViewportResized -= OnHoverLayoutChanged;
            HoverStateChanged?.Invoke(false);
            PreviewHoverChanged?.Invoke(this, false);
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
        SetVisualZoom(1f);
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

    public void SetCard(CardModel card, float baseScale, CombatSynergyContext combatContext)
    {
        bool scaleChanged = !Mathf.IsEqualApprox(_baseScale, baseScale);
        _baseScale = baseScale;
        _cardModel = card;
        // New slots receive their card before AddChild invokes _Ready.
        _combatContext = combatContext;

        if (!IsNodeReady())
        {
            return;
        }

        if (scaleChanged)
        {
            ApplyScaleLayout();
        }

        AttachOrUpdateCard(card);
        _comboHighlight.RefreshRole();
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
        _comboHighlight?.RefreshRole();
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

    public void RefreshVisualsOnly(CombatSynergyContext combatContext)
    {
        if (!IsNodeReady() || _isExiting || _cardModel == null)
        {
            return;
        }

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode) && _cardNode.IsNodeReady())
        {
            _cardNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
        }

        _combatContext = combatContext;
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
        _comboHighlight.SetCardSize(slotSize);

        // Top-right corner of the card (vertical VBoxContainer stacking debuff icons downward along right edge)
        float badgeScale = Mathf.Clamp(_baseScale / HudCardScale.ReferenceScale, 0.6f, 1f);
        _debuffBadgeColumn.Scale = Vector2.One * badgeScale;
        _debuffBadgeColumn.Size = new Vector2(DebuffBadgeColumnWidth, slotSize.Y / badgeScale);
        _debuffBadgeColumn.CustomMinimumSize = new Vector2(DebuffBadgeColumnWidth, 0f);
        _debuffBadgeColumn.Position = new Vector2(
            slotSize.X * 0.5f - (DebuffBadgeColumnWidth - 5f) * badgeScale, -slotSize.Y * 0.5f - BadgeOverhang * badgeScale);

        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
        {
            _cardNode.Scale = Vector2.One * _baseScale;
            _cardNode.Position = -_cardNode.Size * 0.5f * _baseScale;
        }

        OnHoverLayoutChanged();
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
        _debuffAnalysis = CardDebuffInspector.AnalyzeHandCard(card, _combatContext);
        _isPlayable = EvaluatePlayableByOwner(card);
        bool fullParty = card.CombatState?.Players.Count >= 4;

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
            && _fullParty == fullParty
            && _cachedHasDebuff == hasEnemyDebuff
            && _cachedIsPlayable == _isPlayable
            && Nullable.Equals(_cachedPrimaryColor, primaryColor)
            && string.Equals(_cachedDebuffSignature, debuffSignature, StringComparison.Ordinal)
            && _cachedVanillaGlowState == vanillaGlowState)
        {
            return;
        }

        _hasVisualStateCache = true;
        _fullParty = fullParty;
        _cachedHasDebuff = hasEnemyDebuff;
        _cachedIsPlayable = _isPlayable;
        _cachedPrimaryColor = primaryColor;
        _cachedDebuffSignature = debuffSignature;
        _cachedVanillaGlowState = vanillaGlowState;

        RefreshPreviewContrast(force: true);
        ClearDebuffBadges();
        _pulseTween?.Kill();
        _pulseTween = null;

        if (hasEnemyDebuff && primaryColor is Color debuffColor)
        {
            // Debuff card: hide vanilla cyan highlight so our debuff color border is unmistakable
            HideVanillaHighlight(instant: true);

            // In a full party, independently pulsing frames compete with the gold/blue play order.
            Color mutedBorder = new(debuffColor.R * 0.82f, debuffColor.G * 0.82f, debuffColor.B * 0.82f, 0.85f);
            var style = new StyleBoxFlat
            {
                DrawCenter = false,
                BorderColor = _isPlayable ? debuffColor : mutedBorder,
                ShadowColor = new Color(debuffColor, _fullParty ? 0.18f : _isPlayable ? 0.55f : 0.25f),
                ShadowSize = _fullParty ? 2 : _isPlayable ? 8 : 4
            };
            style.SetBorderWidthAll(_fullParty ? 2 : 3);
            style.SetCornerRadiusAll(8);
            _highlightFrame.AddThemeStyleboxOverride("panel", style);
            _highlightFrame.Visible = true;
            _highlightFrame.Modulate = Colors.White;

            if (_isPlayable && !_fullParty)
            {
                _pulseTween = CreateTween().SetLoops();
                _pulseTween.TweenProperty(_highlightFrame, "modulate:a", 0.62f, 0.85)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.InOut);
                _pulseTween.TweenProperty(_highlightFrame, "modulate:a", 1.0f, 0.85)
                    .SetTrans(Tween.TransitionType.Sine)
                    .SetEase(Tween.EaseType.InOut);
            }
            PopulateDebuffBadges(dimmed: !_isPlayable);
            return;
        }

        // Keep badges for afflictions and effects without an active synergy (e.g. Weak).
        _highlightFrame.Visible = false;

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
            if (vanillaGlowState > 0)
            {
                // Native show/hide animates alpha. Tone down only the ordinary cyan glow.
                Color vanillaColor = vanillaGlowState switch
                {
                    3 => NCardHighlight.red,
                    2 => NCardHighlight.gold,
                    _ when _fullParty => NCardHighlight.playableColor * QuietPlayableTint,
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

    // The active matches can change without the hand changing. Leave the badge column,
    // gold/blue rim and entrance/exit opacity alone when adjusting the face and idle frame.
    internal void RefreshPreviewContrast(bool force = false)
    {
        if (!_hasVisualStateCache || _isExiting || _isReparenting)
        {
            return;
        }
        bool preview = _fullParty && HandComboPreview.ActiveRoles != null;
        bool background = preview && !_isHovered && _comboHighlight.Role == ComboRole.None;
        if (!force && _contrast == (preview, background))
        {
            return;
        }
        _contrast = (preview, background);
        _highlightFrame.SelfModulate = preview ? BackgroundFrameTint : Colors.White;
        if (_cardNode != null && GodotObject.IsInstanceValid(_cardNode))
        {
            _cardNode.Modulate = _cachedHasDebuff && !_isPlayable ? UnplayableDebuffTint
                : background ? BackgroundFaceTint : Colors.White;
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
            && !ManualMarkOverlay.IsPicking && !NHoverTipSet.shouldBlockHoverTips
            && NRun.Instance?.GlobalUi?.TargetManager?.IsInSelection != true
            && !MultiplayerHudGuard.IsHudObscuredOrHidden();

    private void OnMouseEntered()
    {
        if (_isHovered || _hoverDelayTween != null || !CanShowHover())
        {
            return;
        }

        double delay = CardReminderSettings.HoverZoomDelaySeconds;
        if (delay <= 0)
        {
            FinishHoverDelay();
            return;
        }

        if (!CardReminderSettings.HoverZoomEnabled)
        {
            // Keyword tips remain immediate. Only the preview waits in this mode.
            BeginHover();
            AlignHoverTips();
            if (!CardReminderSettings.ShowComboPreview)
            {
                return;
            }
        }

        _hoverDelayTween = CreateTween().SetIgnoreTimeScale();
        _hoverDelayTween.TweenInterval(delay);
        _hoverDelayTween.TweenCallback(Callable.From(FinishHoverDelay));
    }

    private void FinishHoverDelay()
    {
        _hoverDelayTween = null;
        if (!CanShowHover())
        {
            return;
        }
        bool starting = !_isHovered;
        if (starting)
        {
            BeginHover();
        }
        // The preview resolves its occupied space synchronously, before the first tip is created.
        PreviewHoverChanged?.Invoke(this, true);
        if (starting && _isHovered)
        {
            AlignHoverTips();
        }
    }

    private void CancelPendingHover()
    {
        _hoverDelayTween?.Kill();
        _hoverDelayTween = null;
    }

    private void BeginHover()
    {
        _isHovered = true;
        RefreshPreviewContrast();
        HoverStateChanged?.Invoke(true);
        SetNotifyTransform(true);
        RunEventHub.ViewportResized += OnHoverLayoutChanged;
        UpdateHoverGeometry(animate: true);
    }

    public override void _Notification(int what)
    {
        // Also follows movement of the tray or player row, not just changes to this slot.
        if (what == NotificationTransformChanged)
        {
            OnHoverLayoutChanged();
        }
    }

    private void OnHoverLayoutChanged()
    {
        if (!_isHovered || _isExiting || !IsInsideTree())
        {
            return;
        }
        UpdateHoverGeometry(animate: false);
        if (_hoverTips != null)
        {
            AlignHoverTips();
        }
        HoverBoundsChanged?.Invoke();
    }

    private void UpdateHoverGeometry(bool animate)
    {
        // The HBox can stretch the slot vertically. Use the card face in canvas coordinates
        // for the tween, the keyword tips and the combo panel alike.
        Transform2D transform = GetGlobalTransform();
        Rect2 face = transform * new Rect2(Vector2.Zero, NCard.defaultSize * _baseScale);
        Vector2 targetVisualPos = GetRestVisualPosition();
        float zoom = 1f;
        bool enlarge = CardReminderSettings.HoverZoomEnabled;
        if (enlarge)
        {
            Rect2 viewport = GetCanvasTransform().AffineInverse() * GetViewportRect();
            float pixelsPerUnit = (GetViewport().GetScreenTransform() * GetCanvasTransform()).Y.Length();
            zoom = HudCardScale.HoverZoom(face.Size.X, face.Size.Y, viewport.Size.X, viewport.Size.Y, pixelsPerUnit);
            Vector2 half = face.Size * (zoom * 0.5f);
            float overhang = Mathf.Max(4f, BadgeOverhang * _debuffBadgeColumn.Scale.Y) * zoom * transform.Y.Length();
            Vector2 center = ComputeClampedZoomCenter(face.GetCenter(), half, viewport, overhang);
            HoverBounds = new Rect2(center - half, half * 2f);
            targetVisualPos = transform.AffineInverse() * center;
        }
        else
        {
            HoverBounds = face;
        }

        ZIndex = enlarge ? 10 : 0;
        // A short delay can bring the pointer here during a staggered entrance.
        _transitionTween?.Kill();
        _visualRoot.Modulate = Colors.White;
        _zoomTween?.Kill();
        if (animate && enlarge)
        {
            AnimateZoom(zoom, targetVisualPos, 0.14);
        }
        else
        {
            SetVisualZoom(zoom);
            _visualRoot.Position = targetVisualPos;
        }
    }

    // Preview availability can change while the pointer stays on the same card.
    internal void SetHoverTipReserve(float width)
    {
        if (!_isHovered || HoverTipReserveWidth == width)
        {
            return;
        }
        HoverTipReserveWidth = width;
        if (_hoverTips != null)
        {
            AlignHoverTips();
        }
    }

    private void AlignHoverTips()
    {
        if (_cardModel == null)
        {
            return;
        }

        Rect2 anchor = HoverBounds.GrowIndividual(12f, 0f, 12f, 0f);
        Rect2 viewport = GetCanvasTransform().AffineInverse() * GetViewportRect();
        float rightSpace = viewport.End.X - anchor.End.X;
        float leftSpace = anchor.Position.X - viewport.Position.X;
        float required = NHoverTipSet.hoverTipWidth + 16f;
        bool useLeft = rightSpace < required + HoverTipReserveWidth && (leftSpace >= required || leftSpace > rightSpace);
        HoverTipAlignment side = useLeft ? HoverTipAlignment.Left : HoverTipAlignment.Right;
        if (_hoverTips == null || _tipSide != side)
        {
            // Vanilla sets ReverseFill on left alignment and doesn't clear it on right alignment.
            // Replacing the owner's set on a side change also resets overflow corrections.
            _tipSide = side;
            _hoverTips = HudHoverTips.Show(this, _cardModel.HoverTips, anchor, side);
        }
        else if (GodotObject.IsInstanceValid(_hoverTips) && !_hoverTips.IsQueuedForDeletion())
        {
            _hoverTips.SetAlignment(anchor, side);
        }
    }

    private void SetVisualZoom(float zoom)
    {
        _visualRoot.Scale = Vector2.One * zoom;
        if (_comboHighlight.Visible)
        {
            // Godot caches draw commands. A partner can light this card up while it shrinks.
            _comboHighlight.QueueRedraw();
        }
    }

    private Tween AnimateZoom(float zoom, Vector2 position, double duration)
    {
        _zoomTween = CreateTween().SetParallel();
        _zoomTween.TweenMethod(Callable.From<float>(SetVisualZoom), HoverZoomFactor, zoom, duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        _zoomTween.TweenProperty(_visualRoot, "position", position, duration)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        return _zoomTween;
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
        AnimateZoom(1f, GetRestVisualPosition(), 0.16).Chain().TweenCallback(Callable.From(() =>
        {
            if (!_isHovered && GodotObject.IsInstanceValid(this))
            {
                ZIndex = 0;
            }
        }));
    }

    private static Vector2 ComputeClampedZoomCenter(Vector2 center, Vector2 half, Rect2 viewport, float overhang)
    {
        Vector2 min = viewport.Position + half + new Vector2(HudCardScale.HoverMargin, HudCardScale.TopBarClearance);
        Vector2 max = viewport.End - half - Vector2.One * HudCardScale.HoverMargin;
        // Include the frame and top badge when space permits, without pushing the face off the bottom.
        min.Y += Mathf.Min(overhang, Mathf.Max(0f, max.Y - min.Y));
        return center.Clamp(min, max.Max(min));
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
