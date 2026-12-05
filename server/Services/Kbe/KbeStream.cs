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

    /// <summary>ASCII string with a trailing NUL, as the client's readString expects.</summary>
    public void Str(string v) { _b.AddRange(Encoding.ASCII.GetBytes(v)); _b.Add(0); }

    /// <summary>uint32 length then raw bytes, as the client's readBlob expects.</summary>
    public void Blob(byte[] v) { U32((uint)v.Length); _b.AddRange(v); }
    public void Raw(byte[] v) => _b.AddRange(v);
}

/// <summary>Thrown when the reader needs more bytes than are buffered (a partial frame).</summary>
public sealed class KbeShort : Exception { }

public struct KbeReader(byte[] data, int pos, int end)
{
    private readonly byte[] _d = data;
    public int Pos = pos;
    private readonly int _end = end;

    private void Need(int n) { if (Pos + n > _end) throw new KbeShort(); }

    public byte U8() { Need(1); return _d[Pos++]; }
    public sbyte I8() => (sbyte)U8();
    public ushort U16() { Need(2); ushort v = (ushort)(_d[Pos] | _d[Pos + 1] << 8); Pos += 2; return v; }
    public short I16() => (short)U16();
    public uint U32() { Need(4); uint v = (uint)(_d[Pos] | _d[Pos + 1] << 8 | _d[Pos + 2] << 16 | _d[Pos + 3] << 24); Pos += 4; return v; }
    public int I32() => (int)U32();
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
        Need((int)n);
        var buf = new byte[n];
        Array.Copy(_d, Pos, buf, 0, (int)n);
        Pos += (int)n;
        return buf;
    }
}
