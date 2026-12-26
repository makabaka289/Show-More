using Godot;
using MegaCrit.Sts2.Core.Entities.UI;
using MegaCrit.Sts2.Core.HoverTips;
using MegaCrit.Sts2.Core.Nodes.HoverTips;

namespace CardReminder.Scripts;

internal static class HudHoverTips
{
    internal static NHoverTipSet? Show(Control owner, IEnumerable<IHoverTip> content,
        Rect2 anchor, HoverTipAlignment side)
    {
        var tips = NHoverTipSet.CreateAndShow(owner, content, HoverTipAlignment.None);
        if (tips != null)
        {
            // Above the raised player row, below the combo and reminder panels.
            tips.ZAsRelative = false;
            tips.ZIndex = 220;
            tips.SetAlignment(anchor, side);
        }
        return tips;
    }
}
