using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ComboPingTests
{
    private static readonly ComboPingPayload Example = new(0x0102030405060708, 9, 0, 3, 4, 5, 0, 0xa1b2c3d4);

    [Fact]
    public void V1HasFixedLittleEndianLayoutAndPreservesTheOrderedCardIds()
    {
        byte[] bytes = Example.Encode();
        Assert.Equal(36, bytes.Length);
        Assert.Equal("0807060504030201090000000000000003000000040000000500000000000000D4C3B2A1",
            Convert.ToHexString(bytes));
        Assert.True(ComboPingPayload.TryDecode(bytes, out var decoded));
        Assert.Equal(Example, decoded);
        Assert.NotEqual(Example, decoded with { FirstCard = decoded.SecondCard, SecondCard = decoded.FirstCard });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(35)]
    [InlineData(37)]
    [InlineData(513)]
    public void RejectsTruncatedOrTrailingBytes(int length)
    {
        byte[] bytes = Example.Encode();
        Array.Resize(ref bytes, length);
        Assert.False(ComboPingPayload.TryDecode(bytes, out _));
    }

    [Fact]
    public void InvalidIdentifiersAndTurnsCannotReachTheCombatLookup()
    {
        ComboPingPayload[] invalid =
        [
            Example with { Recipient = 0 },
            Example with { Floor = -1 },
            Example with { Room = -1 },
            Example with { Round = 0 },
            Example with { FirstTurn = 0 },
            Example with { SecondTurn = -1 },
            Example with { SecondCard = Example.FirstCard }
        ];
        Assert.All(invalid, ping => Assert.False(ComboPingPayload.TryDecode(ping.Encode(), out _)));
    }

    [Fact]
    public void SameCardIdsCannotMatchAnotherRecipientRoomOrTurn()
    {
        Assert.NotEqual(Example, Example with { Recipient = 1 });
        Assert.NotEqual(Example, Example with { Floor = 10 });
        Assert.NotEqual(Example, Example with { Room = 1 });
        Assert.NotEqual(Example, Example with { Round = 4 });
        Assert.NotEqual(Example, Example with { FirstTurn = 5 });
        Assert.NotEqual(Example, Example with { SecondTurn = 6 });
    }

    [Fact]
    public void CooldownLastsThreeSecondsPerPeerAndDirection()
    {
        var sent = new ComboPingCooldown();
        var received = new ComboPingCooldown();
        Assert.False(sent.IsActive(1001, 100));
        sent.Mark(1001, 100);
        Assert.True(sent.IsActive(1001, 3099));
        Assert.False(sent.IsActive(1002, 3099));
        Assert.False(received.IsActive(1001, 3099));
        Assert.False(sent.IsActive(1001, 3100));
    }
}
