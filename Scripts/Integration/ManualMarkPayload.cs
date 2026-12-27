using System.Buffers.Binary;

namespace CardReminder.Scripts;

internal enum MarkConnection { Available, Mismatch, Unavailable, Connecting, CoolingDown }

internal static class MarkAudience
{
    internal static MarkConnection Connection(bool canSend, bool mismatch, bool connecting, long cooldown)
        => canSend ? cooldown > 0 ? MarkConnection.CoolingDown : MarkConnection.Available
            : mismatch ? MarkConnection.Mismatch
            : connecting ? MarkConnection.Connecting : MarkConnection.Unavailable;

    // With no selection we show who could receive a personal announcement. Once an
    // item is picked, the draft and the actual packet follow the same audience rule.
    internal static bool Includes(ulong sender, ulong peer, ulong? firstOwner, ulong? secondOwner)
        => sender != 0 && peer != 0 && peer != sender
            && (peer == firstOwner || peer == secondOwner
                || ((firstOwner == null || firstOwner == sender) && (secondOwner == null || secondOwner == sender)));
}

internal enum MarkItemKind : byte
{
    Card = 1,
    Potion = 2
}

// Index is the combat card ID or the actual (not compressed HUD) potion slot.
// Entry is the game's synchronized model ID, guarding against replacements in the same slot.
internal readonly record struct MarkItemId(ulong Owner, int Turn, MarkItemKind Kind, uint Index, int Entry)
{
    internal const int Size = 21;

    internal bool Valid => Owner != 0 && Turn > 0 && Entry > 0
        && Kind is MarkItemKind.Card or MarkItemKind.Potion;

    internal void Write(Span<byte> bytes)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, Owner);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[8..], Turn);
        bytes[12] = (byte)Kind;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes[13..], Index);
        BinaryPrimitives.WriteInt32LittleEndian(bytes[17..], Entry);
    }

    internal static MarkItemId Read(ReadOnlySpan<byte> bytes) => new(
        BinaryPrimitives.ReadUInt64LittleEndian(bytes),
        BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]),
        (MarkItemKind)bytes[12],
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[13..]),
        BinaryPrimitives.ReadInt32LittleEndian(bytes[17..]));
}

/// <summary>The second selection is either another item or a combat-local enemy ID.</summary>
internal readonly record struct ManualMarkPayload(
    ulong Recipient, int Floor, int Room, int Round, int SenderTurn, MarkItemId First, MarkItemId? Second,
    uint? TargetCombatId = null)
{
    private const byte Single = 1, Pair = 2, Targeted = 3;
    private const int HeaderSize = 25;
    private const int SingleSize = HeaderSize + MarkItemId.Size;
    private const int PairSize = SingleSize + MarkItemId.Size;
    private const int TargetedSize = SingleSize + sizeof(uint);
    internal const int CooldownMs = 1500;

    // A personal plan is an announcement. Otherwise address only the remote owners in the plan.
    internal bool IsIntendedFor(ulong sender)
        => MarkAudience.Includes(sender, Recipient, First.Owner, Second?.Owner);

    internal byte[] Encode()
    {
        var (kind, size) = (Second.HasValue, TargetCombatId.HasValue) switch
        {
            (false, false) => (Single, SingleSize),
            (true, false) => (Pair, PairSize),
            (false, true) => (Targeted, TargetedSize),
            _ => throw new InvalidOperationException("A mark cannot contain both a second item and an enemy.")
        };
        byte[] bytes = new byte[size];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, Recipient);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(8), Floor);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12), Room);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), Round);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(20), SenderTurn);
        bytes[24] = kind;
        First.Write(bytes.AsSpan(HeaderSize));
        Second?.Write(bytes.AsSpan(SingleSize));
        if (TargetCombatId is uint target)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(SingleSize), target);
        return bytes;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> bytes, out ManualMarkPayload mark)
    {
        mark = default;
        // The discriminator must agree with the exact length, including when the target ID is zero.
        if (bytes.Length < HeaderSize || (bytes[24], bytes.Length) is not
            ((Single, SingleSize) or (Pair, PairSize) or (Targeted, TargetedSize))) return false;
        var value = new ManualMarkPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(bytes),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[12..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[20..]),
            MarkItemId.Read(bytes[HeaderSize..]),
            bytes[24] == Pair ? MarkItemId.Read(bytes[SingleSize..]) : null,
            bytes[24] == Targeted ? BinaryPrimitives.ReadUInt32LittleEndian(bytes[SingleSize..]) : null);
        if (value.Recipient == 0 || value.Floor < 0 || value.Room < 0 || value.Round < 1 || value.SenderTurn < 1
            || !value.First.Valid || (value.Second is { } second && (!second.Valid
                || (second.Kind == value.First.Kind && second.Owner == value.First.Owner && second.Index == value.First.Index))))
            return false;
        mark = value;
        return true;
    }
}
