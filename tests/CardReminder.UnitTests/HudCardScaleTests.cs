using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class HudCardScaleTests
{
    private const float UserScale = 0.42f;
    private const float UnscaledCardHeight = 400f;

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
