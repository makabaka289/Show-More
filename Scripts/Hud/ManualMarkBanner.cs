using System.Globalization;
using Godot;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;

namespace CardReminder.Scripts;

// Keep a visual snapshot so a completed step survives removal of its card or bottle.
internal sealed record MarkDisplayItem(ulong OwnerId, string Owner, string Title, Texture2D? Art, bool Potion)
{
    internal static string ShortName(Player owner)
    {
        if (LocalContext.IsMe(owner)) return ShowMoreText.Get("combo_you");
        string name = MultiplayerPlayerInfo.GetPlayerDisplayName(owner);
        var units = new StringInfo(name);
        return units.LengthInTextElements > 12
            ? string.Format(ShowMoreText.Get("combo_short_name"), units.SubstringByTextElements(0, 11)) : name;
    }

    internal static MarkDisplayItem Create(AbstractModel item)
    {
        var owner = ManualMarkService.OwnerOf(item)!;
        if (item is PotionModel potion)
            return new(owner.NetId, ShortName(owner), potion.Title.GetFormattedText(), potion.Image, true);
        var card = (CardModel)item;
        return new(owner.NetId, ShortName(owner), card.Title,
            ResourceLoader.Exists(card.PortraitPath) ? card.Portrait : null, false);
    }
}

// Numbers distinguish identical enemies visually. Only the combat ID is used on the wire.
internal sealed record MarkDisplayTarget(string Name, bool AllEnemies)
{
    internal static readonly Color Coral = new("ff886b");

    internal static MarkDisplayTarget Create(Creature enemy, bool allEnemies)
    {
        string name = enemy.Name;
        if (RunEventHub.CurrentCombat is { } combat
            && VanillaMarkAdapter.TryGetEnemyBounds(enemy, out var chosen))
        {
            int rank = 1, count = 1;
            foreach (var other in combat.HittableEnemies)
            {
                if (ReferenceEquals(other, enemy) || other.Name != name
                    || !VanillaMarkAdapter.TryGetEnemyBounds(other, out var bounds)) continue;
                count++;
                if (bounds.GetCenter().X < chosen.GetCenter().X
                    || (Mathf.IsEqualApprox(bounds.GetCenter().X, chosen.GetCenter().X) && other.CombatId < enemy.CombatId))
                    rank++;
            }
            if (count > 1) name = string.Format(ShowMoreText.Get("mark_enemy_rank"), name, rank);
        }
        return new(name, allEnemies);
    }
}

