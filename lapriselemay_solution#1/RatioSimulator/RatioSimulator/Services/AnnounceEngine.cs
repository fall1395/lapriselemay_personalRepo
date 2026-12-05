using RatioSimulator.Models;

namespace RatioSimulator.Services;

/// <summary>Owns the session lifecycle and serializes tracker requests.</summary>
public sealed class AnnounceEngine : IDisposable, IAsyncDisposable
{
    private sealed class Run : IDisposable
    {
        public required SessionState Session { get; init; }
        public CancellationTokenSource Cancellation { get; } = new();
        public SemaphoreSlim ManualSignal { get; } = new(0, 1);
        public Task Loop { get; set; } = Task.CompletedTask;
        public Task? Stop { get; set; }
        public bool Stopping { get; set; }
        public long LastAnnounceTimestamp { get; set; }
        public void Dispose() { Cancellation.Dispose(); ManualSignal.Dispose(); }
    }

    private readonly object _sync = new();
    private readonly ITrackerTransport _transport;
    private readonly TimeProvider _time;
    private readonly AnnounceEngineOptions _options;
    private Run? _run;
    private SessionState? _session;
    private SessionState? _publishedSession;
    private bool _disposed;
    private Task? _disposeTask;

    public SessionState? CurrentSession { get { lock (_sync) return _publishedSession?.Snapshot(); } }
    public bool IsRunning { get { lock (_sync) return _run is not null; } }
    public event Action<SessionState>? StateChanged;
    public event Action<string>? LogMessage;
    public long UploadSpeedBytesPerSec { get; set; } = 1_048_576;
    public long DownloadSpeedBytesPerSec { get; set; }
    public bool SimulateAsSeeder { get; set; } = true;
    public QBittorrentEmulator Emulator { get; }

    public AnnounceEngine() : this(new QBittorrentEmulator()) { }
    public AnnounceEngine(string qbtVersion, int port) : this(new QBittorrentEmulator(qbtVersion, port)) { }
    public AnnounceEngine(QBittorrentEmulator emulator)
        : this(emulator, new TrackerTransport(emulator)) { }
    public AnnounceEngine(QBittorrentEmulator emulator, TrackerTransportOptions? transportOptions = null)
        : this(emulator, new TrackerTransport(emulator, transportOptions)) { }

    public AnnounceEngine(QBittorrentEmulator emulator, ITrackerTransport transport,
        TimeProvider? timeProvider = null, AnnounceEngineOptions? options = null)
    {
        Emulator = emulator ?? throw new ArgumentNullException(nameof(emulator));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _time = timeProvider ?? TimeProvider.System;
        _options = options ?? new AnnounceEngineOptions();
        _options.Validate();
    }

    public void Start(TorrentFile torrent, string trackerUrl, long initialUploaded = 0, long initialDownloaded = 0)
    {
        ArgumentNullException.ThrowIfNull(torrent);
        if (!Uri.TryCreate(trackerUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https" or "udp") || string.IsNullOrEmpty(uri.Host) ||
            uri.Port == 0 || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("A valid HTTP, HTTPS or UDP tracker URL is required.", nameof(trackerUrl));
        if (initialUploaded < 0 || initialDownloaded < 0 || initialDownloaded > torrent.TotalSize ||
            UploadSpeedBytesPerSec < 0 || DownloadSpeedBytesPerSec < 0 || torrent.TotalSize < 0 || torrent.InfoHash.Length != 20)
            throw new ArgumentOutOfRangeException(nameof(initialDownloaded), "Invalid transfer sizes or speeds.");

        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_run is not null) throw new InvalidOperationException("Engine is already running.");
            _session = new SessionState
            {
                Torrent = torrent, TrackerUrl = trackerUrl, Uploaded = initialUploaded,
                Downloaded = initialDownloaded, Left = SimulateAsSeeder ? 0 : torrent.TotalSize - initialDownloaded,
                Phase = SessionPhase.Starting
            };
            var run = new Run { Session = _session };
            _publishedSession = _session.Snapshot();
            _run = run;
            // The lock prevents Stop racing assignment of the background task.
            run.Loop = Task.Run(() => RunLoopAsync(run));
        }
    }

    public Task StopAsync()
    {
        lock (_sync)
        {
            if (_run is not { } run) return Task.CompletedTask;
            if (run.Stop is not null) return run.Stop;
            run.Stopping = true;
            run.Session.Phase = SessionPhase.Stopping;
            run.Session.NextAnnounce = null;
            run.Cancellation.Cancel();
            return run.Stop = Task.Run(() => StopCoreAsync(run));
        }
    }

