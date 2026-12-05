namespace RatioSimulator.Models;

/// <summary>
/// Represents a parsed .torrent file with all metadata needed for tracker communication.
/// </summary>
public sealed class TorrentFile
{
    /// <summary>SHA1 hash of the info dictionary (20 bytes).</summary>
    public required byte[] InfoHash { get; init; }

    /// <summary>URL-encoded info_hash for HTTP tracker requests.</summary>
    public string InfoHashUrlEncoded => UrlEncodeBytes(InfoHash);

    /// <summary>Hex representation of the info hash.</summary>
    public string InfoHashHex => Convert.ToHexString(InfoHash).ToLowerInvariant();

    /// <summary>Primary announce URL.</summary>
    public required string AnnounceUrl { get; init; }

    /// <summary>All announce URLs (including announce-list tiers).</summary>
    public required List<string> AnnounceUrls { get; init; }

    /// <summary>Torrent display name.</summary>
    public required string Name { get; init; }

    /// <summary>Total size of all files in bytes.</summary>
    public required long TotalSize { get; init; }

    /// <summary>Number of pieces.</summary>
    public required int PieceCount { get; init; }

    /// <summary>Piece length in bytes.</summary>
    public required long PieceLength { get; init; }

    /// <summary>Whether this is a multi-file torrent.</summary>
    public required bool IsMultiFile { get; init; }

    /// <summary>Individual file paths and sizes (for multi-file torrents).</summary>
    public List<TorrentFileEntry> Files { get; init; } = [];

    /// <summary>Source path of the .torrent file on disk.</summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>Formatted total size string.</summary>
    public string TotalSizeFormatted => FormatSize(TotalSize);

    private static string UrlEncodeBytes(byte[] bytes)
    {
        var sb = new System.Text.StringBuilder();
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

    private static string FormatSize(long bytes)
    {
        string[] suffixes = ["B", "KiB", "MiB", "GiB", "TiB"];
        double size = bytes;
        int i = 0;
        while (size >= 1024 && i < suffixes.Length - 1)
        {
            size /= 1024;
            i++;
        }
        return $"{size:F2} {suffixes[i]}";
    }
}

public sealed class TorrentFileEntry
{
    public required string Path { get; init; }
    public required long Size { get; init; }
}
