using System.Buffers.Binary;

namespace CardReminder.Scripts;

// The Sidecar endpoint negotiates v1. Card IDs are combat-local and zero is a valid card ID.
internal readonly record struct ComboPingPayload(
    ulong Recipient, int Floor, int Room, int Round, int FirstTurn, int SecondTurn,
    uint FirstCard, uint SecondCard)
{
    internal const int Size = 36;

    internal byte[] Encode()
    {
        byte[] data = new byte[Size];
        BinaryPrimitives.WriteUInt64LittleEndian(data, Recipient);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(8), Floor);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), Room);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(16), Round);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(20), FirstTurn);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(24), SecondTurn);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(28), FirstCard);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(32), SecondCard);
        return data;
    }

    internal static bool TryDecode(ReadOnlySpan<byte> data, out ComboPingPayload ping)
    {
        ping = default;
        if (data.Length != Size)
        {
            return false;
        }
        var value = new ComboPingPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(data),
            BinaryPrimitives.ReadInt32LittleEndian(data[8..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[12..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[20..]),
            BinaryPrimitives.ReadInt32LittleEndian(data[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(data[32..]));
        if (value.Recipient == 0 || value.Floor < 0 || value.Room < 0 || value.Round < 1
            || value.FirstTurn < 1 || value.SecondTurn < 1 || value.FirstCard == value.SecondCard)
        {
            return false;
        }
        ping = value;
        return true;
    }
}

internal sealed class ComboPingCooldown(int durationMs = 3000)
{
    private readonly Dictionary<ulong, long> _nextAllowed = [];

    internal bool IsActive(ulong peerId, long nowMs)
        => RemainingMs(peerId, nowMs) > 0;

    internal long RemainingMs(ulong peerId, long nowMs)
        => _nextAllowed.TryGetValue(peerId, out long deadline) ? Math.Max(0, deadline - nowMs) : 0;

    internal void Mark(ulong peerId, long nowMs) => _nextAllowed[peerId] = nowMs + durationMs;
}
