using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class MarkAudienceTests
{
    [Theory]
    [InlineData(true, false, false, 0, "Available")]
    [InlineData(true, false, false, 500, "CoolingDown")]
    [InlineData(false, true, false, 0, "Mismatch")]
    [InlineData(false, false, true, 0, "Connecting")]
    [InlineData(false, false, false, 400, "Unavailable")]
    public void ConnectionAndCooldownUseOnlyKnownFacts(bool canSend, bool mismatch, bool connecting, int cooldown, string expected)
    {
        Assert.Equal(expected, MarkAudience.Connection(canSend, mismatch, connecting, cooldown).ToString());
    }

    [Theory]
    [InlineData(null, null, true, true, true)]
    [InlineData(1, null, true, true, true)]
    [InlineData(1, 1, true, true, true)]
    [InlineData(1, 2, true, false, false)]
    [InlineData(2, null, true, false, false)]
    [InlineData(2, 1, true, false, false)]
    [InlineData(3, 2, true, true, false)]
    [InlineData(4, 4, false, false, true)]
    public void DraftFollowsTheSameRecipientRulesAsCommit(int? first, int? second, bool a, bool b, bool c)
    {
        bool Included(ulong peer) => MarkAudience.Includes(1, peer, (ulong?)first, (ulong?)second);
        Assert.Equal(a, Included(2));
        Assert.Equal(b, Included(3));
        Assert.Equal(c, Included(4));
        Assert.False(Included(0));
        Assert.False(Included(1));
    }

    [Fact]
    public void CooldownPredictsWhenARecipientCanBeUsedAgain()
    {
        var sent = new ComboPingCooldown(1500);
        sent.Mark(10, 100);
        Assert.Equal(1500, sent.RemainingMs(10, 100));
        Assert.Equal(0, sent.RemainingMs(15, 100));
        Assert.Equal(1, sent.RemainingMs(10, 1599));
        Assert.Equal(0, sent.RemainingMs(10, 1600));
        Assert.Equal(0, sent.RemainingMs(10, 2000));
    }
}