/// <summary>Input-transparent strip below the top bar, separate from the clickable suggestions.</summary>
public sealed partial class ManualMarkBanner : MarginContainer
{
    private static readonly Color Mint = new("79ebc3");
    private readonly VBoxContainer _content = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly StyleBoxFlat _frame = new()
    {
        BgColor = new Color("111823f7"), ShadowColor = new Color("00000080"), ShadowSize = 9,
        ContentMarginLeft = 12, ContentMarginRight = 12, ContentMarginTop = 7, ContentMarginBottom = 9
    };

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddThemeConstantOverride("margin_top", 90);
        var panel = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Ignore, SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
            SizeFlagsVertical = SizeFlags.ShrinkBegin
        };
        _frame.SetBorderWidthAll(2);
        _frame.SetCornerRadiusAll(12);
        panel.AddThemeStyleboxOverride("panel", _frame);
        AddChild(panel);
        panel.AddChild(_content);
        _content.AddThemeConstantOverride("separation", 6);
        Hide();
    }

    internal void Present(string heading, MarkDisplayItem? first, MarkDisplayItem? second,
        MarkDisplayTarget? target, int done, bool drafting, IReadOnlyList<MarkPeer> peers)
    {
        foreach (Node child in _content.GetChildren())
        {
            _content.RemoveChild(child);
            child.QueueFree();
        }
        _frame.BorderColor = drafting ? ComboCardHighlight.FirstColor : Mint;
        AddThemeConstantOverride("margin_top", drafting ? 84 : 90);
        _frame.ContentMarginTop = drafting ? 5 : 7;
        _frame.ContentMarginBottom = drafting ? 6 : 9;
        _content.AddThemeConstantOverride("separation", drafting ? 4 : 6);
        var instruction = TextLabel(heading, drafting ? StsColors.cream : Mint, 18);
        if (drafting && first != null)
        {
            // A third line would cover the step numbers above the top teammate's hand.
            var header = new HBoxContainer
            {
                MouseFilter = MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Center
            };
            header.AddThemeConstantOverride("separation", 12);
            header.AddChild(instruction);
            header.AddChild(Separator());
            header.AddChild(Audience(peers, true));
            _content.AddChild(header);
        }
        else _content.AddChild(instruction);
        if (first != null)
        {
            var steps = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Center };
            steps.AddThemeConstantOverride("separation", 10);
            steps.AddChild(Step(first, 1, done));
            if (second != null || target != null)
            {
                steps.AddChild(TextLabel(ShowMoreText.Get("combo_arrow"), StsColors.cream, 24));
                steps.AddChild(target != null ? EnemyCell(target, done > 0) : Step(second!, 2, done));
            }
            _content.AddChild(steps);
        }
        if (drafting && first == null) _content.AddChild(Audience(peers, false));
        Show();
    }

    private static ColorRect Separator() => new()
    {
        Color = new Color("a4b5c380"), MouseFilter = MouseFilterEnum.Ignore,
        CustomMinimumSize = new Vector2(1, 17), SizeFlagsVertical = SizeFlags.ShrinkCenter
    };

    private static HBoxContainer Audience(IReadOnlyList<MarkPeer> peers, bool picked)
    {
        bool ready = peers.Any(p => p.CanReceive);
        var row = new HBoxContainer
        {
            Name = "MarkAudience", MouseFilter = MouseFilterEnum.Ignore, Alignment = BoxContainer.AlignmentMode.Center
        };
        row.AddThemeConstantOverride("separation", 9);
        string key = !ready ? picked ? "mark_draft_local" : "mark_local"
            : picked ? "mark_will_send" : "mark_can_send";
        row.AddChild(TextLabel(ShowMoreText.Get(key), ready ? Mint : StsColors.cream, 17));
        bool separate = ready;
        foreach (var peer in peers.Where(p => p.Intended).OrderByDescending(p => p.CanReceive))
        {
            if (separate && !peer.CanReceive)
            {
                row.AddChild(Separator());
                separate = false;
            }
            Color color = MarkLinkIcon.Tint(peer.Connection);
            var tag = new HBoxContainer
            {
                Name = $"Audience_{peer.Player.NetId}", MouseFilter = MouseFilterEnum.Ignore
            };
            tag.AddThemeConstantOverride("separation", 4);
            var icon = new Control
            {
                CustomMinimumSize = new Vector2(19, 19), SizeFlagsVertical = SizeFlags.ShrinkCenter,
                MouseFilter = MouseFilterEnum.Ignore
            };
            icon.Draw += () => MarkLinkIcon.Draw(icon, icon.Size / 2, peer.Connection);
            tag.AddChild(icon);
            tag.AddChild(TextLabel(MarkDisplayItem.ShortName(peer.Player), color, 17, 120));
            string? reason = peer.Connection switch
            {
                MarkConnection.Mismatch => "mark_mismatch",
                MarkConnection.Unavailable => "mark_unavailable",
                MarkConnection.Connecting => "mark_connecting",
                MarkConnection.CoolingDown => "mark_cooldown",
                _ => null
            };
            if (reason != null) tag.AddChild(TextLabel(ShowMoreText.Get(reason), color, 16));
            row.AddChild(tag);
        }
        return row;
    }

    private static PanelContainer EnemyCell(MarkDisplayTarget target, bool done)
    {
        Color color = done ? Mint : MarkDisplayTarget.Coral;
        var cell = Cell(color, done, out var row);
        var icon = new Control
        {
            MouseFilter = MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(36, 36),
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        icon.Draw += () =>
        {
            var center = icon.Size * 0.5f;
            icon.DrawArc(center, 11, 0, Mathf.Tau, 36, color, 2.5f, true);
            icon.DrawCircle(center, 3, color);
            for (int i = 0; i < 4; i++)
            {
                Vector2 dir = Vector2.FromAngle(Mathf.Pi * i / 2);
                icon.DrawLine(center + dir * 7, center + dir * 16, color, 2.5f, true);
            }
        };
        row.AddChild(icon);
        var labels = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        labels.AddThemeConstantOverride("separation", 0);
        labels.AddChild(TextLabel(ShowMoreText.Get(target.AllEnemies ? "mark_enemy_area" : "mark_enemy"), StsColors.cream, 15));
        var name = TextLabel(target.Name, color, 20, 230);
        name.Name = "MarkedEnemyName";
        labels.AddChild(name);
        row.AddChild(labels);
        return cell;
    }

    private static PanelContainer Cell(Color color, bool used, out HBoxContainer row)
    {
        var cell = new PanelContainer { MouseFilter = MouseFilterEnum.Ignore };
        var style = new StyleBoxFlat
        {
            BgColor = new Color(color, used ? 0.07f : 0.13f),
            ContentMarginLeft = 9, ContentMarginRight = 12, ContentMarginTop = 4, ContentMarginBottom = 4
        };
        style.SetCornerRadiusAll(7);
        cell.AddThemeStyleboxOverride("panel", style);
        row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 7);
        cell.AddChild(row);
        return cell;
    }

    private static PanelContainer Step(MarkDisplayItem item, int number, int done)
    {
        bool used = done >= number;
        Color color = used ? Mint : number == 1 ? ComboCardHighlight.FirstColor : ComboCardHighlight.SecondColor;
        var cell = Cell(color, used, out var row);
        row.AddChild(TextLabel(used ? ShowMoreText.Get("mark_done") : number.ToString(CultureInfo.InvariantCulture), color, 18));
        if (item.Art != null)
        {
            row.AddChild(new TextureRect
            {
                Texture = item.Art, CustomMinimumSize = new Vector2(item.Potion ? 42 : 54, 42),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                MouseFilter = MouseFilterEnum.Ignore, Modulate = used ? new Color("aaaaaa") : Colors.White
            });
        }
        var labels = new VBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        labels.AddThemeConstantOverride("separation", 0);
        labels.AddChild(TextLabel(item.Owner, StsColors.cream, 15, 205));
        labels.AddChild(TextLabel(item.Title, color, 20, 205));
        row.AddChild(labels);
        return cell;
    }

    private static Label TextLabel(string text, Color color, int size, float maxWidth = 0)
    {
        var label = new Label
        {
            Text = text, MouseFilter = MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
        };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color);
        if (maxWidth > 0 && label.GetCombinedMinimumSize().X > maxWidth)
        {
            label.ClipText = true;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.CustomMinimumSize = new Vector2(maxWidth, 0);
        }
        return label;
    }
}
