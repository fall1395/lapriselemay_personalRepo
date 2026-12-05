using System.IO;
using System.Security.Cryptography;
using System.Text;
using RatioSimulator.Models;

namespace RatioSimulator.Services;

/// <summary>Parses v1 and hybrid torrent metadata for tracker communication.</summary>
public static class TorrentParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static TorrentFile Parse(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > BEncodingParser.MaxDataLength)
            throw new FormatException("Torrent file exceeds the size limit.");
        byte[] data = new byte[(int)stream.Length];
        stream.ReadExactly(data);
        return Parse(data, filePath);
    }

    public static TorrentFile Parse(byte[] rawData, string filePath = "")
    {
        if (BEncodingParser.Decode(rawData) is not Dictionary<string, object> root)
            throw new FormatException("Invalid torrent file: root is not a dictionary.");
        var info = Get<Dictionary<string, object>>(root, "info");
        byte[] infoBytes = BEncodingParser.ExtractInfoDictionaryBytes(rawData);

        var announceUrls = new List<string>();
        if (root.ContainsKey("announce"))
            AddTracker(announceUrls, GetText(root, "announce"));
        if (root.TryGetValue("announce-list", out object? announceList))
        {
            if (announceList is not List<object> tiers)
                throw new FormatException("Invalid 'announce-list': expected a list of tiers.");
            foreach (object tier in tiers)
            {
                if (tier is not List<object> urls || urls.Count == 0)
                    throw new FormatException("Invalid tracker tier: expected a nonempty list.");
                foreach (object url in urls)
                    AddTracker(announceUrls, DecodeText(url, "tracker URL"));
            }
        }
        if (announceUrls.Count == 0)
            throw new FormatException("Torrent contains no supported tracker URL.");

        string name = GetText(info, "name");
        ValidatePathPart(name);
        long pieceLength = Get<long>(info, "piece length");
        if (pieceLength <= 0)
            throw new FormatException("'piece length' must be positive.");
        byte[] pieces = Get<byte[]>(info, "pieces");
        if (pieces.Length % 20 != 0)
            throw new FormatException("'pieces' must contain complete 20-byte SHA-1 hashes.");

        var files = new List<TorrentFileEntry>();
        long totalSize = 0;
        bool isMultiFile = info.ContainsKey("files");
        if (isMultiFile)
        {
            if (info.ContainsKey("length"))
                throw new FormatException("Torrent cannot contain both 'files' and 'length'.");
            var entries = Get<List<object>>(info, "files");
            if (entries.Count == 0)
                throw new FormatException("'files' must not be empty.");
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (object entry in entries)
            {
                if (entry is not Dictionary<string, object> file)
                    throw new FormatException("Invalid file entry: expected a dictionary.");
                long size = GetLength(file);
                try { totalSize = checked(totalSize + size); }
                catch (OverflowException ex) { throw new FormatException("Torrent total size exceeds the supported range.", ex); }
                var components = Get<List<object>>(file, "path");
                if (components.Count == 0)
                    throw new FormatException("File path must not be empty.");
                string[] parts = components.Select(p => DecodeText(p, "path component")).ToArray();
                foreach (string part in parts) ValidatePathPart(part);
                string path = string.Join(Path.DirectorySeparatorChar, parts);
                if (!paths.Add(path))
                    throw new FormatException("Torrent contains duplicate file paths.");
                files.Add(new TorrentFileEntry { Path = path, Size = size });
            }
        }
        else
        {
            totalSize = GetLength(info);
            files.Add(new TorrentFileEntry { Path = name, Size = totalSize });
        }

        int pieceCount = pieces.Length / 20;
        long expectedPieces = totalSize / pieceLength + (totalSize % pieceLength == 0 ? 0 : 1);
        if (pieceCount != expectedPieces)
            throw new FormatException("Piece count does not match the torrent size and piece length.");

        return new TorrentFile
        {
            InfoHash = SHA1.HashData(infoBytes),
            AnnounceUrl = announceUrls[0],
            AnnounceUrls = announceUrls,
            Name = name,
            TotalSize = totalSize,
            PieceLength = pieceLength,
            PieceCount = pieceCount,
            IsMultiFile = isMultiFile,
            Files = files,
            FilePath = filePath
        };
    }

    private static T Get<T>(Dictionary<string, object> values, string key)
    {
        if (!values.TryGetValue(key, out object? value) || value is not T typed)
            throw new FormatException($"Missing or invalid '{key}' field.");
        return typed;
    }

    private static string GetText(Dictionary<string, object> values, string key)
        => DecodeText(Get<byte[]>(values, key), key);

    private static string DecodeText(object value, string field)
    {
        if (value is not byte[] bytes)
            throw new FormatException($"Invalid '{field}': expected a byte string.");
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new FormatException($"Invalid UTF-8 in '{field}'.", ex); }
    }

    private static long GetLength(Dictionary<string, object> values)
    {
        long size = Get<long>(values, "length");
        if (size < 0) throw new FormatException("File lengths must not be negative.");
        return size;
    }

    private static void ValidatePathPart(string value)
    {
        if (value.Length == 0 || value is "." or ".." || value.IndexOfAny(['/', '\\', '\0', ':']) >= 0)
            throw new FormatException("Torrent contains an invalid file name or path component.");
    }

    private static void AddTracker(List<string> urls, string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || string.IsNullOrEmpty(uri.Host) ||
            uri.Scheme is not ("http" or "https" or "udp") || !string.IsNullOrEmpty(uri.Fragment))
            throw new FormatException("Tracker URL must be an absolute HTTP, HTTPS or UDP URL without a fragment.");
        if (!urls.Contains(value, StringComparer.Ordinal)) urls.Add(value);
    }
}
