using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class HudCardScaleTests
{
    private const float UserScale = 0.42f;
    private const float UnscaledCardHeight = 400f;

    [Theory]
    [InlineData(2, 0.18f)]
    [InlineData(2, 0.26f)]
    [InlineData(3, 0.26f)]
    [InlineData(4, 0.26f)]
    [InlineData(4, 0.18f)]
    [InlineData(2, 0.42f)]
    public void HoverTargetsTheSameVisibleHeightAcrossTrays(int players, float userScale)
    {
        float scale = HudCardScale.ForPartySize(userScale, players);
        float height = 422f * scale;
        float zoom = HudCardScale.HoverZoom(300f * scale, height, 1920f, 1080f);
        Assert.Equal(324f, height * zoom, precision: 3);
    }

    [Theory]
    [InlineData(80f, 100f, 1280f, 720f, 2.70f)]
    [InlineData(80f, 100f, 2560f, 1440f, 4.32f)]
    [InlineData(80f, 100f, 188f, 1080f, 2f)] // leave 14 on each side
    [InlineData(10f, 15f, 160f, 122f, 2f)] // leave 78 above and 14 below
    [InlineData(20f, 30f, 1920f, 1080f, 7f)]
    [InlineData(300f, 422f, 1920f, 1080f, 1f)]
    [InlineData(80f, 100f, 0f, 0f, 1f)]
    [InlineData(0f, 0f, 1920f, 1080f, 1f)]
    [InlineData(80f, float.NaN, 1920f, 1080f, 1f)]
    public void HoverUsesViewportAndBounds(float width, float height, float viewportWidth, float viewportHeight, float expected)
        => Assert.Equal(expected, HudCardScale.HoverZoom(width, height, viewportWidth, viewportHeight), precision: 4);

    [Theory]
    [InlineData(2160f, 648f)]
    [InlineData(1080f, 324f)]
    [InlineData(900f, 270f)]
    [InlineData(720f, 270f)]
    [InlineData(717f, 270f)]
    [InlineData(540f, 270f)]
    [InlineData(480f, 240f)]
    public void SmallWindowsUseScreenPixelsEvenWithAFullSizeCanvas(float windowHeight, float expected)
    {
        float pixelsPerUnit = windowHeight / 1080f;
        float scale = HudCardScale.ForPartySize(0.18f, 4);
        float height = 422f * scale;
        float zoom = HudCardScale.HoverZoom(300f * scale, height, 1920f, 1080f, pixelsPerUnit);
        Assert.Equal(expected, height * zoom * pixelsPerUnit, precision: 3);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void InvalidScreenScaleFallsBackToLogicalPixels(float pixelsPerUnit)
        => Assert.Equal(2.7f, HudCardScale.HoverZoom(80f, 100f, 1280f, 720f, pixelsPerUnit), precision: 4);

    [Theory]
    [InlineData(2, 0.26f)]
    [InlineData(3, 0.22f)]
    [InlineData(4, 0.18f)]
    public void DefaultScaleTracksPartySizeEvenWhenTheLocalRowIsHidden(int players, float expected)
    {
        float basis = new CardReminderConfig().CardScalePercent / 100f;
        float partyScale = HudCardScale.ForPartySize(basis, players);
        Assert.Equal(expected, partyScale, precision: 5);
        foreach (int visible in new[] { players - 1, players })
        {
            Assert.Equal(expected, HudCardScale.ComputeEffectiveScale(
                partyScale, visible, players - visible, 900f, 8f, 64f, 422f), precision: 5);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void EverySliderStepStillChangesTheRequestedSize(int players)
    {
        float previous = 0f;
        for (int percent = 18; percent <= 42; percent += 2)
        {
            float requested = HudCardScale.ForPartySize(percent / 100f, players);
            Assert.True(requested > previous);
            Assert.True(requested <= percent / 100f);
            Assert.Equal(requested, HudCardScale.ComputeEffectiveScale(
                requested, players, 0, 1000f, 8f, 64f, 422f), precision: 5);
            previous = requested;
        }
    }

    [Theory]
    [InlineData(90f)]
    [InlineData(400f)]
    [InlineData(900f)]
    public void HeightBudgetNeverEnlargesSmallManualSettings(float height)
    {
        float requested = HudCardScale.ForPartySize(0.18f, 4);
        Assert.True(requested < 0.18f);
        Assert.Equal(requested, HudCardScale.ComputeEffectiveScale(
            requested, 3, 1, height, 8f, 64f, 422f), precision: 5);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public void TwoPlayerLayoutKeepsUserScaleDespiteTightSpace(int cardRows, int compactRows)
        => Assert.Equal(UserScale, HudCardScale.ComputeEffectiveScale(
            UserScale, cardRows, compactRows, 90f, 8f, 64f, UnscaledCardHeight));

    [Theory]
    [InlineData(3, 1, 484f, 8f, 64f, 0.31f)]
    [InlineData(3, 1, 484f, 0f, 64f, 0.31f)]
    [InlineData(3, 1, 484f, 8f, 76f, 0.30f)]
    [InlineData(4, 0, 456f, 8f, 64f, 0.25f)]
    [InlineData(3, 1, 90f, 8f, 64f, 0.18f)]
    [InlineData(4, 0, 200f, 8f, 64f, 0.18f)]
    [InlineData(4, 0, 1_000f, 8f, 64f, UserScale)]
    public void FourPlayerLayoutUsesItsBudgetWithinSupportedScale(
        int cardRows, int compactRows, float availableHeight, float rowSeparation, float baseHeight, float expected)
    {
        float scale = HudCardScale.ComputeEffectiveScale(
            UserScale, cardRows, compactRows, availableHeight, rowSeparation, baseHeight, UnscaledCardHeight);

        Assert.Equal(expected, scale, precision: 5);
        Assert.InRange(scale, 0.18f, UserScale);
    }
}
