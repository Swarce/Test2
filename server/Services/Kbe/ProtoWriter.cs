namespace Cnr.Services.Kbe;

/// <summary>
/// Minimal protobuf (proto3) wire-format writer — enough to build the <c>AvatarData</c> blob the server hands
/// the client in <c>onConnectInitSuccessNew(datas)</c>. We hand-roll it (like <see cref="KbeWriter"/>) instead
/// of taking a Google.Protobuf + generated-code dependency into the NativeAOT build. Only the features the
/// inventory needs: varint scalar fields, length-delimited (sub-message / packed) fields, and packed repeated
/// uint32. Fields must be written in ascending field-number order to match canonical protobuf output (parsers
/// accept any order, but canonical output keeps the encoder test byte-exact against the reference lib).
/// </summary>
public sealed class ProtoWriter
{
    private readonly List<byte> _b = new();

    public int Length => _b.Count;
    public byte[] ToArray() => _b.ToArray();

    /// <summary>Base-128 varint (LEB128), unsigned.</summary>
    public void Varint(ulong v)
    {
        while (v >= 0x80) { _b.Add((byte)(v | 0x80)); v >>= 7; }
        _b.Add((byte)v);
    }

    private void Tag(int field, int wire) => Varint((ulong)((field << 3) | wire));

    /// <summary>A varint scalar field (wire type 0): int32/uint32/int64/uint64/bool/enum.</summary>
    public void VarintField(int field, ulong value)
    {
        Tag(field, 0);
        Varint(value);
    }

    /// <summary>A length-delimited field (wire type 2): a sub-message, string, bytes, or a packed block.</summary>
    public void LenField(int field, byte[] data)
    {
        Tag(field, 2);
        Varint((ulong)data.Length);
        _b.AddRange(data);
    }

    /// <summary>A packed repeated uint32 field (proto3 default for scalar repeated). Nothing is written when
    /// the list is empty, matching the reference encoder (an absent field and an empty packed field decode the
    /// same, and the reference omits it).</summary>
    public void PackedUInt32(int field, IReadOnlyList<uint> xs)
    {
        if (xs.Count == 0) return;
        var inner = new ProtoWriter();
        foreach (var x in xs) inner.Varint(x);
        LenField(field, inner.ToArray());
    }
}
