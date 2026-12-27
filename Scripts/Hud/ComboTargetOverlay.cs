using Godot;
using MegaCrit.Sts2.Core.Entities.Creatures;

namespace CardReminder.Scripts;

/// <summary>Passive enemy brackets for the currently hovered suggestion. The first target is preferred.</summary>
public sealed partial class ComboTargetOverlay : Control
{
    private static readonly Color Gold = new("ffdf93");
    private static readonly Color White = new("f1f6ffd0");
    private static readonly Color Ink = new("0b111fdf");
    private readonly Vector2[] _corner = new Vector2[3];
    private IReadOnlyList<Creature> _targets = [];
    private Rect2[] _boxes = [];

#if CARDREMINDER_TEST
    private readonly List<Creature> _drawn = [];
    internal IReadOnlyList<Creature> DrawnTargets => _drawn;
#endif

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetProcessInput(false);
        SetProcess(false);
        ZIndex = -1; // Below the preview panel, relative to its HUD layer.
        Hide();
        ItemRectChanged += RefreshBounds;
        VisibilityChanged += OnVisibilityChanged;
        ManualMarkOverlay.BannerChanged += UpdateVisibility;
    }

    public override void _ExitTree()
    {
        ManualMarkOverlay.BannerChanged -= UpdateVisibility;
        VisibilityChanged -= OnVisibilityChanged;
        ItemRectChanged -= RefreshBounds;
        ClearTargets();
        base._ExitTree();
    }

    internal void Present(IReadOnlyList<Creature> targets)
    {
        _targets = targets;
        if (_boxes.Length != targets.Count) _boxes = new Rect2[targets.Count];
        bool wasVisible = IsVisibleInTree();
        UpdateVisibility();
        if (wasVisible && IsVisibleInTree())
        {
            RefreshBounds();
            QueueRedraw();
        }
    }

    internal void ClearTargets()
    {
        _targets = [];
        Hide();
        SetProcess(false);
#if CARDREMINDER_TEST
        _drawn.Clear();
#endif
    }

    private void UpdateVisibility() => Visible = _targets.Count > 0 && !ManualMarkOverlay.HasMark;

    private void OnVisibilityChanged()
    {
        bool active = IsVisibleInTree();
        SetProcess(active);
        if (active)
        {
            RefreshBounds();
            QueueRedraw();
        }
#if CARDREMINDER_TEST
        else _drawn.Clear();
#endif
    }

    // Only track moving hitboxes while a row is hovered. Combat eligibility and ordering
    // are supplied by the event-driven preview, never recomputed during layout or drawing.
    public override void _Process(double delta) => RefreshBounds();

    private void RefreshBounds()
    {
        if (!IsVisibleInTree()) return;
        // A MarginContainer can move this child independently of the combat canvas.
        var inverse = GetGlobalTransform().AffineInverse();
        var viewport = (GetGlobalTransformWithCanvas().AffineInverse() * GetViewportRect()).Grow(-8);
        bool moved = false;
        for (int i = 0; i < _targets.Count; i++)
        {
            var box = VanillaMarkAdapter.TryGetEnemyBounds(_targets[i], out var hitbox)
                ? (inverse * hitbox).Grow(5).Intersection(viewport) : default;
            if (_boxes[i] == box) continue;
            _boxes[i] = box;
            moved = true;
        }
        if (moved) QueueRedraw();
    }

    public override void _Draw()
    {
#if CARDREMINDER_TEST
        _drawn.Clear();
#endif
        // Draw the preferred target last where neighboring hitboxes overlap.
        for (int i = _targets.Count - 1; i >= 0; i--)
        {
            var box = _boxes[i];
            if (!box.HasArea()) continue;
            DrawBrackets(box, i == 0);
#if CARDREMINDER_TEST
            _drawn.Insert(0, _targets[i]);
#endif
        }
    }

    private void DrawBrackets(Rect2 box, bool preferred)
    {
        Color color = preferred ? Gold : White;
        float width = preferred ? 4f : 2.25f;
        float length = Mathf.Min(preferred ? 32f : 22f, Mathf.Min(box.Size.X, box.Size.Y) * 0.20f);
        for (int i = 0; i < 4; i++)
        {
            float dx = i % 2 == 0 ? 1 : -1;
            float dy = i < 2 ? 1 : -1;
            var corner = new Vector2(dx > 0 ? box.Position.X : box.End.X, dy > 0 ? box.Position.Y : box.End.Y);
            _corner[0] = corner + new Vector2(dx * length, 0);
            _corner[1] = corner;
            _corner[2] = corner + new Vector2(0, dy * length);
            DrawPolyline(_corner, Ink, width + 3f, true);
            DrawPolyline(_corner, color, width, true);
        }
    }
}
