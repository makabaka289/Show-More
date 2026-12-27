using Godot;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

public sealed partial class ManualMarkOverlay
{
    private static readonly Color Ink = new("0b111fee");
    private static readonly Color Spark = new("fff2c9");
    private readonly Vector2[] _outline = new Vector2[29];
    private readonly Vector2[] _bracket = new Vector2[3];

    private static AbstractModel? HitTest(Vector2 point)
    {
        foreach (var row in TeammateHudCoordinator.ActiveRows)
        {
            if (row.ResourceBar is { } bar && bar.IsVisibleInTree())
            {
                foreach (var pair in bar.PotionHolders)
                    if (Hit(pair.Value, point)) return pair.Key;
            }
            if (row.CardTray is not { IsObscured: false } tray || !tray.IsVisibleInTree()) continue;
            // At large manual sizes neighbouring slots can overlap.
            for (int i = tray.ActiveSlots.Count - 1; i >= 0; i--)
            {
                var slot = tray.ActiveSlots[i];
                if (!slot.IsExiting && Hit(slot, point)) return slot.CardModel;
            }
        }
        return VanillaMarkAdapter.HitTest(point);
    }

    private static bool Hit(Control node, Vector2 point)
        => node.IsVisibleInTree() && node.MouseFilter != MouseFilterEnum.Ignore && node.GetGlobalRect().HasPoint(point);

    internal static bool TryGetBounds(AbstractModel item, out Rect2 bounds)
    {
        if (VanillaMarkAdapter.TryGetBounds(item, out bounds)) return true;
        foreach (var row in TeammateHudCoordinator.ActiveRows)
        {
            if (item is PotionModel potion && row.ResourceBar is { } bar
                && bar.PotionHolders.TryGetValue(potion, out var holder) && holder.IsVisibleInTree())
            {
                bounds = holder.GetGlobalRect();
                return true;
            }
            if (item is not CardModel || row.CardTray is not { IsObscured: false } tray || !tray.IsVisibleInTree()) continue;
            foreach (var slot in tray.ActiveSlots)
            {
                if (!slot.IsExiting && ReferenceEquals(item, slot.CardModel) && slot.IsVisibleInTree())
                {
                    bounds = slot.HoverZoomFactor > 1.01f && slot.HoverBounds.HasArea()
                        ? slot.HoverBounds : slot.GetGlobalRect();
                    return true;
                }
            }
        }
        return false;
    }