    private async Task StopCoreAsync(Run run)
    {
        try
        {
            await run.Loop.ConfigureAwait(false);
            Notify(run);
            Log("Sending 'stopped' event...");
            using var timeout = new CancellationTokenSource(_options.StopTimeout, _time);
            var response = await SendAsync(run, "stopped", timeout.Token).ConfigureAwait(false);
            if (!response.Success) run.Session.LastError = response.FailureReason;
        }
        catch (OperationCanceledException)
        {
            run.Session.LastError = "Timed out sending the final stopped event.";
            Log(run.Session.LastError);
        }
        catch (Exception ex)
        {
            run.Session.LastError = $"Failed to send the final stopped event: {ex.Message}";
            Log(run.Session.LastError);
        }
        finally
        {
            lock (_sync)
            {
                run.Session.Phase = SessionPhase.Stopped;
                run.Session.NextAnnounce = null;
                if (ReferenceEquals(_run, run)) _run = null;
                run.Dispose();
            }
            Notify(run);
        }
    }

    private async Task RunLoopAsync(Run run)
    {
        var ct = run.Cancellation.Token;
        var session = run.Session;
        try
        {
            SetPhase(run, SessionPhase.Starting);
            Log($"Connecting to tracker: {session.TrackerUrl}");
            var response = await SendWithRetryAsync(run, "started", ct).ConfigureAwait(false);
            if (!response.Success)
            {
                session.LastError = response.FailureReason;
                SetPhase(run, SessionPhase.Error);
                return;
            }
            HandleResponse(run, response);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                long jitter = (long)(session.CurrentInterval * (Random.Shared.NextDouble() * 0.1 - 0.05));
                double waitSeconds = Math.Max(Math.Max(60, session.MinInterval), (long)session.CurrentInterval + jitter);
                SetPhase(run, response.Success ? SessionPhase.Running : SessionPhase.Retrying);
                await WaitAndTransferAsync(run, TimeSpan.FromSeconds(waitSeconds), ct).ConfigureAwait(false);
                session.NextAnnounce = null;
                response = await SendWithRetryAsync(run, "empty", ct).ConfigureAwait(false);
                if (response.Success) HandleResponse(run, response);
                else
                {
                    session.LastError = response.FailureReason;
                    session.CurrentInterval = Math.Max(60, session.MinInterval);
                    SetPhase(run, SessionPhase.Retrying);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            session.LastError = ex.Message;
            Log($"Unexpected error: {ex.Message}");
            SetPhase(run, SessionPhase.Error);
        }
        finally
        {
            bool notify;
            lock (_sync)
            {
                notify = !run.Stopping;
                if (notify)
                {
                    session.NextAnnounce = null;
                    if (session.Phase != SessionPhase.Error) session.Phase = SessionPhase.Stopped;
                    if (ReferenceEquals(_run, run)) _run = null;
                    run.Dispose();
                }
            }
            if (notify) Notify(run);
        }
    }

    public void TriggerAnnounceNow()
    {
        lock (_sync)
        {
            if (_run is { Stopping: false } run && run.ManualSignal.CurrentCount == 0)
                run.ManualSignal.Release();
        }
    }

    private async Task<TrackerResponse> SendWithRetryAsync(Run run, string eventType, CancellationToken ct)
    {
        TrackerResponse response = new() { Success = false };
        for (int attempt = 0; attempt < _options.MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            response = await SendAsync(run, eventType, ct).ConfigureAwait(false);
            if (response.Success) return response;
            run.Session.LastError = response.FailureReason;
            if (attempt + 1 < _options.MaxRetries)
            {
                var delay = _options.RetryDelay * (1 << attempt);
                SetPhase(run, SessionPhase.Retrying);
                run.Session.NextAnnounce = LocalNow.Add(delay);
                Notify(run);
                Log($"Announce failed ({attempt + 1}/{_options.MaxRetries}); retrying in {delay.TotalSeconds:F0}s.");
                await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            }
        }
        return response;
    }

    private async Task WaitAndTransferAsync(Run run, TimeSpan duration, CancellationToken ct)
    {
        var session = run.Session;
        long started = _time.GetTimestamp();
        long previous = started;
        using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task manual = run.ManualSignal.WaitAsync(waitCancellation.Token);
        bool requested = false;
        double uploadRemainder = 0, downloadRemainder = 0;
        bool completionPending = session.Left > 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var elapsed = _time.GetElapsedTime(started);
                if (requested)
                {
                    var minimumRemaining = TimeSpan.FromSeconds(session.MinInterval) - _time.GetElapsedTime(run.LastAnnounceTimestamp, started);
                    duration = TimeSpan.FromTicks(Math.Min(duration.Ticks, Math.Max(elapsed.Ticks, minimumRemaining.Ticks)));
                }
                var remaining = duration - elapsed;
                if (remaining <= TimeSpan.Zero) break;
                session.NextAnnounce = LocalNow.Add(remaining);
                Notify(run);
                var step = remaining < _options.UpdateInterval ? remaining : _options.UpdateInterval;
                using var tickCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var tick = Task.Delay(step, _time, tickCancellation.Token);
                var winner = requested ? await Task.WhenAny(tick).ConfigureAwait(false)
                    : await Task.WhenAny(tick, manual).ConfigureAwait(false);
                if (winner == manual)
                {
                    await manual.ConfigureAwait(false);
                    requested = true;
                    tickCancellation.Cancel();
                    Log("Manual announce requested (tracker minimum interval applies).");
                }
                else await tick.ConfigureAwait(false);
                long now = _time.GetTimestamp();
                double seconds = _time.GetElapsedTime(previous, now).TotalSeconds;
                previous = now;
                double factor = 0.9 + Random.Shared.NextDouble() * 0.2;
                session.Uploaded += TransferBytes(UploadSpeedBytesPerSec, seconds, factor,
                    long.MaxValue - session.Uploaded, ref uploadRemainder);
                long downloaded = TransferBytes(DownloadSpeedBytesPerSec, seconds, factor,
                    session.Left, ref downloadRemainder);
                session.Downloaded += downloaded;
                session.Left -= downloaded;
                if (completionPending && session.Left == 0)
                {
                    session.Event = "completed";
                    completionPending = false;
                }
            }
        }
        finally
        {
            waitCancellation.Cancel();
            try { await manual.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    private static long TransferBytes(long speed, double seconds, double factor, long limit, ref double remainder)
    {
        double amount = Math.Max(0, speed) * seconds * factor + remainder;
        long bytes = amount >= limit ? limit : (long)amount;
        remainder = amount >= limit ? 0 : amount - bytes;
        return bytes;
    }

    private async Task<TrackerResponse> SendAsync(Run run, string eventType, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = run.Session;
        if (eventType == "empty" && session.Event == "completed") eventType = "completed";
        var response = await _transport.AnnounceAsync(session.Snapshot(), eventType, ct).ConfigureAwait(false);
        session.AnnounceCount++;
        session.LastAnnounce = LocalNow;
        run.LastAnnounceTimestamp = _time.GetTimestamp();
        if (response.Success)
        {
            session.Event = "empty";
            Log($"Announce OK — Seeders: {response.Complete}, Leechers: {response.Incomplete}, Interval: {response.Interval}s");
        }
        else Log($"Announce FAILED — {response.FailureReason}");
        return response;
    }

    private void HandleResponse(Run run, TrackerResponse response)
    {
        var session = run.Session;
        session.MinInterval = Math.Max(0, response.MinInterval);
        session.CurrentInterval = Math.Max(60, Math.Max(response.Interval, session.MinInterval));
        session.Seeders = response.Complete;
        session.Leechers = response.Incomplete;
        session.TrackerId = response.TrackerId ?? session.TrackerId;
        session.LastError = null;
        if (!string.IsNullOrEmpty(response.WarningMessage)) Log($"Tracker warning: {response.WarningMessage}");
    }

    private DateTime LocalNow => _time.GetLocalNow().DateTime;
    private void SetPhase(Run run, SessionPhase phase)
    {
        lock (_sync) if (!run.Stopping) run.Session.Phase = phase;
        Notify(run);
    }
    private void Notify(Run run)
    {
        SessionState snapshot;
        lock (_sync)
        {
            if (!ReferenceEquals(_session, run.Session)) return;
            snapshot = run.Session.Snapshot();
            // Only the worker publishes progress; Stop waits for it before publishing the final state.
            _publishedSession = snapshot;
        }
        if (StateChanged is not { } handlers) return;
        foreach (Action<SessionState> handler in handlers.GetInvocationList())
        {
            try { handler(snapshot.Snapshot()); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Session observer failed: {ex}"); }
        }
    }
    private void Log(string message)
    {
        if (LogMessage is not { } handlers) return;
        string line = $"[{LocalNow:HH:mm:ss}] {message}";
        foreach (Action<string> handler in handlers.GetInvocationList())
        {
            try { handler(line); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Log observer failed: {ex}"); }
        }
    }

    private Task BeginDispose()
    {
        lock (_sync)
        {
            if (_disposeTask is not null) return _disposeTask;
            _disposed = true;
            var stop = StopAsync();
            return _disposeTask = DisposeResourcesAsync(stop);
        }
    }
    private async Task DisposeResourcesAsync(Task stop)
    {
        try { await stop.ConfigureAwait(false); }
        finally { _transport.Dispose(); }
    }
    public void Dispose() => _ = BeginDispose();
    public ValueTask DisposeAsync() => new(BeginDispose());
}
