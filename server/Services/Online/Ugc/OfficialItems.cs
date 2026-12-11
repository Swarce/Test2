using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The id namespace of official items on the phone (design §12.1, §L.3.3): an official id <c>o</c> is shown to the client
/// as <c>2^52 + o</c> for shares, shadows and creator avatars alike (each kind has its own table on both sides).
/// Local share / shadow ids are <c>avatarId * 100000 + n</c> (about 1e12), so the ranges never meet. Ids at or above
/// 2^52 on the official side are not listed (logged; official ids are expected far below, I). The mapping is
/// stateless and stable across restarts, so local follows, ratings and copy records on official items survive.
/// Every mapped id stays below 2^53 (it survives a double conversion in the client, I).
/// </summary>
public static class OfficialIds
{
    public const ulong Base = 1UL << 52;

    public static bool IsOfficial(ulong id) => id >= Base && id < 2 * Base;

    /// <summary>The client-side id of an official id, or 0 when it cannot be mapped (0 or at/above 2^52).</summary>
    public static ulong ToLocal(ulong officialId) => officialId is 0 or >= Base ? 0 : Base + officialId;

    /// <summary>The official id behind a client-side id, or 0 when the id is not in the official range.</summary>
    public static ulong ToOfficial(ulong id) => IsOfficial(id) ? id - Base : 0;
}

/// <summary>
/// Rewrite on serve (design §12.2, §L.3.3): official ShareFileData / ShadowFileData / UserInfoData go to the client
/// with every field unchanged except the ids (mapped), <c>28 extraData.couponPrice</c> (dropped: no coupon dialog;
/// the local copy is free; extraData itself is always present, empty when nothing is left) and the local overlay of the player's own actions on that item (their rating, recommend,
/// author follow and copies). The guest never acts, so the official answer has no caller-relative state worth keeping
/// (ShareFileData / UserInfoData carry none in all.fds). The cached official bytes are never changed. A message that
/// does not parse, or an item whose id cannot be mapped, gives null (the caller skips it).
/// </summary>
public static class OfficialRewrite
{
    /// <summary>The official id and type of a ShareFileData (0, 0 when malformed).</summary>
    public static (ulong Id, uint Type, string Name) ShareKey(byte[] raw)
    {
        try
        {
            ulong id = 0; uint type = 0; string name = "";
            foreach (var f in CommonCodec.ReadFields(raw))
            {
                if (f.Field == 1 && f.Wire == 0) id = f.Varint;
                else if (f.Field == 6 && f.Wire == 0) type = (uint)f.Varint;
                else if (f.Field == 5 && f.Wire == 2) name = System.Text.Encoding.UTF8.GetString(f.Bytes);
            }
            return (id, type, name);
        }
        catch (FormatException) { return (0, 0, ""); }
    }

    /// <summary>The official id and type of a ShadowFileData (0, 0 when malformed).</summary>
    public static (ulong Id, uint Type, string Name) ShadowKey(byte[] raw)
    {
        try
        {
            ulong id = 0; uint type = 0; string name = "";
            foreach (var f in CommonCodec.ReadFields(raw))
            {
                if (f.Field == 1 && f.Wire == 0) id = f.Varint;
                else if (f.Field == 2 && f.Wire == 0) type = (uint)f.Varint;
                else if (f.Field == 10 && f.Wire == 2) name = System.Text.Encoding.UTF8.GetString(f.Bytes);
            }
            return (id, type, name);
        }
        catch (FormatException) { return (0, 0, ""); }
    }

    /// <summary>The creator's official avatar id of a ShareFileData (creator 2 → details 9 → id 1), or 0.</summary>
    public static ulong ShareCreator(byte[] raw)
    {
        try
        {
            var creator = Last(CommonCodec.ReadFields(raw), 2);
            return creator == null ? 0 : UserInfoId(creator);
        }
        catch (FormatException) { return 0; }
    }

