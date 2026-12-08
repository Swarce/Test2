using System.Text;

namespace Cnr.Services.Kbe;

/// <summary>
/// KBEngine wire primitives, matching the Unity client's <c>MemoryStream</c>/<c>Bundle</c> exactly:
/// little-endian integers, ASCII strings terminated by a NUL byte, and blobs prefixed with a uint32 length.
/// See docs/research/04-kbengine.md. Reader throws <see cref="KbeShort"/> when more bytes are needed.
/// </summary>
public sealed class KbeWriter
{
    private readonly List<byte> _b = new(64);
    public int Length => _b.Count;
    public byte[] ToArray() => _b.ToArray();

    public void U8(byte v) => _b.Add(v);
    public void I8(sbyte v) => _b.Add((byte)v);
    public void U16(ushort v) { _b.Add((byte)(v & 0xff)); _b.Add((byte)(v >> 8 & 0xff)); }
    public void I16(short v) => U16((ushort)v);
    public void U32(uint v) { for (int i = 0; i < 4; i++) _b.Add((byte)(v >> i * 8 & 0xff)); }
    public void I32(int v) => U32((uint)v);
    public void U64(ulong v) { for (int i = 0; i < 8; i++) _b.Add((byte)(v >> i * 8 & 0xff)); }

    public void Float(float v) => Raw(BitConverter.GetBytes(v));   // 4 bytes LE, as readFloat expects
    public void Double(double v) => Raw(BitConverter.GetBytes(v)); // 8 bytes LE, as readDouble expects
    public void Vector2(float x, float y) { Float(x); Float(y); }
    public void Vector3(float x, float y, float z) { Float(x); Float(y); Float(z); }
    public void Vector4(float x, float y, float z, float w) { Float(x); Float(y); Float(z); Float(w); }

    /// <summary>A KBEngine UNICODE value: uint32 byte-length then UTF-8 bytes, as the client's readUnicode expects.</summary>
    public void Unicode(string v) => Blob(Encoding.UTF8.GetBytes(v));

    /// <summary>ASCII string with a trailing NUL, as the client's readString expects.</summary>
    public void Str(string v) { _b.AddRange(Encoding.ASCII.GetBytes(v)); _b.Add(0); }

    /// <summary>uint32 length then raw bytes, as the client's readBlob expects.</summary>
    public void Blob(byte[] v) { U32((uint)v.Length); _b.AddRange(v); }
    public void Raw(byte[] v) => _b.AddRange(v);

    /// <summary>A KBEngine UINT32_LIST: uint32 count then that many uint32s (the client's ARRAY&lt;UINT32&gt; read).</summary>
    public void U32List(IReadOnlyList<uint> xs) { U32((uint)xs.Count); foreach (var x in xs) U32(x); }

    /// <summary>A KBEngine BLOB_LIST: uint32 count then that many blobs.</summary>
    public void BlobList(IReadOnlyList<byte[]> xs) { U32((uint)xs.Count); foreach (var x in xs) Blob(x); }
}

/// <summary>Thrown when the reader needs more bytes than are buffered (a partial frame).</summary>
public sealed class KbeShort : Exception { }

public struct KbeReader(byte[] data, int pos, int end)
{
    private readonly byte[] _d = data;
    public int Pos = pos;
    public readonly int End = end;

    private void Need(int n) { if (Pos + n > End) throw new KbeShort(); }

    public byte U8() { Need(1); return _d[Pos++]; }
    public sbyte I8() => (sbyte)U8();
    public ushort U16() { Need(2); ushort v = (ushort)(_d[Pos] | _d[Pos + 1] << 8); Pos += 2; return v; }
    public short I16() => (short)U16();
    public uint U32() { Need(4); uint v = (uint)(_d[Pos] | _d[Pos + 1] << 8 | _d[Pos + 2] << 16 | _d[Pos + 3] << 24); Pos += 4; return v; }
    public int I32() => (int)U32();
    public float Float() { Need(4); float v = BitConverter.ToSingle(_d, Pos); Pos += 4; return v; }
    public double Double() { Need(8); double v = BitConverter.ToDouble(_d, Pos); Pos += 8; return v; }
    public ulong U64() { Need(8); ulong v = 0; for (int i = 0; i < 8; i++) v |= (ulong)_d[Pos + i] << i * 8; Pos += 8; return v; }

    public string Str()
    {
        int start = Pos;
        while (true) { Need(1); if (_d[Pos++] == 0) break; }
        return Encoding.ASCII.GetString(_d, start, Pos - start - 1);
    }

    public byte[] Blob()
    {
        uint n = U32();
        // Compare unsigned: a length above int.MaxValue must not wrap negative and slip past Need.
        if (n > (uint)(End - Pos)) throw new KbeShort();
        var buf = new byte[n];
        Array.Copy(_d, Pos, buf, 0, (int)n);
        Pos += (int)n;
        return buf;
    }

    private static readonly UTF8Encoding Utf8Lenient = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <summary>
    /// A KBEngine UNICODE value: uint32 byte length then that many UTF-8 bytes, no NUL (the client's writeUnicode).
    /// The reader always holds one whole frame, so a length that runs past it is a malformed body, not a partial
    /// one: it throws <see cref="FormatException"/>, which the dispatcher logs and ignores. Invalid UTF-8 decodes to
    /// U+FFFD instead of throwing.
    /// </summary>
    public string Unicode()
    {
        uint n = U32();
        if (n > (uint)(End - Pos)) throw new FormatException($"UNICODE length {n} runs past the frame ({End - Pos} bytes left)");
        var v = Utf8Lenient.GetString(_d, Pos, (int)n);
        Pos += (int)n;
        return v;
    }

    /// <summary>A KBEngine UINT32_LIST: uint32 count then that many uint32s.</summary>
    public uint[] U32List()
    {
        uint n = U32();
        if (n > (uint)(End - Pos) / 4) throw new KbeShort(); // never allocate more than the frame can hold
        var a = new uint[n];
        for (int i = 0; i < n; i++) a[i] = U32();
        return a;
    }
}
