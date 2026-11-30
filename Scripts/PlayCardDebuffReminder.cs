using System;
using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Nodes;

namespace CardReminder.Scripts;

/// <summary>
/// Full-screen click-anywhere-to-dismiss reminder overlay displayed when playing a card
/// while teammates hold enemy-debuff cards (e.g. Vulnerable / Weak).
/// </summary>
public sealed partial class PlayCardDebuffReminder : Control
{
    private static PlayCardDebuffReminder? _activeOverlay;

    private const ulong DismissGraceMsec = 120uL;
    private const float MaxPlayerNameWidth = 220f;
    private const float MaxDebuffFlowWidth = 420f;

    public static event Action? OverlayVisibilityChanged;

    private ColorRect _backdrop = null!;
    private CenterContainer _anchorBox = null!;
    private PanelContainer _cardPanel = null!;
    private bool _dismissing;
    private ulong _shownAtMsec;

    public static bool IsShowing => _activeOverlay != null && GodotObject.IsInstanceValid(_activeOverlay) && _activeOverlay.IsInsideTree() && !_activeOverlay._dismissing;

    public static void Show(IReadOnlyList<TeammateDebuffSummary> teammates, bool wasPlayIntercepted)
    {
        if (teammates.Count == 0)
        {
            return;
        }

        DismissActive();

        Node? host = ResolveOverlayHost();
        if (host == null)
        {
            return;
        }

        var overlay = new PlayCardDebuffReminder();
        overlay.BuildContent(teammates, wasPlayIntercepted);
        host.AddChild(overlay);
        _activeOverlay = overlay;
        OverlayVisibilityChanged?.Invoke();
    }

    public static void DismissActive()
    {
        bool hadOverlay = _activeOverlay != null;
        if (_activeOverlay != null && GodotObject.IsInstanceValid(_activeOverlay))
        {
            _activeOverlay.QueueFree();
        }
        _activeOverlay = null;
        if (hadOverlay)
        {
            OverlayVisibilityChanged?.Invoke();
        }
    }

    public override void _Ready()
    {
        Name = "CardReminderDebuffOverlay";
        _shownAtMsec = Time.GetTicksMsec();
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 240;
        ZAsRelative = false;

        if (GodotObject.IsInstanceValid(_backdrop))
        {
            _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }

        if (GodotObject.IsInstanceValid(_anchorBox))
        {
            _anchorBox.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            _anchorBox.OffsetBottom = -160f;
        }

        GuiInput += OnOverlayGuiInput;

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
    }

