using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace CardReminder.Scripts;

/// <summary>One preview per run. Only rows for compatible teammates accept a click.</summary>
public sealed partial class HandComboPreview : MarginContainer
{
    private const int CharacterIconSize = 28;
    private const int CharacterIconGap = 4;
    private const int RightMargin = 24;
    internal const float ReservedWidth = 560f + CharacterIconSize + CharacterIconGap + 150f;
    private const int TopMargin = 92;
    private int _toastHeight;
    private sealed record PreviewRow(string First, string Second, Texture2D? CharacterIcon, bool TeammateFirst,
        Texture2D? EffectIcon, int EnergyAdjustment, string? Detail, ulong? PingTarget,
        string? Benefit, ComboBenefitKind? BenefitKind, string? Outcome);
    private readonly ComboPingService _pings = new();
    private ComboPingToast? _incoming;
    private IReadOnlyList<HandCombo> _suggestions = [];
    private Tween? _leaveDelay;
    private bool _leftCard;
    private readonly ComboTargetOverlay _targets = new() { Name = "CardReminderComboTargets" };
    private readonly ComboOrderGuide _guide = new();
    private Control? _hoveredRow;
    private int _hoveredIndex = -1;
    private readonly ComboRoles<CardModel> _roles = new();
    private readonly ComboRoles<CardModel> _focusedPair = new();
    private ComboPointerTravel _travel;
    internal static event Action? HighlightsChanged;
    internal static ComboRoles<CardModel>? ActiveRoles { get; private set; }
    private CardModel? _focus;
    private TeammateCardSlot? _slot;
    private TeammateCardSlot? LiveSlot => _slot is { } slot && GodotObject.IsInstanceValid(slot)
        && !slot.IsQueuedForDeletion() && slot.IsInsideTree() && !slot.IsExiting ? slot : null;
    private Tween? _delay;
    private PanelContainer _panel = null!;
    private bool _queued;
    private PreviewRow[] _rows = [];
    private VBoxContainer _list = null!;

