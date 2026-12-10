using Cnr.Services.Kbe;

namespace Cnr.WorkshopArchive.Official;

/// <summary>One field as read off the wire: varint (wire 0) or length-delimited (wire 2).</summary>
internal readonly record struct Field(int Number, int Wire, ulong Varint, byte[]? Bytes);

/// <summary>
/// Strict protobuf field reading on top of the server's <see cref="ProtoReader"/>: only varint and
/// length-delimited fields are accepted (none of the messages the tool sends or reads has another wire type in the
/// fields it uses; unknown wire types in answers are skipped by the lenient path). Throws
/// <see cref="FormatException"/> on anything malformed.
/// </summary>
internal static class StrictProto
{
    /// <summary>Read every field; refuses wire types other than 0 and 2 (the gate's view of outbound bodies).</summary>
    public static List<Field> ReadStrict(byte[] b)
    {
        var r = new ProtoReader(b);
        var list = new List<Field>();
        while (r.ReadTag(out int f, out int w))
        {
            if (f <= 0) throw new FormatException("protobuf field number 0");
            if (w == 0) list.Add(new Field(f, 0, r.Varint(), null));
            else if (w == 2) list.Add(new Field(f, 2, 0, r.Bytes()));
            else throw new FormatException($"wire type {w} not allowed (field {f})");
        }
        return list;
    }

    /// <summary>Read fields leniently (answers): varint and length-delimited are returned, the rest is skipped.</summary>
    public static List<Field> ReadLenient(byte[] b)
    {
        var r = new ProtoReader(b);
        var list = new List<Field>();
        while (r.ReadTag(out int f, out int w))
        {
            if (w == 0) list.Add(new Field(f, 0, r.Varint(), null));
            else if (w == 2) list.Add(new Field(f, 2, 0, r.Bytes()));
            else r.Skip(w);
        }
        return list;
    }

    /// <summary>The values of a packed repeated varint field (proto3 default), or of unpacked occurrences.</summary>
    public static List<ulong> Varints(IEnumerable<Field> fields, int number)
    {
        var res = new List<ulong>();
        foreach (var f in fields)
        {
            if (f.Number != number) continue;
            if (f.Wire == 0) res.Add(f.Varint);
            else if (f.Bytes != null)
            {
                var r = new ProtoReader(f.Bytes);
                while (!r.End) res.Add(r.Varint());
            }
        }
        return res;
    }

    /// <summary>An int32 value from its varint form: a non-negative value, or a 10-byte sign-extended negative.</summary>
    public static bool TryInt32(ulong v, out int value)
    {
        long l = unchecked((long)v);
        if (l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
        value = 0; return false;
    }

    public static void PackedUInt64(ProtoWriter w, int field, IReadOnlyList<ulong> xs)
    {
        if (xs.Count == 0) return;
        var inner = new ProtoWriter();
        foreach (var x in xs) inner.Varint(x);
        w.LenField(field, inner.ToArray());
    }
}