    public override void _Draw()
    {
        if (!IsSelecting && !IsShowing) return;
        ulong now = Time.GetTicksMsec();
        var inverse = GetGlobalTransform().AffineInverse();
        Rect2? LocalBox(AbstractModel? model)
            => model != null && TryGetBounds(model, out var rect) ? inverse * rect : null;

        Rect2? first = CompletedSteps == 0 ? LocalBox(First) : null;
        Rect2? second = CompletedSteps < 2 ? LocalBox(Second) : null;
        var enemy = Target ?? _hoveredEnemy;
        Rect2? enemyBox = CompletedSteps == 0 && enemy != null
            && VanillaMarkAdapter.TryGetEnemyBounds(enemy, out var hitbox) ? inverse * hitbox : null;
        Color gold = ComboCardHighlight.FirstColor;
        Color blue = ComboCardHighlight.SecondColor;
        if (IsSelecting)
        {
            foreach (var row in TeammateHudCoordinator.ActiveRows)
            {
                if (row.Player == null || row.ResourceBar is not { } bar
                    || row.Vanilla?.MarkSignalCenter(bar) is not { } globalCenter) continue;
                foreach (var peer in _audience)
                {
                    if (peer.Player != row.Player) continue;
                    var center = inverse * globalCenter;
                    MarkLinkIcon.Draw(this, center, peer.Connection);
                    if (First != null && peer.Intended)
                        DrawArc(center, 12, 0, Mathf.Tau, 24, MarkLinkIcon.Tint(peer.Connection), 1.7f, true);
                    break;
                }
            }
            var hovered = HitTest(_pointer);
            if (hovered != null && !ReferenceEquals(hovered, First) && !ReferenceEquals(hovered, Second)
                && LocalBox(hovered) is { } candidate)
                DrawFrame(hovered, candidate, First == null ? gold : blue, 0.55f);
        }

        if (first is { } a && (IsSelecting || now - _presentedAt < 1200))
        {
            float sweep = _motion.Sweep(now);
            if (Target != null && enemyBox is { } box)
                DrawConnector(a, box.GetCenter(), box, MarkDisplayTarget.Coral, sweep, toEnemy: true);
            else if (second is { } b) DrawConnector(a, b.GetCenter(), b, blue, sweep);
            else if (IsSelecting) DrawConnector(a, inverse * _pointer, null, enemyBox != null ? MarkDisplayTarget.Coral : blue);
        }
        float pulse = 0.84f + 0.16f * Mathf.Sin(now * 0.009f);
        if (first is { } start) DrawStep(First!, start, gold, 1, pulse, now);
        if (second is { } follow) DrawStep(Second!, follow, blue, 2, first == null ? pulse : 0.8f, now);
        if (enemyBox is { } target) DrawEnemy(target, Target == null ? 0.58f : pulse, _motion.EnemyLock(now));
        if (IsSelecting)
        {
            var cursor = inverse * _pointer;
            var color = First == null ? gold : enemyBox != null ? MarkDisplayTarget.Coral : blue;
            DrawArc(cursor, 10, 0, Mathf.Tau, 32, Ink, 5, true);
            DrawArc(cursor, 10, 0, Mathf.Tau, 32, color, 2, true);
            DrawCircle(cursor, 2.5f, color);
        }
    }

    private void DrawEnemy(Rect2 rect, float opacity, float progress)
    {
        // Leave the body, intent and health bar readable even on very large monsters.
        float extra = 0;
        if (progress < 1)
        {
            float remaining = 1 - progress;
            extra = 25 * remaining * remaining * remaining - 7 * Mathf.Sin(progress * Mathf.Pi);
        }
        var box = rect.Grow(5 + extra).Intersection(new Rect2(Vector2.Zero, Size).Grow(-8));
        if (!box.HasArea()) return;
        var color = new Color(MarkDisplayTarget.Coral, opacity);
        float length = Mathf.Min(35, Mathf.Min(box.Size.X, box.Size.Y) * 0.23f);
        for (int i = 0; i < 4; i++)
        {
            float dx = i % 2 == 0 ? 1 : -1;
            float dy = i < 2 ? 1 : -1;
            var corner = new Vector2(dx > 0 ? box.Position.X : box.End.X, dy > 0 ? box.Position.Y : box.End.Y);
            _bracket[0] = corner + new Vector2(dx * length, 0);
            _bracket[1] = corner;
            _bracket[2] = corner + new Vector2(0, dy * length);
            DrawPolyline(_bracket, new Color(color, 0.22f), 14, true);
            DrawPolyline(_bracket, Ink, 8, true);
            DrawPolyline(_bracket, color, 4, true);
            if (progress < 1)
                DrawGlint(corner, MarkDisplayTarget.Coral, Mathf.Sin(progress * Mathf.Pi));
        }
    }

    private void DrawGlint(Vector2 center, Color color, float strength)
    {
        if (strength < 0.01f) return;
        DrawCircle(center, 21 * strength, new Color(color, 0.16f * strength));
        DrawCircle(center, 11 * strength, new Color(color, 0.36f * strength));
        var vertical = Vector2.Down * (13 * strength);
        var horizontal = Vector2.Right * (9 * strength);
        var light = new Color(Colors.White, strength);
        DrawLine(center - vertical, center + vertical, light, 2, true);
        DrawLine(center - horizontal, center + horizontal, light, 2, true);
        DrawCircle(center, 4 * strength, light, true, -1, true);
    }

