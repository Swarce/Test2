namespace Cnr.Services.Online.Config;

/// <summary>LZ4 block-format decoder (decode only; LZ4 and LZ4HC share the format). UnityFS stores its blocks info and
/// data blocks this way (compression types 2 and 3). Malformed input throws <see cref="InvalidDataException"/> instead of
/// reading or writing out of range.</summary>
internal static class Lz4
{
    /// <summary>Decodes a block whose decompressed size is known and checks that size.</summary>
    public static byte[] Decode(ReadOnlySpan<byte> src, int uncompressedSize)
    {
        if (uncompressedSize < 0) throw new InvalidDataException("lz4: negative size");
        var dst = new byte[uncompressedSize];
        var n = Decode(src, dst);
        if (n != uncompressedSize) throw new InvalidDataException($"lz4: decoded {n} bytes, expected {uncompressedSize}");
        return dst;
    }

    /// <summary>Decodes <paramref name="src"/> into <paramref name="dst"/> and returns the number of bytes written.</summary>
    public static int Decode(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int s = 0, d = 0;
        if (src.Length == 0) return 0;
        while (true)
        {
            if (s >= src.Length) throw new InvalidDataException("lz4: truncated block");
            int token = src[s++];
            var lit = token >> 4;
            if (lit == 15) lit += Length(src, ref s);
            if (lit > src.Length - s || lit > dst.Length - d) throw new InvalidDataException("lz4: literal run out of range");
            src.Slice(s, lit).CopyTo(dst[d..]);
            s += lit; d += lit;
            if (s == src.Length) return d;                       // the last sequence carries literals only
            if (src.Length - s < 2) throw new InvalidDataException("lz4: truncated offset");
            var off = src[s] | src[s + 1] << 8;
            s += 2;
            if (off == 0 || off > d) throw new InvalidDataException("lz4: bad match offset");
            var ml = token & 15;
            if (ml == 15) ml += Length(src, ref s);
            ml += 4;
            if (ml > dst.Length - d) throw new InvalidDataException("lz4: match out of range");
            if (off >= ml) dst.Slice(d - off, ml).CopyTo(dst[d..]);
            else for (var i = 0; i < ml; i++) dst[d + i] = dst[d - off + i]; // overlapping copy repeats the pattern
            d += ml;
        }
    }

    private static int Length(ReadOnlySpan<byte> src, ref int s)
    {
        var n = 0;
        int b;
        do
        {
            if (s >= src.Length) throw new InvalidDataException("lz4: truncated length");
            b = src[s++];
            n += b;
            if (n > int.MaxValue / 2) throw new InvalidDataException("lz4: length overflow");
        } while (b == 255);
        return n;
    }
}
