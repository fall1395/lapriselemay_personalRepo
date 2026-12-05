using System.Security.Cryptography;
using System.Text;
using RatioSimulator.Services;

namespace RatioSimulator.Tests;

internal static class ParserRegressionTests
{
    public static void Run(Action<string, bool> check)
    {
        static byte[] Bytes(string text) => Encoding.ASCII.GetBytes(text);
        static bool Rejects(Action action)
        {
            try { action(); return false; }
            catch (FormatException) { return true; }
        }

        check("Bencode accepts long.MinValue", (long)BEncodingParser.Decode(Bytes("i-9223372036854775808e")) == long.MinValue);
        check("Bencode accepts long.MaxValue", (long)BEncodingParser.Decode(Bytes("i9223372036854775807e")) == long.MaxValue);
        check("Bencode accepts empty string", ((byte[])BEncodingParser.Decode(Bytes("0:"))).Length == 0);
        check("Bencode accepts generic info scalar", BEncodingParser.Decode(Bytes("d4:infoi1ee")) is Dictionary<string, object>);
        foreach (string malformed in new[]
        {
            "", "d", "l", "d1:ai1e", "i1eJUNK", "i-0e", "i00e", "i01e", "i+1e", "ie", "i-e",
            "i9223372036854775808e", "i-9223372036854775809e", "i1", "i1.0e", "03:abc", "3:ab",
            "99999999999999999999999999:", "1", "d1:ai1e1:ai2ee", "di1ei2ee"
        })
            check($"Bencode rejects malformed '{malformed}'", Rejects(() => BEncodingParser.Decode(Bytes(malformed))));
        check("Bencode rejects invalid key UTF-8", Rejects(() => BEncodingParser.Decode([(byte)'d', (byte)'1', (byte)':', 0xff, (byte)'i', (byte)'1', (byte)'e', (byte)'e'])));
        check("Bencode rejects excessive nesting", Rejects(() => BEncodingParser.Decode(Bytes(new string('l', 102) + new string('e', 102)))));
        check("Bencode rejects excessive size", Rejects(() => BEncodingParser.Decode(new byte[BEncodingParser.MaxDataLength + 1])));
        check("Bencode rejects excessive values", Rejects(() => BEncodingParser.Decode(Bytes("l" + string.Concat(Enumerable.Repeat("0:", 1_000_001)) + "e"))));

        var info = Info();
        var root = Root(info);
        root["comment"] = "4:infoi42e";
        byte[] torrentBytes = BEncodingParser.Encode(root);
        byte[] expectedInfo = BEncodingParser.Encode(info);
        check("Info extraction ignores comment marker", BEncodingParser.ExtractInfoDictionaryBytes(torrentBytes).SequenceEqual(expectedInfo));
        check("Torrent hash matches original info bytes", TorrentParser.Parse(torrentBytes).InfoHash.SequenceEqual(SHA1.HashData(expectedInfo)));
        root["comment"] = "4:info";
        check("Info extraction ignores incomplete marker in comment", BEncodingParser.ExtractInfoDictionaryBytes(BEncodingParser.Encode(root)).SequenceEqual(expectedInfo));
        root["extra"] = new Dictionary<string, object> { ["info"] = new Dictionary<string, object> { ["unrelated"] = 42L } };
        check("Info extraction ignores nested info key", BEncodingParser.ExtractInfoDictionaryBytes(BEncodingParser.Encode(root)).SequenceEqual(expectedInfo));
        check("Info extraction rejects scalar info", Rejects(() => BEncodingParser.ExtractInfoDictionaryBytes(Bytes("d4:infoi1ee"))));
        check("Info extraction rejects missing info", Rejects(() => BEncodingParser.ExtractInfoDictionaryBytes(Bytes("de"))));
        check("Info extraction preserves original field order", Encoding.ASCII.GetString(BEncodingParser.ExtractInfoDictionaryBytes(Bytes("d4:infod1:bi1e1:ai2eee"))) == "d1:bi1e1:ai2ee");

        check("Torrent parses a single file", TorrentParser.Parse(BEncodingParser.Encode(Root(Info()))).TotalSize == 1);
        var multiple = Info();
        multiple.Remove("length");
        multiple["files"] = new List<object>
        {
            new Dictionary<string, object> { ["length"] = 1L, ["path"] = new List<object> { "sub", "file" } }
        };
        check("Torrent parses multiple files", TorrentParser.Parse(BEncodingParser.Encode(Root(multiple))).IsMultiFile);
        var onlyTiers = Root(Info());
        onlyTiers.Remove("announce");
        onlyTiers["announce-list"] = new List<object> { new List<object> { "https://example.invalid/announce" } };
        check("Torrent accepts announce-list without announce", TorrentParser.Parse(BEncodingParser.Encode(onlyTiers)).AnnounceUrls.Count == 1);

        foreach (var (field, value) in new (string, object)[]
        {
            ("length", -1L), ("length", "wrong"), ("piece length", 0L), ("piece length", -1L),
            ("pieces", new byte[19]), ("pieces", new byte[40]), ("name", ".."), ("name", ""), ("name", "x/y")
        })
        {
            var invalid = Info();
            invalid[field] = value;
            check($"Torrent rejects invalid {field} ({value})", Rejects(() => TorrentParser.Parse(BEncodingParser.Encode(Root(invalid)))));
        }
        var missing = Info();
        missing.Remove("piece length");
        check("Torrent missing metadata produces FormatException", Rejects(() => TorrentParser.Parse(BEncodingParser.Encode(Root(missing)))));
        var invalidTracker = Root(Info());
        invalidTracker["announce"] = "file:///C:/file";
        check("Torrent rejects unsupported tracker scheme", Rejects(() => TorrentParser.Parse(BEncodingParser.Encode(invalidTracker))));
        var conflicting = Info();
        conflicting["files"] = new List<object>();
        check("Torrent rejects conflicting length and files", Rejects(() => TorrentParser.Parse(BEncodingParser.Encode(Root(conflicting)))));
        multiple["files"] = new List<object>
        {
            new Dictionary<string, object> { ["length"] = long.MaxValue, ["path"] = new List<object> { "a" } },
            new Dictionary<string, object> { ["length"] = 1L, ["path"] = new List<object> { "b" } }
        };
        check("Torrent rejects overflowing total size", Rejects(() => TorrentParser.Parse(BEncodingParser.Encode(Root(multiple)))));
    }

    private static Dictionary<string, object> Info() => new()
    {
        ["length"] = 1L, ["name"] = "x", ["piece length"] = 1L, ["pieces"] = new byte[20]
    };

    private static Dictionary<string, object> Root(Dictionary<string, object> info) => new()
    {
        ["announce"] = "http://127.0.0.1/announce", ["info"] = info
    };
}
