namespace CardReminder.Scripts;

internal static class HudCardScale
{
    internal const float ReferenceScale = 0.26f;
    internal const float HoverMargin = 14f;
    internal const float TopBarClearance = 78f;
    private const float BudgetFloor = 0.18f;

    // The game can render a 1080-unit canvas into a much smaller window.
    internal static float HoverZoom(float cardWidth, float cardHeight, float viewportWidth, float viewportHeight,
        float pixelsPerUnit = 1f)
    {
        if (!(cardWidth > 0f && cardHeight > 0f && viewportWidth > 0f && viewportHeight > 0f))
        {
            return 1f;
        }

        if (!float.IsFinite(pixelsPerUnit) || pixelsPerUnit <= 0f)
        {
            pixelsPerUnit = 1f;
        }

        float targetHeight = Math.Clamp(270f / pixelsPerUnit, viewportHeight * 0.30f, viewportHeight * 0.50f);
        targetHeight = Math.Min(targetHeight, viewportHeight - TopBarClearance - HoverMargin);
        float widthLimit = (viewportWidth - 2f * HoverMargin) / cardWidth;
        // Compensate for downscaling only when the normal 7x cap would defeat the pixel floor.
        float zoomLimit = 7f / Math.Min(1f, pixelsPerUnit);
        return Math.Clamp(Math.Min(targetHeight / cardHeight, widthLimit), 1f, zoomLimit);
    }

    // The slider controls the two-player size. Scale the entire range so every step
    // still works in a larger party, even when the default is already at 18%.
    internal static float ForPartySize(float baseScale, int players) => players switch
    {
        <= 2 => baseScale,
        3 => baseScale * (0.22f / ReferenceScale),
        _ => baseScale * (0.18f / ReferenceScale)
    };

    internal static float ComputeEffectiveScale(
        float userScale, int cardRows, int compactRows, float availableHeight,
        float rowSeparation, float baseMinimumHeight, float unscaledCardHeight)
    {
        if (cardRows < 3)
        {
            return userScale;
        }

        if (rowSeparation <= 0f)
        {
            rowSeparation = 8f;
        }

        int totalRows = cardRows + compactRows;
        float compactHeight = compactRows * Math.Max(64f, baseMinimumHeight);
        float totalSeparations = Math.Max(0, totalRows - 1) * rowSeparation;
        float heightForCardRows = availableHeight - compactHeight - totalSeparations;
        if (heightForCardRows <= 0f)
        {
            return Math.Min(userScale, BudgetFloor);
        }

        float maxRowHeight = heightForCardRows / cardRows;
        float maxScale = (maxRowHeight - 8f) / unscaledCardHeight;
        // The height budget may shrink a large tray, but must never enlarge a compact one.
        return Math.Min(userScale, Math.Max(BudgetFloor, maxScale));
    }
}
