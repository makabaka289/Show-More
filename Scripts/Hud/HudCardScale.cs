namespace CardReminder.Scripts;

internal static class HudCardScale
{
    private const float MinCardScale = 0.18f;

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
            return Math.Min(userScale, MinCardScale);
        }

        float maxRowHeight = heightForCardRows / cardRows;
        float maxScale = (maxRowHeight - 8f) / unscaledCardHeight;
        return Math.Clamp(Math.Min(userScale, maxScale), MinCardScale, userScale);
    }
}
