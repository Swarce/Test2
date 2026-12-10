namespace Cnr.Services.Kbe;

/// <summary>
/// Minimal protobuf (proto3) wire-format reader — the counterpart to <see cref="ProtoWriter"/>. Enough to parse
/// the <c>CommonRequest</c> / <c>google.protobuf.Any</c> / <c>EquipWeaponRequest</c> the client sends for an
/// equip (base method <c>reqCommonRequest</c>, utype 126): varint, length-delimited (string/bytes/sub-message),
/// and skip-unknown. No groups (deprecated, unused here). Throws <see cref="FormatException"/> on a truncated or
/// malformed body so the caller can log-and-ignore, exactly like a short KBE frame.
/// </summary>
public sealed class ProtoReader
{
    private readonly byte[] _b;
    private int _p;
    private readonly int _end;

    public ProtoReader(byte[] b) : this(b, 0, b.Length) { }
    public ProtoReader(byte[] b, int off, int end) { _b = b; _p = off; _end = end; }

    public bool End => _p >= _end;

    /// <summary>Base-128 varint (LEB128), unsigned.</summary>
    public ulong Varint()
    {
        ulong v = 0; int shift = 0;
        while (true)
        {
            if (_p >= _end) throw new FormatException("protobuf varint truncated");
            byte x = _b[_p++];
            v |= (ulong)(x & 0x7f) << shift;
            if ((x & 0x80) == 0) return v;
            shift += 7;
            if (shift > 63) throw new FormatException("protobuf varint too long");
        }
    }

    /// <summary>Read the next field tag. Returns false at end-of-message; otherwise sets field number and wire type.</summary>
    public bool ReadTag(out int field, out int wire)
    {
        if (End) { field = 0; wire = 0; return false; }
        ulong t = Varint();
        field = (int)(t >> 3);
        wire = (int)(t & 7);
        return true;
    }

    /// <summary>A length-delimited value (wire type 2): string/bytes/sub-message bytes.</summary>
    public byte[] Bytes()
    {
        long len = (long)Varint();
        if (len < 0 || len > _end - _p) throw new FormatException("protobuf length-delimited truncated"); // no _p + len: it can wrap
        var r = new byte[len];
        Array.Copy(_b, _p, r, 0, (int)len);
        _p += (int)len;
        return r;
    }

    /// <summary>A 32-bit little-endian value (wire type 5: fixed32 / float).</summary>
    public uint Fixed32()
    {
        if (_p + 4 > _end) throw new FormatException("protobuf fixed32 truncated");
        uint v = (uint)(_b[_p] | _b[_p + 1] << 8 | _b[_p + 2] << 16 | _b[_p + 3] << 24);
        _p += 4;
        return v;
    }

    public string Str() => System.Text.Encoding.UTF8.GetString(Bytes());

    /// <summary>Skip a field of the given wire type (unknown/unused fields).</summary>
    public void Skip(int wire)
    {
        switch (wire)
        {
            case 0: Varint(); break;                                  // varint
            case 1: _p += 8; break;                                   // 64-bit
            case 2:                                                   // length-delimited
            {
                long len = (long)Varint();
                if (len < 0 || len > _end - _p) throw new FormatException("protobuf skip length out of range");
                _p += (int)len;
                break;
            }
            case 5: _p += 4; break;                                   // 32-bit
            default: throw new FormatException($"protobuf unknown wire type {wire}");
        }
        if (_p > _end) throw new FormatException("protobuf skip past end");
    }
}
