using System.Net;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Windows;
using RatioSimulator.Models;
using RatioSimulator.Services;
using RatioSimulator.ViewModels;

namespace RatioSimulator.Tests;

public static class UiRegressionTests
{
    public static async Task Run(Action<string, bool> check)
    {
        int calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = new AsyncRelayCommand(async () => { calls++; await gate.Task; }, null, _ => { });
        command.Execute(null);
        command.Execute(null);
        check("UI async command rejects concurrent execution", calls == 1 && !command.CanExecute(null));
        gate.SetResult();
        await WaitUntil(() => command.CanExecute(null));
        check("UI async command is enabled after completion", command.CanExecute(null));
        int errors = 0;
        var failing = new AsyncRelayCommand(() => throw new InvalidOperationException("expected"), null, _ => errors++);
        failing.Execute(null);
        check("UI async command observes errors and recovers", errors == 1 && failing.CanExecute(null));

        using var vm = new MainViewModel();
        vm.Torrent = new TorrentFile
        {
            InfoHash = new byte[20], Name = "UI test", TotalSize = 1, PieceLength = 1, PieceCount = 1,
            AnnounceUrl = "http://127.0.0.1/announce", AnnounceUrls = ["http://127.0.0.1/announce"], IsMultiFile = false
        };
        vm.SelectedTracker = vm.Torrent.AnnounceUrl;
        foreach (string port in new[] { "0", "65536", "abc", "", "2147483648" })
        {
            vm.PortText = port;
            check($"UI invalid port '{port}' blocks start", !vm.CanStart && !string.IsNullOrEmpty(vm.SettingsError));
        }
        vm.PortText = "65535";
        check("UI accepts valid boundary port", vm.CanStart && vm.Port == 65535);
        vm.UploadSpeedMbps = double.NaN;
        check("UI rejects non-finite speed", !vm.CanStart);
        vm.UploadSpeedMbps = 1;
        vm.SelectedTracker = "file:///C:/test";
        check("UI rejects unsupported tracker scheme", !vm.CanStart);
        vm.SelectedTracker = "http://username:password@127.0.0.1/announce";
        check("UI rejects tracker credentials", !vm.CanStart);
        vm.SelectedTracker = "udp://127.0.0.1:0/announce";
        check("UI rejects tracker port zero", !vm.CanStart);
        vm.SelectedTracker = vm.Torrent.AnnounceUrl;

        var append = typeof(MainViewModel).GetMethod("AppendLog", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < 1500; i++) append.Invoke(vm, [$"log-{i:D4}"]);
        check("UI log evicts old entries", !vm.LogText.Contains("log-0000") && vm.LogText.Contains("log-1499"));
        check("UI log bounds retained entries", vm.LogText.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length <= 1000);
        for (int i = 0; i < 100; i++) append.Invoke(vm, [new string('x', 10000)]);
        check("UI log bounds retained characters", vm.LogText.Length <= 262144);
        vm.ClearLogCommand.Execute(null);
        check("UI clear removes retained log entries", vm.LogText.Length == 0);

        vm.RandomizeIdentityCommand.Execute(null);
        string peer = vm.PeerId;
        var identityField = typeof(MainViewModel).GetField("_identity", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var identity = (QBittorrentEmulator)identityField.GetValue(vm)!;
        vm.PortText = "22457";
        check("UI changing identity settings invalidates preview", vm.PeerId == "-" && identityField.GetValue(vm) == null);
        vm.RandomizeIdentityCommand.Execute(null);
        identity = (QBittorrentEmulator)identityField.GetValue(vm)!;
        peer = vm.PeerId;

        // A loopback-only tracker answers both the initial and final update.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var trackerCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task server = ServeTracker(listener, trackerCts.Token);
        vm.SelectedTracker = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/announce";
        vm.StartCommand.Execute(null);
        await WaitUntil(() => vm.AnnounceCount >= 1 || !vm.IsRunning);
        var engine = (AnnounceEngine)typeof(MainViewModel).GetField("_engine", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!;
        check("UI start uses previewed identity", ReferenceEquals(engine.Emulator, identity) && vm.PeerId == peer);
        check("UI session disables settings while running", vm.IsRunning && !vm.CanEditSettings && !vm.CanStart);
        vm.StopCommand.Execute(null);
        vm.StopCommand.Execute(null);
        await WaitUntil(() => !vm.IsRunning && vm.CanEditSettings);
        check("UI stop restores settings and final state", vm.StatusText == "Stopped" && vm.CanStart);
        await vm.ShutdownAsync();
        check("UI shutdown disables further starts", !vm.CanStart);
        trackerCts.Cancel();
        listener.Stop();
        try { await server; } catch (OperationCanceledException) { }

        // Loading the actual XAML also catches resource and binding setup failures.
        // An idle close must yield before re-entering Window.Close().
        if (Application.Current == null)
        {
            var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.InitializeComponent();
        }
        var window = new MainWindow();
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        await WaitUntil(() => closed);
        check("UI idle window closes after async cleanup", closed);

        using var closingListener = new TcpListener(IPAddress.Loopback, 0);
        closingListener.Start();
        using var closingCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stoppedReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task closingServer = ServeTracker(closingListener, closingCts.Token,
            request => { if (request.Contains("event=stopped")) stoppedReceived.TrySetResult(); });
        var activeWindow = new MainWindow();
        var closingVm = (MainViewModel)activeWindow.DataContext;
        closingVm.Torrent = vm.Torrent;
        closingVm.SelectedTracker = $"http://127.0.0.1:{((IPEndPoint)closingListener.LocalEndpoint).Port}/announce";
        closingVm.StartCommand.Execute(null);
        await WaitUntil(() => closingVm.AnnounceCount >= 1 || !closingVm.IsRunning);
        bool activeClosed = false;
        bool stoppedBeforeClosed = false;
        activeWindow.Closed += (_, _) =>
        {
            stoppedBeforeClosed = stoppedReceived.Task.IsCompleted && !closingVm.IsRunning;
            activeClosed = true;
        };
        activeWindow.Close();
        await WaitUntil(() => activeClosed);
        check("UI active window waits for final stopped update before closing", stoppedBeforeClosed);
        check("UI active window disables controls during shutdown", !closingVm.CanStart && !closingVm.CanStop);
        closingCts.Cancel();
        closingListener.Stop();
        try { await closingServer; } catch (OperationCanceledException) { }
    }

    private static async Task WaitUntil(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private static async Task ServeTracker(TcpListener listener, CancellationToken ct, Action<string>? onRequest = null)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(ct);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var request = await reader.ReadLineAsync(ct);
                onRequest?.Invoke(request ?? string.Empty);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync(ct))) { }
                const string body = "d8:intervali1800e5:peers0:e";
                byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                await stream.WriteAsync(response, ct);
            }
        }
        catch (SocketException) when (ct.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (ct.IsCancellationRequested) { }
    }
}
