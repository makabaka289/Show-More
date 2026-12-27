using Godot;
using MegaCrit.Sts2.Core.Helpers;

namespace CardReminder.Scripts;

/// <summary>One illustrative gesture. Does not synthesize or consume input.</summary>
public sealed partial class ManualMarkGuide : Control
{
    private const float Duration = 3.4f;
    private const float Width = 362, Height = 70;
    private static readonly Color Gold = ComboCardHighlight.FirstColor;
    private static readonly Color Ink = new("101b2b");
    private static readonly Color KeyFace = new("22334c");
    private static readonly Color KeyHighlight = new("ffec9d");
    private readonly StyleBoxFlat _panel = Rounded(Ink, Gold, 12);
    private readonly StyleBoxFlat _keyBase = Rounded(new Color("614f37"), new Color("614f37"), 7);
    private readonly StyleBoxFlat _key = Rounded(KeyFace, StsColors.cream, 7);
    private readonly StyleBoxFlat _mouse = Rounded(new Color("24354b"), StsColors.cream, 15);
    private readonly StyleBoxFlat _button = new() { CornerRadiusTopRight = 13 };
    private readonly Label _action = new()
    {
        Name = "GuideAction",
        MouseFilter = MouseFilterEnum.Ignore,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };
    private string _keyText = "";
    private string _actionKey = "mark_guide_hold";
    private Tween? _animation;
    private float _elapsed;
    private bool _localOnly;

    public override void _Ready()
    {
        Hide();
        SetProcessInput(false);
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetAnchorsPreset(LayoutPreset.CenterTop);
        OffsetLeft = -Width / 2;
        OffsetRight = Width / 2;
        OffsetTop = 90;
        OffsetBottom = 90 + Height;
        PivotOffset = new Vector2(Width / 2, 0);
        _panel.ShadowColor = new Color("00000080");
        _panel.ShadowSize = 9;
        _key.ShadowSize = 7;
        _action.AddThemeColorOverride("font_color", StsColors.cream);
        _action.AddThemeFontSizeOverride("font_size", 20);
        _action.Position = new Vector2(151, 0);
        _action.Size = new Vector2(Width - 163, Height);
        AddChild(_action);
    }

    public override void _ExitTree()
    {
        Stop();
        base._ExitTree();
    }

    internal void Start(bool localOnly)
    {
        if (Visible) return;
        _localOnly = localOnly;
        _actionKey = "mark_guide_hold";
        RefreshLocale();
        Animate(0);
        Show();
        _animation = CreateTween().SetIgnoreTimeScale();
        _animation.TweenMethod(Callable.From<float>(Animate), 0f, Duration, Duration);
        _animation.TweenCallback(Callable.From(Stop));
    }

    internal void Stop()
    {
        _animation?.Kill();
        _animation = null;
        Hide();
    }

    internal void RefreshLocale()
    {
        _keyText = ShowMoreText.Get("mark_guide_key");
        _action.Text = ShowMoreText.Get(_actionKey);
        QueueRedraw();
    }

    private float Ramp(float start, float end)
        => Mathf.SmoothStep(0f, 1f, Mathf.Clamp((_elapsed - start) / (end - start), 0f, 1f));

    private void Animate(float elapsed)
    {
        _elapsed = elapsed;
        string actionKey = elapsed < 1.05f ? "mark_guide_hold"
            : elapsed < 2.1f ? "mark_guide_click" : _localOnly ? "mark_guide_local" : "mark_guide_release";
        if (_actionKey != actionKey)
        {
            _actionKey = actionKey;
            _action.Text = ShowMoreText.Get(actionKey);
        }
        Modulate = new Color(Colors.White, Ramp(0, 0.16f) - Ramp(3.2f, Duration));
        Scale = Vector2.One * Mathf.Min(1f, GetParentAreaSize().X / (Width + 16));
        QueueRedraw();
    }

    public override void _Draw()
    {
        float hold = Ramp(0.72f, 0.94f) - Ramp(2.57f, 2.8f);
        float click = Ramp(1.55f, 1.66f) - Ramp(1.72f, 1.87f);
        DrawStyleBox(_panel, new Rect2(Vector2.Zero, Size));
        DrawStyleBox(_keyBase, new Rect2(20, 16, 62, 43));
        _key.BgColor = KeyFace.Lerp(Gold, hold);
        _key.BorderColor = StsColors.cream.Lerp(KeyHighlight, hold);
        _key.ShadowColor = new Color(Gold, 0.45f * hold);
        float down = 5 * hold;
        DrawStyleBox(_key, new Rect2(20, 16 + down, 62, 38));
        DrawString(ThemeDB.FallbackFont, new Vector2(20, 43 + down), _keyText,
            HorizontalAlignment.Center, 62, 22, hold > 0.5f ? Ink : StsColors.cream);
        DrawLine(new Vector2(91, 35), new Vector2(105, 35), StsColors.cream, 2, true);
        DrawLine(new Vector2(98, 28), new Vector2(98, 42), StsColors.cream, 2, true);

        float y = 13 + 3 * click;
        DrawStyleBox(_mouse, new Rect2(114, y, 30, 44));
        _button.BgColor = new Color(Gold.Lerp(Colors.White, click), Ramp(1, 1.2f) - Ramp(1.94f, 2.1f));
        DrawStyleBox(_button, new Rect2(129, y + 2, 13, 18));
        DrawLine(new Vector2(129, y), new Vector2(129, y + 20), StsColors.cream, 2, true);
        DrawLine(new Vector2(115, y + 20), new Vector2(143, y + 20), StsColors.cream, 2, true);
        float ripple = Ramp(1.61f, 2.03f);
        if (ripple is > 0 and < 1)
            DrawCircle(new Vector2(136, y + 12), 8 + 15 * ripple, new Color(Gold, 1 - ripple), false, 2, true);
    }

    private static StyleBoxFlat Rounded(Color fill, Color edge, int radius)
    {
        var style = new StyleBoxFlat { BgColor = fill, BorderColor = edge };
        style.SetBorderWidthAll(2);
        style.SetCornerRadiusAll(radius);
        return style;
    }
}
