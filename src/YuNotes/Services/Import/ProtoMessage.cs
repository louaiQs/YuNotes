using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace YuNotes.Services.Import;

/// <summary>
/// A protobuf message read without its schema: fields by number. Enough for GoodNotes,
/// whose files are streams of length-prefixed messages.
/// </summary>
internal sealed class ProtoMessage
{
    // Value: ulong (varint and fixed), or ReadOnlyMemory<byte> (length-delimited).
    private readonly List<(int Number, object Value)> _fields = new();

    public int Count => _fields.Count;
    public int FirstNumber => _fields.Count > 0 ? _fields[0].Number : 0;
    public bool Has(int number) => _fields.Any(f => f.Number == number);

    /// <summary>The field's bytes, or null when it is missing or a number.</summary>
    public ReadOnlyMemory<byte>? Bytes(int number)
    {
        // Not "? b : null": that null would become empty bytes (through byte[]), not missing.
        if (Last(number) is ReadOnlyMemory<byte> b) return b;
        return null;
    }

    public ulong Number(int number) => Last(number) is ulong v ? v : 0;

    /// <summary>A 32-bit float field; zero when missing, as protobuf leaves zeros out.</summary>
    public float Float(int number) => BitConverter.UInt32BitsToSingle((uint)Number(number));

    public string? Text(int number) => Bytes(number) is { } b ? Encoding.UTF8.GetString(b.Span) : null;

    public ProtoMessage? Message(int number) => Bytes(number) is { } b ? Parse(b) : null;

    public IEnumerable<ProtoMessage> Messages(int number)
        => _fields.Where(f => f.Number == number && f.Value is ReadOnlyMemory<byte>)
                  .Select(f => Parse((ReadOnlyMemory<byte>)f.Value));

    // Protobuf's rule for a repeated scalar: the last one counts.
    private object? Last(int number)
    {
        for (int i = _fields.Count - 1; i >= 0; i--)
            if (_fields[i].Number == number) return _fields[i].Value;
        return null;
    }

    /// <summary>Splits a stream of messages, each with its length in front.</summary>
    public static List<ProtoMessage> ParseStream(ReadOnlyMemory<byte> data)
    {
        var all = new List<ProtoMessage>();
        int at = 0;
        while (at < data.Length) all.Add(Parse(TakeSized(data, ref at)));
        return all;
    }

    public static ProtoMessage Parse(ReadOnlyMemory<byte> data)
    {
        var m = new ProtoMessage();
        int at = 0;
        while (at < data.Length)
        {
            ulong key = Varint(data.Span, ref at);
            int number = (int)(key >> 3);
            if (number == 0) throw new InvalidDataException("Bad field in message.");
            object value;
            switch (key & 7)
            {
                case 0: value = Varint(data.Span, ref at); break;
                case 1: value = BinaryPrimitives.ReadUInt64LittleEndian(Take(data, ref at, 8).Span); break;
                case 2: value = TakeSized(data, ref at); break;
                case 5: value = (ulong)BinaryPrimitives.ReadUInt32LittleEndian(Take(data, ref at, 4).Span); break;
                default: throw new InvalidDataException("Unknown field type in message.");
            }
            m._fields.Add((number, value));
        }
        return m;
    }

    private static ReadOnlyMemory<byte> TakeSized(ReadOnlyMemory<byte> data, ref int at)
    {
        ulong n = Varint(data.Span, ref at);
        return Take(data, ref at, n <= int.MaxValue ? (int)n : -1);
    }

    private static ReadOnlyMemory<byte> Take(ReadOnlyMemory<byte> data, ref int at, int n)
    {
        if (n < 0 || n > data.Length - at) throw new InvalidDataException("Message ends early.");
        at += n;
        return data.Slice(at - n, n);
    }

    private static ulong Varint(ReadOnlySpan<byte> d, ref int at)
    {
        ulong v = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (at >= d.Length) throw new InvalidDataException("Message ends early.");
            byte b = d[at++];
            v |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return v;
        }
        throw new InvalidDataException("Bad number in message.");
    }
}
