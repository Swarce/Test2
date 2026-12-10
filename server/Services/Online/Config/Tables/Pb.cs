using System.Text;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Config;

/// <summary>
/// One decoded protobuf message, schema-free, for the config decoders: every field as (number, wire type, varint,
/// bytes). Accessors return the LAST occurrence of a scalar field (protobuf merge rule) and a default when absent.
/// Built on <see cref="ProtoReader"/>, so malformed bytes throw <see cref="FormatException"/>, which
/// <see cref="GameConfig"/> turns into one warning and an empty table.
/// </summary>
internal sealed class Pb
{
    private readonly List<(int F, int W, ulong V, byte[]? B)> _fields = [];

    public Pb(byte[] message)
    {
        var r = new ProtoReader(message);
        while (r.ReadTag(out var f, out var w))
        {
            switch (w)
            {
                case 0: _fields.Add((f, w, r.Varint(), null)); break;
                case 2: _fields.Add((f, w, 0, r.Bytes())); break;
                case 5: _fields.Add((f, w, r.Fixed32(), null)); break;
                default: r.Skip(w); break;               // fixed64: no config field the server reads uses it
            }
        }
    }

    private (int F, int W, ulong V, byte[]? B)? Last(int field, int wire)
    {
        for (var i = _fields.Count - 1; i >= 0; i--)
            if (_fields[i].F == field && _fields[i].W == wire) return _fields[i];
        return null;
    }

    public uint U32(int field) => (uint)(Last(field, 0)?.V ?? 0);
    public int I32(int field) => (int)(Last(field, 0)?.V ?? 0);
    public bool Bool(int field) => (Last(field, 0)?.V ?? 0) != 0;
    public float F32(int field) => BitConverter.UInt32BitsToSingle((uint)(Last(field, 5)?.V ?? 0));
    public string Str(int field) => Last(field, 2)?.B is { } b ? Encoding.UTF8.GetString(b) : "";
    public byte[] Msg(int field) => Last(field, 2)?.B ?? [];

    /// <summary>Every length-delimited occurrence of a field (repeated messages, map entries).</summary>
    public IEnumerable<byte[]> All(int field)
    {
        foreach (var x in _fields) if (x.F == field && x.W == 2) yield return x.B!;
    }

    /// <summary>The entries of a <c>map&lt;uint32, Message&gt;</c> at <paramref name="field"/> (entry: key 1, value 2).</summary>
    public IEnumerable<(uint Key, Pb Value)> MapU32(int field)
    {
        foreach (var e in All(field))
        {
            var entry = new Pb(e);
            yield return (entry.U32(1), new Pb(entry.Msg(2)));
        }
    }

    /// <summary>The entries of a <c>map&lt;string, Message&gt;</c> at <paramref name="field"/>.</summary>
    public IEnumerable<(string Key, Pb Value)> MapStr(int field)
    {
        foreach (var e in All(field))
        {
            var entry = new Pb(e);
            yield return (entry.Str(1), new Pb(entry.Msg(2)));
        }
    }

    /// <summary>A RewardList sub-message at <paramref name="field"/> (empty when absent).</summary>
    public List<Reward> RewardList(int field) => Last(field, 2)?.B is { } b ? Online.Rewards.RewardList.Decode(b) : [];

    /// <summary>Repeated Reward messages at <paramref name="field"/>.</summary>
    public List<Reward> Rewards(int field) => All(field).Select(Reward.Decode).ToList();
}
