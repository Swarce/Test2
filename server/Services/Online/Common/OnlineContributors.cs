using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Common;

/// <summary>
/// A feature's contribution to the login AvatarData (onConnectInitSuccessNew datas). Contributors write only fields
/// that are non-default for this account, so an account that never touched a feature keeps today's bytes. Fields are
/// merged into the base message in ascending field order (canonical protobuf), see <see cref="AvatarDataMerge"/>.
/// </summary>
public interface IAvatarDataContributor
{
    void Contribute(LocalAccount a, AvatarDataParts parts);
}

/// <summary>A feature's contribution to the login LoginExtraData (alias 23's extra BLOB); same rules.</summary>
public interface ILoginExtraContributor
{
    void Contribute(LocalAccount a, LoginContext ctx, FieldChunks fields);
}

/// <summary>What a login-time contributor may read besides the account.</summary>
public sealed record LoginContext(ulong Now, GameConfig Config, OnlineSettings Settings)
{
    public static LoginContext Default(ulong now = 0) => new(now, GameConfig.Empty, new OnlineSettings());
}

/// <summary>
/// The registration lists of the login contributors. Each feature step appends ONE line here (the only shared edit),
/// so feature folders never edit each other's files.
/// </summary>
public static class OnlineContributors
{
    /// <summary>AvatarData contributors, in registration order (field order is fixed by the merge, not by this order).</summary>
    public static readonly List<IAvatarDataContributor> All =
    [
        new Rewards.RewardStateContributor(),
        new Equip.EquipContributor(),
        new Equip.OwnershipSeedContributor(),
        new Weapons.WeaponContributor(),
        new Single.SingleModeContributor(),
        new BattlePass.GrowthFundContributor(),
        new Homeland.HomelandContributor(),
    ];

    /// <summary>LoginExtraData contributors.</summary>
    public static readonly List<ILoginExtraContributor> LoginExtra =
    [
        new Benefit.BenefitLoginContributor(),
        new Events.SpecialOfferLoginContributor(),
        new Events.EventLoginContributor(),
        new BattlePass.BattlePassLoginContributor(),
    ];
}

/// <summary>
/// Raw protobuf field occurrences ("chunks": tag + value bytes) of one message, tagged with their field number, so
/// contributions can be merged into a base message in ascending field order. Several chunks may share a field number
/// (map entries, repeated fields); their relative order is kept.
/// </summary>
public sealed class FieldChunks
{
    private readonly List<(int Field, byte[] Raw)> _chunks = [];

    public int Count => _chunks.Count;
    public IReadOnlyList<(int Field, byte[] Raw)> Items => _chunks;
    public bool Has(int field) => _chunks.Any(c => c.Field == field);

    /// <summary>Write anything for <paramref name="field"/> through a fresh writer (it may emit several occurrences of the
    /// field, e.g. map entries); nothing is recorded when the writer stays empty.</summary>
    public void Write(int field, Action<ProtoWriter> write)
    {
        var w = new ProtoWriter();
        write(w);
        if (w.Length > 0) _chunks.Add((field, w.ToArray()));
    }

    public void Varint(int field, ulong value) => Write(field, w => w.VarintField(field, value));
    public void OptVarint(int field, ulong value) { if (value != 0) Varint(field, value); }
    public void Len(int field, byte[] data) => Write(field, w => w.LenField(field, data));
    public void Packed(int field, IReadOnlyList<uint> ids) => Write(field, w => w.PackedUInt32(field, ids));

    /// <summary>Drop every chunk of <paramref name="field"/> (used to replace a base field, e.g. EquippedData.skins).</summary>
    public void Remove(int field) => _chunks.RemoveAll(c => c.Field == field);

    internal void AddRaw(int field, byte[] raw) => _chunks.Add((field, raw));

    /// <summary>All chunks, stable-sorted by field number, concatenated.</summary>
    public byte[] ToArray()
    {
        var sorted = _chunks.Select((c, i) => (c, i)).OrderBy(x => x.c.Field).ThenBy(x => x.i);
        var outp = new List<byte>();
        foreach (var (c, _) in sorted) outp.AddRange(c.Raw);
        return outp.ToArray();
    }

    /// <summary>Split a serialized message into its field chunks (wire types 0, 1, 2, 5). Throws FormatException on
    /// malformed bytes.</summary>
    public static FieldChunks Split(byte[] msg)
    {
        var fc = new FieldChunks();
        int p = 0;
        while (p < msg.Length)
        {
            int start = p;
            ulong tag = ReadVarint(msg, ref p);
            int field = (int)(tag >> 3), wire = (int)(tag & 7);
            switch (wire)
            {
                case 0: ReadVarint(msg, ref p); break;
                case 1: p += 8; break;
                case 2:
                {
                    ulong len = ReadVarint(msg, ref p);
                    if (len > (ulong)(msg.Length - p)) throw new FormatException("chunk length out of range");
                    p += (int)len;
                    break;
                }
                case 5: p += 4; break;
                default: throw new FormatException($"unsupported wire type {wire}");
            }
            if (p > msg.Length) throw new FormatException("chunk past end");
            fc._chunks.Add((field, msg[start..p]));
        }
        return fc;
    }

    /// <summary>The value bytes of a length-delimited chunk (its tag and length stripped).</summary>
    public static byte[] Payload(byte[] raw)
    {
        int p = 0;
        ReadVarint(raw, ref p);
        ulong len = ReadVarint(raw, ref p);
        return raw[p..(p + (int)len)];
    }

    private static ulong ReadVarint(byte[] b, ref int p)
    {
        ulong v = 0; int shift = 0;
        while (true)
        {
            if (p >= b.Length) throw new FormatException("varint truncated");
            byte x = b[p++];
            v |= (ulong)(x & 0x7f) << shift;
            if ((x & 0x80) == 0) return v;
            shift += 7;
            if (shift > 63) throw new FormatException("varint too long");
        }
    }
}

