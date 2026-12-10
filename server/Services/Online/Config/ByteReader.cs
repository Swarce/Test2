using System.Buffers.Binary;
using System.Text;

namespace Cnr.Services.Online.Config;

/// <summary>Bounds-checked reader over a byte array with switchable endianness (UnityFS headers are big-endian,
/// SerializedFile objects usually little-endian). Every out-of-range read throws <see cref="InvalidDataException"/>.</summary>
internal sealed class ByteReader(byte[] data, int start = 0, int length = -1, bool bigEndian = false)
{
    private readonly int _end = length < 0 ? data.Length : checked(start + length);
    public byte[] Data { get; } = data;
    public int Start { get; } = start;
    public int Position { get; set; } = start;
    public bool BigEndian { get; set; } = bigEndian;
    public int Remaining => _end - Position;

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || n > _end - Position) throw new InvalidDataException($"read of {n} bytes past the end at 0x{Position:x}");
        var s = Data.AsSpan(Position, n);
        Position += n;
        return s;
    }

    public byte U8() => Take(1)[0];
    public bool Bool() => Take(1)[0] != 0;
    public short I16() { var s = Take(2); return BigEndian ? BinaryPrimitives.ReadInt16BigEndian(s) : BinaryPrimitives.ReadInt16LittleEndian(s); }
    public ushort U16() { var s = Take(2); return BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s); }
    public int I32() { var s = Take(4); return BigEndian ? BinaryPrimitives.ReadInt32BigEndian(s) : BinaryPrimitives.ReadInt32LittleEndian(s); }
    public uint U32() { var s = Take(4); return BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s); }
    public long I64() { var s = Take(8); return BigEndian ? BinaryPrimitives.ReadInt64BigEndian(s) : BinaryPrimitives.ReadInt64LittleEndian(s); }
    public byte[] Bytes(int n) => Take(n).ToArray();
    public ReadOnlySpan<byte> Span(int n) => Take(n);
    public void Skip(int n) => Take(n);

    /// <summary>A count read as int32 and checked against a sane upper bound.</summary>
    public int Count(int max, string what)
    {
        var n = I32();
        if (n < 0 || n > max) throw new InvalidDataException($"bad {what} count {n}");
        return n;
    }

    /// <summary>Zero-terminated UTF-8 string.</summary>
    public string CString()
    {
        var span = Data.AsSpan(Position, _end - Position);
        var z = span.IndexOf((byte)0);
        if (z < 0) throw new InvalidDataException($"unterminated string at 0x{Position:x}");
        var s = Encoding.UTF8.GetString(span[..z]);
        Position += z + 1;
        return s;
    }

    /// <summary>Aligns the position to a multiple of <paramref name="n"/> relative to <see cref="Start"/>.</summary>
    public void Align(int n)
    {
        var pad = (n - (Position - Start) % n) % n;
        if (pad > _end - Position) throw new InvalidDataException("alignment past the end");
        Position += pad;
    }
}
