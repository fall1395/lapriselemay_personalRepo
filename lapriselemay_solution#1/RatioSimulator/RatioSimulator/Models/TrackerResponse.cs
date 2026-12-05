namespace RatioSimulator.Models;

/// <summary>
/// Represents a parsed tracker announce response.
/// </summary>
public sealed class TrackerResponse
{
    public bool Success { get; init; }
    public string? FailureReason { get; init; }
    public string? WarningMessage { get; init; }

    /// <summary>Seconds between re-announces.</summary>
    public int Interval { get; init; } = 1800;

    /// <summary>Minimum announce interval (if specified).</summary>
    public int MinInterval { get; init; }

    /// <summary>Tracker ID to send back on subsequent announces.</summary>
    public string? TrackerId { get; init; }

    /// <summary>Number of seeders.</summary>
    public int Complete { get; init; }

    /// <summary>Number of leechers.</summary>
    public int Incomplete { get; init; }

    /// <summary>Number of times the torrent has been completed.</summary>
    public int Downloaded { get; init; }

    /// <summary>Raw peer data returned.</summary>
    public int PeerCount { get; init; }
}

/// <summary>
/// Represents the current state of a simulation session.
/// </summary>
public enum SessionPhase { Idle, Starting, Running, Retrying, Stopping, Stopped, Error }

public sealed class SessionState
{
    public required Models.TorrentFile Torrent { get; init; }
    public long Uploaded { get; set; }
    public long Downloaded { get; set; }
    public long Left { get; set; }
    public string Event { get; set; } = "started";
    public int AnnounceCount { get; set; }
    public DateTime? LastAnnounce { get; set; }
    public DateTime? NextAnnounce { get; set; }
    public int Seeders { get; set; }
    public int Leechers { get; set; }
    public int CurrentInterval { get; set; } = 1800;
    public SessionPhase Phase { get; set; } = SessionPhase.Idle;
    public bool IsRunning => Phase is SessionPhase.Starting or SessionPhase.Running or SessionPhase.Retrying or SessionPhase.Stopping;
    public string Status => Phase switch
    {
        SessionPhase.Starting => "Starting...",
        SessionPhase.Running => Left == 0 ? "Seeding" : "Downloading",
        SessionPhase.Retrying => "Retrying...",
        SessionPhase.Stopping => "Stopping...",
        _ => Phase.ToString()
    };
    public int MinInterval { get; set; }
    public string? TrackerId { get; set; }
    public string? LastError { get; set; }
    public string TrackerUrl { get; set; } = string.Empty;

    public SessionState Snapshot()
    {
        return new SessionState
        {
            Torrent = Torrent,
            Uploaded = Uploaded,
            Downloaded = Downloaded,
            Left = Left,
            Event = Event,
            AnnounceCount = AnnounceCount,
            LastAnnounce = LastAnnounce,
            NextAnnounce = NextAnnounce,
            Seeders = Seeders,
            Leechers = Leechers,
            CurrentInterval = CurrentInterval,
            Phase = Phase,
            MinInterval = MinInterval,
            TrackerId = TrackerId,
            LastError = LastError,
            TrackerUrl = TrackerUrl
        };
    }
}