/// <summary>
/// The contributions to one login AvatarData: top-level fields, AvatarPropsData (field 3) fields, EquippedData (field 6)
/// fields, an optional replacement of EquippedData.skins (3), and per-weapon WeaponExtraData fields (inside the
/// systemWeapons map value of an owned weapon).
/// </summary>
public sealed class AvatarDataParts(LoginContext ctx)
{
    public LoginContext Context { get; } = ctx;
    public FieldChunks Top { get; } = new();
    public FieldChunks Props { get; } = new();
    public FieldChunks Equipped { get; } = new();
    /// <summary>EquippedList bytes that replace the always-empty EquippedData.skins (field 3); null keeps it.</summary>
    public byte[]? EquippedSkins { get; set; }
    public Dictionary<uint, FieldChunks> WeaponExtra { get; } = new();

    public FieldChunks Weapon(uint weaponId)
    {
        if (!WeaponExtra.TryGetValue(weaponId, out var fc)) WeaponExtra[weaponId] = fc = new FieldChunks();
        return fc;
    }

    /// <summary>Append everything <paramref name="other"/> holds (used to merge one contributor's isolated parts).</summary>
    public void MergeFrom(AvatarDataParts other)
    {
        foreach (var (f, r) in other.Top.Items) Top.AddRaw(f, r);
        foreach (var (f, r) in other.Props.Items) Props.AddRaw(f, r);
        foreach (var (f, r) in other.Equipped.Items) Equipped.AddRaw(f, r);
        if (other.EquippedSkins != null) EquippedSkins = other.EquippedSkins;
        foreach (var (id, fc) in other.WeaponExtra)
        {
            if (fc.Count == 0) continue;
            var dst = Weapon(id);
            foreach (var (f, r) in fc.Items) dst.AddRaw(f, r);
        }
    }

    public bool IsEmpty => Top.Count == 0 && Props.Count == 0 && Equipped.Count == 0 && EquippedSkins == null && WeaponExtra.Values.All(w => w.Count == 0);
}

/// <summary>Merges contributions into a base AvatarData / LoginExtraData. With no contribution the base bytes are
/// returned unchanged.</summary>
public static class AvatarDataMerge
{
    public const int FSystemWeapons = 1, FProps = 3, FEquippeds = 6;

    public static byte[] Merge(byte[] baseMsg, AvatarDataParts parts)
    {
        if (parts.IsEmpty) return baseMsg;
        var top = FieldChunks.Split(baseMsg);
        var merged = new FieldChunks();
        bool propsSeen = false, equippedSeen = false;
        foreach (var (field, raw) in top.Items)
        {
            if (field == FProps && (parts.Props.Count > 0))
            {
                propsSeen = true;
                merged.Len(FProps, MergeMessage(FieldChunks.Payload(raw), parts.Props, null));
            }
            else if (field == FEquippeds && (parts.Equipped.Count > 0 || parts.EquippedSkins != null))
            {
                equippedSeen = true;
                merged.Len(FEquippeds, MergeMessage(FieldChunks.Payload(raw), parts.Equipped, parts.EquippedSkins));
            }
            else if (field == FSystemWeapons && parts.WeaponExtra.Count > 0)
                merged.AddRaw(field, MergeWeaponEntry(raw, parts));
            else merged.AddRaw(field, raw);
        }
        if (!propsSeen && parts.Props.Count > 0) merged.Len(FProps, parts.Props.ToArray());
        if (!equippedSeen && (parts.Equipped.Count > 0 || parts.EquippedSkins != null))
            merged.Len(FEquippeds, MergeMessage([], parts.Equipped, parts.EquippedSkins));
        foreach (var (field, raw) in parts.Top.Items) merged.AddRaw(field, raw);
        return merged.ToArray();
    }

    /// <summary>LoginExtraData: the base (clientRecord) plus the contributed fields, ascending.</summary>
    public static byte[] MergeFields(byte[] baseMsg, FieldChunks extra)
    {
        if (extra.Count == 0) return baseMsg;
        var merged = FieldChunks.Split(baseMsg);
        foreach (var (field, raw) in extra.Items) merged.AddRaw(field, raw);
        return merged.ToArray();
    }

    private static byte[] MergeMessage(byte[] inner, FieldChunks add, byte[]? skinsOverride)
    {
        var fc = FieldChunks.Split(inner);
        if (skinsOverride != null) { fc.Remove(3); fc.Len(3, skinsOverride); }
        foreach (var (field, raw) in add.Items) fc.AddRaw(field, raw);
        return fc.ToArray();
    }

    // systemWeapons entry {1 key, 2 value WeaponExtraData}: merge the contributed WeaponExtraData fields into the value.
    private static byte[] MergeWeaponEntry(byte[] raw, AvatarDataParts parts)
    {
        var entry = FieldChunks.Split(FieldChunks.Payload(raw));
        uint key = 0;
        foreach (var (f, r) in entry.Items)
            if (f == 1) { var pr = new ProtoReader(r); pr.ReadTag(out _, out _); key = (uint)pr.Varint(); }
        if (!parts.WeaponExtra.TryGetValue(key, out var add) || add.Count == 0) return raw;
        var outEntry = new FieldChunks();
        foreach (var (f, r) in entry.Items)
        {
            if (f == 2) outEntry.Len(2, MergeMessage(FieldChunks.Payload(r), add, null));
            else outEntry.AddRaw(f, r);
        }
        var w = new ProtoWriter();
        w.LenField(FSystemWeapons, outEntry.ToArray());
        return w.ToArray();
    }
}
