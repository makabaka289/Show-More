using CardReminder.Scripts;
using Xunit;

namespace CardReminder.UnitTests;

public sealed class ManualMarkTests
{
    private const ulong Me = 1, Alice = 1001, Bob = 1002, Observer = 1003;
    private static readonly MarkItemId Card = new(Alice, 4, MarkItemKind.Card, 0, 504);
    private static readonly MarkItemId Potion = new(Bob, 3, MarkItemKind.Potion, 0, 305);
    private static readonly ManualMarkPayload Pair = new(Alice, 9, 0, 4, 3, Card, Potion);

    [Theory]
    [InlineData(false, 0u)]
    [InlineData(false, 1u)]
    [InlineData(true, 0u)]
    [InlineData(true, 0x12345678u)]
    public void EnemyIsASingleTargetAndNotASecondItem(bool usePotion, uint combatId)
    {
        var item = usePotion ? Potion : Card;
        var mark = Pair with { Recipient = item.Owner, First = item, Second = null, TargetCombatId = combatId };
        byte[] data = mark.Encode();
        Assert.Equal(50, data.Length);
        Assert.True(ManualMarkPayload.TryDecode(data, out var decoded));
        Assert.Equal(mark, decoded);
        Assert.Null(decoded.Second);
        Assert.NotEqual(mark, decoded with { TargetCombatId = null });
        Assert.True(mark.IsIntendedFor(Me));
        Assert.False((mark with { Recipient = Observer }).IsIntendedFor(Me));
        Assert.True((mark with { Recipient = Observer, First = item with { Owner = Me } }).IsIntendedFor(Me));
    }

    [Fact]
    public void AnEnemyMarkCannotBeConvertedToAnUntargetedMarkByTruncation()
    {
        var mark = Pair with { Second = null, TargetCombatId = 0x12345678u };
        byte[] data = mark.Encode();
        Assert.Equal("78563412", Convert.ToHexString(data.AsSpan(46)));
        Assert.False(ManualMarkPayload.TryDecode(data.AsSpan(0, 46), out _));
        Assert.False(ManualMarkPayload.TryDecode(data.AsSpan(0, 49), out _));
        Assert.False(ManualMarkPayload.TryDecode([.. data, 0], out _));
        Assert.False(ManualMarkPayload.TryDecode(Pair.Encode().AsSpan(0, 50), out _));
        data[24] = 1;
        Assert.False(ManualMarkPayload.TryDecode(data, out _));
        data[24] = 2;
        Assert.False(ManualMarkPayload.TryDecode(data, out _));
        data[24] = 0xff;
        Assert.False(ManualMarkPayload.TryDecode(data, out _));
    }

    [Fact]
    public void APlanCannotEncodeBothASecondItemAndAnEnemy()
        => Assert.Throws<InvalidOperationException>(() => (Pair with { TargetCombatId = 9 }).Encode());

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EveryOrderedPairAndSingleItemRoundTrips(bool potionFirst, bool potionSecond)
    {
        var first = potionFirst ? Potion : Card;
        var second = (potionSecond ? Potion : Card) with { Index = 1 };
        var pair = Pair with { First = first, Second = second };
        Assert.Equal(67, pair.Encode().Length);
        Assert.True(ManualMarkPayload.TryDecode(pair.Encode(), out var decoded));
        Assert.Equal(pair, decoded);
        Assert.NotEqual(pair, decoded with { First = second, Second = first });

        var single = pair with { Second = null };
        Assert.Equal(46, single.Encode().Length);
        Assert.True(ManualMarkPayload.TryDecode(single.Encode(), out var item));
        Assert.Equal(single, item);
    }

    [Fact]
    public void SameOwnerSameIndexIsValidAcrossCardAndPotionOnly()
    {
        var differentKind = Pair with { Second = Potion with { Owner = Alice, Turn = Card.Turn } };
        Assert.True(ManualMarkPayload.TryDecode(differentKind.Encode(), out _));
        var sameItem = Pair with { Second = Card };
        Assert.False(ManualMarkPayload.TryDecode(sameItem.Encode(), out _));
        var otherSlot = Pair with { First = Potion, Second = Potion with { Index = 1 } };
        Assert.True(ManualMarkPayload.TryDecode(otherSlot.Encode(), out _));
        Assert.NotEqual(otherSlot, otherSlot with { Second = otherSlot.Second!.Value with { Entry = 502 } });
    }

    [Fact]
    public void PersonalPlansAnnounceToCompatibleOthersAndNeverLoopBack()
    {
        var mine = Pair with { First = Card with { Owner = Me }, Second = null };
        Assert.True(mine.IsIntendedFor(Me));
        Assert.True((mine with { Recipient = Observer, Second = Potion with { Owner = Me } }).IsIntendedFor(Me));
        Assert.False((mine with { Recipient = Me }).IsIntendedFor(Me));
        Assert.False((mine with { Recipient = 0 }).IsIntendedFor(Me));
        Assert.False(mine.IsIntendedFor(0));
    }

    [Fact]
    public void MarksAreDirectedOnlyToTheNamedRemoteOwners()
    {
        var recipients = new[] { Me, Alice, Bob, Observer };
        ulong[] Targets(ManualMarkPayload mark)
            => recipients.Where(recipient => (mark with { Recipient = recipient }).IsIntendedFor(Me)).ToArray();
        Assert.Equal([Alice, Bob], Targets(Pair));
        Assert.Equal([Alice], Targets(Pair with { Second = null }));
        Assert.Equal([Alice], Targets(Pair with { Second = Potion with { Owner = Alice } }));
        Assert.Equal([Alice], Targets(Pair with { Second = Potion with { Owner = Me } }));
        Assert.Equal([Bob], Targets(Pair with { First = Card with { Owner = Me } }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(36)]
    [InlineData(45)]
    [InlineData(46)]
    [InlineData(66)]
    [InlineData(68)]
    [InlineData(513)]
    public void RejectsWrongLengthIncludingLegacySuggestionPackets(int length)
    {
        var data = Pair.Encode();
        Array.Resize(ref data, length);
        Assert.False(ManualMarkPayload.TryDecode(data, out _));
    }

    [Fact]
    public void RejectsInvalidItemsAndCombatContexts()
    {
        ManualMarkPayload[] invalid = [
            Pair with { Recipient = 0 },
            Pair with { Floor = -1 },
            Pair with { Room = -1 },
            Pair with { Round = 0 },
            Pair with { SenderTurn = 0 },
            Pair with { First = Card with { Owner = 0 } },
            Pair with { First = Card with { Turn = 0 } },
            Pair with { Second = Potion with { Kind = (MarkItemKind)99 } },
            Pair with { Second = Potion with { Entry = 0 } }
        ];
        Assert.All(invalid, mark => Assert.False(ManualMarkPayload.TryDecode(mark.Encode(), out _)));
    }

    [Fact]
    public void ManualMarkCooldownIsIndependentOfSuggestions()
    {
        var manual = new ComboPingCooldown(ManualMarkPayload.CooldownMs);
        var suggested = new ComboPingCooldown();
        manual.Mark(Alice, 100);
        Assert.False(suggested.IsActive(Alice, 200));
        Assert.False(manual.IsActive(Bob, 200));
        Assert.True(manual.IsActive(Alice, 1599));
        Assert.False(manual.IsActive(Alice, 1600));
    }
}
