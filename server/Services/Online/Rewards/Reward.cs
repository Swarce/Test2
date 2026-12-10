using Cnr.Services.Kbe;

namespace Cnr.Services.Online.Rewards;

/// <summary>
/// One <c>riovox.protocol.common.client.Reward</c>: {1 type PropsType, 2 num, 3 itemId, 4 limit, 5 level, 6 cut float,
/// 7 extraData bytes, 8 fixedLimit bool} (field numbers from the client's descriptor). A POCO so mail attachments can
/// be persisted as JSON.
/// </summary>
public sealed class Reward
{
    public uint Type { get; set; }
    public uint Num { get; set; }
    public uint ItemId { get; set; }
    public uint Limit { get; set; }
    public uint Level { get; set; }
    public float Cut { get; set; }
    public byte[]? ExtraData { get; set; }
    public bool FixedLimit { get; set; }

    public Reward() { }
    public Reward(uint type, uint num, uint itemId = 0, uint level = 0) { Type = type; Num = num; ItemId = itemId; Level = level; }

    public Reward Copy() => new()
    {
        Type = Type, Num = Num, ItemId = ItemId, Limit = Limit, Level = Level, Cut = Cut,
        ExtraData = ExtraData == null ? null : [.. ExtraData], FixedLimit = FixedLimit,
    };

    /// <summary>The Reward message bytes (canonical: defaults omitted, ascending fields).</summary>
    public byte[] Encode()
    {
        var w = new ProtoWriter();
        w.OptVarint(1, Type);
        w.OptVarint(2, Num);
        w.OptVarint(3, ItemId);
        w.OptVarint(4, Limit);
        w.OptVarint(5, Level);
        w.OptFloat(6, Cut);
        if (ExtraData is { Length: > 0 }) w.LenField(7, ExtraData);
        w.OptBool(8, FixedLimit);
        return w.ToArray();
    }

    /// <summary>Parse one Reward message (unknown fields skipped). Throws FormatException on malformed bytes.</summary>
    public static Reward Decode(byte[] b)
    {
        var r = new Reward();
        var pr = new ProtoReader(b);
        while (pr.ReadTag(out int f, out int wire))
        {
            switch (f, wire)
            {
                case (1, 0): r.Type = (uint)pr.Varint(); break;
                case (2, 0): r.Num = (uint)pr.Varint(); break;
                case (3, 0): r.ItemId = (uint)pr.Varint(); break;
                case (4, 0): r.Limit = (uint)pr.Varint(); break;
                case (5, 0): r.Level = (uint)pr.Varint(); break;
                case (6, 5): r.Cut = FiniteOrZero(BitConverter.UInt32BitsToSingle(pr.Fixed32())); break; // NaN/Inf never persisted (PERSIST-1)
                case (7, 2): r.ExtraData = pr.Bytes(); break;
                case (8, 0): r.FixedLimit = pr.Varint() != 0; break;
                default: pr.Skip(wire); break;
            }
        }
        return r;
    }

    /// <summary><paramref name="v"/>, or 0 when it is NaN or infinite (the account JSON must never hold one).</summary>
    public static float FiniteOrZero(float v) => float.IsFinite(v) ? v : 0f;

    public override string ToString() => $"{{type {Type}, num {Num}{(ItemId != 0 ? $", item {ItemId}" : "")}{(Level != 0 ? $", lv {Level}" : "")}}}";
}

/// <summary>RewardList{1 repeated Reward} encode/decode.</summary>
public static class RewardList
{
    /// <summary>The RewardList message bytes (empty for no rewards).</summary>
    public static byte[] Encode(IEnumerable<Reward> rewards)
    {
        var w = new ProtoWriter();
        foreach (var r in rewards) w.LenField(1, r.Encode());
        return w.ToArray();
    }

    /// <summary>Parse a RewardList; throws FormatException on malformed bytes.</summary>
    public static List<Reward> Decode(byte[] b)
    {
        var list = new List<Reward>();
        var pr = new ProtoReader(b);
        while (pr.ReadTag(out int f, out int wire))
        {
            if (f == 1 && wire == 2) list.Add(Reward.Decode(pr.Bytes()));
            else pr.Skip(wire);
        }
        return list;
    }
}
