using System.Collections.Concurrent;
using RatioSimulator.Models;
using RatioSimulator.Services;

namespace RatioSimulator.Tests;

public static class EngineRegressionTests
{
    private const string Url = "http://127.0.0.1/announce";
    private static readonly AnnounceEngineOptions Fast = new() { RetryDelay = TimeSpan.Zero, StopTimeout = TimeSpan.FromMilliseconds(80) };
    private static readonly TrackerResponse Ok = new() { Success = true, Interval = 60 };

    public static async Task Run(Action<string, bool> check)
    {
        var identity = new QBittorrentEmulator();
        check("identity validates zero port", Throws<ArgumentOutOfRangeException>(() => new QBittorrentEmulator(port: 0)));
        check("identity validates overflowing port", Throws<ArgumentOutOfRangeException>(() => new QBittorrentEmulator(port: 65536)));
        check("identity validates version", Throws<ArgumentException>(() => new QBittorrentEmulator("invalid")));

        using (var transport = new FakeTransport((_, _, _) => Task.FromResult(new TrackerResponse { FailureReason = "timeout" })))
        await using (var engine = new AnnounceEngine(identity, transport, options: Fast))
        {
            var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.StateChanged += state => { if (state.Phase == SessionPhase.Error) terminal.TrySetResult(); };
            engine.Start(Torrent(), Url);
            await terminal.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Until(() => !engine.IsRunning);
            check("failed start exhausts retries", transport.Calls.Count == 5);
            check("failed start is terminal with error", engine.CurrentSession is { Phase: SessionPhase.Error, IsRunning: false, LastError: "timeout", NextAnnounce: null });
            engine.Start(Torrent(), Url);
            await Until(() => !engine.IsRunning);
            check("engine can restart after failed start", transport.Calls.Count == 10);
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool cancelled = false;
        using (var transport = new FakeTransport(async (_, eventType, ct) =>
        {
            if (eventType == "stopped") { check("loop cancelled before stopped request", cancelled); return Ok; }
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { cancelled = true; throw; }
            return Ok;
        }))
        await using (var engine = new AnnounceEngine(identity, transport, options: Fast))
        {
            engine.Start(Torrent(), Url);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Task first = engine.StopAsync(), second = engine.StopAsync();
            check("concurrent stop shares one task", ReferenceEquals(first, second));
            await first.WaitAsync(TimeSpan.FromSeconds(3));
            check("stop sends exactly one final event", transport.Calls.Count(x => x.Event == "stopped") == 1);
            check("stop leaves no active loop", !engine.IsRunning && engine.CurrentSession is { Phase: SessionPhase.Stopped, NextAnnounce: null });
            check("requests never overlap", transport.MaxConcurrent == 1);
        }

        using (var transport = new FakeTransport(async (_, ev, ct) =>
        {
            if (ev == "stopped") await Task.Delay(Timeout.Infinite, ct);
            return Ok;
        }))
        await using (var engine = new AnnounceEngine(identity, transport, options: Fast))
        {
            engine.Start(Torrent(), Url);
            await Until(() => engine.CurrentSession?.NextAnnounce is not null);
            await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check("final announce timeout still cleans up", !engine.IsRunning && engine.CurrentSession is { Phase: SessionPhase.Stopped, LastError: not null });
        }

        using (var transport = new FakeTransport((_, ev, _) => ev == "stopped" ? throw new InvalidOperationException("broken stop") : Task.FromResult(Ok)))
        await using (var engine = new AnnounceEngine(identity, transport, options: Fast))
        {
            engine.Start(Torrent(), Url);
            await Until(() => engine.CurrentSession?.NextAnnounce is not null);
            await engine.StopAsync();
            check("final announce exception still cleans up", !engine.IsRunning && engine.CurrentSession!.LastError!.Contains("broken stop"));
        }

        var clock = new ManualTimeProvider();
        using (var transport = new FakeTransport((_, _, _) => Task.FromResult(Ok)))
        await using (var engine = new AnnounceEngine(identity, transport, clock, Fast) { SimulateAsSeeder = false, DownloadSpeedBytesPerSec = 1000 })
        {
            engine.Start(Torrent(10), Url, initialDownloaded: 5);
            await Until(() => engine.CurrentSession?.NextAnnounce is not null);
            check("resumed download subtracts initial bytes", engine.CurrentSession!.Left == 5);
            var snapshot = engine.CurrentSession!;
            snapshot.Uploaded = -99;
            check("public session snapshots cannot mutate engine", engine.CurrentSession!.Uploaded >= 0);
            clock.Advance(TimeSpan.FromSeconds(1));
            await Until(() => engine.CurrentSession!.Downloaded == 10);
            check("download clamps at remaining size", engine.CurrentSession is { Downloaded: 10, Left: 0 });
            engine.TriggerAnnounceNow();
            await Until(() => transport.Calls.Any(c => c.Event == "completed"));
            check("download completion sends completed event", transport.Calls.Count(c => c.Event == "completed") == 1);
            engine.TriggerAnnounceNow();
            await Until(() => transport.Calls.Count >= 3);
            check("completion event is not repeated", transport.Calls.Count(c => c.Event == "completed") == 1);
            await engine.StopAsync();
        }

        clock = new ManualTimeProvider();
        using (var transport = new FakeTransport((_, _, _) => Task.FromResult(new TrackerResponse { Success = true, Interval = 60, MinInterval = 120, TrackerId = "id" })))
        await using (var engine = new AnnounceEngine(identity, transport, clock, Fast))
        {
            int manualSeen = 0;
            engine.LogMessage += m => { if (m.Contains("Manual announce requested")) Interlocked.Increment(ref manualSeen); };
            engine.Start(Torrent(), Url);
            await Until(() => engine.CurrentSession?.NextAnnounce is not null);
            engine.TriggerAnnounceNow();
            await Until(() => Volatile.Read(ref manualSeen) > 0);
            clock.Advance(TimeSpan.FromSeconds(119));
            await Until(() => engine.CurrentSession!.Uploaded > 0);
            check("manual announce respects tracker minimum", transport.Calls.Count == 1);
            clock.Advance(TimeSpan.FromSeconds(1));
            await Until(() => transport.Calls.Count >= 2);
            check("minimum interval eventually releases manual announce", transport.Calls.Count == 2);
            check("tracker identity carried into later requests", transport.Calls.Last().Session.TrackerId == "id");
            await engine.StopAsync();
        }

        using (var transport = new FakeTransport((_, _, _) => Task.FromResult(Ok)))
        {
            var engine = new AnnounceEngine(identity, transport, options: Fast);
            engine.Start(Torrent(), Url);
            await Until(() => engine.CurrentSession?.NextAnnounce is not null);
            await engine.DisposeAsync();
            await engine.DisposeAsync();
            check("async disposal completes final event before resource disposal", transport.Disposed && transport.Calls.Count(c => c.Event == "stopped") == 1);
            check("disposed engine rejects restart", Throws<ObjectDisposedException>(() => engine.Start(Torrent(), Url)));
        }

        using (var transport = new FakeTransport((_, _, _) => Task.FromResult(Ok)))
        await using (var engine = new AnnounceEngine(identity, transport, options: Fast))
        {
            int healthyNotifications = 0;
            engine.StateChanged += _ => throw new InvalidOperationException("broken observer");
            engine.StateChanged += _ => Interlocked.Increment(ref healthyNotifications);
            engine.LogMessage += _ => throw new InvalidOperationException("broken log observer");
            engine.Start(Torrent(), Url);
            await Until(() => engine.CurrentSession?.NextAnnounce is not null);
            await engine.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            check("observer exceptions cannot prevent cleanup", !engine.IsRunning && engine.CurrentSession?.Phase == SessionPhase.Stopped);
            check("observer exceptions do not suppress later observers", healthyNotifications > 0);
        }
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; } catch (T) { return true; }
    }
    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }
    private static TorrentFile Torrent(long size = 1) => new()
    {
        InfoHash = new byte[20], Name = "test", TotalSize = size, AnnounceUrl = Url,
        AnnounceUrls = [Url], PieceLength = size, PieceCount = 1, IsMultiFile = false
    };
    private sealed class FakeTransport(Func<SessionState, string, CancellationToken, Task<TrackerResponse>> send) : ITrackerTransport
    {
        public ConcurrentQueue<(SessionState Session, string Event)> Calls { get; } = new();
        public bool Disposed;
        public int MaxConcurrent;
        private int _concurrent;
        public async Task<TrackerResponse> AnnounceAsync(SessionState session, string eventType, CancellationToken ct)
        {
            int count = Interlocked.Increment(ref _concurrent);
            MaxConcurrent = Math.Max(count, MaxConcurrent);
            Calls.Enqueue((session, eventType));
            try { return await send(session, eventType, ct); }
            finally { Interlocked.Decrement(ref _concurrent); }
        }
        public void Dispose() => Disposed = true;
    }
}
