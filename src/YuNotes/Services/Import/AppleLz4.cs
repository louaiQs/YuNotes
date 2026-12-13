using System;
using System.Buffers.Binary;
using System.IO;

namespace YuNotes.Services.Import;

/// <summary>
/// Unpacks the LZ4 stream Apple's compression library writes: blocks tagged "bv41"
/// (compressed) or "bv4-" (stored), ending with "bv4$". Matches may reach back into
/// earlier blocks.
/// </summary>
internal static class AppleLz4
{
    // Far above any real stroke; keeps a damaged size from allocating gigabytes.
    private const int MaxSize = 256 * 1024 * 1024;

    public static bool IsStream(ReadOnlySpan<byte> d) => d.Length >= 4 && d[..3].SequenceEqual("bv4"u8);

    public static byte[] Decompress(ReadOnlySpan<byte> src)
    {
        var dst = Array.Empty<byte>();
        int written = 0, at = 0;
        while (true)
        {
            var tag = Take(src, ref at, 4);
            if (tag.SequenceEqual("bv4$"u8)) return dst;

            bool packed = tag.SequenceEqual("bv41"u8);
            if (!packed && !tag.SequenceEqual("bv4-"u8)) throw new InvalidDataException("Unknown LZ4 block.");
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(Take(src, ref at, 4));
            if (size > MaxSize - (uint)written) throw new InvalidDataException("LZ4 block too large.");
            int packedSize = packed ? ReadSize(src, ref at) : (int)size;
            var block = Take(src, ref at, packedSize);

            Array.Resize(ref dst, written + (int)size);
            if (packed) Unpack(block, dst, written);
            else block.CopyTo(dst.AsSpan(written));
            written = dst.Length;
        }
    }

    private static void Unpack(ReadOnlySpan<byte> src, byte[] dst, int to)
    {
        int at = 0;
        while (at < src.Length)
        {
            int token = src[at++];
            int literals = ReadLength(src, ref at, token >> 4);
            var run = Take(src, ref at, literals);
            if (literals > dst.Length - to) throw new InvalidDataException("LZ4 block overruns its size.");
            run.CopyTo(dst.AsSpan(to));
            to += literals;
            if (at >= src.Length) break;   // the last sequence has no match

            int offset = BinaryPrimitives.ReadUInt16LittleEndian(Take(src, ref at, 2));
            int match = ReadLength(src, ref at, token & 15) + 4;
            if (offset == 0 || offset > to || match > dst.Length - to)
                throw new InvalidDataException("Bad LZ4 match.");
            // Byte by byte: a match may overlap what it is writing.
            for (int i = 0; i < match; i++, to++) dst[to] = dst[to - offset];
        }
        if (to != dst.Length) throw new InvalidDataException("LZ4 block is shorter than it says.");
    }

    private static int ReadLength(ReadOnlySpan<byte> src, ref int at, int n)
    {
        if (n != 15) return n;
        byte b;
        do
        {
            b = Take(src, ref at, 1)[0];
            n += b;
            if (n > MaxSize) throw new InvalidDataException("Bad LZ4 length.");
        } while (b == 255);
        return n;
    }

    private static int ReadSize(ReadOnlySpan<byte> src, ref int at)
    {
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(Take(src, ref at, 4));
        return n <= int.MaxValue ? (int)n : throw new InvalidDataException("Bad LZ4 size.");
    }

    private static ReadOnlySpan<byte> Take(ReadOnlySpan<byte> src, ref int at, int n)
    {
        if (n < 0 || n > src.Length - at) throw new InvalidDataException("LZ4 data ends early.");
        at += n;
        return src.Slice(at - n, n);
    }
}
