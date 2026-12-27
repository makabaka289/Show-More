using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ComboPointerTravelTests
{
    [Fact]
    public void ProgressTowardPanelKeepsItReachablePastTheOrdinaryTimeout()
    {
        var travel = new ComboPointerTravel(1000, 1000);
        travel.Observe(1400, 700);
        travel.Observe(1650, 350);
        Assert.True(travel.Remaining(1900) > 0);
        travel.Observe(2050, 25);
        Assert.True(travel.Remaining(2350) > 0);
        Assert.Equal(0UL, travel.Remaining(2800));
    }

    [Fact]
    public void StationaryJitterAndRetreatNeverExtendOrReopenTheWindow()
    {
        var travel = new ComboPointerTravel(0, 600);
        travel.Observe(500, 597);
        travel.Observe(620, 690);
        travel.Observe(725, 599);
        Assert.Equal(0UL, travel.Remaining(750));
        travel.Observe(820, 50);
        Assert.Equal(0UL, travel.Remaining(820));
    }

    [Fact]
    public void ContinuousProgressCannotLeaveAPanelOnScreenIndefinitely()
    {
        var travel = new ComboPointerTravel(0, 1700);
        for (ulong now = 200; now <= 1600; now += 200)
            travel.Observe(now, 1700 - now);
        Assert.Equal(0UL, travel.Remaining(1800));
    }
}
