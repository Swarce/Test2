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

    /// <summary>Already-encoded fields, appended as they are (a passed-through message body).</summary>
    public void Raw(byte[] encoded) => _b.AddRange(encoded);

    /// <summary>A varint field written only when non-zero (proto3 omits defaults; canonical output).</summary>
    public void OptVarint(int field, ulong value) { if (value != 0) VarintField(field, value); }

    /// <summary>An int32 field written only when non-zero; a negative value is the 10-byte sign-extended varint.</summary>
    public void OptInt32(int field, int value) { if (value != 0) VarintField(field, unchecked((ulong)(long)value)); }

    /// <summary>A bool field written only when true.</summary>
    public void OptBool(int field, bool value) { if (value) VarintField(field, 1); }

    /// <summary>A UTF-8 string field written only when non-empty.</summary>
    public void OptString(int field, string? value)
    {
        if (!string.IsNullOrEmpty(value)) LenField(field, System.Text.Encoding.UTF8.GetBytes(value));
    }

    /// <summary>A float field (wire type 5, 4 bytes little-endian) written only when non-zero.</summary>
    public void OptFloat(int field, float value)
    {
        if (value == 0f) return;
        Tag(field, 5);
        uint bits = BitConverter.SingleToUInt32Bits(value);
        for (int i = 0; i < 4; i++) _b.Add((byte)(bits >> (8 * i)));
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