    public override void _ExitTree()
    {
        GuiInput -= OnOverlayGuiInput;
        if (GodotObject.IsInstanceValid(_cardPanel))
        {
            _cardPanel.Resized -= CenterCardPanelPivot;
        }
        bool wasActive = _activeOverlay == this;
        if (wasActive)
        {
            _activeOverlay = null;
        }
        base._ExitTree();
        if (wasActive)
        {
            OverlayVisibilityChanged?.Invoke();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (_dismissing || !IsVisibleInTree())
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
            DismissWithFade();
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
                DismissWithFade();
            }
        }
    }

    private void DismissWithFade()
    {
        if (_dismissing)
        {
            return;
        }

        _dismissing = true;
        MouseFilter = MouseFilterEnum.Ignore;
        OverlayVisibilityChanged?.Invoke();

        Tween tween = CreateTween();
        tween.TweenProperty(this, "modulate:a", 0f, 0.10)
            .SetTrans(Tween.TransitionType.Quad)
            .SetEase(Tween.EaseType.Out);
        tween.TweenCallback(Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(this))
            {
                QueueFree();
            }
        }));
    }

    private void BuildContent(IReadOnlyList<TeammateDebuffSummary> teammates, bool wasPlayIntercepted)
    {
        // Soft dim backdrop across screen so clicking anywhere cancels
        _backdrop = new ColorRect
        {
            Color = new Color(0.02f, 0.02f, 0.03f, 0.30f),
            MouseFilter = MouseFilterEnum.Ignore
        };
        AddChild(_backdrop);
        _backdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        // Centered container positioned slightly above screen center so it doesn't cover hand cards
        _anchorBox = new CenterContainer
        {
            MouseFilter = MouseFilterEnum.Ignore
        };
        AddChild(_anchorBox);
        _anchorBox.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _anchorBox.OffsetBottom = -160f;

        _cardPanel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore
        };

        var panelStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.11f, 0.09f, 0.12f, 0.96f),
            BorderColor = new Color(0.84f, 0.65f, 0.36f, 0.95f),
            ContentMarginLeft = 24,
            ContentMarginRight = 24,
            ContentMarginTop = 16,
            ContentMarginBottom = 16,
            ShadowColor = new Color(0f, 0f, 0f, 0.65f),
            ShadowSize = 14,
            ShadowOffset = new Vector2(0f, 6f)
        };
        panelStyle.SetBorderWidthAll(2);
        panelStyle.SetCornerRadiusAll(10);
        _cardPanel.AddThemeStyleboxOverride("panel", panelStyle);

        var rootColumn = new VBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore
        };
        rootColumn.AddThemeConstantOverride("separation", 10);
        _cardPanel.AddChild(rootColumn);

        // Header
        var titleLabel = new Label
        {
            Text = "队友减益卡牌提醒",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        titleLabel.AddThemeColorOverride("font_color", StsColors.gold);
        titleLabel.AddThemeFontSizeOverride("font_size", 22);
        rootColumn.AddChild(titleLabel);

        // Divider
        var sep = new Panel
        {
            CustomMinimumSize = new Vector2(280f, 1f),
            MouseFilter = MouseFilterEnum.Ignore
        };
        sep.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = new Color(0.84f, 0.65f, 0.36f, 0.35f) });
        rootColumn.AddChild(sep);

        // One row per teammate: [CharacterIcon] {PlayerName} 有 [Icon][DebuffName] ...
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
                Text = "有",
                VerticalAlignment = VerticalAlignment.Center,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            hasLabel.AddThemeColorOverride("font_color", StsColors.cream);
            hasLabel.AddThemeFontSizeOverride("font_size", 19);
            row.AddChild(hasLabel);

            float estimatedPillsWidth = 0f;
            var pills = new List<Control>(teammate.Debuffs.Count);
            foreach (DebuffInfo debuff in teammate.Debuffs)
            {
                Control pill = CreateDebuffPill(debuff);
                pills.Add(pill);
                float textWidth = measureFont != null
                    ? measureFont.GetStringSize(debuff.DisplayName, HorizontalAlignment.Left, -1, 18).X
                    : debuff.DisplayName.Length * 18f;
                float iconExtra = debuff.Icon != null ? 27f : 0f;
                float pillWidth = Math.Max(pill.GetCombinedMinimumSize().X, textWidth + iconExtra + 26f);
                estimatedPillsWidth += pillWidth + 6f;
            }

            if (teammate.Debuffs.Count > 3 || (teammate.Debuffs.Count > 2 && estimatedPillsWidth > MaxDebuffFlowWidth))
            {
                var flow = new HFlowContainer
                {
                    CustomMinimumSize = new Vector2(MaxDebuffFlowWidth, 0f),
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

            rootColumn.AddChild(row);
        }

        // Dismiss hint
        var hintLabel = new Label
        {
            Text = wasPlayIntercepted
                ? "已暂停本次出牌 · 点击任意位置关闭（再次打出将直接生效）"
                : "点击任意位置关闭",
            HorizontalAlignment = HorizontalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        hintLabel.AddThemeColorOverride("font_color", new Color(0.78f, 0.74f, 0.66f, 0.90f));
        hintLabel.AddThemeFontSizeOverride("font_size", 14);
        rootColumn.AddChild(hintLabel);

        _anchorBox.AddChild(_cardPanel);
    }

    private static Control CreateDebuffPill(DebuffInfo debuff)
    {
        var pill = new PanelContainer
        {
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };

        var style = new StyleBoxFlat
        {
            BgColor = new Color(debuff.HighlightColor.R * 0.22f, debuff.HighlightColor.G * 0.22f, debuff.HighlightColor.B * 0.22f, 0.92f),
            BorderColor = debuff.HighlightColor,
            ContentMarginLeft = 8,
            ContentMarginRight = 10,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        style.SetBorderWidthAll(2);
        style.SetCornerRadiusAll(8);
        pill.AddThemeStyleboxOverride("panel", style);

        var inner = new HBoxContainer
        {
            MouseFilter = MouseFilterEnum.Ignore
        };
        inner.AddThemeConstantOverride("separation", 5);

        if (debuff.Icon != null)
        {
            var icon = new TextureRect
            {
                Texture = debuff.Icon,
                CustomMinimumSize = new Vector2(22f, 22f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            inner.AddChild(icon);
        }

        var nameLabel = new Label
        {
            Text = debuff.DisplayName,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        nameLabel.AddThemeColorOverride("font_color", debuff.HighlightColor.Lightened(0.20f));
        nameLabel.AddThemeFontSizeOverride("font_size", 18);
        inner.AddChild(nameLabel);

        pill.AddChild(inner);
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
