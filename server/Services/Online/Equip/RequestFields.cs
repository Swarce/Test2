using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Equip;

/// <summary>
/// A parsed CommonRequest body for the inventory handlers (equip, weapons, badges): varint fields by number, repeated
/// uint32 fields (packed or not), map&lt;uint32, uint32&gt; fields and strings. <see cref="Parse"/> returns null for malformed
/// bytes, so a handler answers its refusal instead of throwing.
/// </summary>
public sealed class RequestFields
{
    private readonly List<(int Field, int Wire, ulong Varint, byte[] Bytes)> _f;

    private RequestFields(List<(int, int, ulong, byte[])> f) { _f = f; }

    public static RequestFields? Parse(byte[] body)
    {
        try { return new RequestFields(CommonCodec.ReadFields(body)); }
        catch (FormatException) { return null; }
    }

    /// <summary>The last varint of <paramref name="field"/> (0 when absent).</summary>
    public ulong V(int field)
    {
        ulong v = 0;
        foreach (var x in _f) if (x.Field == field && x.Wire == 0) v = x.Varint;
        return v;
    }

    public uint U32(int field) => (uint)V(field);
    public int I32(int field) => unchecked((int)V(field));
    public bool Bool(int field) => V(field) != 0;

    /// <summary>A string field ("" when absent).</summary>
    public string Str(int field)
    {
        string s = "";
        foreach (var x in _f) if (x.Field == field && x.Wire == 2) s = System.Text.Encoding.UTF8.GetString(x.Bytes);
        return s;
    }

    /// <summary>The raw bytes of every occurrence of a length-delimited field.</summary>
    public IEnumerable<byte[]> All(int field) => _f.Where(x => x.Field == field && x.Wire == 2).Select(x => x.Bytes);

    /// <summary>A repeated uint32 / enum field, packed or unpacked, in wire order. Throws FormatException on a malformed
    /// packed run (callers use <see cref="TryU32s"/>).</summary>
    public List<uint> U32s(int field)
    {
        var r = new List<uint>();
        foreach (var x in _f)
        {
            if (x.Field != field) continue;
            if (x.Wire == 0) r.Add((uint)x.Varint);
            else if (x.Wire == 2)
            {
                var p = new ProtoReader(x.Bytes);
                while (!p.End) r.Add((uint)p.Varint());
            }
        }
        return r;
    }

    public List<uint>? TryU32s(int field)
    {
        try { return U32s(field); }
        catch (FormatException) { return null; }
    }

    /// <summary>A map&lt;uint32, uint32&gt; field (entries {1 key, 2 value}); a repeated key keeps the last value. Null when an
    /// entry is malformed.</summary>
    public Dictionary<uint, uint>? U32Map(int field)
    {
        var m = new Dictionary<uint, uint>();
        try
        {
            foreach (var e in All(field))
            {
                uint k = 0, v = 0;
                var p = new ProtoReader(e);
                while (p.ReadTag(out int f, out int w))
                {
                    if (f == 1 && w == 0) k = (uint)p.Varint();
                    else if (f == 2 && w == 0) v = (uint)p.Varint();
                    else p.Skip(w);
                }
                m[k] = v;
            }
        }
        catch (FormatException) { return null; }
        return m;
    }

    /// <summary>The repeated EquippedItem{1 id, 2 isSystem} messages of a field, in order. Null when malformed.</summary>
    public List<(uint Id, bool IsSystem)>? EquippedItems(int field)
    {
        var r = new List<(uint, bool)>();
        try
        {
            foreach (var e in All(field))
            {
                uint id = 0; bool sys = false;
                var p = new ProtoReader(e);
                while (p.ReadTag(out int f, out int w))
                {
                    if (f == 1 && w == 0) id = (uint)p.Varint();
                    else if (f == 2 && w == 0) sys = p.Varint() != 0;
                    else p.Skip(w);
                }
                r.Add((id, sys));
            }
        }
        catch (FormatException) { return null; }
        return r;
    }
}
