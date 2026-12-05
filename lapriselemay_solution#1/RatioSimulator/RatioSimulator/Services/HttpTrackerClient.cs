using System.IO;
using System.Net.Http;
using System.Text;
using RatioSimulator.Models;

namespace RatioSimulator.Services;

/// <summary>Handles communication with HTTP/HTTPS BitTorrent trackers.</summary>
public sealed class HttpTrackerClient : IDisposable
{
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxPeers = 500;
    private readonly HttpClient _http;
    private readonly QBittorrentEmulator _emulator;
    private readonly TimeSpan _requestTimeout;

    public HttpTrackerClient(QBittorrentEmulator emulator, TimeSpan? requestTimeout = null, bool ignoreSslErrors = false)
    {
        ArgumentNullException.ThrowIfNull(emulator);
        _emulator = emulator;
        _requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        if (_requestTimeout <= TimeSpan.Zero || _requestTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            UseCookies = false,
        };
        if (ignoreSslErrors)
        {
            handler.ServerCertificateCustomValidationCallback = (_, __, ___, ____) => true;
        }
        // One token bounds the entire request, including the streamed response body.
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(_emulator.UserAgent);
        _http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
    }

    public async Task<TrackerResponse> AnnounceAsync(
        string announceUrl, string infoHashUrlEncoded, long uploaded, long downloaded, long left,
        string eventType, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!Uri.TryCreate(announceUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.Fragment))
                throw new ArgumentException("An absolute HTTP/HTTPS tracker URL without a fragment is required.");
            if (uploaded < 0 || downloaded < 0 || left < 0)
                throw new ArgumentOutOfRangeException(nameof(uploaded), "Transfer counters cannot be negative.");

            string query = _emulator.BuildAnnounceQuery(
                infoHashUrlEncoded, uploaded, downloaded, left, eventType);
            string separator = string.IsNullOrEmpty(uri.Query) ? "?" : uri.Query.EndsWith('&') ? "" : "&";
            string url = $"{uri.AbsoluteUri}{separator}{query}";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_requestTimeout);
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return Failure($"HTTP error: {(int)response.StatusCode} {response.ReasonPhrase}");
            if (response.Content.Headers.ContentLength is > MaxResponseBytes)
                return Failure("HTTP response exceeds the size limit.");

            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var body = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await source.ReadAsync(buffer, timeout.Token)) != 0)
            {
                if (body.Length + count > MaxResponseBytes)
                    return Failure("HTTP response exceeds the size limit.");
                body.Write(buffer, 0, count);
            }
            return ParseResponse(body.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failure("HTTP timeout: the tracker did not respond within the request deadline.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure($"HTTP error: {ex.Message}");
        }
    }

    private static TrackerResponse ParseResponse(byte[] data)
    {
        try
        {
            if (BEncodingParser.Decode(data) is not Dictionary<string, object> dict)
                throw new FormatException("Response is not a dictionary.");
            if (dict.TryGetValue("failure reason", out var failure))
                return Failure(ReadText(failure, "failure reason"));

            if (!dict.ContainsKey("interval"))
                throw new FormatException("Missing announce interval.");
            int interval = ReadCount(dict, "interval");
            if (interval == 0) throw new FormatException("Announce interval must be positive.");

            int peerCount = 0;
            if (dict.TryGetValue("peers", out var peers))
            {
                peerCount = peers switch
                {
                    byte[] bytes when bytes.Length % 6 == 0 => Math.Min(bytes.Length / 6, MaxPeers),
                    List<object> list => Math.Min(list.Count, MaxPeers),
                    _ => throw new FormatException("Invalid IPv4 peer data.")
                };
            }
            if (dict.TryGetValue("peers6", out var peers6))
            {
                if (peers6 is not byte[] bytes || bytes.Length % 18 != 0)
                    throw new FormatException("Invalid IPv6 peer data.");
                peerCount += Math.Min(bytes.Length / 18, MaxPeers - peerCount);
            }
            peerCount = Math.Min(peerCount, MaxPeers);
            return new TrackerResponse
            {
                Success = true,
                Interval = interval,
                MinInterval = ReadCount(dict, "min interval"),
                Complete = ReadCount(dict, "complete"),
                Incomplete = ReadCount(dict, "incomplete"),
                Downloaded = ReadCount(dict, "downloaded"),
                TrackerId = dict.TryGetValue("tracker id", out var tid) ? ReadText(tid, "tracker id") : null,
                WarningMessage = dict.TryGetValue("warning message", out var warning) ? ReadText(warning, "warning message") : null,
                PeerCount = peerCount
            };
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException)
        {
            return Failure($"Parse error: {ex.Message}");
        }
    }

    private static int ReadCount(Dictionary<string, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var value)) return 0;
        if (value is not long count || count < 0 || count > int.MaxValue)
            throw new FormatException($"Invalid '{key}' value.");
        return (int)count;
    }

    private static string ReadText(object value, string key) => value is byte[] bytes
        ? Encoding.UTF8.GetString(bytes)
        : throw new FormatException($"Invalid '{key}' value.");

    private static TrackerResponse Failure(string reason) => new() { Success = false, FailureReason = reason };
    public void Dispose() => _http.Dispose();
}
