using Godot;
using MegaCrit.Sts2.Core.Helpers;

namespace CardReminder.Scripts;

/// <summary>A one-time legend inside the preview. A fleeting hover does not consume it.</summary>
public sealed partial class ComboOrderGuide : VBoxContainer
{
    private static ComboOrderGuide? _active;
    internal static bool IsTeaching => _active != null;
    private bool _seen;
    private Tween? _lifetime;
    private readonly List<(Label Label, string Key)> _lines = [];

    public override void _Ready()
    {
        Name = "ComboOrderGuide";
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetProcessInput(false);
        _seen = CardReminderSettings.ComboGuideSeen;
        Hide();
        AddThemeConstantOverride("separation", 6);
        AddChild(new ColorRect
        {
            MouseFilter = MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(0, 1),
            Color = new Color("bfa68077")
        });
        var samples = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore, Alignment = AlignmentMode.Center };
        samples.AddThemeConstantOverride("separation", 18);
        AddChild(samples);
        var first = ComboCardHighlight.FirstColor;
        var second = ComboCardHighlight.SecondColor;
        samples.AddChild(Sample("combo_guide_first", first, first));
        samples.AddChild(Sample("combo_guide_second", second, second));
        samples.AddChild(Sample("combo_guide_both", first, second));
        AddChild(Text("combo_guide_hover", new Color("c1cddd"), 16));
        RunEventHub.LocaleChanged += RefreshText;
    }

    public override void _ExitTree()
    {
        RunEventHub.LocaleChanged -= RefreshText;
        Stop();
        base._ExitTree();
    }

    internal void TryShow()
    {
        if (_seen || Visible || ManualMarkOverlay.BannerActive || !GetParent<Control>().IsVisibleInTree()) return;
        _active = this;
        Show();
        _lifetime = CreateTween().SetIgnoreTimeScale();
        _lifetime.TweenInterval(0.85);
        _lifetime.TweenCallback(Callable.From(() =>
        {
            if (!IsVisibleInTree()) return;
            _seen = true;
            CardReminderSettings.MarkComboGuideSeen();
        }));
        _lifetime.TweenInterval(3);
        _lifetime.TweenCallback(Callable.From(Stop));
    }

    internal void Stop()
    {
        if (ReferenceEquals(_active, this)) _active = null;
        _lifetime?.Kill();
        _lifetime = null;
        Hide();
    }

#if CARDREMINDER_TEST
    internal void ReloadForTest(bool seen)
    {
        Stop();
        _seen = seen;
    }
#endif

    private Control Sample(string key, Color left, Color right)
    {
        var sample = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        sample.AddThemeConstantOverride("separation", 6);
        var icon = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(16, 22),
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        icon.Draw += () =>
        {
            icon.DrawRect(new Rect2(2, 2, 12, 18), new Color("30435d"));
            icon.DrawPolyline([new(8, 2), new(3, 2), new(2, 3), new(2, 19), new(3, 20), new(8, 20)], left, 2.5f, true);
            icon.DrawPolyline([new(8, 2), new(13, 2), new(14, 3), new(14, 19), new(13, 20), new(8, 20)], right, 2.5f, true);
        };
        sample.AddChild(icon);
        sample.AddChild(Text(key, left == right ? left : StsColors.cream, 18));
        return sample;
    }

    private Label Text(string key, Color color, int fontSize)
    {
        var label = new Label
        {
            Text = ShowMoreText.Get(key), MouseFilter = MouseFilterEnum.Ignore,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        label.AddThemeColorOverride("font_color", color);
        label.AddThemeFontSizeOverride("font_size", fontSize);
        _lines.Add((label, key));
        return label;
    }

    private void RefreshText()
    {
        foreach (var (label, key) in _lines) label.Text = ShowMoreText.Get(key);
    }
}
