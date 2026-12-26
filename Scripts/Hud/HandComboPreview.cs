using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace CardReminder.Scripts;

/// <summary>One input-transparent preview per run, shared by native hand focus and the teammate trays.</summary>
public sealed partial class HandComboPreview : MarginContainer
{
    internal const float ReservedWidth = 560f;
    private const int TopMargin = 92;
    private int _toastHeight;
    private sealed record PreviewRow(string First, string Second, string Detail);
    private readonly ComboRoles<CardModel> _roles = new();
    internal static event Action? HighlightsChanged;
    internal static ComboRoles<CardModel>? ActiveRoles { get; private set; }
    private CardModel? _focus;
    private TeammateCardSlot? _slot;
    private TeammateCardSlot? LiveSlot => _slot is { } slot && GodotObject.IsInstanceValid(slot)
        && !slot.IsQueuedForDeletion() && slot.IsInsideTree() && !slot.IsExiting ? slot : null;
    private Tween? _delay;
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
        AddThemeConstantOverride("margin_right", 24);
        AddThemeConstantOverride("margin_top", TopMargin);

        var panel = new PanelContainer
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
        panel.AddThemeStyleboxOverride("panel", style);
        AddChild(panel);
        _list = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        _list.AddThemeConstantOverride("separation", 6);
        panel.AddChild(_list);

        RunEventHub.LocalCardHovered += OnNativeHover;
        TeammateCardSlot.PreviewHoverChanged += OnTrayHover;
        RunEventHub.CombatStateChanged += OnCombatChanged;
        RunEventHub.PlayerTurnReadinessChanged += OnPlayerChanged;
        RunEventHub.PlayerSynced += OnPlayerChanged;
        RunEventHub.PlayerConnectivityChanged += OnConnectivityChanged;
        RunEventHub.LocaleChanged += QueueRefresh;
        RunEventHub.HudOcclusionChanged += OnOcclusionChanged;
        RunEventHub.TurnScopeChanged += ClearFocus;
        RunEventHub.TargetingBegan += ClearFocus;
        ReminderCoordinator.Instance.OverlayVisibilityChanged += OnOcclusionChanged;
        PlayCardDebuffReminder.ToastHeightChanged += OnToastHeightChanged;
        CardReminderSettings.SettingsAreaChanged += OnSettingsChanged;
    }

    public override void _ExitTree()
    {
        RunEventHub.LocalCardHovered -= OnNativeHover;
        TeammateCardSlot.PreviewHoverChanged -= OnTrayHover;
        RunEventHub.CombatStateChanged -= OnCombatChanged;
        RunEventHub.PlayerTurnReadinessChanged -= OnPlayerChanged;
        RunEventHub.PlayerSynced -= OnPlayerChanged;
        RunEventHub.PlayerConnectivityChanged -= OnConnectivityChanged;
        RunEventHub.LocaleChanged -= QueueRefresh;
        RunEventHub.HudOcclusionChanged -= OnOcclusionChanged;
        RunEventHub.TurnScopeChanged -= ClearFocus;
        RunEventHub.TargetingBegan -= ClearFocus;
        ReminderCoordinator.Instance.OverlayVisibilityChanged -= OnOcclusionChanged;
        PlayCardDebuffReminder.ToastHeightChanged -= OnToastHeightChanged;
        CardReminderSettings.SettingsAreaChanged -= OnSettingsChanged;
        ClearFocus();
        base._ExitTree();
    }

    private void OnCombatChanged(CombatState _) => QueueRefresh();
    private void OnPlayerChanged(Player _) => QueueRefresh();
    private void OnConnectivityChanged(ulong _) => QueueRefresh();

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
        if (LiveSlot is { } slot && slot.HoverBounds.End.X > GetGlobalRect().End.X - ReservedWidth)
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
        if (_focus != null && MultiplayerHudGuard.IsHudObscuredOrHidden())
        {
            ClearFocus();
        }
    }

    private void OnNativeHover(CardModel? card)
    {
        if (card == null && LiveSlot != null)
        {
            return;
        }
        BeginFocus(card, null);
    }

    private void OnTrayHover(TeammateCardSlot slot, bool entered)
    {
        if (!entered && ReferenceEquals(slot, _slot))
        {
            ClearFocus();
        }
        else if (entered && GodotObject.IsInstanceValid(slot))
        {
            BeginFocus(slot.CardModel, slot);
        }
    }

    private void BeginFocus(CardModel? card, TeammateCardSlot? slot)
    {
        ClearFocus();
        if (card == null || !CardReminderSettings.ShowComboPreview || !CardReminderSettings.ShowTeammateHandCards)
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

    private void ClearFocus()
    {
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
        LiveSlot?.SetHoverTipReserve(0f);
        if (ReferenceEquals(ActiveRoles, _roles))
        {
            ActiveRoles = null;
            _roles.Clear();
            HighlightsChanged?.Invoke();
        }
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
            var rows = ReminderRuleEngine.Default.CollectHandCombos(_focus, _roles, context).Select(ToRow).ToArray();
            if (rows.Length == 0)
            {
                ClearPreview();
                return;
            }
            // Hand instances can change even if the three displayed rows remain identical.
            ActiveRoles = _roles;
            HighlightsChanged?.Invoke();
            if (!_rows.SequenceEqual(rows))
            {
                Render(rows);
                _rows = rows;
            }
            PositionPreview();
            Show();
            LiveSlot?.SetHoverTipReserve(ReservedWidth);
        }
        catch (Exception ex)
        {
            ClearFocus();
            Entry.Logger.Warn($"[HandComboPreview] Could not preview hand: {ex.Message}");
        }
    }

    private static PreviewRow ToRow(HandCombo combo)
    {
        string name = MultiplayerPlayerInfo.GetPlayerDisplayName(combo.Teammate);
        var playerName = new System.Globalization.StringInfo(name);
        if (playerName.LengthInTextElements > 8)
        {
            name = string.Format(ShowMoreText.Get("combo_short_name"), playerName.SubstringByTextElements(0, 7));
        }
        string Step(CardModel card) => string.Format(ShowMoreText.Get("combo_step"),
            card.Owner == combo.Teammate ? name : ShowMoreText.Get("combo_you"), card.Title);
        string detail = string.Format(ShowMoreText.Get(combo.Reason), combo.EnergyGap, combo.EnergyGift);
        if (combo.OtherChoices > 0)
        {
            detail = string.Format(ShowMoreText.Get("combo_choices"), detail, combo.OtherChoices);
        }
        return new PreviewRow(Step(combo.First), Step(combo.Second), detail);
    }

    private void Render(PreviewRow[] rows)
    {
        foreach (Node child in _list.GetChildren())
        {
            _list.RemoveChild(child);
            child.QueueFree();
        }

        foreach (PreviewRow row in rows)
        {
            if (_list.GetChildCount() > 0)
            {
                _list.AddChild(new ColorRect
                {
                    MouseFilter = MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(0, 1),
                    Color = new Color(1f, 0.9f, 0.7f, 0.22f)
                });
            }
            var steps = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            steps.AddThemeConstantOverride("separation", 10);
            steps.AddChild(TextLabel(row.First, ComboCardHighlight.FirstColor, 20, 225));
            steps.AddChild(TextLabel(ShowMoreText.Get("combo_arrow"), StsColors.cream, 20));
            steps.AddChild(TextLabel(row.Second, ComboCardHighlight.SecondColor, 20, 225));
            _list.AddChild(steps);
            _list.AddChild(TextLabel(row.Detail, StsColors.cream, 17));
        }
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
