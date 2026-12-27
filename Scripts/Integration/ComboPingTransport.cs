using System.Buffers.Binary;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Game.Lobby;
using MegaCrit.Sts2.Core.Runs;
using STS2RitsuLib.Networking.Sidecar;
using Messages = STS2RitsuLib.Networking.Sidecar.RitsuLibSidecarTypedMessageRegistry;

namespace CardReminder.Scripts;

/// <summary>Optional, directed pings. An unmodded lobby never needs to register this channel.</summary>
internal sealed class ComboPingTransport : IDisposable
{
    private const byte Hello = 1, Ready = 2, Roster = 3, Request = 4, Delivery = 5;
    private const byte MarkRequest = 6, MarkDelivery = 7;
    private static readonly RitsuLibSidecarMessageDescriptor<byte[]> Channel = new(
        Entry.ModId, "combo-ping-v1", static data => data,
        static data => data.Length is > 0 and <= 512 ? data.ToArray() : [], Required: false);

    private readonly RunLobby _lobby;
    private readonly Action<ulong, byte[]> _receive;
    private readonly Action<ulong, byte[]> _receiveMark;
    private readonly Action _peersChanged;
    private readonly HashSet<ulong> _peers = [];
    private readonly Dictionary<ulong, ComboPingCooldown> _relayed = [];
    private readonly Dictionary<ulong, ComboPingCooldown> _relayedMarks = [];
    private readonly string? _localMod;
    private readonly long _discoveryDeadline = Environment.TickCount64 + 5000;
    private readonly Dictionary<ulong, long> _pending = [];
    private IDisposable? _subscription;

