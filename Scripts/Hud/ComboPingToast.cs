using Godot;
using MegaCrit.Sts2.Core.Helpers;

namespace CardReminder.Scripts;

/// <summary>A short, passive request. It never selects or plays a card.</summary>
public sealed partial class ComboPingToast : MarginContainer
{
    private Label _heading = null!;
    private Label _first = null!;
    private Label _arrow = null!;
    private Label _second = null!;
    private HandCombo? _combo;
    private Tween? _lifetime;

    public override void _Ready()
    {
        Hide();
        MouseFilter = MouseFilterEnum.Ignore;
        SetProcessInput(false);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        ZAsRelative = false;
        ZIndex = 231;
        ManualMarkOverlay.BannerChanged += PositionToast;
        PositionToast();

        var panel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(0.06f, 0.09f, 0.13f, 0.96f),
            BorderColor = new Color(0.46f, 0.85f, 0.77f, 0.9f),
            ContentMarginLeft = 18, ContentMarginRight = 18,
            ContentMarginTop = 9, ContentMarginBottom = 11
        };
        style.SetBorderWidthAll(2);
        style.SetCornerRadiusAll(10);
        panel.AddThemeStyleboxOverride("panel", style);
        AddChild(panel);
        var column = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        panel.AddChild(column);
        _heading = MakeLabel(StsColors.cream, 17);
        column.AddChild(_heading);
        var order = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Center };
        order.AddThemeConstantOverride("separation", 10);
        column.AddChild(order);
        order.AddChild(_first = MakeLabel(ComboCardHighlight.FirstColor, 21));
        order.AddChild(_arrow = MakeLabel(StsColors.cream, 21));
        order.AddChild(_second = MakeLabel(ComboCardHighlight.SecondColor, 21));
    }

    public override void _ExitTree()
    {
        ManualMarkOverlay.BannerChanged -= PositionToast;
        base._ExitTree();
    }

    private void PositionToast() => AddThemeConstantOverride("margin_top", ManualMarkOverlay.BannerActive ? 212 : 92);

    private static Label MakeLabel(Color color, int fontSize)
    {
        var label = new Label { MouseFilter = MouseFilterEnum.Ignore, HorizontalAlignment = HorizontalAlignment.Center };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    internal void Present(HandCombo combo, string first, string second)
    {
        _combo = combo;
        _heading.Text = ShowMoreText.Get(combo.First.Owner == combo.Teammate ? "combo_ping_follow" : "combo_ping_lead");
        _first.Text = first;
        _arrow.Text = ShowMoreText.Get("combo_arrow");
        _second.Text = second;
        Show();
        _lifetime?.Kill();
        _lifetime = CreateTween().SetIgnoreTimeScale();
        _lifetime.TweenInterval(3.4);
        _lifetime.TweenCallback(Callable.From(Dismiss));
    }

    internal void DismissIfExpired()
    {
        if (_combo is not { } combo) return;
        if (!RunEventHub.CanPing(combo.Teammate.NetId)
            || ComboPingService.Recheck(combo.First, combo.Second)?.Reason != combo.Reason)
        {
            Dismiss();
        }
    }

    internal void Dismiss()
    {
        _lifetime?.Kill();
        _lifetime = null;
        _combo = null;
        Hide();
    }
}
