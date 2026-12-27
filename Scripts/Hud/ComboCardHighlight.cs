using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace CardReminder.Scripts;

/// <summary>A separate rim on the holder or tray, never on the pooled card or its playable glow.</summary>
public sealed partial class ComboCardHighlight : Control
{
    internal const string NodeName = "CardReminderComboHighlight";
    internal static readonly Color FirstColor = new(1f, 0.79f, 0.22f);
    internal static readonly Color SecondColor = new(0.28f, 0.67f, 1f);
    private static readonly Color Ink = new(0.045f, 0.05f, 0.09f, 0.96f);

    internal TeammateCardSlot? Slot { get; init; }
    internal ComboRole Role { get; private set; }
    private NHandCardHolder? _holder;

    public override void _EnterTree()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        FocusMode = FocusModeEnum.None;
        SetProcessInput(false);
        Visible = false;
        _holder = GetParent() as NHandCardHolder;
        if (_holder != null)
        {
            // The native holder's origin is the center of its card, even as the hand fans out.
            SetCardSize(NCard.defaultSize);
            _holder.ChildExitingTree += OnHolderChildLeaving;
        }
        HandComboPreview.HighlightsChanged += RefreshRole;
        RefreshRole();
    }

    public override void _ExitTree()
    {
        HandComboPreview.HighlightsChanged -= RefreshRole;
        if (GodotObject.IsInstanceValid(_holder))
        {
            _holder!.ChildExitingTree -= OnHolderChildLeaving;
        }
        _holder = null;
        SetRole(ComboRole.None);
        base._ExitTree();
    }

    internal void SetCardSize(Vector2 size)
    {
        Size = size;
        Position = -size * 0.5f;
        if (Visible)
        {
            QueueRedraw();
        }
    }

    private void OnHolderChildLeaving(Node child)
    {
        if (child is NCard)
        {
            SetRole(ComboRole.None);
        }
    }

    internal void RefreshRole()
    {
        ComboRole role = ComboRole.None;
        if (HandComboPreview.ActiveRoles is { } roles)
        {
            CardModel? card = Slot is { IsExiting: false } slot ? slot.CardModel : _holder?.CardModel;
            if (card != null && (_holder == null || NPlayerHand.Instance?.IsAwaitingPlay(_holder) == false))
            {
                role = roles[card];
            }
        }
        SetRole(role);
        // Unmatched cards keep Role.None both while a preview is active and after it clears.
        Slot?.RefreshPreviewContrast();
    }

    private void SetRole(ComboRole role)
    {
        if (role == Role)
        {
            return;
        }
        Role = role;
        Visible = role != ComboRole.None;
        if (Visible)
        {
            QueueRedraw();
        }
    }

    public override void _Draw()
    {
        if (Role == ComboRole.None)
        {
            return;
        }
        bool native = _holder != null;
        float zoom = Mathf.Max(1f, Slot?.HoverZoomFactor ?? 1f);
        // Cap the on-screen stroke throughout both tweens, including the last step back to rest.
        float width = native ? 7.5f : Mathf.Min(Mathf.Clamp(Size.X * 0.05f, 2.7f, 5f), 7f / zoom);
        float pad = native ? 5f : Mathf.Min(2.5f, 7.5f / zoom);
        float radius = native ? 18f : Mathf.Min(7f, 21f / zoom);
        float middle = Size.X * 0.5f;
        Color left = Role == ComboRole.Second ? SecondColor : FirstColor;
        Color right = Role == ComboRole.First ? FirstColor : SecondColor;

        // Split at the top/bottom midpoint when different partners support opposite orders.
        Vector2[] half = new Vector2[16];
        half[0] = new Vector2(middle, -pad);
        half[^1] = new Vector2(middle, Size.Y + pad);
        for (int i = 0; i <= 6; i++)
        {
            float a = i * Mathf.Pi / 12f;
            float x = radius * (1f - Mathf.Sin(a)) - pad;
            float y = radius * (1f - Mathf.Cos(a)) - pad;
            half[1 + i] = new Vector2(x, y);
            half[14 - i] = new Vector2(x, Size.Y - y);
        }
        // Leave the upper-left energy pip uncovered. The native additive glow otherwise
        // washes out a gold outline if drawn underneath it.
        float clearance = Size.X * 0.16f;
        DrawRim([half[0], new Vector2(clearance, -pad)], left, width);
        Vector2[] lowerLeft = half[7..];
        lowerLeft[0] = new Vector2(-pad, clearance);
        DrawRim(lowerLeft, left, width);
        for (int i = 0; i < half.Length; i++)
        {
            half[i].X = Size.X - half[i].X;
        }
        DrawRim(half, right, width);
    }

    private void DrawRim(Vector2[] points, Color color, float width)
    {
        DrawPolyline(points, new Color(color, 0.22f), width * 3.5f, true);
        DrawPolyline(points, Ink, width * 1.65f, true);
        DrawPolyline(points, color, width, true);
        DrawPolyline(points, color.Lightened(0.48f), width * 0.25f, true);
    }
}