    internal ComboPingTransport(RunLobby lobby, Action<ulong, byte[]> receive, Action<ulong, byte[]> receiveMark,
        Action peersChanged)
    {
        _lobby = lobby;
        _receive = receive;
        _receiveMark = receiveMark;
        _peersChanged = peersChanged;
        try
        {
            _localMod = RunManager.Instance.NetService.LocalVersion.otherMods?
                .FirstOrDefault(name => name.StartsWith(Entry.ModId + "-", StringComparison.Ordinal));
            _subscription = Messages.Subscribe(Channel, message =>
                RitsuLibSidecarGodotMainLoopScheduling.TryPostToMainLoop(() => Dispatch(message)));
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ComboPing] Optional channel unavailable: {ex.Message}");
        }
    }

    private INetGameService? Session => _subscription != null && RunManager.Instance is { } run
        && ReferenceEquals(run.RunLobby, _lobby) && run.NetService.IsConnected ? run.NetService : null;

    // Only the host has the vanilla peer mod list. Never probe a vanilla or older client.
    private bool SupportsVersion(NetHostGameService host, ulong peer)
        => peer != host.NetId && _localMod != null && _lobby.PlayerIds.Contains(peer)
            && host.GetVersionInfoForPeer(peer)?.otherMods?.Contains(_localMod) == true
            && RitsuLibSidecarSessionManager.CanSendToPeer(peer);

    internal void RefreshParticipants()
    {
        if (Session is not NetHostGameService host) return;
        try
        {
            bool changed = _peers.RemoveWhere(peer => !SupportsVersion(host, peer)) > 0;
            foreach (ulong peer in _lobby.PlayerIds)
            {
                if (!_peers.Contains(peer) && SupportsVersion(host, peer))
                {
                    if (Messages.SendToPeer(host, peer, Channel, [Hello]))
                        _pending.TryAdd(peer, Environment.TickCount64 + 5000);
                }
            }
            if (changed)
            {
                PublishRoster(host);
                _peersChanged();
            }
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ComboPing] Peer discovery failed: {ex.Message}");
        }
    }

    internal void Forget(ulong peer)
    {
        _pending.Remove(peer);
        if (!_peers.Remove(peer)) return;
        _relayed.Remove(peer);
        _relayedMarks.Remove(peer);
        if (Session is NetHostGameService host)
        {
            try { PublishRoster(host); }
            catch (Exception ex) { Entry.Logger.Warn($"[ComboPing] Roster update failed: {ex.Message}"); }
        }
        _peersChanged();
    }

    private void PublishRoster(NetHostGameService host)
    {
        // This list contains only IDs. No card information goes to bystanders.
        byte[] data = new byte[1 + _peers.Count * sizeof(ulong)];
        data[0] = Roster;
        int offset = 1;
        foreach (ulong peer in _peers)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(offset), peer);
            offset += sizeof(ulong);
        }
        foreach (ulong peer in _peers)
            Messages.SendToPeer(host, peer, Channel, data);
    }

    internal bool CanPing(ulong peer)
        => peer != 0 && _peers.Contains(peer) && _lobby.PlayerIds.Contains(peer)
            && Session is { } net && net.NetId != peer
            && RitsuLibSidecarSessionManager.CanSendToPeer(net is NetClientGameService client ? client.HostNetId : peer);

    // Never infer a version mismatch from silence or send a status probe. On clients
    // we know only whether the host has confirmed this recipient in its roster.
    internal MarkConnection Connection(ulong peer, long cooldownMs, out long recheckMs)
    {
        recheckMs = 0;
        if (!_lobby.PlayerIds.Contains(peer) || Session is not { } net || net.NetId == peer)
            return MarkConnection.Unavailable;
        bool ready = CanPing(peer);
        bool mismatch = false;
        if (!ready && net is NetHostGameService host)
        {
            var remote = host.GetVersionInfoForPeer(peer)?.otherMods?
                .FirstOrDefault(m => m.StartsWith(Entry.ModId + "-", StringComparison.Ordinal));
            mismatch = remote != null && _localMod != null && remote != _localMod;
            if (!mismatch && _pending.TryGetValue(peer, out long until))
                recheckMs = Math.Max(0, until - Environment.TickCount64);
        }
        else if (!ready && net is NetClientGameService && _peers.Count == 0)
        {
            recheckMs = Math.Max(0, _discoveryDeadline - Environment.TickCount64);
        }
        if (ready) recheckMs = cooldownMs;
        return MarkAudience.Connection(ready, mismatch, recheckMs > 0, cooldownMs);
    }

    internal bool TrySend(ulong peer, byte[] payload, bool manual = false)
    {
        if (!CanPing(peer) || Session is not { } net || ReadTarget(payload, manual, net.NetId) != peer)
            return false;
        try
        {
            return net switch
            {
                NetHostGameService host => Deliver(host, host.NetId, peer, payload, manual),
                NetClientGameService client => Messages.SendToHost(client, Channel, [manual ? MarkRequest : Request, ..payload]),
                _ => false
            };
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ComboPing] Send failed: {ex.Message}");
            return false;
        }
    }

    private static ulong? ReadTarget(ReadOnlySpan<byte> payload, bool manual, ulong sender, bool relay = false)
    {
        if (manual)
            return ManualMarkPayload.TryDecode(payload, out var mark) && mark.IsIntendedFor(sender)
                && (!relay || ManualMarkService.IsValidRelay(sender, mark)) ? mark.Recipient : null;
        return ComboPingPayload.TryDecode(payload, out var ping)
            && (!relay || ComboPingService.IsValidRelay(sender, ping)) ? ping.Recipient : null;
    }

    private static bool Deliver(NetHostGameService host, ulong sender, ulong recipient, ReadOnlySpan<byte> payload, bool manual)
    {
        byte[] data = new byte[9 + payload.Length];
        data[0] = manual ? MarkDelivery : Delivery;
        BinaryPrimitives.WriteUInt64LittleEndian(data.AsSpan(1), sender);
        payload.CopyTo(data.AsSpan(9));
        return Messages.SendToPeer(host, recipient, Channel, data);
    }

    private void Dispatch(RitsuLibSidecarTypedDispatchContext<byte[]> message)
    {
        if (message.Message.Length == 0 || Session is not { } session) return;
        try
        {
            if (session is NetHostGameService host && message.IsHostIngest && SupportsVersion(host, message.SenderNetId))
                OnHost(host, message.SenderNetId, message.Message);
            else if (session is NetClientGameService client && !message.IsHostIngest && message.SenderNetId == client.HostNetId)
                OnClient(client, message.Message);
        }
        catch (Exception ex)
        {
            Entry.Logger.Warn($"[ComboPing] Message ignored: {ex.Message}");
        }
    }

    private void OnHost(NetHostGameService host, ulong sender, ReadOnlySpan<byte> data)
    {
        if (data is [Ready] && _peers.Add(sender))
        {
            _pending.Remove(sender);
            PublishRoster(host);
            _peersChanged();
            return;
        }
        bool manual = data[0] == MarkRequest;
        if ((!manual && data[0] != Request) || !CanPing(sender)
            || ReadTarget(data[1..], manual, sender) is not { } recipient) return;
        if (recipient == host.NetId)
        {
            (manual ? _receiveMark : _receive)(sender, data[1..].ToArray());
        }
        else if (recipient != sender && CanPing(recipient))
        {
            var relayed = manual ? _relayedMarks : _relayed;
            if (!relayed.TryGetValue(sender, out var cooldown))
                relayed[sender] = cooldown = manual ? new ComboPingCooldown(ManualMarkPayload.CooldownMs) : new ComboPingCooldown();
            if (!cooldown.IsActive(recipient, Environment.TickCount64)
                && ReadTarget(data[1..], manual, sender, relay: true) == recipient
                && Deliver(host, sender, recipient, data[1..], manual))
                cooldown.Mark(recipient, Environment.TickCount64);
        }
    }

    private void OnClient(NetClientGameService client, ReadOnlySpan<byte> data)
    {
        if (data is [Hello])
        {
            Messages.SendToHost(client, Channel, [Ready]);
        }
        else if (data[0] == Roster && (data.Length - 1) % 8 == 0)
        {
            _peers.Clear();
            _peers.Add(client.HostNetId);
            for (int i = 1; i < data.Length; i += 8)
            {
                ulong peer = BinaryPrimitives.ReadUInt64LittleEndian(data[i..]);
                if (peer != client.NetId && _lobby.PlayerIds.Contains(peer)) _peers.Add(peer);
            }
            _peersChanged();
        }
        else if (data[0] is Delivery or MarkDelivery && data.Length > 9)
        {
            bool manual = data[0] == MarkDelivery;
            ulong sender = BinaryPrimitives.ReadUInt64LittleEndian(data[1..]);
            if (CanPing(sender) && ReadTarget(data[9..], manual, sender) == client.NetId)
                (manual ? _receiveMark : _receive)(sender, data[9..].ToArray());
        }
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
        _peers.Clear();
        _pending.Clear();
        _relayed.Clear();
        _relayedMarks.Clear();
    }
}
