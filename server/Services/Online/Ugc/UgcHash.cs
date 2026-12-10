using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The hashes and the gzip reader the UGC answers need, in managed code. System.Security.Cryptography is avoided on
/// purpose: its OpenSSL shim is absent in the game process on Android and aborts on first use (see AccountStore.NewToken),
/// so MD5 (RFC 1321) and SHA-1 (FIPS 180-4) are implemented here; the tests check them against the platform ones.
/// <list type="bullet">
/// <item>UserFileData.md5 = lowercase MD5-hex of the GUNZIPPED content, "" when there is no content (the client hashes
/// the raw bytes before it compresses them, onl_ugc §1.4 / verifier corr. 8).</item>
/// <item>bytes-storage hashValue = lowercase SHA1-hex of the content as received.</item>
/// </list>
/// </summary>
public static class UgcHash
{
    /// <summary>Largest gunzipped size accepted (the HTTP body cap); a larger stream is treated as not gzip.</summary>
    public const int MaxInflated = 64 * 1024 * 1024;

    public static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    public static string Md5Hex(byte[] data) => Hex(Md5(data));
    public static string Sha1Hex(byte[] data) => Hex(Sha1(data));

    /// <summary>MD5-hex of the gunzipped content; content that is not gzip is hashed as is; "" for no content.</summary>
    public static string ContentMd5(byte[] content)
    {
        if (content.Length == 0) return "";
        return Md5Hex(Gunzip(content) ?? content);
    }

    /// <summary>The gunzipped bytes, or null when <paramref name="data"/> is not a gzip stream (or inflates past
    /// <see cref="MaxInflated"/>).</summary>
    public static byte[]? Gunzip(byte[] data)
    {
        if (data.Length < 18 || data[0] != 0x1f || data[1] != 0x8b) return null;
        try
        {
            using var z = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
            using var outp = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (outp.Length + n > MaxInflated) return null;
                outp.Write(buf, 0, n);
            }
            return outp.ToArray();
        }
        catch (InvalidDataException) { return null; }
    }

    // ---- MD5 (RFC 1321) ----------------------------------------------------------------------------------------------

    private static readonly uint[] K = MakeMd5K();
    private static readonly int[] S =
    [
        7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22, 7, 12, 17, 22,
        5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20, 5, 9, 14, 20,
        4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23, 4, 11, 16, 23,
        6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21, 6, 10, 15, 21,
    ];

    private static uint[] MakeMd5K()
    {
        var k = new uint[64];
        for (int i = 0; i < 64; i++) k[i] = (uint)(long)Math.Floor(Math.Abs(Math.Sin(i + 1)) * 4294967296.0);
        return k;
    }

    public static byte[] Md5(byte[] data)
    {
        uint a0 = 0x67452301, b0 = 0xefcdab89, c0 = 0x98badcfe, d0 = 0x10325476;
        var msg = Pad(data, bigEndianLength: false);
        var m = new uint[16];
        for (int off = 0; off < msg.Length; off += 64)
        {
            for (int i = 0; i < 16; i++) m[i] = BinaryPrimitives.ReadUInt32LittleEndian(msg.AsSpan(off + i * 4));
            uint a = a0, b = b0, c = c0, d = d0;
            for (int i = 0; i < 64; i++)
            {
                uint f; int g;
                if (i < 16) { f = (b & c) | (~b & d); g = i; }
                else if (i < 32) { f = (d & b) | (~d & c); g = (5 * i + 1) % 16; }
                else if (i < 48) { f = b ^ c ^ d; g = (3 * i + 5) % 16; }
                else { f = c ^ (b | ~d); g = 7 * i % 16; }
                f = f + a + K[i] + m[g];
                a = d; d = c; c = b;
                b += BitOperations.RotateLeft(f, S[i]);
            }
            a0 += a; b0 += b; c0 += c; d0 += d;
        }
        var outp = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(0), a0);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(4), b0);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(8), c0);
        BinaryPrimitives.WriteUInt32LittleEndian(outp.AsSpan(12), d0);
        return outp;
    }

    // ---- SHA-1 (FIPS 180-4) ------------------------------------------------------------------------------------------

    public static byte[] Sha1(byte[] data)
    {
        uint h0 = 0x67452301, h1 = 0xEFCDAB89, h2 = 0x98BADCFE, h3 = 0x10325476, h4 = 0xC3D2E1F0;
        var msg = Pad(data, bigEndianLength: true);
        var w = new uint[80];
        for (int off = 0; off < msg.Length; off += 64)
        {
            for (int i = 0; i < 16; i++) w[i] = BinaryPrimitives.ReadUInt32BigEndian(msg.AsSpan(off + i * 4));
            for (int i = 16; i < 80; i++) w[i] = BitOperations.RotateLeft(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1);
            uint a = h0, b = h1, c = h2, d = h3, e = h4;
            for (int i = 0; i < 80; i++)
            {
                uint f, k;
                if (i < 20) { f = (b & c) | (~b & d); k = 0x5A827999; }
                else if (i < 40) { f = b ^ c ^ d; k = 0x6ED9EBA1; }
                else if (i < 60) { f = (b & c) | (b & d) | (c & d); k = 0x8F1BBCDC; }
                else { f = b ^ c ^ d; k = 0xCA62C1D6; }
                uint t = BitOperations.RotateLeft(a, 5) + f + e + k + w[i];
                e = d; d = c; c = BitOperations.RotateLeft(b, 30); b = a; a = t;
            }
            h0 += a; h1 += b; h2 += c; h3 += d; h4 += e;
        }
        var outp = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(0), h0);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(4), h1);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(8), h2);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(12), h3);
        BinaryPrimitives.WriteUInt32BigEndian(outp.AsSpan(16), h4);
        return outp;
    }

    /// <summary>Merkle-Damgard padding: 0x80, zeros to 56 mod 64, then the bit length (64-bit, LE for MD5, BE for SHA-1).</summary>
    private static byte[] Pad(byte[] data, bool bigEndianLength)
    {
        long len = data.Length;
        int padded = (int)((len + 9 + 63) / 64 * 64);
        var msg = new byte[padded];
        data.CopyTo(msg, 0);
        msg[len] = 0x80;
        ulong bits = (ulong)len * 8;
        if (bigEndianLength) BinaryPrimitives.WriteUInt64BigEndian(msg.AsSpan(padded - 8), bits);
        else BinaryPrimitives.WriteUInt64LittleEndian(msg.AsSpan(padded - 8), bits);
        return msg;
    }
}
