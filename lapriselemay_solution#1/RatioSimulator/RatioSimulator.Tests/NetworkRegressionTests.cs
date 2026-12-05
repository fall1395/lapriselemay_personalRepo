using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RatioSimulator.Models;
using RatioSimulator.Services;

namespace RatioSimulator.Tests;

public static class NetworkRegressionTests
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(600);

    public static async Task Run(Action<string, bool> check)
    {
        const string validBody = "d8:intervali1800ee";
        var response = await Http(Response(200, validBody)).ConfigureAwait(false);
        check("HTTP: valid response", response.Success && response.Interval == 1800);
        response = await Http(Response(500, "")).ConfigureAwait(false);
        check("HTTP: unsuccessful status rejected", !response.Success && response.FailureReason!.Contains("500"));
        response = await Http("HTTP/1.1 200 OK\r\nContent-Length: 5000000\r\nConnection: close\r\n\r\n").ConfigureAwait(false);
        check("HTTP: declared response size bounded", !response.Success && response.FailureReason!.Contains("size limit"));
        response = await Http("HTTP/1.1 200 OK\r\nContent-Length: 20\r\n\r\n", holdOpen: true).ConfigureAwait(false);
        check("HTTP: body timeout returns failure", !response.Success && response.FailureReason!.Contains("timeout"));
        response = await Http(Response(200, "d8:intervali2147483648ee")).ConfigureAwait(false);
        check("HTTP: oversized interval rejected", !response.Success);
        using (var cancellation = new CancellationTokenSource())
        using (var http = new HttpTrackerClient(new QBittorrentEmulator(), Deadline))
        {
            cancellation.Cancel();
            bool propagated = false;
            try { await http.AnnounceAsync("http://127.0.0.1:1/announce", new string('a', 20), 0, 0, 0, "started", cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { propagated = true; }
            check("HTTP: caller cancellation propagated", propagated);
        }
        response = await Udp(UdpReply.Silent).ConfigureAwait(false);
        check("UDP: timeout returns failure", !response.Success && response.FailureReason!.Contains("timeout"));
        response = await Udp(UdpReply.Success).ConfigureAwait(false);
        check("UDP: connect and announce succeed", response.Success && response.Interval == 1800);
        response = await Udp(UdpReply.ShortError).ConfigureAwait(false);
        check("UDP: short error response retained", !response.Success && response.FailureReason!.Contains("denied"));
        bool udpCancellation = false;
        using (var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            try { await Udp(UdpReply.Silent, cancellation.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { udpCancellation = true; }
        }
        check("UDP: caller cancellation propagated", udpCancellation);
    }

    private static string Response(int status, string body) =>
        $"HTTP/1.1 {status} Test\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    private static async Task<TrackerResponse> Http(string response, bool holdOpen = false)
    {
        using var serverCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task server = Serve();
        try
        {
            using var client = new HttpTrackerClient(new QBittorrentEmulator(), Deadline);
            return await client.AnnounceAsync($"http://127.0.0.1:{port}/announce", new string('a', 20),
                0, 0, 0, "started").ConfigureAwait(false);
        }
        finally
        {
            serverCancellation.Cancel();
            listener.Stop();
            await FinishServer(server).ConfigureAwait(false);
        }
        async Task Serve()
        {
            using var socket = await listener.AcceptTcpClientAsync(serverCancellation.Token).ConfigureAwait(false);
            using var stream = socket.GetStream();
            var buffer = new byte[4096];
            await stream.ReadAsync(buffer, serverCancellation.Token).ConfigureAwait(false);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), serverCancellation.Token).ConfigureAwait(false);
            if (holdOpen) await Task.Delay(Timeout.InfiniteTimeSpan, serverCancellation.Token).ConfigureAwait(false);
        }
    }

    private enum UdpReply { Silent, Success, ShortError }

    private static async Task<TrackerResponse> Udp(UdpReply reply, CancellationToken ct = default)
    {
        using var serverCancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
        using var serverSocket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)serverSocket.Client.LocalEndPoint!).Port;
        Task server = Serve();
        try
        {
            using var client = new UdpTrackerClient(new QBittorrentEmulator(), Deadline);
            return await client.AnnounceAsync($"udp://127.0.0.1:{port}/announce", new byte[20],
                0, 0, 0, "started", ct).ConfigureAwait(false);
        }
        finally
        {
            serverCancellation.Cancel();
            await FinishServer(server).ConfigureAwait(false);
        }
        async Task Serve()
        {
            var connect = await serverSocket.ReceiveAsync(serverCancellation.Token).ConfigureAwait(false);
            if (reply == UdpReply.Silent)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, serverCancellation.Token).ConfigureAwait(false);
                return;
            }
            byte[] packet = new byte[16];
            connect.Buffer.AsSpan(12, 4).CopyTo(packet.AsSpan(4));
            BinaryPrimitives.WriteInt64BigEndian(packet.AsSpan(8), 123);
            await serverSocket.SendAsync(packet, connect.RemoteEndPoint, serverCancellation.Token).ConfigureAwait(false);
            var announce = await serverSocket.ReceiveAsync(serverCancellation.Token).ConfigureAwait(false);
            packet = new byte[reply == UdpReply.ShortError ? 14 : 20];
            BinaryPrimitives.WriteInt32BigEndian(packet, reply == UdpReply.ShortError ? 3 : 1);
            announce.Buffer.AsSpan(12, 4).CopyTo(packet.AsSpan(4));
            if (reply == UdpReply.ShortError) Encoding.ASCII.GetBytes("denied").CopyTo(packet, 8);
            else BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(8), 1800);
            await serverSocket.SendAsync(packet, announce.RemoteEndPoint, serverCancellation.Token).ConfigureAwait(false);
        }
    }

    private static async Task FinishServer(Task server)
    {
        try { await server.WaitAsync(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }
}
