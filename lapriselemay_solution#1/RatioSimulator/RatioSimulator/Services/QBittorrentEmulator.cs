using System.Text;

namespace RatioSimulator.Services;

/// <summary>
/// Emulates qBittorrent's identity for tracker communication.
/// Generates peer_id, key, and user-agent strings matching real qBittorrent behavior.
/// </summary>
public sealed class QBittorrentEmulator
{

    // Supported qBittorrent versions for emulation
    public static readonly string[] SupportedVersions =
    [
        "4.6.7",
        "4.6.6",
        "4.6.5",
        "4.6.4",
        "4.6.3",
        "4.6.2",
        "5.0.3",
        "5.0.2",
        "5.0.1",
        "5.0.0",
    ];

    public string Version { get; }
    public string UserAgent { get; }
    public string PeerId { get; }
    public byte[] PeerIdBytes { get; }
    public string PeerIdUrlEncoded { get; }
    public string Key { get; }
    public int Port { get; }

    public QBittorrentEmulator(string? version = null, int? port = null)
    {
        Version = version ?? SupportedVersions[0];
        if (!SupportedVersions.Contains(Version, StringComparer.Ordinal))
            throw new ArgumentException("Unsupported qBittorrent version.", nameof(version));
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be between 1 and 65535.");
        UserAgent = $"qBittorrent/{Version}";
        Port = port ?? Random.Shared.Next(10000, 65000);

        // Generate peer_id: -qBVVMM- followed by 12 random alphanumeric chars
        // V = major version, MM = minor+patch
        // e.g., qBittorrent 4.6.2 → "-qB4620-"
        string versionParts = Version.Replace(".", "");
        string prefix = $"-qB{versionParts}-";

        // 12 random alphanumeric characters
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        char[] randomPart = new char[20 - prefix.Length];
        for (int i = 0; i < randomPart.Length; i++)
            randomPart[i] = chars[Random.Shared.Next(chars.Length)];

        PeerId = prefix + new string(randomPart);
        PeerIdBytes = Encoding.ASCII.GetBytes(PeerId);
        PeerIdUrlEncoded = UrlEncodeBytes(PeerIdBytes);

        // Key: 8 hex characters (uppercase), as qBittorrent does
        Key = Random.Shared.Next(0, int.MaxValue).ToString("X8");
    }

    /// <summary>
    /// Builds HTTP query parameters matching qBittorrent's announce format.
    /// The parameter order matches real qBittorrent behavior.
    /// </summary>
    public string BuildAnnounceQuery(
        string infoHashUrlEncoded,
        long uploaded,
        long downloaded,
        long left,
        string eventType,
        bool compact = true,
        bool noPeerId = true,
        int numWant = 200)
    {
        var sb = new StringBuilder();
        sb.Append($"info_hash={infoHashUrlEncoded}");
        sb.Append($"&peer_id={PeerIdUrlEncoded}");
        sb.Append($"&port={Port}");
        sb.Append($"&uploaded={uploaded}");
        sb.Append($"&downloaded={downloaded}");
        sb.Append($"&left={left}");
        sb.Append($"&corrupt=0");
        sb.Append($"&key={Key}");

        if (!string.IsNullOrEmpty(eventType) && eventType != "empty")
            sb.Append($"&event={eventType}");

        sb.Append($"&numwant={numWant}");
        sb.Append($"&compact={(compact ? 1 : 0)}");
        sb.Append($"&no_peer_id={(noPeerId ? 1 : 0)}");
        sb.Append("&supportcrypto=1");
        sb.Append("&redundant=0");

        return sb.ToString();
    }

    private static string UrlEncodeBytes(byte[] bytes)
    {
        var sb = new StringBuilder();
        foreach (byte b in bytes)
        {
            if ((b >= 'A' && b <= 'Z') || (b >= 'a' && b <= 'z') ||
                (b >= '0' && b <= '9') || b == '-' || b == '_' || b == '.' || b == '~')
            {
                sb.Append((char)b);
            }
            else
            {
                sb.Append('%');
                sb.Append(b.ToString("X2"));
            }
        }
        return sb.ToString();
    }
}
