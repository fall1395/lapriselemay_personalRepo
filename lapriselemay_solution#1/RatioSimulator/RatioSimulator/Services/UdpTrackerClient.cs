using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RatioSimulator.Models;

namespace RatioSimulator.Services;

/// <summary>Simple DNS cache with TTL.</summary>
internal sealed class DnsCache : IDisposable
{
    private readonly ConcurrentDictionary<string, (IPAddress[] Addresses, DateTime Expires)> _cache = new();
    private readonly TimeSpan _ttl;
    private readonly TimeSpan _cleanupInterval;
    private readonly Timer? _cleanupTimer;
    private bool _disposed;

    public DnsCache(TimeSpan ttl = default, TimeSpan cleanupInterval = default)
    {
        _ttl = ttl == default ? TimeSpan.FromMinutes(5) : ttl;
        _cleanupInterval = cleanupInterval == default ? TimeSpan.FromMinutes(1) : cleanupInterval;
        _cleanupTimer = new Timer(_ => Cleanup(), null, _cleanupInterval, _cleanupInterval);
    }

    public async Task<IPAddress[]> GetHostAddressesAsync(string host, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_cache.TryGetValue(host, out var entry) && entry.Expires > DateTime.Now)
            return entry.Addresses;

        var addresses = await Dns.GetHostAddressesAsync(host, ct);
        _cache[host] = (addresses, DateTime.Now.Add(_ttl));
        return addresses;
    }

    private void Cleanup()
    {
        if (_disposed) return;
        var now = DateTime.Now;
        foreach (var key in _cache.Keys.ToList())
        {
            if (_cache.TryGetValue(key, out var entry) && entry.Expires <= now)
                _cache.TryRemove(key, out _);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cleanupTimer?.Dispose();
        _cache.Clear();
    }
}

/// <summary>Handles connect and announce requests to UDP BitTorrent trackers.</summary>
public sealed class UdpTrackerClient : IDisposable
{
    private const long ProtocolId = 0x41727101980;
    private const int ActionConnect = 0;
    private const int ActionAnnounce = 1;
    private readonly QBittorrentEmulator _emulator;
    private readonly TimeSpan _requestTimeout;

    private static readonly DnsCache _dnsCache = new();