    private Vector2 DrawFrame(AbstractModel item, Rect2 bounds, Color color, float alpha)
    {
        var transform = new Transform2D(0f, bounds.Position);
        Vector2 size = bounds.Size;
        if (item is CardModel card && VanillaMarkAdapter.TryGetCardFrame(card, out var face, out var faceSize))
        {
            transform = GetGlobalTransform().AffineInverse() * face;
            size = faceSize;
        }
        // Transform the vertices, not the stroke. Thickness stays constant while a hand fans out.
        float radius = Mathf.Clamp(size.X * 0.10f, 8f, 22f);
        var box = new Rect2(Vector2.Zero, size).Grow(3);
        int count = 0;
        for (int corner = 0; corner < 4; corner++)
        {
            var center = new Vector2(corner is 0 or 3 ? box.End.X - radius : box.Position.X + radius,
                corner < 2 ? box.End.Y - radius : box.Position.Y + radius);
            for (int i = 0; i <= 6; i++)
                _outline[count++] = transform * (center + Vector2.FromAngle((corner + i / 6f) * Mathf.Pi * 0.5f) * radius);
        }
        _outline[count] = _outline[0];
        DrawPolyline(_outline, new Color(color, 0.26f * alpha), 11f, true);
        DrawPolyline(_outline, Ink, 6f, true);
        DrawPolyline(_outline, new Color(color, alpha), 3f, true);
        // Keep the number above the title, independent of card scale and fan angle.
        return transform * new Vector2(size.X / 2, 0) + Vector2.Up * (item is PotionModel ? 17 : 12);
    }

    private void DrawStep(AbstractModel item, Rect2 bounds, Color color, int step, float opacity, ulong now)
    {
        var point = DrawFrame(item, bounds, color, opacity);
        if (bounds.Position.Y < 38)
            point = new Vector2(bounds.End.X, bounds.End.Y);
        point = point.Clamp(Vector2.One * 24, Size - Vector2.One * 24);
        float progress = _motion.Badge(now, step);
        float scale = 1;
        if (progress < 1)
        {
            if (progress < 0.6f) scale += 0.35f * Mathf.Sin(Mathf.Pi * progress / 0.6f);
            float fade = (1 - progress) * (1 - progress);
            float radius = 17 + 43 * (1 - fade);
            DrawArc(point, radius, 0, Mathf.Tau, 56, new Color(color, 0.21f * fade), 9, true);
            DrawArc(point, radius, 0, Mathf.Tau, 56, new Color(color, fade), 3, true);
        }
        float handoff = _motion.Handoff(now);
        if (step == 2 && handoff < 1)
            DrawHandoffArrow(point, color, handoff);

        DrawCircle(point, 17 * scale, Ink, true, -1f, true);
        DrawCircle(point, 14 * scale, color, true, -1f, true);
        var font = ThemeDB.FallbackFont;
        string digit = step.ToString(System.Globalization.CultureInfo.InvariantCulture);
        DrawString(font, point + new Vector2(-14, 7 * scale), digit, HorizontalAlignment.Center, 28,
            Mathf.RoundToInt(19 * scale), Ink);
    }

    private void DrawHandoffArrow(Vector2 point, Color color, float progress)
    {
        // Top-bar potions need the arrow underneath. Neither the badge nor the item moves.
        var away = point.Y < 92 ? Vector2.Down : Vector2.Up;
        float lift = 19 * (1 - Mathf.SmoothStep(0, 0.36f, progress));
        float alpha = 1 - Mathf.SmoothStep(0.63f, 1, progress);
        var tip = point + away * (30 + lift);
        _bracket[0] = tip + away * 9 + Vector2.Left * 13;
        _bracket[1] = tip;
        _bracket[2] = tip + away * 9 + Vector2.Right * 13;
        DrawPolyline(_bracket, new Color(Ink, alpha), 10, true);
        DrawPolyline(_bracket, new Color(color, alpha), 5, true);
    }

    private static Vector2 Edge(Rect2 bounds, Vector2 direction)
    {
        var half = bounds.Size * 0.5f + Vector2.One * 7f;
        float divisor = Mathf.Max(Mathf.Abs(direction.X) / half.X, Mathf.Abs(direction.Y) / half.Y);
        return divisor < 0.0001f ? bounds.GetCenter() : bounds.GetCenter() + direction / divisor;
    }

