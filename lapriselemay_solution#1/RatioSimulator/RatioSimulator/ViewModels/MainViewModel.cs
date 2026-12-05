using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using RatioSimulator.Models;
using RatioSimulator.Services;

namespace RatioSimulator.ViewModels;

public class MainViewModel : BaseViewModel, IDisposable, IAsyncDisposable
{
    private AnnounceEngine? _engine;
    private Action<SessionState>? _stateHandler;
    private Action<string>? _logHandler;
    private QBittorrentEmulator? _identity;
    private readonly DispatcherTimer _countdownTimer;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Queue<string> _logLines = new();
    private int _logCharacters;
    private const int MaxLogLines = 1000;
    private const int MaxLogCharacters = 262144;
    private bool _isStarting;
    private bool _isStopping;
    private bool _isClosing;
    private bool _disposed;
    private Task? _shutdownTask;
    private DateTime? _nextAnnounceAt;

    #region Properties

    private TorrentFile? _torrent;
    public TorrentFile? Torrent
    {
        get => _torrent;
        set { SetField(ref _torrent, value); OnPropertyChanged(nameof(HasTorrent)); NotifyCommandState(); }
    }

    public bool HasTorrent => _torrent != null;

    private string _torrentName = "No torrent loaded";
    public string TorrentName { get => _torrentName; set => SetField(ref _torrentName, value); }

    private string _torrentSize = "-";
    public string TorrentSize { get => _torrentSize; set => SetField(ref _torrentSize, value); }

    private string _infoHash = "-";
    public string InfoHash { get => _infoHash; set => SetField(ref _infoHash, value); }

    private string _selectedTracker = string.Empty;
    public string SelectedTracker
    {
        get => _selectedTracker;
        set { if (SetField(ref _selectedTracker, value)) NotifySettingsChanged(); }
    }

    private ObservableCollection<string> _trackerUrls = [];
    public ObservableCollection<string> TrackerUrls { get => _trackerUrls; set => SetField(ref _trackerUrls, value); }

    // qBittorrent emulation settings
    private string _selectedVersion = QBittorrentEmulator.SupportedVersions[0];
    public string SelectedVersion
    {
        get => _selectedVersion;
        set
        {
            if (!SetField(ref _selectedVersion, value)) return;
            InvalidateIdentity();
            NotifySettingsChanged();
        }
    }

    public string[] AvailableVersions => QBittorrentEmulator.SupportedVersions;

    private int _port = 22457;
    public int Port
    {
        get => _port;
        set
        {
            PortText = value.ToString(CultureInfo.InvariantCulture);
        }
    }

