using RatioSimulator.Models;

namespace RatioSimulator.Services;

/// <summary>A transport boundary for deterministic, offline engine tests.</summary>
public interface ITrackerTransport : IDisposable
{
    Task<TrackerResponse> AnnounceAsync(SessionState session, string eventType, CancellationToken ct);
}

public sealed class TrackerTransportOptions
{
    public TimeSpan? HttpTimeout { get; init; }
    public bool IgnoreSslErrors { get; init; }
}

internal sealed class TrackerTransport : ITrackerTransport
{
    private readonly HttpTrackerClient _http;
    private readonly UdpTrackerClient _udp;

    public TrackerTransport(QBittorrentEmulator emulator, TrackerTransportOptions? options = null)
    {
        options ??= new TrackerTransportOptions();
        _http = new HttpTrackerClient(emulator, options.HttpTimeout, options.IgnoreSslErrors);
        _udp = new UdpTrackerClient(emulator);
    }

    public Task<TrackerResponse> AnnounceAsync(SessionState session, string eventType, CancellationToken ct)
    {
        if (new Uri(session.TrackerUrl).Scheme == "udp")
            return _udp.AnnounceAsync(session.TrackerUrl, session.Torrent.InfoHash,
                session.Uploaded, session.Downloaded, session.Left, eventType, ct);

        string url = session.TrackerUrl;
        if (session.TrackerId is not null)
            url += (url.Contains('?') ? "&" : "?") + "trackerid=" + Uri.EscapeDataString(session.TrackerId);
        return _http.AnnounceAsync(url, session.Torrent.InfoHashUrlEncoded,
            session.Uploaded, session.Downloaded, session.Left, eventType, ct);
    }

    public void Dispose()
    {
        _http.Dispose();
        _udp.Dispose();
    }
}

public sealed record AnnounceEngineOptions
{
    public int MaxRetries { get; init; } = 5;
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan UpdateInterval { get; init; } = TimeSpan.FromSeconds(1);

    internal void Validate()
    {
        if (MaxRetries is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(MaxRetries));
        if (RetryDelay < TimeSpan.Zero || RetryDelay > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(RetryDelay));
        if (StopTimeout <= TimeSpan.Zero || StopTimeout > TimeSpan.FromMinutes(1))
            throw new ArgumentOutOfRangeException(nameof(StopTimeout));
        if (UpdateInterval <= TimeSpan.Zero || UpdateInterval > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(UpdateInterval));
    }
}
