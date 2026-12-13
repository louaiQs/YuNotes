using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace YuNotes.Services.Import;

/// <summary>A reference into an NSKeyedArchiver "$objects" array.</summary>
public readonly record struct PlistUid(int Index);

/// <summary>
/// Reads Apple binary property lists ("bplist00"), the format of Notability's
/// Session.plist. Values come back as plain .NET objects: Dictionary&lt;string, object?&gt;,
/// List&lt;object?&gt;, string, long, double, bool, byte[], DateTime, <see cref="PlistUid"/>
/// or null.
/// </summary>
public static class BinaryPlist
{
    public static bool IsBinaryPlist(ReadOnlySpan<byte> data)
        => data.Length >= 40 && Encoding.ASCII.GetString(data[..6]) == "bplist";

    public static object? Parse(byte[] data)
    {
        if (!IsBinaryPlist(data)) throw new FormatException("Not a binary property list.");
        var trailer = data.AsSpan(data.Length - 32);
        int offsetSize = trailer[6];
        int refSize    = trailer[7];
        long count     = BinaryPrimitives.ReadInt64BigEndian(trailer[8..]);
        long top       = BinaryPrimitives.ReadInt64BigEndian(trailer[16..]);
        long tableAt   = BinaryPrimitives.ReadInt64BigEndian(trailer[24..]);
        if (offsetSize is < 1 or > 8 || refSize is < 1 or > 8 || count <= 0 || count > int.MaxValue
            || tableAt < 8 || tableAt + count * offsetSize > data.Length - 32 || top >= count)
            throw new FormatException("Damaged property list trailer.");

        var offsets = new long[count];
        for (long i = 0; i < count; i++)
            offsets[i] = ReadUInt(data, tableAt + i * offsetSize, offsetSize);
        return new Reader(data, offsets, refSize).Read((int)top, 0);
    }

    private static long ReadUInt(byte[] d, long at, int size)
    {
        if (at < 0 || at + size > d.Length) throw new FormatException("Property list read past its end.");
        long v = 0;
        for (int i = 0; i < size; i++) v = (v << 8) | d[at + i];
        return v;
    }

    private sealed class Reader
    {
        private readonly byte[] _d;
        private readonly long[] _offsets;
        private readonly int _refSize;
        private readonly Dictionary<int, object?> _cache = new();

        public Reader(byte[] d, long[] offsets, int refSize) { _d = d; _offsets = offsets; _refSize = refSize; }

        public object? Read(int index, int depth)
        {
            if (depth > 512) throw new FormatException("Property list nests too deep.");
            if (index < 0 || index >= _offsets.Length) throw new FormatException("Bad object reference.");
            if (_cache.TryGetValue(index, out var cached)) return cached;
            var value = ReadAt(_offsets[index], depth);
            _cache[index] = value;
            return value;
        }

        private object? ReadAt(long at, int depth)
        {
            if (at < 0 || at >= _d.Length) throw new FormatException("Bad object offset.");
            byte marker = _d[at];
            int hi = marker >> 4, lo = marker & 0xF;
            switch (hi)
            {
                case 0x0:
                    return lo switch { 0x8 => false, 0x9 => true, _ => null };
                case 0x1:
                {
                    int size = 1 << lo;
                    if (size == 16) return (long)ReadUInt(_d, at + 9, 8);   // 128-bit: keep the low half
                    long v = ReadUInt(_d, at + 1, size);
                    if (size == 8) return v;                                // 8-byte ints are signed
                    return v;
                }
                case 0x2:
                {
                    int size = 1 << lo;
                    long bits = ReadUInt(_d, at + 1, size);
                    return size == 4 ? BitConverter.Int32BitsToSingle((int)bits)
                                     : BitConverter.Int64BitsToDouble(bits);
                }
                case 0x3:
                {
                    double secs = BitConverter.Int64BitsToDouble(ReadUInt(_d, at + 1, 8));
                    return new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs);
                }
                case 0x4:
                {
                    var (len, start) = Length(at, lo);
                    Check(start, len);
                    return _d.AsSpan((int)start, (int)len).ToArray();
                }
                case 0x5:
                {
                    var (len, start) = Length(at, lo);
                    Check(start, len);
                    return Encoding.ASCII.GetString(_d, (int)start, (int)len);
                }
                case 0x6:
                {
                    var (len, start) = Length(at, lo);
                    Check(start, len * 2);
                    return Encoding.BigEndianUnicode.GetString(_d, (int)start, (int)len * 2);
                }
                case 0x7:
                {
                    var (len, start) = Length(at, lo);
                    Check(start, len);
                    return Encoding.UTF8.GetString(_d, (int)start, (int)len);
                }
                case 0x8:
                    return new PlistUid((int)ReadUInt(_d, at + 1, lo + 1));
                case 0xA:
                case 0xB:
                case 0xC:
                {
                    var (len, start) = Length(at, lo);
                    Check(start, len * _refSize);
                    var list = new List<object?>((int)Math.Min(len, 1 << 16));
                    for (long i = 0; i < len; i++)
                        list.Add(Read((int)ReadUInt(_d, start + i * _refSize, _refSize), depth + 1));
                    return list;
                }
                case 0xD:
                {
                    var (len, start) = Length(at, lo);
                    Check(start, len * 2 * _refSize);
                    var dict = new Dictionary<string, object?>((int)Math.Min(len, 1 << 16));
                    for (long i = 0; i < len; i++)
                    {
                        var key = Read((int)ReadUInt(_d, start + i * _refSize, _refSize), depth + 1);
                        var val = Read((int)ReadUInt(_d, start + (len + i) * _refSize, _refSize), depth + 1);
                        dict[key?.ToString() ?? ""] = val;
                    }
                    return dict;
                }
                default:
                    return null;
            }
        }

        // Lengths of 15 or more follow the marker as an int object.
        private (long Len, long Start) Length(long at, int lo)
        {
            if (lo != 0xF) return (lo, at + 1);
            byte m = _d[at + 1];
            if ((m >> 4) != 0x1) throw new FormatException("Bad length in property list.");
            int size = 1 << (m & 0xF);
            return (ReadUInt(_d, at + 2, size), at + 2 + size);
        }

        private void Check(long start, long len)
        {
            if (len < 0 || start + len > _d.Length) throw new FormatException("Property list read past its end.");
        }
    }
}