    public override void _Ready()
    {
        Hide();
        MouseFilter = MouseFilterEnum.Ignore;
        SetProcessInput(false);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        ZAsRelative = false;
        ZIndex = 230;
        AddThemeConstantOverride("margin_right", RightMargin);
        AddThemeConstantOverride("margin_top", TopMargin);
        AddChild(_targets);

        _panel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.08f, 0.09f, 0.13f, 0.96f),
            BorderColor = new Color(0.83f, 0.66f, 0.4f, 0.9f),
            ShadowColor = new Color(0f, 0f, 0f, 0.5f),
            ShadowSize = 10,
            ContentMarginLeft = 16, ContentMarginRight = 16,
            ContentMarginTop = 10, ContentMarginBottom = 12
        };
        style.SetBorderWidthAll(2);
        style.SetCornerRadiusAll(10);
        _panel.AddThemeStyleboxOverride("panel", style);
        AddChild(_panel);
        _list = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _list.AddThemeConstantOverride("separation", 6);
        var column = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        column.AddThemeConstantOverride("separation", 10);
        _panel.AddChild(column);
        column.AddChild(_list);
        column.AddChild(_guide);
        _panel.MinimumSizeChanged += RepositionIfVisible;

        RunEventHub.LocalCardHovered += OnNativeHover;
        ManualMarkOverlay.PickingStarted += ClearAll;
        TeammateCardSlot.PreviewHoverChanged += OnTrayHover;
        RunEventHub.CombatStateChanged += OnCombatChanged;
        RunEventHub.PlayerTurnReadinessChanged += OnPlayerChanged;
        RunEventHub.PlayerSynced += OnPlayerChanged;
        RunEventHub.PlayerConnectivityChanged += OnConnectivityChanged;
        RunEventHub.ComboPeersChanged += OnPeersChanged;
        RunEventHub.ComboPingReceived += OnPing;
        RunEventHub.LocaleChanged += QueueRefresh;
        RunEventHub.HudOcclusionChanged += OnOcclusionChanged;
        RunEventHub.TurnScopeChanged += ClearAll;
        RunEventHub.TargetingBegan += ClearAll;
        RunEventHub.WindowFocusLost += ClearFocus;
        ReminderCoordinator.Instance.OverlayVisibilityChanged += OnOcclusionChanged;
        PlayCardDebuffReminder.ToastHeightChanged += OnToastHeightChanged;
        CardReminderSettings.SettingsAreaChanged += OnSettingsChanged;
    }

    public override void _ExitTree()
    {
        _panel.MinimumSizeChanged -= RepositionIfVisible;
        RunEventHub.LocalCardHovered -= OnNativeHover;
        ManualMarkOverlay.PickingStarted -= ClearAll;
        TeammateCardSlot.PreviewHoverChanged -= OnTrayHover;
        RunEventHub.CombatStateChanged -= OnCombatChanged;
        RunEventHub.PlayerTurnReadinessChanged -= OnPlayerChanged;
        RunEventHub.PlayerSynced -= OnPlayerChanged;
        RunEventHub.PlayerConnectivityChanged -= OnConnectivityChanged;
        RunEventHub.ComboPeersChanged -= OnPeersChanged;
        RunEventHub.ComboPingReceived -= OnPing;
        RunEventHub.LocaleChanged -= QueueRefresh;
        RunEventHub.HudOcclusionChanged -= OnOcclusionChanged;
        RunEventHub.TurnScopeChanged -= ClearAll;
        RunEventHub.TargetingBegan -= ClearAll;
        RunEventHub.WindowFocusLost -= ClearFocus;
        ReminderCoordinator.Instance.OverlayVisibilityChanged -= OnOcclusionChanged;
        PlayCardDebuffReminder.ToastHeightChanged -= OnToastHeightChanged;
        CardReminderSettings.SettingsAreaChanged -= OnSettingsChanged;
        ClearFocus();
        if (GodotObject.IsInstanceValid(_incoming)) _incoming!.QueueFree();
        _incoming = null;
        base._ExitTree();
    }

    private void OnCombatChanged(CombatState _) => OnPeersChanged();
    private void OnPlayerChanged(Player _) => OnPeersChanged();
    private void OnConnectivityChanged(ulong _) => OnPeersChanged();

    private void OnPeersChanged()
    {
        _incoming?.DismissIfExpired();
        QueueRefresh();
    }

    private void OnPing(ulong sender, byte[] payload)
    {
        if (!IsInsideTree() || MultiplayerHudGuard.IsHudObscuredOrHidden()
            || NRun.Instance?.GlobalUi?.TargetManager.IsInSelection == true)
        {
            return;
        }
        try
        {
            if (_pings.TryReceive(sender, payload) is not { } combo) return;
            // The preview hides when focus leaves a card. The incoming notice has its own lifetime.
            if (!GodotObject.IsInstanceValid(_incoming))
            {
                _incoming = new ComboPingToast { Name = "CardReminderComboPingToast" };
                GetParent().AddChild(_incoming);
            }
            var row = ToRow(combo, showDetails: false);
            _incoming!.Present(combo, row.First, row.Second);
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ComboPing] Could not display suggestion: {ex.Message}");
        }
    }

    private void ClearAll()
    {
        _incoming?.Dismiss();
        ClearFocus();
    }

    private void OnToastHeightChanged(float height)
    {
        _toastHeight = height == 0 ? 0 : Mathf.CeilToInt(height) + 12;
        RepositionIfVisible();
    }

    private void RepositionIfVisible()
    {
        if (Visible)
        {
            PositionPreview();
        }
    }

    private void PositionPreview()
    {
        int top = TopMargin + _toastHeight;
        // Reserve enough space for the longest tooltip, but only move a suggestion down
        // when the enlarged card would actually intersect the rendered panel.
        float occupied = _panel.GetCombinedMinimumSize().X + RightMargin + 8;
        if (LiveSlot is { } slot && slot.HoverBounds.End.X > GetGlobalRect().End.X - occupied)
        {
            // At high HUD scales the magnified card itself can occupy the top right corner.
            top = Math.Max(top, Mathf.CeilToInt(slot.HoverBounds.End.Y - GlobalPosition.Y) + 14);
        }
        AddThemeConstantOverride("margin_top", top);
    }

    private void OnSettingsChanged(CardReminderSettings.SettingsArea area)
    {
        if ((area & (CardReminderSettings.SettingsArea.Hover | CardReminderSettings.SettingsArea.Display)) != 0)
        {
            if (!CardReminderSettings.ShowComboPreview || !CardReminderSettings.ShowTeammateHandCards)
            {
                ClearFocus();
            }
            else
            {
                QueueRefresh();
            }
        }
    }

    private void OnOcclusionChanged()
    {
        if ((_focus != null || _incoming?.Visible == true) && MultiplayerHudGuard.IsHudObscuredOrHidden())
        {
            ClearAll();
        }
    }

    private void OnNativeHover(CardModel? card)
    {
        if (card == null && LiveSlot != null)
        {
            return;
        }
        if (card == null)
        {
            LeaveCard();
        }
        else
        {
            BeginFocus(card, null);
        }
    }

    private void OnTrayHover(TeammateCardSlot slot, bool entered)
    {
        if (!entered && ReferenceEquals(slot, _slot))
        {
            LeaveCard();
        }
        else if (entered && GodotObject.IsInstanceValid(slot))
        {
            BeginFocus(slot.CardModel, slot);
        }
    }

    private void BeginFocus(CardModel? card, TeammateCardSlot? slot)
    {
        ClearFocus();
        if (card == null || ManualMarkOverlay.IsPicking
            || !CardReminderSettings.ShowComboPreview || !CardReminderSettings.ShowTeammateHandCards)
        {
            return;
        }
        _slot = slot;
        _focus = card;
        if (slot != null)
        {
            // The tray has already waited. Resolve its first placement before creating the tip.
            slot.HoverBoundsChanged += RepositionIfVisible;
            Refresh();
            return;
        }

        double delay = CardReminderSettings.HoverZoomDelaySeconds;
        if (delay > 0)
        {
            _delay = CreateTween().SetIgnoreTimeScale();
            _delay.TweenInterval(delay);
            _delay.TweenCallback(Callable.From(() =>
            {
                _delay = null;
                QueueRefresh();
            }));
        }
        else
        {
            QueueRefresh();
        }
    }

    private void LeaveCard()
    {
        if (!Visible || _suggestions.Count == 0)
        {
            ClearFocus();
            return;
        }
        // Keep the suggestion reachable while the pointer crosses the combat area.
        if (_leftCard) return;
        _leftCard = true;
        if (_hoveredRow != null) return;
        _travel = new ComboPointerTravel(Time.GetTicksMsec(), DistanceToPanel(GetGlobalMousePosition()));
        SetProcessInput(true);
        CloseAfter(ComboPointerTravel.InitialMs / 1000.0);
    }

    private float DistanceToPanel(Vector2 point)
    {
        var rect = _panel.GetGlobalRect();
        return point.DistanceTo(point.Clamp(rect.Position, rect.End));
    }

    public override void _Input(InputEvent input)
    {
        if (!_leftCard || _hoveredRow != null || input is not InputEventMouseMotion motion
            || motion.ButtonMask != 0) return;
        var point = GetCanvasTransform().AffineInverse() * motion.Position;
        _travel.Observe(Time.GetTicksMsec(), DistanceToPanel(point));
    }

    private void CloseAfter(double seconds)
    {
        _leaveDelay?.Kill();
        _leaveDelay = CreateTween().SetIgnoreTimeScale();
        _leaveDelay.TweenInterval(seconds);
        _leaveDelay.TweenCallback(Callable.From(FinishTravel));
    }

    private void FinishTravel()
    {
        _leaveDelay = null;
        if (_hoveredRow != null || !_leftCard) return;
        ulong left = _travel.Remaining(Time.GetTicksMsec());
        if (left > 0) CloseAfter(left / 1000.0);
        else ClearFocus();
    }

    private void ClearFocus()
    {
        _leftCard = false;
        SetProcessInput(false);
        _travel = default;
        _leaveDelay?.Kill();
        _leaveDelay = null;
        _queued = false;
        _delay?.Kill();
        _delay = null;
        _focus = null;
        if (GodotObject.IsInstanceValid(_slot))
        {
            _slot!.HoverBoundsChanged -= RepositionIfVisible;
        }
        ClearPreview();
        _slot = null;
    }

    private void ClearPreview()
    {
        HidePanel();
        if (ReferenceEquals(ActiveRoles, _roles) || ReferenceEquals(ActiveRoles, _focusedPair))
        {
            ActiveRoles = null;
            _roles.Clear();
            HighlightsChanged?.Invoke();
        }
    }

    private void HidePanel()
    {
        EndRowHover(restore: false);
        if (GodotObject.IsInstanceValid(_guide)) _guide.Stop();
        LiveSlot?.SetHoverTipReserve(0f);
        _suggestions = [];
        Hide();
    }

    private void QueueRefresh()
    {
        if (_queued || _focus == null || _delay != null)
        {
            return;
        }
        _queued = true;
        Callable.From(() =>
        {
            if (_queued)
            {
                Refresh();
            }
        }).CallDeferred();
    }

    private void Refresh()
    {
        _queued = false;
        if (!GodotObject.IsInstanceValid(this) || !IsInsideTree() || _focus == null || _delay != null)
        {
            return;
        }
        try
        {
            if ((_slot != null && LiveSlot == null)
                || !CardReminderSettings.ShowComboPreview || !CardReminderSettings.ShowTeammateHandCards
                || NPlayerHand.Instance is not { CurrentMode: NPlayerHand.Mode.Play, InCardPlay: false }
                || MultiplayerHudGuard.IsHudObscuredOrHidden() || NRun.Instance?.GlobalUi?.TargetManager.IsInSelection == true)
            {
                ClearFocus();
                return;
            }

            var context = TeammateHudCoordinator.GetCombatContext(_focus.CombatState);
            var combos = ReminderRuleEngine.Default.CollectHandCombos(_focus, _roles, context);
            if (combos.Count == 0)
            {
                if (_leftCard) ClearFocus();
                else ClearPreview();
                return;
            }
            // Hand instances can change even if the three displayed rows remain identical.
            string style = CardReminderSettings.ComboPreviewStyle;
            if (style == "outline")
            {
                if (_leftCard) ClearFocus();
                else
                {
                    HidePanel();
                    ShowAllMatches();
                }
                return;
            }

            var rows = combos.Select(combo => ToRow(combo, style == "details")).ToArray();
            _suggestions = combos;
            if (!_rows.SequenceEqual(rows))
            {
                bool crossing = _hoveredRow != null && _leftCard;
                EndRowHover(restore: false);
                Render(rows);
                _rows = rows;
                if (crossing) CloseAfter(0.75);
            }
            // The actual cards and targets can change while the row text stays identical.
            if (_hoveredIndex >= 0 && _hoveredIndex < combos.Count) FocusPair(combos[_hoveredIndex]);
            else ShowAllMatches();
            PositionPreview();
            Show();
            _guide.TryShow();
            LiveSlot?.SetHoverTipReserve(ReservedWidth);
        }
        catch (Exception ex)
        {
            ClearFocus();
            Entry.Logger.Warn($"[HandComboPreview] Could not preview hand: {ex.Message}");
        }
    }

    private static PreviewRow ToRow(HandCombo combo, bool showDetails)
    {
        string name = MultiplayerPlayerInfo.GetPlayerDisplayName(combo.Teammate);
        var playerName = new System.Globalization.StringInfo(name);
        if (playerName.LengthInTextElements > 8)
        {
            name = string.Format(ShowMoreText.Get("combo_short_name"), playerName.SubstringByTextElements(0, 7));
        }
        string Step(CardModel card) => string.Format(ShowMoreText.Get("combo_step"),
            card.Owner == combo.Teammate ? name : ShowMoreText.Get("combo_you"), card.Title);
        string? detail = null;
        if (showDetails)
        {
            detail = string.Format(ShowMoreText.Get(combo.Reason), combo.EnergyGap, combo.EnergyGift);
            if (combo.OtherChoices > 0)
            {
                detail = string.Format(ShowMoreText.Get("combo_choices"), detail, combo.OtherChoices);
            }
        }
        return new PreviewRow(Step(combo.First), Step(combo.Second), combo.Teammate.Character.IconTexture,
            combo.First.Owner == combo.Teammate, DebuffVisualCatalog.ResolveComboIcon(combo), combo.EnergyAdjustment,
            detail, RunEventHub.CanPing(combo.Teammate.NetId) ? combo.Teammate.NetId : null,
            combo.Benefit is { } gain ? ShowMoreText.BenefitText(gain) : null, combo.Benefit?.Kind,
            combo.Benefit switch
            {
                { EnablesKill: true } => ShowMoreText.Get("combo_kill"),
                { PreventsDeath: true } => ShowMoreText.Get("combo_save"),
                _ => null
            });
    }

    private void Render(PreviewRow[] rows)
    {
        foreach (Node child in _list.GetChildren())
        {
            _list.RemoveChild(child);
            child.QueueFree();
        }

        for (int index = 0; index < rows.Length; index++)
        {
            PreviewRow row = rows[index];
            if (_list.GetChildCount() > 0)
            {
                _list.AddChild(new ColorRect
                {
                    MouseFilter = MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(0, 1),
                    Color = new Color(1f, 0.9f, 0.7f, 0.22f)
                });
            }
            var steps = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            steps.AddThemeConstantOverride("separation", 8);
            if (row.EffectIcon != null)
            {
                steps.AddChild(EffectIcon(row.EffectIcon, row.EnergyAdjustment));
            }
            float stepWidth = row.PingTarget.HasValue ? 170 : 205;
            steps.AddChild(PlayStep(row.First, ComboCardHighlight.FirstColor, stepWidth,
                row.TeammateFirst ? row.CharacterIcon : null));
            steps.AddChild(TextLabel(ShowMoreText.Get("combo_arrow"), StsColors.cream, 20));
            steps.AddChild(PlayStep(row.Second, ComboCardHighlight.SecondColor, stepWidth,
                row.TeammateFirst ? null : row.CharacterIcon));
            if (row.Benefit != null)
            {
                Color tint = row.BenefitKind switch
                {
                    ComboBenefitKind.Damage => new Color("ffac86"),
                    ComboBenefitKind.Block => new Color("98ddff"),
                    _ => new Color("a7e8bb")
                };
                var gain = TextLabel(row.Benefit, tint, 18);
                gain.Name = "ComboBenefit";
                gain.HorizontalAlignment = HorizontalAlignment.Right;
                gain.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                gain.SizeFlagsVertical = SizeFlags.ShrinkCenter;
                steps.AddChild(gain);
            }
            if (row.Outcome != null)
            {
                var outcome = TextLabel(row.Outcome, ComboCardHighlight.FirstColor, 17);
                outcome.Name = "ComboOutcome";
                outcome.SizeFlagsVertical = SizeFlags.ShrinkCenter;
                steps.AddChild(outcome);
            }
            if (row.PingTarget == null) BindRowHover(steps, index);
            _list.AddChild(row.PingTarget is ulong peer ? ClickableSteps(steps, index, peer) : steps);
            if (row.Detail != null)
            {
                var detail = TextLabel(row.Detail, StsColors.cream, 17);
                BindRowHover(detail, index);
                _list.AddChild(detail);
            }
        }
    }

    private static HBoxContainer PlayStep(string text, Color color, float maxWidth, Texture2D? portrait)
    {
        var step = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        step.AddThemeConstantOverride("separation", CharacterIconGap);
        if (portrait != null && GodotObject.IsInstanceValid(portrait))
        {
            step.AddChild(new TextureRect
            {
                Name = "ComboCharacterIcon",
                Texture = portrait,
                CustomMinimumSize = new Vector2(CharacterIconSize, CharacterIconSize),
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore
            });
        }
        var label = TextLabel(text, color, 20, maxWidth);
        label.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        step.AddChild(label);
        return step;
    }

    private Control ClickableSteps(HBoxContainer steps, int index, ulong peer)
    {
        var hitbox = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        var button = new Button
        {
            Name = "ComboPingButton",
            Text = ShowMoreText.Get("combo_ping_send"),
            Alignment = HorizontalAlignment.Right,
            FocusMode = FocusModeEnum.None,
            MouseDefaultCursorShape = CursorShape.PointingHand,
            MouseFilter = MouseFilterEnum.Stop,
            Flat = true
        };
        button.AddThemeFontSizeOverride("font_size", 17);
        button.AddThemeColorOverride("font_color", new Color(0.66f, 0.93f, 0.88f));
        button.AddThemeStyleboxOverride("hover", new StyleBoxFlat { BgColor = new Color(0.27f, 0.56f, 0.52f, 0.33f) });
        BindRowHover(button, index);
        button.Pressed += () => SendSuggestion(button, index, peer);
        hitbox.AddChild(button);
        var content = new MarginContainer { MouseFilter = MouseFilterEnum.Ignore };
        content.AddThemeConstantOverride("margin_right", 68);
        content.AddChild(steps);
        hitbox.AddChild(content);
        return hitbox;
    }

    private void BindRowHover(Control row, int index)
    {
        // Local-only previews still support hover. Only a negotiated button can send a ping.
        if (row is not Button) row.MouseFilter = MouseFilterEnum.Pass;
        row.MouseEntered += () =>
        {
            if (!row.IsVisibleInTree() || index >= _suggestions.Count) return;
            _hoveredRow = row;
            _hoveredIndex = index;
            _leaveDelay?.Kill();
            SetProcessInput(false);
            _travel = default;
            FocusPair(_suggestions[index]);
        };
        row.MouseExited += () =>
        {
            if (_hoveredRow != row) return;
            EndRowHover(restore: true);
            if (_leftCard) CloseAfter(0.2);
        };
    }

    private void ShowAllMatches()
    {
        ActiveRoles = _roles;
        HighlightsChanged?.Invoke();
    }

    private void FocusPair(HandCombo selection)
    {
        _focusedPair.Clear();
        _focusedPair.Add(selection.First, selection.Second);
        ActiveRoles = _focusedPair;
        HighlightsChanged?.Invoke();
        _targets.Present(selection.Targets);
    }

    private void EndRowHover(bool restore)
    {
        _hoveredRow = null;
        _hoveredIndex = -1;
        _focusedPair.Clear();
        if (GodotObject.IsInstanceValid(_targets)) _targets.ClearTargets();
        if (restore && ReferenceEquals(ActiveRoles, _focusedPair)) ShowAllMatches();
    }

    private void SendSuggestion(Button button, int index, ulong peer)
    {
        if (!button.IsVisibleInTree() || index >= _suggestions.Count || _suggestions[index].Teammate.NetId != peer
            || _focus == null || !CardReminderSettings.ShowComboPreview || !CardReminderSettings.ShowTeammateHandCards
            || CardReminderSettings.ComboPreviewStyle == "outline" || MultiplayerHudGuard.IsHudObscuredOrHidden()
            || NPlayerHand.Instance is not { CurrentMode: NPlayerHand.Mode.Play, InCardPlay: false }
            || NRun.Instance?.GlobalUi?.TargetManager.IsInSelection == true)
        {
            return;
        }
        if (_pings.IsOnCooldown(peer)) return;
        if (!_pings.TrySend(_suggestions[index]))
        {
            QueueRefresh();
            return;
        }
        button.Text = ShowMoreText.Get("combo_ping_sent");
        var reset = button.CreateTween().SetIgnoreTimeScale();
        reset.TweenInterval(3);
        reset.TweenCallback(Callable.From(() => button.Text = ShowMoreText.Get("combo_ping_send")));
    }

    private static TextureRect EffectIcon(Texture2D texture, int adjustment)
    {
        var icon = new TextureRect
        {
            Name = "ComboEffectIcon",
            Texture = texture,
            CustomMinimumSize = new Vector2(28, 28),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore
        };
        if (adjustment != 0)
        {
            var amount = TextLabel(ShowMoreText.SignedAmount(adjustment), Colors.White, 17);
            amount.HorizontalAlignment = HorizontalAlignment.Center;
            amount.VerticalAlignment = VerticalAlignment.Center;
            amount.AddThemeColorOverride("font_outline_color", Colors.Black);
            amount.AddThemeConstantOverride("outline_size", 4);
            icon.AddChild(amount);
            amount.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }
        return icon;
    }

    private static Label TextLabel(string text, Color color, int size, float maxWidth = 0)
    {
        var label = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        if (maxWidth > 0 && label.GetCombinedMinimumSize().X > maxWidth)
        {
            label.ClipText = true;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.CustomMinimumSize = new Vector2(maxWidth, 0);
        }
        return label;
    }
}
