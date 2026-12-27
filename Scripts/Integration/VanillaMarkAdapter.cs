using Godot;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Potions;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace CardReminder.Scripts;

/// <summary>Native items and enemies in the same canvas space as the multiplayer trays.</summary>
internal static class VanillaMarkAdapter
{
    private static bool IsCurrentEnemy(Creature enemy)
        => enemy is { IsEnemy: true, IsAlive: true, CombatId: { } id }
            && RunEventHub.CurrentCombat is { } combat && ReferenceEquals(enemy.CombatState, combat)
            && ReferenceEquals(combat.GetCreature(id), enemy);

    // Run targeting hooks on selection and validation, never from a drawing callback.
    internal static bool IsLiveEnemy(Creature enemy)
        => IsCurrentEnemy(enemy) && enemy.IsHittable && Hook.ShouldAllowTargeting(enemy.CombatState!, enemy, out _);

    internal static Creature? HitTestEnemy(Vector2 globalPoint)
    {
        if (NCombatRoom.Instance is not { } room || !GodotObject.IsInstanceValid(room)) return null;
        Creature? closest = null;
        float best = float.PositiveInfinity;
        foreach (NCreature node in room.CreatureNodes)
        {
            if (!Visible(node) || node.Entity is not { IsEnemy: true } enemy
                || node.Hitbox is not { } hitbox || !Visible(hitbox) || !Contains(hitbox, globalPoint)
                || !IsLiveEnemy(enemy)) continue;

            // Adjacent monsters can have overlapping hitboxes. Use the nearest centre rather
            // than whichever creature last received a mouse-entered signal.
            float distance = CanvasBounds(hitbox).GetCenter().DistanceSquaredTo(globalPoint);
            if (distance < best)
            {
                closest = enemy;
                best = distance;
            }
        }
        return closest;
    }

    internal static bool TryGetEnemyBounds(Creature enemy, out Rect2 bounds)
    {
        bounds = default;
        if (!IsCurrentEnemy(enemy) || NCombatRoom.Instance is not { } room || !GodotObject.IsInstanceValid(room)
            || room.GetCreatureNode(enemy) is not { } node || !Visible(node)
            || node.Hitbox is not { } hitbox || !Visible(hitbox)) return false;

        bounds = CanvasBounds(hitbox);
        return bounds.HasArea();
    }

    internal static AbstractModel? HitTest(Vector2 globalPoint)
    {
        if (NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders is { } potions)
        {
            foreach (NPotionHolder holder in potions)
            {
                if (Visible(holder) && holder.Potion is { } potion && Visible(potion)
                    && Contains(holder, globalPoint) && !potion.Model.HasBeenRemovedFromState)
                {
                    return potion.Model;
                }
            }
        }

        if (NPlayerHand.Instance is not { CurrentMode: NPlayerHand.Mode.Play, InCardPlay: false } hand
            || !Visible(hand))
        {
            return null;
        }

        // The focused card is drawn above its neighbours. Within the remaining fan,
        // Godot gives later siblings priority. Test in the rotated hitbox's own space.
        if (hand.FocusedHolder is { } focused && IsHeld(hand, focused) && Contains(focused.Hitbox, globalPoint))
        {
            return focused.CardModel;
        }
        var holders = hand.ActiveHolders;
        for (int i = holders.Count - 1; i >= 0; i--)
        {
            var holder = holders[i];
            if (IsHeld(hand, holder) && Contains(holder.Hitbox, globalPoint))
            {
                return holder.CardModel;
            }
        }
        return null;
    }

    internal static bool TryGetBounds(AbstractModel item, out Rect2 bounds)
    {
        bounds = default;
        if (item is CardModel card && TryGetCardFrame(card, out var transform, out var size))
        {
            bounds = transform * new Rect2(Vector2.Zero, size);
        }
        else if (item is PotionModel { HasBeenRemovedFromState: false } potion
            && NRun.Instance?.GlobalUi?.TopBar?.PotionContainer?.Holders is { } potions)
        {
            foreach (NPotionHolder slot in potions)
            {
                if (Visible(slot) && slot.Potion is { } node && Visible(node) && ReferenceEquals(node.Model, potion))
                {
                    bounds = CanvasBounds(Visible(node.Image) ? node.Image : node);
                    break;
                }
            }
        }
        return bounds.HasArea();
    }

    internal static bool TryGetCardFrame(CardModel card, out Transform2D transform, out Vector2 size)
    {
        transform = Transform2D.Identity;
        size = Vector2.Zero;
        if (NPlayerHand.Instance is not { } hand || !Visible(hand)
            || hand.GetCardHolder(card) is not NHandCardHolder holder || !IsHeld(hand, holder)
            || holder.CardNode is not { } node || !Visible(node))
        {
            return false;
        }

        // NCard's origin is the centre, but %Frame already has the correct local top left.
        // Its global transform includes the fan angle, hover scale and any card animation.
        var frame = node.GetNodeOrNull<TextureRect>("%Frame");
        Control face = frame != null && Visible(frame) ? frame : holder.Hitbox;
        transform = face.GetGlobalTransform();
        size = face.Size;
        return size.X > 0f && size.Y > 0f && !Mathf.IsZeroApprox(transform.Determinant());
    }

    private static bool IsHeld(NPlayerHand hand, NHandCardHolder holder)
        => Visible(holder) && !hand.IsAwaitingPlay(holder) && Visible(holder.Hitbox)
            && holder.CardModel?.Pile?.Type == PileType.Hand;

    private static bool Visible(Control node)
        => GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion() && node.IsVisibleInTree();

    private static bool Contains(Control node, Vector2 point)
    {
        Transform2D transform = node.GetGlobalTransform();
        return !Mathf.IsZeroApprox(transform.Determinant())
            && new Rect2(Vector2.Zero, node.Size).HasPoint(transform.AffineInverse() * point);
    }

    private static Rect2 CanvasBounds(Control node)
        => node.GetGlobalTransform() * new Rect2(Vector2.Zero, node.Size);
}
