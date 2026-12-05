using System.Globalization;
using System.IO;
using System.Text;

namespace RatioSimulator.Services;

/// <summary>Reads and writes the bencode format used by torrent files and trackers.</summary>
public static class BEncodingParser
{
    public const int MaxDataLength = 64 * 1024 * 1024;
    private const int MaxDepth = 100;
    private const int MaxValueCount = 1_000_000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static object Decode(byte[] data) => new Decoder(data).ReadDocument();

    /// <summary>Returns the original bytes of the root dictionary's info value.</summary>
    public static byte[] ExtractInfoDictionaryBytes(byte[] torrentData)
    {
        var decoder = new Decoder(torrentData);
        if (decoder.ReadDocument() is not Dictionary<string, object> || !decoder.InfoIsDictionary)
            throw new FormatException("Invalid torrent file: missing 'info' dictionary.");
        return torrentData.AsSpan(decoder.InfoStart, decoder.InfoLength).ToArray();
    }

    private sealed class Decoder
    {
        private readonly byte[] _data;
        private int _index;
        private int _valueCount;
        public bool InfoIsDictionary { get; private set; }
        public int InfoStart { get; private set; }
        public int InfoLength { get; private set; }

        public Decoder(byte[] data)
        {
            ArgumentNullException.ThrowIfNull(data);
            if (data.Length > MaxDataLength)
                throw new FormatException($"Bencoded data exceeds the {MaxDataLength} byte limit.");
            _data = data;
        }

        public object ReadDocument()
        {
            object result = ReadValue(0);
            if (_index != _data.Length)
                throw new FormatException("Unexpected data after the bencoded value.");
            return result;
        }

        private object ReadValue(int depth)
        {
            if (depth > MaxDepth)
                throw new FormatException("Bencoded data exceeds the nesting limit.");
            if (++_valueCount > MaxValueCount)
                throw new FormatException("Bencoded data contains too many values.");
            if (_index >= _data.Length)
                throw new FormatException("Unexpected end of bencoded data.");
            return _data[_index] switch
            {
                (byte)'d' => ReadDictionary(depth),
                (byte)'l' => ReadList(depth),
                (byte)'i' => ReadInteger(),
                >= (byte)'0' and <= (byte)'9' => ReadByteString(),
                _ => throw new FormatException($"Invalid bencode token at position {_index}.")
            };
        }

        private Dictionary<string, object> ReadDictionary(int depth)
        {
            _index++;
            var result = new Dictionary<string, object>(StringComparer.Ordinal);
            while (!ReadTerminator())
            {
                byte[] keyBytes = ReadByteString();
                string key;
                try { key = StrictUtf8.GetString(keyBytes); }
                catch (DecoderFallbackException ex) { throw new FormatException("Dictionary key is not valid UTF-8.", ex); }
                if (result.ContainsKey(key))
                    throw new FormatException($"Duplicate dictionary key '{key}'.");
                int valueStart = _index;
                object value = ReadValue(depth + 1);
                result.Add(key, value);
                if (depth == 0 && key == "info")
                {
                    InfoIsDictionary = value is Dictionary<string, object>;
                    InfoStart = valueStart;
                    InfoLength = _index - valueStart;
                }
            }
            return result;
        }

        private List<object> ReadList(int depth)
        {
            _index++;
            var result = new List<object>();
            while (!ReadTerminator())
                result.Add(ReadValue(depth + 1));
            return result;
        }

        private bool ReadTerminator()
        {
            if (_index >= _data.Length)
                throw new FormatException("Unterminated bencoded collection.");
            if (_data[_index] != (byte)'e') return false;
            _index++;
            return true;
        }