    public UdpTrackerClient(QBittorrentEmulator emulator, TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(emulator);
        _emulator = emulator;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(10);
        if (_requestTimeout <= TimeSpan.Zero || _requestTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));
    }

    public async Task<TrackerResponse> AnnounceAsync(
        string announceUrl, byte[] infoHash, long uploaded, long downloaded, long left,
        string eventType, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!Uri.TryCreate(announceUrl, UriKind.Absolute, out var uri) || uri.Scheme != "udp" ||
                string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.Fragment))
                throw new ArgumentException("An absolute UDP tracker URL without a fragment is required.");
            if (infoHash is not { Length: 20 } || _emulator.PeerIdBytes.Length != 20)
                throw new ArgumentException("The info hash and peer ID must each contain 20 bytes.");
            if (uploaded < 0 || downloaded < 0 || left < 0)
                throw new ArgumentOutOfRangeException(nameof(uploaded), "Transfer counters cannot be negative.");
            if (_emulator.Port is < 1 or > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(_emulator.Port));
            int eventCode = MapEvent(eventType);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_requestTimeout);
            var addresses = await _dnsCache.GetHostAddressesAsync(uri.DnsSafeHost, timeout.Token);
            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6)
                ?? throw new SocketException((int)SocketError.HostNotFound);
            int port = uri.Port == -1 ? 80 : uri.Port;
            if (port is < 1 or > ushort.MaxValue) throw new ArgumentException("Invalid tracker port.");
            using var udp = new UdpClient(address.AddressFamily);
            // Connected UDP sockets accept packets only from this tracker endpoint.
            udp.Connect(new IPEndPoint(address, port));
            long connectionId = await ConnectAsync(udp, timeout.Token);
            return await SendAnnounceAsync(udp, connectionId, infoHash,
                uploaded, downloaded, left, eventCode, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure("UDP timeout: the tracker did not respond within the request deadline.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure($"UDP error: {ex.Message}");
        }
    }

    private static async Task<long> ConnectAsync(UdpClient udp, CancellationToken ct)
    {
        int transactionId = Random.Shared.Next();
        byte[] request = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(request, ProtocolId);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(8), ActionConnect);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(12), transactionId);
        await udp.SendAsync(request, ct);
        byte[] result = await ReceiveResponseAsync(udp, transactionId, ActionConnect, ct);
        if (result.Length < 16) throw new FormatException("Connect response too short.");
        return BinaryPrimitives.ReadInt64BigEndian(result.AsSpan(8));
    }

    private async Task<TrackerResponse> SendAnnounceAsync(
        UdpClient udp, long connectionId, byte[] infoHash,
        long uploaded, long downloaded, long left, int eventCode, CancellationToken ct)
    {
        int transactionId = Random.Shared.Next();
        byte[] request = new byte[98];
        BinaryPrimitives.WriteInt64BigEndian(request, connectionId);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(8), ActionAnnounce);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(12), transactionId);
        infoHash.CopyTo(request, 16);
        _emulator.PeerIdBytes.CopyTo(request, 36);
        BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(56), downloaded);
        BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(64), left);
        BinaryPrimitives.WriteInt64BigEndian(request.AsSpan(72), uploaded);
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(80), eventCode);
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(88), uint.Parse(_emulator.Key, NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(92), 200);
        BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(96), (ushort)_emulator.Port);
        await udp.SendAsync(request, ct);
        byte[] result = await ReceiveResponseAsync(udp, transactionId, ActionAnnounce, ct);
        if (result.Length < 20) throw new FormatException("Announce response too short.");
        int interval = BinaryPrimitives.ReadInt32BigEndian(result.AsSpan(8));
        int leechers = BinaryPrimitives.ReadInt32BigEndian(result.AsSpan(12));
        int seeders = BinaryPrimitives.ReadInt32BigEndian(result.AsSpan(16));
        int peerLength = udp.Client.AddressFamily == AddressFamily.InterNetworkV6 ? 18 : 6;
        if (interval <= 0 || leechers < 0 || seeders < 0 || (result.Length - 20) % peerLength != 0)
            throw new FormatException("Invalid announce interval, counts or peer data.");
        return new TrackerResponse
        {
            Success = true, Interval = interval, Complete = seeders, Incomplete = leechers,
            PeerCount = (result.Length - 20) / peerLength
        };
    }

    private static async Task<byte[]> ReceiveResponseAsync(
        UdpClient udp, int transactionId, int expectedAction, CancellationToken ct)
    {
        while (true)
        {
            byte[] response = (await udp.ReceiveAsync(ct)).Buffer;
            if (response.Length < 8) throw new FormatException("UDP response header too short.");
            // Discard stale packets; the shared deadline still bounds this loop.
            if (BinaryPrimitives.ReadInt32BigEndian(response.AsSpan(4)) != transactionId) continue;
            int action = BinaryPrimitives.ReadInt32BigEndian(response);
            // Error responses have an 8-byte header, not a 16/20-byte success header.
            if (action == 3) throw new IOException(Encoding.UTF8.GetString(response, 8, response.Length - 8));
            if (action != expectedAction) throw new FormatException($"Unexpected UDP action: {action}.");
            return response;
        }
    }

    private static int MapEvent(string eventType) => eventType switch
    {
        "started" => 2,
        "completed" => 1,
        "stopped" => 3,
        "" or "empty" => 0,
        _ => throw new ArgumentException("Unknown announce event.", nameof(eventType))
    };

    private static TrackerResponse Failure(string reason) => new() { Success = false, FailureReason = reason };
    public void Dispose() { }
}
