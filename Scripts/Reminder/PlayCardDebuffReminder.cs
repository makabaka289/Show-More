using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;

namespace CardReminder.Scripts;

/// <summary>
/// Shows teammate synergy effects as a passive hint or an opt-in play confirmation.
/// Layout: [Character Icon] [Player Name] 有 [Buff/Debuff Icon(s)]
/// </summary>
public sealed partial class PlayCardDebuffReminder : Control
{
    private const ulong DismissGraceMsec = 120uL;
    private const double PassiveLifetimeSeconds = 3.0;
    private const float MaxPlayerNameWidth = 220f;
    private const float MaxIconFlowWidth = 280f;
    private const float PillIconSize = 24f;

    private Control _anchorBox = null!;
    private VBoxContainer? _rootColumn;
    private PanelContainer _cardPanel = null!;
    private Tween? _toastLifetime;
    private bool _wasPlayIntercepted;
    private bool _dismissing;
    private ulong _shownAtMsec;

    internal event Action<PlayCardDebuffReminder>? Closed;
    internal static event Action<float>? ToastHeightChanged;

    internal bool IsShowing => IsInsideTree() && !_dismissing;

    internal static PlayCardDebuffReminder? Create(
        IReadOnlyList<TeammateDebuffSummary> teammates, bool wasPlayIntercepted)
    {
        if (ResolveOverlayHost() is not { } host)
        {
            return null;
        }

        var overlay = new PlayCardDebuffReminder { _wasPlayIntercepted = wasPlayIntercepted };
        overlay.BuildContent(teammates);
        host.AddChild(overlay);
        return overlay;
    }

    public override void _Ready()
    {
        Name = "CardReminderDebuffOverlay";
        _shownAtMsec = Time.GetTicksMsec();
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = _wasPlayIntercepted ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
        SetProcessInput(_wasPlayIntercepted);
        ZIndex = 240;
        ZAsRelative = false;

        _anchorBox.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        if (_wasPlayIntercepted)
        {
            _anchorBox.OffsetBottom = -160f;
            GuiInput += OnOverlayGuiInput;
        }

        // Subtle pop-in animation centered around panel midpoint
        Modulate = new Color(1f, 1f, 1f, 0f);
        if (GodotObject.IsInstanceValid(_cardPanel))
        {
            _cardPanel.Resized += CenterCardPanelPivot;
            Vector2 initialSize = _cardPanel.Size.X > 1f ? _cardPanel.Size : _cardPanel.GetCombinedMinimumSize();
            _cardPanel.PivotOffset = initialSize * 0.5f;
            _cardPanel.Scale = new Vector2(0.92f, 0.92f);
            CallDeferred(nameof(CenterCardPanelPivot));
        }

        Tween tween = CreateTween().SetParallel();
        tween.TweenProperty(this, "modulate:a", 1f, 0.14)
            .SetTrans(Tween.TransitionType.Cubic)
            .SetEase(Tween.EaseType.Out);
        if (GodotObject.IsInstanceValid(_cardPanel))
        {
            tween.TweenProperty(_cardPanel, "scale", Vector2.One, 0.16)
                .SetTrans(Tween.TransitionType.Back)
                .SetEase(Tween.EaseType.Out);
        }
        RestartToastLifetime();
    }

    internal void RestartToastLifetime()
    {
        if (_wasPlayIntercepted || _dismissing)
        {
            return;
        }

        _toastLifetime?.Kill();
        _toastLifetime = CreateTween().SetPauseMode(Tween.TweenPauseMode.Process).SetIgnoreTimeScale();
        _toastLifetime.TweenInterval(PassiveLifetimeSeconds);
        _toastLifetime.TweenCallback(Callable.From(Dismiss));
    }

    public override void _ExitTree()
    {
        if (_wasPlayIntercepted)
        {
            GuiInput -= OnOverlayGuiInput;
        }
        if (GodotObject.IsInstanceValid(_cardPanel))
        {
            _cardPanel.Resized -= CenterCardPanelPivot;
        }
        if (!_dismissing)
        {
            _dismissing = true;
            Closed?.Invoke(this);
        }
        base._ExitTree();
    }