        private long ReadInteger()
        {
            int start = ++_index;
            int end = Array.IndexOf(_data, (byte)'e', start);
            if (end < 0) throw new FormatException("Unterminated integer.");
            var text = _data.AsSpan(start, end - start);
            bool negative = text.Length > 0 && text[0] == (byte)'-';
            int digitStart = negative ? 1 : 0;
            if (text.Length <= digitStart || text.Length > 20 ||
                (text[digitStart] == (byte)'0' && (negative || text.Length - digitStart > 1)))
                throw new FormatException("Invalid or noncanonical integer.");
            for (int i = digitStart; i < text.Length; i++)
                if (text[i] < (byte)'0' || text[i] > (byte)'9')
                    throw new FormatException("Invalid integer.");
            if (!long.TryParse(Encoding.ASCII.GetString(text), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out long value))
                throw new FormatException("Integer is outside the supported 64-bit range.");
            _index = end + 1;
            return value;
        }

        private byte[] ReadByteString()
        {
            int start = _index;
            int length = 0;
            while (_index < _data.Length && _data[_index] >= (byte)'0' && _data[_index] <= (byte)'9')
            {
                int digit = _data[_index] - (byte)'0';
                if (length > (MaxDataLength - digit) / 10)
                    throw new FormatException("Byte string exceeds the size limit.");
                length = length * 10 + digit;
                _index++;
            }
            if (_index == start || _index >= _data.Length || _data[_index] != (byte)':')
                throw new FormatException("Invalid byte string length.");
            if (_index - start > 1 && _data[start] == (byte)'0')
                throw new FormatException("Byte string length has a leading zero.");
            _index++;
            if (length > _data.Length - _index)
                throw new FormatException("Byte string is truncated.");
            byte[] value = _data.AsSpan(_index, length).ToArray();
            _index += length;
            return value;
        }
    }

    public static byte[] Encode(object value)
    {
        if (value == null)
            throw new ArgumentNullException(nameof(value));
        using var stream = new MemoryStream();
        EncodeValue(stream, value);
        return stream.ToArray();
    }

    private static void EncodeValue(MemoryStream stream, object value)
    {
        switch (value)
        {
            case Dictionary<string, object> dictionary:
                stream.WriteByte((byte)'d');
                // Bencode sorts keys by their encoded bytes, rather than UTF-16 code units.
                foreach (var entry in dictionary.Select(p => (Key: StrictUtf8.GetBytes(p.Key), p.Value))
                    .OrderBy(p => p.Key, ByteArrayComparer.Instance))
                {
                    EncodeByteString(stream, entry.Key);
                    EncodeValue(stream, entry.Value);
                }
                stream.WriteByte((byte)'e');
                break;
            case List<object> list:
                stream.WriteByte((byte)'l');
                foreach (object item in list) EncodeValue(stream, item);
                stream.WriteByte((byte)'e');
                break;
            case long number:
                EncodeInteger(stream, number);
                break;
            case int number:
                EncodeInteger(stream, number);
                break;
            case uint number:
                EncodeInteger(stream, (long)number);
                break;
            case ulong number:
                EncodeInteger(stream, (long)number);
                break;
            case short number:
                EncodeInteger(stream, number);
                break;
            case ushort number:
                EncodeInteger(stream, number);
                break;
            case byte[] bytes:
                EncodeByteString(stream, bytes);
                break;
            case string text:
                EncodeByteString(stream, Encoding.UTF8.GetBytes(text));
                break;
            case bool boolean:
                // Bencode doesn't have a native bool type; encode as integer 0 or 1
                EncodeInteger(stream, boolean ? 1 : 0);
                break;
            default:
                throw new ArgumentException($"Cannot bencode type {value.GetType().Name}.", nameof(value));
        }
    }

    private static void EncodeInteger(MemoryStream stream, long value)
    {
        stream.WriteByte((byte)'i');
        stream.Write(Encoding.ASCII.GetBytes(value.ToString(CultureInfo.InvariantCulture)));
        stream.WriteByte((byte)'e');
    }

    private static void EncodeByteString(MemoryStream stream, byte[] value)
    {
        stream.Write(Encoding.ASCII.GetBytes(value.Length.ToString(CultureInfo.InvariantCulture)));
        stream.WriteByte((byte)':');
        stream.Write(value);
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