    private string _portText = "22457";
    public string PortText
    {
        get => _portText;
        set
        {
            if (!SetField(ref _portText, value)) return;
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int port))
                SetField(ref _port, port, nameof(Port));
            InvalidateIdentity();
            NotifySettingsChanged();
        }
    }

    private string _peerId = "-";
    public string PeerId { get => _peerId; set => SetField(ref _peerId, value); }

    private string _key = "-";
    public string Key { get => _key; set => SetField(ref _key, value); }

    // Simulation settings
    private double _uploadSpeedMbps = 1.0;
    public double UploadSpeedMbps
    {
        get => _uploadSpeedMbps;
        set { SetField(ref _uploadSpeedMbps, value); OnPropertyChanged(nameof(UploadSpeedDisplay)); NotifySettingsChanged(); }
    }

    public string UploadSpeedDisplay => $"{_uploadSpeedMbps:F1} MiB/s";

    private bool _simulateAsSeeder = true;
    public bool SimulateAsSeeder { get => _simulateAsSeeder; set => SetField(ref _simulateAsSeeder, value); }

    // Session state
    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        private set { SetField(ref _isRunning, value); NotifyCommandState(); }
    }

    public bool CanStart => HasTorrent && CanEditSettings && string.IsNullOrEmpty(SettingsError);
    public bool CanStop => IsRunning && !_isStarting && !_isStopping && !_isClosing;
    public bool CanAnnounce => CanStop;
    public bool CanEditSettings => !IsRunning && !_isStarting && !_isStopping && !_isClosing && !_disposed;
    public bool CanRandomizeIdentity => CanEditSettings && ValidIdentitySettings;
    private bool ValidIdentitySettings => int.TryParse(PortText, NumberStyles.None, CultureInfo.InvariantCulture, out int port)
        && port is >= 1 and <= 65535 && AvailableVersions.Contains(SelectedVersion);

    public string SettingsError
    {
        get
        {
            if (!int.TryParse(PortText, NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535)
                return "Port must be an integer between 1 and 65535.";
            if (!AvailableVersions.Contains(SelectedVersion)) return "Select a supported client version.";
            if (!double.IsFinite(UploadSpeedMbps) || UploadSpeedMbps is < 0.1 or > 50)
                return "Upload speed must be between 0.1 and 50 MiB/s.";
            if (HasTorrent && (!Uri.TryCreate(SelectedTracker, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https" or "udp") || string.IsNullOrWhiteSpace(uri.Host)
                || uri.Port == 0 || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)))
                return "Select a valid HTTP, HTTPS or UDP tracker without credentials or a fragment.";
            return string.Empty;
        }
    }

    private string _statusText = "Idle";
    public string StatusText { get => _statusText; set => SetField(ref _statusText, value); }

    private string _uploadedDisplay = "0 B";
    public string UploadedDisplay { get => _uploadedDisplay; set => SetField(ref _uploadedDisplay, value); }

    private string _downloadedDisplay = "0 B";
    public string DownloadedDisplay { get => _downloadedDisplay; set => SetField(ref _downloadedDisplay, value); }

    private string _ratioDisplay = "0.00";
    public string RatioDisplay { get => _ratioDisplay; set => SetField(ref _ratioDisplay, value); }

    private int _seeders;
    public int Seeders { get => _seeders; set => SetField(ref _seeders, value); }

    private int _leechers;
    public int Leechers { get => _leechers; set => SetField(ref _leechers, value); }

    private int _announceCount;
    public int AnnounceCount { get => _announceCount; set => SetField(ref _announceCount, value); }

    private string _nextAnnounce = "-";
    public string NextAnnounce { get => _nextAnnounce; set => SetField(ref _nextAnnounce, value); }

    private string _lastError = string.Empty;
    public string LastError { get => _lastError; set => SetField(ref _lastError, value); }

    // Log
    private string _logText = string.Empty;
    public string LogText { get => _logText; private set => SetField(ref _logText, value); }

    #endregion

    #region Commands

    public ICommand LoadTorrentCommand { get; }
    public ICommand StartCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand AnnounceNowCommand { get; }
    public ICommand ClearLogCommand { get; }
    public ICommand RandomizeIdentityCommand { get; }

    #endregion

    public MainViewModel()
    {
        LoadTorrentCommand = new RelayCommand(LoadTorrent, () => CanEditSettings);
        StartCommand = new AsyncRelayCommand(StartAsync, () => CanStart, OnCommandError);
        StopCommand = new AsyncRelayCommand(StopAsync, () => CanStop, OnCommandError);
        AnnounceNowCommand = new RelayCommand(AnnounceNow, () => CanAnnounce);
        ClearLogCommand = new RelayCommand(ClearLog);
        RandomizeIdentityCommand = new RelayCommand(RandomizeIdentity, () => CanRandomizeIdentity);

        // 1-second countdown timer for the "Next Announce" display.
        // Keeps the UI ticking every second even during retry-wait phases
        // where the engine does not emit StateChanged events.
        _countdownTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _countdownTimer.Tick += (_, _) => UpdateNextAnnounceDisplay();
    }

    private void LoadTorrent()
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Torrent files (*.torrent)|*.torrent|All files (*.*)|*.*",
            Title = "Select a .torrent file"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var torrent = TorrentParser.Parse(dialog.FileName);
            Torrent = torrent;
            TorrentName = torrent.Name;
            TorrentSize = torrent.TotalSizeFormatted;
            InfoHash = torrent.InfoHashHex;

            TrackerUrls = new ObservableCollection<string>(torrent.AnnounceUrls);
            if (TrackerUrls.Count > 0)
                SelectedTracker = TrackerUrls[0];

            AppendLog($"Loaded: {torrent.Name}");
            AppendLog($"Size: {torrent.TotalSizeFormatted} | Pieces: {torrent.PieceCount} | Trackers: {torrent.AnnounceUrls.Count}");
            AppendLog($"Info hash: {torrent.InfoHashHex}");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to parse torrent:\n{ex.Message}", "Error",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task StartAsync()
    {
        if (!CanStart || Torrent == null) return;
        // Reserve the controls while an old engine completes disposal.
        _isStarting = true;
        IsRunning = true;

        try
        {
            if (_engine != null)
            {
                DetachEngine(_engine);
                await _engine.DisposeAsync();
            }
            if (_isClosing) return;
            _identity ??= new QBittorrentEmulator(SelectedVersion, Port);
            _engine = new AnnounceEngine(_identity)
            {
                UploadSpeedBytesPerSec = (long)(UploadSpeedMbps * 1024 * 1024),
                SimulateAsSeeder = SimulateAsSeeder
            };
            var engine = _engine;
            _stateHandler = state => OnStateChanged(engine, state);
            _logHandler = message => OnLogMessage(engine, message);
            engine.StateChanged += _stateHandler;
            engine.LogMessage += _logHandler;
            PeerId = _identity.PeerId;
            Key = _identity.Key;
            LastError = string.Empty;
            StatusText = "Starting...";
            _nextAnnounceAt = null;
            NextAnnounce = "-";
            _countdownTimer.Start();
            AppendLog($"Starting simulation — {_identity.UserAgent}");
            AppendLog($"Peer ID: {PeerId} | Key: {Key} | Port: {Port}");
            AppendLog($"Upload speed: {UploadSpeedMbps:F1} MiB/s | Seeder: {SimulateAsSeeder}");
            _engine.Start(Torrent, SelectedTracker);
        }
        catch (Exception ex)
        {
            StatusText = "Error";
            LastError = ex.Message;
            IsRunning = false;
            _countdownTimer.Stop();
            AppendLog($"Failed to start: {ex.Message}");
        }
        finally
        {
            _isStarting = false;
            if (_isClosing) IsRunning = false;
            NotifyCommandState();
        }
    }

    private async Task StopAsync()
    {
        if (_engine == null || _isStopping) return;
        _isStopping = true;
        NotifyCommandState();

        try
        {
            await _engine.StopAsync();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "Error";
            AppendLog($"Error stopping: {ex.Message}");
        }
        finally
        {
            _isStopping = false;
            IsRunning = _engine.IsRunning;
            if (!IsRunning)
            {
                _countdownTimer.Stop();
                _nextAnnounceAt = null;
                NextAnnounce = "-";
            }
            NotifyCommandState();
        }
    }

    private void RandomizeIdentity()
    {
        if (!CanRandomizeIdentity) return;
        _identity = new QBittorrentEmulator(SelectedVersion, Port);
        PeerId = _identity.PeerId;
        Key = _identity.Key;
        AppendLog($"New identity — Peer ID: {PeerId} | Key: {Key}");
    }

    private void AnnounceNow()
    {
        if (_engine == null || !CanAnnounce) return;
        AppendLog("Triggering manual announce...");
        _engine.TriggerAnnounceNow();
    }

    private void OnStateChanged(AnnounceEngine engine, SessionState state)
    {
        // Copy values before queuing work: the engine continues mutating its session.
        var status = state.Status;
        var running = state.IsRunning;
        var uploaded = state.Uploaded;
        var downloaded = state.Downloaded;
        var seeders = state.Seeders;
        var leechers = state.Leechers;
        var count = state.AnnounceCount;
        var error = state.LastError;
        var next = state.NextAnnounce;
        Dispatch(() =>
        {
            if (_disposed || !ReferenceEquals(_engine, engine)) return;
            StatusText = status;
            IsRunning = running;
            UploadedDisplay = FormatSize(uploaded);
            DownloadedDisplay = FormatSize(downloaded);
            Seeders = seeders;
            Leechers = leechers;
            AnnounceCount = count;
            LastError = error ?? string.Empty;

            // Calculate ratio
            double ratio = downloaded > 0
                ? (double)uploaded / downloaded
                : uploaded > 0 ? double.PositiveInfinity : 0;
            RatioDisplay = double.IsInfinity(ratio) ? "∞" : ratio.ToString("F2");

            // Store the target for the countdown timer to tick against.
            _nextAnnounceAt = next;
            if (running) _countdownTimer.Start();
            else _countdownTimer.Stop();
            UpdateNextAnnounceDisplay();
        });
    }

    /// <summary>
    /// Recomputes the "Next Announce" countdown string. Called by the 1 Hz
    /// DispatcherTimer so the display ticks smoothly regardless of when the
    /// engine last emitted StateChanged.
    /// </summary>
    private void UpdateNextAnnounceDisplay()
    {
        if (!_nextAnnounceAt.HasValue)
        {
            NextAnnounce = "-";
            return;
        }

        var remaining = _nextAnnounceAt.Value - DateTime.Now;
        NextAnnounce = remaining.TotalSeconds > 0
            ? $"{(int)remaining.TotalMinutes}m {remaining.Seconds}s"
            : "Now";
    }

    private void AppendLog(string message)
    {
        string line = message.Length > 4096 ? message[..4096] + "…" : message;
        line += Environment.NewLine;
        _logLines.Enqueue(line);
        _logCharacters += line.Length;
        while (_logLines.Count > MaxLogLines || _logCharacters > MaxLogCharacters)
            _logCharacters -= _logLines.Dequeue().Length;
        LogText = string.Concat(_logLines);
    }

    private void ClearLog()
    {
        _logLines.Clear();
        _logCharacters = 0;
        LogText = string.Empty;
    }

    private void OnLogMessage(AnnounceEngine engine, string message)
        => Dispatch(() => { if (!_disposed && ReferenceEquals(_engine, engine)) AppendLog(message); });

    private void DetachEngine(AnnounceEngine engine)
    {
        if (_stateHandler != null) engine.StateChanged -= _stateHandler;
        if (_logHandler != null) engine.LogMessage -= _logHandler;
        _stateHandler = null;
        _logHandler = null;
    }

    private void Dispatch(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess()) action();
        else _dispatcher.InvokeAsync(action);
    }

    private void InvalidateIdentity()
    {
        _identity = null;
        PeerId = "-";
        Key = "-";
    }

    private void NotifySettingsChanged()
    {
        OnPropertyChanged(nameof(SettingsError));
        NotifyCommandState();
    }

    private void NotifyCommandState()
    {
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanAnnounce));
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(CanRandomizeIdentity));
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnCommandError(Exception ex)
    {
        StatusText = "Error";
        LastError = ex.ToString();
        AppendLog($"Command failed: {ex}");
    }

    private static string FormatSize(long bytes)
    {
        string[] suffixes = ["B", "KiB", "MiB", "GiB", "TiB"];
        double size = bytes;
        int i = 0;
        while (size >= 1024 && i < suffixes.Length - 1) { size /= 1024; i++; }
        return $"{size:F2} {suffixes[i]}";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _countdownTimer.Stop();
        if (_engine != null)
        {
            DetachEngine(_engine);
            _engine.Dispose();
        }
    }

    public Task ShutdownAsync()
    {
        if (_shutdownTask != null) return _shutdownTask;
        _isClosing = true;
        NotifyCommandState();
        return _shutdownTask = ShutdownCoreAsync();
    }

    private async Task ShutdownCoreAsync()
    {
        try
        {
            if (_engine != null) await _engine.DisposeAsync();
        }
        finally { Dispose(); }
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());
}