    public override void _Input(InputEvent @event)
    {
        if (!_wasPlayIntercepted || _dismissing || !IsVisibleInTree())
        {
            return;
        }

        bool isDiscretePress = @event is InputEventMouseButton { Pressed: true }
            or InputEventKey { Pressed: true }
            or InputEventJoypadButton { Pressed: true };

        bool isGamepadDismissAction = @event.IsActionPressed(MegaInput.select)
            || @event.IsActionPressed(MegaInput.cancel)
            || @event.IsActionPressed(MegaInput.confirm)
            || @event.IsActionPressed(MegaInput.back)
            || @event.IsActionPressed(MegaInput.pauseAndBack);

        if (!isDiscretePress && !isGamepadDismissAction)
        {
            return;
        }

        // Always swallow clicks, hotkeys (1-9, E, etc.), and gamepad presses while overlay is active,
        // including during the 120ms protection window so no input leaks through to combat.
        GetViewport()?.SetInputAsHandled();

        if (Time.GetTicksMsec() - _shownAtMsec < DismissGraceMsec)
        {
            return;
        }

        if (@event is InputEventMouseButton { Pressed: true }
            || @event is InputEventKey { Pressed: true, Keycode: Key.Escape or Key.Space or Key.Enter }
            || isGamepadDismissAction)
        {
            Close(fade: true);
        }
    }

    private void CenterCardPanelPivot()
    {
        if (!GodotObject.IsInstanceValid(_cardPanel))
        {
            return;
        }

        Vector2 size = _cardPanel.Size.X > 1f ? _cardPanel.Size : _cardPanel.GetCombinedMinimumSize();
        _cardPanel.PivotOffset = size * 0.5f;
        if (!_wasPlayIntercepted && !_dismissing)
        {
            ToastHeightChanged?.Invoke(size.Y);
        }
    }

    private void OnOverlayGuiInput(InputEvent @event)
    {
        if (_dismissing)
        {
            return;
        }

        if (@event is InputEventMouseButton { Pressed: true })
        {
            AcceptEvent();
            if (Time.GetTicksMsec() - _shownAtMsec >= DismissGraceMsec)
            {
                Close(fade: true);
            }
        }
    }

    internal void Dismiss() => Close(fade: false);

    private void Close(bool fade)
    {
        if (_dismissing)
        {
            return;
        }

        _dismissing = true;
        _toastLifetime?.Kill();
        if (!_wasPlayIntercepted)
        {
            ToastHeightChanged?.Invoke(0);
        }
        MouseFilter = MouseFilterEnum.Ignore;
        SetProcessInput(false);

        if (fade)
        {
            Tween tween = CreateTween();
            tween.TweenProperty(this, "modulate:a", 0f, 0.10)
                .SetTrans(Tween.TransitionType.Quad)
                .SetEase(Tween.EaseType.Out);
            tween.TweenCallback(Callable.From(QueueFree));
        }
        else
        {
            Hide();
            QueueFree();
        }

        Closed?.Invoke(this);
    }

    private void BuildContent(IReadOnlyList<TeammateDebuffSummary> teammates)
    {
        if (_wasPlayIntercepted)
        {
            var backdrop = new ColorRect
            {
                Color = new Color(0.02f, 0.02f, 0.03f, 0.30f),
                MouseFilter = MouseFilterEnum.Ignore
            };
            AddChild(backdrop);
            backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _anchorBox = new CenterContainer();
        }
        else
        {
            var margin = new MarginContainer();
            margin.AddThemeConstantOverride("margin_top", 92);
            margin.AddThemeConstantOverride("margin_right", 24);
            _anchorBox = margin;
        }

        _anchorBox.MouseFilter = MouseFilterEnum.Ignore;
        AddChild(_anchorBox);
        _cardPanel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ShrinkEnd,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };

        var panelStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.09f, 0.12f, 0.96f),
            BorderColor = new Color(0.84f, 0.65f, 0.36f, 0.95f),
            ContentMarginLeft = _wasPlayIntercepted ? 22 : 12,
            ContentMarginRight = _wasPlayIntercepted ? 22 : 12,
            ContentMarginTop = _wasPlayIntercepted ? 14 : 8,
            ContentMarginBottom = _wasPlayIntercepted ? 14 : 8,
            ShadowColor = new Color(0f, 0f, 0f, 0.65f),
            ShadowSize = 14,
            ShadowOffset = new Vector2(0f, 6f)
        };
        panelStyle.SetBorderWidthAll(2);
        panelStyle.SetCornerRadiusAll(10);
        _cardPanel.AddThemeStyleboxOverride("panel", panelStyle);

        _anchorBox.AddChild(_cardPanel);
        RenderRows(teammates);
    }

    internal void RenderRows(IReadOnlyList<TeammateDebuffSummary> teammates)
    {
        if (_rootColumn != null)
        {
            _cardPanel.RemoveChild(_rootColumn);
            _rootColumn.QueueFree();
        }

        var rootColumn = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore
        };
        rootColumn.AddThemeConstantOverride("separation", _wasPlayIntercepted ? 10 : 6);
        _cardPanel.AddChild(rootColumn);
        _rootColumn = rootColumn;

        float maxFlowWidth = _wasPlayIntercepted ? MaxIconFlowWidth : 210f;
        Font? measureFont = ThemeDB.FallbackFont;
        foreach (TeammateDebuffSummary teammate in teammates)
        {
            var row = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = MouseFilterEnum.Ignore
            };
            row.AddThemeConstantOverride("separation", 8);

            if (teammate.Player.Character.IconTexture != null)
            {
                var charIcon = new TextureRect
                {
                    Texture = teammate.Player.Character.IconTexture,
                    CustomMinimumSize = new Vector2(28f, 28f),
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    SizeFlagsVertical = SizeFlags.ShrinkCenter,
                    MouseFilter = MouseFilterEnum.Ignore
                };
                row.AddChild(charIcon);
            }

            var playerLabel = new Label
            {
                Text = teammate.PlayerName,
                VerticalAlignment = VerticalAlignment.Center,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            playerLabel.AddThemeColorOverride("font_color", StsColors.gold);
            playerLabel.AddThemeFontSizeOverride("font_size", 20);
            float measuredNameWidth = measureFont != null
                ? measureFont.GetStringSize(teammate.PlayerName, HorizontalAlignment.Left, -1, 20).X
                : teammate.PlayerName.Length * 14f;
            if (measuredNameWidth > MaxPlayerNameWidth)
            {
                playerLabel.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
                playerLabel.ClipText = true;
                playerLabel.CustomMinimumSize = new Vector2(MaxPlayerNameWidth, 0f);
            }
            row.AddChild(playerLabel);

            var hasLabel = new Label
            {
                Text = ShowMoreText.Get(teammate.Missed != null ? "toast_lead" : "has_debuff"),
                VerticalAlignment = VerticalAlignment.Center,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            hasLabel.AddThemeColorOverride("font_color", StsColors.cream);
            hasLabel.AddThemeFontSizeOverride("font_size", 19);
            row.AddChild(hasLabel);

            var pills = new List<Control>(teammate.Debuffs.Count);
            foreach (DebuffInfo debuff in teammate.Debuffs)
            {
                pills.Add(CreateDebuffPill(debuff));
            }

            const float estimatedPillWidth = PillIconSize + 18f;
            float estimatedTotalWidth = pills.Count * estimatedPillWidth;
            if (pills.Count > 5 || (pills.Count > 1 && estimatedTotalWidth > maxFlowWidth))
            {
                var flow = new HFlowContainer
                {
                    CustomMinimumSize = new Vector2(maxFlowWidth, 0f),
                    SizeFlagsVertical = SizeFlags.ShrinkCenter,
                    MouseFilter = MouseFilterEnum.Ignore
                };
                flow.AddThemeConstantOverride("h_separation", 6);
                flow.AddThemeConstantOverride("v_separation", 6);
                foreach (Control pill in pills)
                {
                    flow.AddChild(pill);
                }
                row.AddChild(flow);
            }
            else
            {
                foreach (Control pill in pills)
                {
                    row.AddChild(pill);
                }
            }

            if (teammate.Missed is { Benefit: { } benefit } opportunity)
            {
                var title = new Label
                {
                    Name = "MissedCardTitle", Text = opportunity.First.Title, MouseFilter = MouseFilterEnum.Ignore,
                    SizeFlagsVertical = SizeFlags.ShrinkCenter
                };
                title.AddThemeFontSizeOverride("font_size", 19);
                if (title.GetCombinedMinimumSize().X > 190)
                {
                    title.ClipText = true;
                    title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
                    title.CustomMinimumSize = new Vector2(190, 0);
                }
                row.AddChild(title);
                var gain = new Label
                {
                    Name = "MissedBenefit", Text = string.Format(ShowMoreText.Get("toast_gain"),
                        ShowMoreText.BenefitText(benefit)),
                    SizeFlagsVertical = SizeFlags.ShrinkCenter, MouseFilter = MouseFilterEnum.Ignore
                };
                gain.AddThemeFontSizeOverride("font_size", 19);
                gain.AddThemeColorOverride("font_color", benefit.Kind == ComboBenefitKind.Block
                    ? new Color("98ddff") : new Color("ffac86"));
                row.AddChild(gain);
            }
            rootColumn.AddChild(row);
        }

        if (_wasPlayIntercepted)
        {
            var sep = new Panel
            {
                CustomMinimumSize = new Vector2(240f, 1f),
                MouseFilter = MouseFilterEnum.Ignore
            };
            sep.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.84f, 0.65f, 0.36f, 0.35f) });
            rootColumn.AddChild(sep);

            var hintLabel = new Label
            {
                Text = ShowMoreText.Get("paused_hint"),
                HorizontalAlignment = HorizontalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore
            };
            hintLabel.AddThemeColorOverride("font_color", new Color(0.78f, 0.74f, 0.66f, 0.90f));
            hintLabel.AddThemeFontSizeOverride("font_size", 14);
            rootColumn.AddChild(hintLabel);
        }
    }

    private static Control CreateDebuffPill(DebuffInfo debuff)
    {
        var pill = new PanelContainer
        {
            Name = $"EffectPill_{debuff.PowerId.Replace('.', '_')}",
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        pill.SetMeta("power_id", debuff.PowerId);

        var style = new StyleBoxFlat
        {
            BgColor = new Color(debuff.HighlightColor.R * 0.22f, debuff.HighlightColor.G * 0.22f, debuff.HighlightColor.B * 0.22f, 0.92f),
            BorderColor = debuff.HighlightColor,
            ContentMarginLeft = 4,
            ContentMarginRight = 4,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        style.SetBorderWidthAll(2);
        style.SetCornerRadiusAll(8);
        pill.AddThemeStyleboxOverride("panel", style);

        Texture2D? iconTexture = debuff.Icon ?? DebuffVisualCatalog.ResolveMissingDebuffIcon();
        if (iconTexture != null)
        {
            var icon = new TextureRect
            {
                Texture = iconTexture,
                CustomMinimumSize = new Vector2(PillIconSize, PillIconSize),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            pill.AddChild(icon);
        }
        else
        {
            var fallbackDot = new Panel
            {
                CustomMinimumSize = new Vector2(PillIconSize, PillIconSize),
                MouseFilter = MouseFilterEnum.Ignore
            };
            var dotStyle = new StyleBoxFlat { BgColor = debuff.HighlightColor };
            dotStyle.SetCornerRadiusAll(8);
            fallbackDot.AddThemeStyleboxOverride("panel", dotStyle);
            pill.AddChild(fallbackDot);
        }

        return pill;
    }

    private static Node? ResolveOverlayHost()
    {
        if (NRun.Instance?.GlobalUi is { } globalUi && GodotObject.IsInstanceValid(globalUi))
        {
            return globalUi;
        }

        if (NGame.Instance is { } game && GodotObject.IsInstanceValid(game))
        {
            return game;
        }

        return null;
    }
}