    /// <summary>The property (field 22) of a ShareFileData or (field 9) of a ShadowFileData, or empty.</summary>
    public static byte[] Property(byte[] raw, bool shadow)
    {
        try { return Last(CommonCodec.ReadFields(raw), shadow ? 9 : 22) ?? []; }
        catch (FormatException) { return []; }
    }

    /// <summary>
    /// ShareFileData for the client: ids mapped, couponPrice dropped, extraData always present, the local overlay
    /// applied. Field 28 is ALWAYS written, also when the official item has no systemTags (live_nre, fixed in embLIVE2:
    /// four stock methods read <c>ugc.extraData.couponPrice</c> without a null check - UGCItemInfo.InitUGCData,
    /// UGCPreviewWindow.ShowDetailPanel / OnDownloadBtnClicked / RefreshUI - and an absent message is null in
    /// Google.Protobuf C#, while a zero-length one is an empty, non-null message). systemTags are kept as sent;
    /// couponPrice is never sent (a non-zero price opens the coupon purchase dialog).
    /// </summary>
    public static byte[]? Share(byte[] raw, LocalAccount? acc)
    {
        try
        {
            var fields = CommonCodec.ReadFields(raw);
            ulong id = OfficialIds.ToLocal(LastVarint(fields, 1));
            if (id == 0) return null;
            var fc = FieldChunks.Split(raw);
            var u = acc?.Online.Ugc;
            ReplaceVarint(fc, 1, id);
            if (Last(fields, 2) is { } creator && UserInfo(creator, acc) is { } mapped) { fc.Remove(2); fc.Len(2, mapped); }
            if (LastVarint(fields, 26) is var suit and not 0) { fc.Remove(26); fc.OptVarint(26, OfficialIds.ToLocal(suit)); }
            // a suit's config (23 SuitConfig{1 items rep SuitItem{1 shareId, 2 type, 3 subType}}) names its items by
            // official share id: mapped like every other id, so preview (BatchDownloadShareFiles) and use (BuySuit) ask
            // for ids the gallery knows (polish tier 1, A1; L3: "0 of 5 snapshot(s)" + KeyNotFound on the raw ids)
            if (LastVarint(fields, 6) == UgcRules.Suit && Last(fields, 23) is { } config) { fc.Remove(23); fc.Len(23, SuitConfig(config)); }
            var extra = Last(fields, 28);
            byte[] served = extra == null ? [] : WithoutField(extra, 2);
            fc.Remove(28);
            fc.Len(28, served);                     // present even when empty: extraData must never be null in the client
            // a weapon's WeaponProperty.extraData (16) is read unchecked by ShowDetailPanel: added only when missing
            if (LastVarint(fields, 6) == UgcRules.Weapon)
            {
                var property = Last(fields, 22) ?? [];
                var safe = UgcCodec.WeaponPropertyForServe(property);
                if (!ReferenceEquals(safe, property)) { fc.Remove(22); fc.Len(22, safe); }
            }
            if (u != null)
            {
                uint copies = u.OfficialDownloads.GetValueOrDefault(id);
                if (copies > 0) ReplaceVarint(fc, 15, LastVarint(fields, 15) + copies);
                if (u.Rated.TryGetValue(id, out int score))
                {
                    ulong reviews = LastVarint(fields, 16) + 1;
                    int sum = unchecked((int)LastVarint(fields, 17)) + score;
                    ReplaceVarint(fc, 16, reviews);
                    fc.Remove(17); fc.Write(17, w => CommonCodec.WriteInt32(w, 17, sum));
                    fc.Remove(18); fc.Write(18, w => w.OptFloat(18, (float)sum / reviews));
                }
                if (u.Recommended.ContainsValue(id)) ReplaceVarint(fc, 29, LastVarint(fields, 29) + 1);
            }
            return fc.ToArray();
        }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// SuitConfig{1 items rep SuitItem{1 shareId, 2 type, 3 subType}} with every item's shareId mapped
    /// (<see cref="OfficialIds.ToLocal"/>); the other bytes of each item and every other field are kept byte-exact.
    /// An item whose id cannot be mapped (0, at or above 2^52, or not a well-formed message) is dropped. Throws
    /// FormatException on a malformed config (the caller skips the whole share).
    /// </summary>
    public static byte[] SuitConfig(byte[] config)
    {
        var outp = new FieldChunks();
        foreach (var (field, raw) in FieldChunks.Split(config).Items)
        {
            if (field != 1 || (raw[0] & 7) != 2) { outp.AddRaw(field, raw); continue; }
            byte[] item = FieldChunks.Payload(raw);
            ulong mapped;
            FieldChunks ic;
            try
            {
                mapped = OfficialIds.ToLocal(LastVarint(CommonCodec.ReadFields(item), 1));
                ic = FieldChunks.Split(item);
            }
            catch (FormatException) { continue; }
            if (mapped == 0) continue;
            ReplaceVarint(ic, 1, mapped);
            outp.Len(1, ic.ToArray());
        }
        return outp.ToArray();
    }

    /// <summary>ShadowFileData for the client: id, creatorId, ownerId and shareId mapped.</summary>
    public static byte[]? Shadow(byte[] raw)
    {
        try
        {
            var fields = CommonCodec.ReadFields(raw);
            ulong id = OfficialIds.ToLocal(LastVarint(fields, 1));
            if (id == 0) return null;
            var fc = FieldChunks.Split(raw);
            ReplaceVarint(fc, 1, id);
            foreach (int f in new[] { 3, 5, 6 })
                if (LastVarint(fields, f) is var v and not 0) { fc.Remove(f); fc.OptVarint(f, OfficialIds.ToLocal(v)); }
            return fc.ToArray();
        }
        catch (FormatException) { return null; }
    }

    /// <summary>UserInfoData for the client: details.id mapped, follows + the player's author follow.</summary>
    public static byte[]? UserInfo(byte[] raw, LocalAccount? acc)
    {
        try
        {
            var fields = CommonCodec.ReadFields(raw);
            var fc = FieldChunks.Split(raw);
            ulong mappedId = 0;
            if (Last(fields, 9) is { } details)
            {
                var df = CommonCodec.ReadFields(details);
                ulong oid = LastVarint(df, 1);
                mappedId = OfficialIds.ToLocal(oid);
                if (oid != 0 && mappedId == 0) return null;
                var dc = FieldChunks.Split(details);
                if (mappedId != 0) ReplaceVarint(dc, 1, mappedId);
                fc.Remove(9); fc.Len(9, dc.ToArray());
            }
            if (acc != null && mappedId != 0 && acc.Online.Ugc.Follows.Any(f => f.Type == 2 && f.FollowId == mappedId))
                ReplaceVarint(fc, 7, LastVarint(fields, 7) + 1);
            return fc.ToArray();
        }
        catch (FormatException) { return null; }
    }

    /// <summary>The user id (UserInfoData.details field 9 -> field 1), 0 when absent; throws FormatException on bad
    /// bytes.</summary>
    public static ulong UserInfoId(byte[] userInfo)
    {
        var d = Last(CommonCodec.ReadFields(userInfo), 9);
        return d == null ? 0 : LastVarint(CommonCodec.ReadFields(d), 1);
    }

    private static void ReplaceVarint(FieldChunks fc, int field, ulong value)
    {
        fc.Remove(field);
        fc.OptVarint(field, value);
    }

    private static byte[] WithoutField(byte[] msg, int field)
    {
        var fc = FieldChunks.Split(msg);
        fc.Remove(field);
        return fc.ToArray();
    }

    private static ulong LastVarint(List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fs, int n)
    {
        ulong v = 0;
        foreach (var f in fs) if (f.Field == n && f.Wire == 0) v = f.Varint;
        return v;
    }

    private static byte[]? Last(List<(int Field, int Wire, ulong Varint, byte[] Bytes)> fs, int n)
    {
        byte[]? v = null;
        foreach (var f in fs) if (f.Field == n && f.Wire == 2) v = f.Bytes;
        return v;
    }
}