    private void DrawConnector(Rect2 source, Vector2 target, Rect2? destination, Color tip,
        float sweep = 1, bool toEnemy = false)
    {
        Vector2 start = source.GetCenter();
        Vector2 delta = target - start;
        if (delta.Length() < 12f || (destination == null && source.Grow(8).HasPoint(target))) return;
        Vector2 bend = (start + target) * 0.5f;
        if (Mathf.Abs(delta.X) > Mathf.Abs(delta.Y))
        {
            // A top-bar bottle should point down, away from the toolbar and status strip.
            if (Mathf.Min(start.Y, target.Y) < 85)
                bend.Y = Mathf.Max(start.Y, target.Y) + 120f;
            else
                bend.Y += (bend.Y < 250 ? 1 : -1) * Mathf.Clamp(delta.Length() * 0.32f, 90f, 175f);
        }
        else
            bend.X += (bend.X > Size.X / 2 ? -1 : 1) * Mathf.Clamp(delta.Length() * 0.2f, 75f, 155f);
        Vector2 outgoing = bend, incoming = bend;
        if (toEnemy && destination is { } enemy)
        {
            // Approach from above the enemy line, or from the side to avoid the HP label below.
            if (start.Y < enemy.Position.Y)
            {
                float gap = enemy.Position.Y - start.Y;
                outgoing = new Vector2(start.X, start.Y + gap * 0.80f);
                incoming = new Vector2(target.X - Mathf.Clamp(delta.X * 0.30f, -125, 125),
                    enemy.Position.Y - gap * 0.42f);
            }
            else if (start.Y > enemy.End.Y)
            {
                float side = start.X < target.X ? -1 : 1;
                if (enemy.End.X > Size.X - 80) side = -1;
                outgoing = incoming = new Vector2(target.X + side * (enemy.Size.X / 2 + 70),
                    target.Y + enemy.Size.Y * 0.33f);
            }
        }
        start = Edge(source, outgoing - start);
        if (destination is { } dest) target = Edge(dest, incoming - target);
        // The centre of the top edge is directly below the enemy's intent number.
        if (toEnemy && destination is { } frame && target.Y < frame.Position.Y)
            target.X = frame.GetCenter().X + (delta.X >= 0 ? -1 : 1) * frame.Size.X * 0.29f;
        Vector2 Sample(float t) => toEnemy ? start.BezierInterpolate(outgoing, incoming, target, t)
            : start.Lerp(bend, t).Lerp(bend.Lerp(target, t), t);
        float length = start.DistanceTo(outgoing) + outgoing.DistanceTo(incoming) + incoming.DistanceTo(target);
        int segments = Mathf.Clamp(Mathf.CeilToInt(length / 21f), 4, 120);
        for (int i = 0; i < segments - 1; i++)
        {
            float t = (float)i / segments;
            var a = Sample(t);
            var b = Sample((i + 0.65f) / segments);
            DrawLine(a, b, Ink, 6, true);
            DrawLine(a, b, ComboCardHighlight.FirstColor.Lerp(tip, t), 3, true);
        }
        var tail = target.DirectionTo(incoming);
        var normal = tail.Orthogonal();
        DrawColoredPolygon([target, target + tail * 21 + normal * 10, target + tail * 16, target + tail * 21 - normal * 10],
            tip);
        if (sweep < 1)
        {
            // Sample the same moving curve as the dashes, including on a rotated hand.
            float trail = Mathf.Min(0.22f, 145f / length);
            for (int i = 1; i <= 14; i++)
            {
                float strength = i / 14f;
                float t = sweep - trail * (1 - strength);
                if (t >= 0) DrawCircle(Sample(t), 4 * strength, new Color(Spark, strength));
            }
            DrawGlint(Sample(sweep), ComboCardHighlight.FirstColor.Lerp(tip, sweep), 1);
        }
    }
}
