using Godot;

namespace CardReminder.Scripts;

// Status also has a distinct silhouette for players who do not distinguish the colors.
internal static class MarkLinkIcon
{
    private static readonly Color Background = new("101a27f5");
    private static readonly Color Ready = new("74f1bf");
    private static readonly Color Notice = new("ffce66");
    private static readonly Color Muted = new("bac1cf");

    internal static Color Tint(MarkConnection state) => state switch
    {
        MarkConnection.Available => Ready,
        MarkConnection.Mismatch or MarkConnection.CoolingDown => Notice,
        _ => Muted
    };

    internal static void Draw(CanvasItem canvas, Vector2 center, MarkConnection state)
    {
        Color color = Tint(state);
        canvas.DrawCircle(center, 11f, Background, true, -1, true);
        switch (state)
        {
            case MarkConnection.Available:
                var point = center + Vector2.Down * 5;
                canvas.DrawCircle(point, 1.8f, color);
                canvas.DrawArc(point, 5.4f, -2.36f, -0.78f, 12, color, 2.1f, true);
                canvas.DrawArc(point, 10f, -2.36f, -0.78f, 16, color, 2.2f, true);
                break;
            case MarkConnection.Connecting:
                for (int i = -1; i <= 1; i++) canvas.DrawCircle(center + Vector2.Right * i * 5, 1.6f, color);
                break;
            case MarkConnection.Mismatch:
                canvas.DrawLine(center + Vector2.Up * 6, center + Vector2.Down, color, 3, true);
                canvas.DrawCircle(center + Vector2.Down * 5, 1.7f, color);
                break;
            case MarkConnection.CoolingDown:
                canvas.DrawArc(center, 7, 0, Mathf.Tau, 18, color, 1.8f, true);
                canvas.DrawLine(center, center + Vector2.Up * 5, color, 1.8f, true);
                canvas.DrawLine(center, center + new Vector2(4, 2), color, 1.8f, true);
                break;
            default:
                canvas.DrawArc(center, 7, 0, Mathf.Tau, 18, color, 1.8f, true);
                canvas.DrawLine(center + new Vector2(-5, 5), center + new Vector2(5, -5), color, 2, true);
                break;
        }
    }
}
