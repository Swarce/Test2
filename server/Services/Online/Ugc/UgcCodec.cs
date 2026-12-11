using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Profile;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// UGC rules: the UserFileType names the GET routes use, the UgcItemData oneof field per type, the slot limits, and the
/// share / shadow id spaces. Field numbers and enum values are from the client's descriptors (onl_ugc §3.3, all.fds).
/// </summary>
public static class UgcRules
{
    /// <summary>UserFileType (riovox.protocol.common.enum): 1 Weapon .. 12 Sticker.</summary>
    public const uint Weapon = 1, Skin = 2, Map = 3, WeaponModel = 4, UserIcon = 5, GuildIcon = 6, Armor = 7, Suit = 8,
        MapPrefab = 9, WeaponPrefab = 10, ArmorModel = 11, Sticker = 12;

    /// <summary>
    /// The type segment of every S3 path the client builds, index = type: the C# enum field name
    /// (<c>UserFileWeapon</c> ...). GetUserFilePath 0x3E038F8, GetShowFilePath 0x3E03B70, GetShareFilePath 0x3E03CA0
    /// and GetShadowFilePath 0x3E03E10 all box the UserFileType and call System.Enum::ToString(), which returns the field
    /// name from global-metadata (skeleton Riovox.Protocol/.../Enum/UserFileType.cs), not the protobuf OriginalName.
    /// Every name the server emits uses this form.
    /// </summary>
    public static readonly string[] TypeNames =
    [
        "UserFileUnknown", "UserFileWeapon", "UserFileSkin", "UserFileMap", "UserFileWeaponModel", "UserFileUserIcon",
        "UserFileGuildIcon", "UserFileArmor", "UserFileSuit", "UserFileMapPrefab", "UserFileWeaponPrefab",
        "UserFileArmorModel", "UserFileSticker",
    ];

    /// <summary>The protobuf OriginalName of each type (<c>UserFile_Weapon</c> ...), index = type. The client never puts
    /// these in a URL; <see cref="TypeOf"/> still accepts them defensively (older notes and builds of this server used
    /// them).</summary>
    public static readonly string[] ProtoTypeNames =
    [
        "UserFile_Unknown", "UserFile_Weapon", "UserFile_Skin", "UserFile_Map", "UserFile_WeaponModel", "UserFile_UserIcon",
        "UserFile_GuildIcon", "UserFile_Armor", "UserFile_Suit", "UserFile_MapPrefab", "UserFile_WeaponPrefab",
        "UserFile_ArmorModel", "UserFile_Sticker",
    ];

    public static bool IsValidType(uint type) => type is >= 1 and <= 12;

    /// <summary>The type an S3 path segment names: the client's enum name (<see cref="TypeNames"/>) or, defensively, the
    /// proto OriginalName (<see cref="ProtoTypeNames"/>); exact, case-sensitive. Null for Unknown (0) and anything else.</summary>
    public static uint? TypeOf(string name)
    {
        int i = Array.IndexOf(TypeNames, name);
        if (i < 1) i = Array.IndexOf(ProtoTypeNames, name);
        return i >= 1 ? (uint)i : null;
    }

    /// <summary>UgcItemData oneof field per type (weapons 3, skins 4, maps 5, userIcons 6, guildIcons 7, armors 8, suits 9,
    /// mapPrefabs 10, weaponPrefabs 11, stickers 12); types 4 and 11 have none (the client reads them only through
    /// GetUserFile). The login reader requires the oneof case to equal this field number.</summary>
    public static int? OneofField(uint type) => type switch
    {
        1 => 3, 2 => 4, 3 => 5, 5 => 6, 6 => 7, 7 => 8, 8 => 9, 9 => 10, 10 => 11, 12 => 12,
        _ => null,
    };

    /// <summary>Files allowed for a type without a stored slot limit (icons, suits, moulds, prefabs). INFERRED: the
    /// client gates these by its own UI; the cap only bounds the account file.</summary>
    public const int UnlimitedTypeCap = 50;

    /// <summary>The slot limit AddUserFile / CopyShareFile enforce: the stored limit of a seeded type
    /// (<see cref="AvatarProfileCodec.UgcSeededTypes"/>, 0 = locked), else <see cref="UnlimitedTypeCap"/>.</summary>
    public static int Limit(LocalAccount a, uint type)
        => AvatarProfileCodec.UgcSeededTypes.Contains(type) ? (int)a.UgcLimits.GetValueOrDefault(type) : UnlimitedTypeCap;

    /// <summary>Largest XxxProperty a file, share or shadow stores (the same bound as the KBE 67 echo,
    /// <see cref="Cnr.Services.Kbe.AvatarStoreHandlers.MaxEchoBlobBytes"/>; the real properties are small). Bigger ones are refused: the
    /// properties travel in the single login frame (AvatarData 8), which must stay under the KBE payload limit.</summary>
    public const int MaxPropertyBytes = 4096;

    /// <summary><paramref name="p"/> when it fits <see cref="MaxPropertyBytes"/>, else the empty (default) property; for
    /// copies from records written before the cap.</summary>
    public static byte[] Capped(byte[] p) => p.Length <= MaxPropertyBytes ? p : [];

    /// <summary>Bounds per account on shares, shadows and follows, and per share on the update history
    /// (<see cref="MaxHistory"/> snapshots).</summary>
    public const int MaxShares = 200, MaxShadows = 50, MaxFollows = 200, MaxHistory = 50;

    /// <summary>Bound on the battle-season map votes of one week.</summary>
    public const int MaxVotes = 200;

    /// <summary>Share id space: <c>avatarId * 100000 + n</c> (unique across the accounts of one device).</summary>
    public static ulong ShareId(ulong avatarId, ulong n) => avatarId * 100_000 + n;

    /// <summary>Shadow ids: <c>avatarId * 100000 + 50000 + n</c>.</summary>
    public static ulong ShadowId(ulong avatarId, ulong n) => avatarId * 100_000 + 50_000 + n;

    public static UgcFile? Find(UgcIndexRef u, uint type, uint index) => u.Files.Find(f => f.Type == type && f.Index == index);

    /// <summary>The index a new file of <paramref name="type"/> gets: the requested one when it is free and non-zero, else
    /// the next counter value (never reused). Advances the counter past the chosen index.</summary>
    public static uint TakeIndex(UgcIndexRef u, uint type, uint requested)
    {
        uint next = Math.Max(1, u.NextIndex.GetValueOrDefault(type));
        uint index = requested != 0 && Find(u, type, requested) == null ? requested : next;
        while (Find(u, type, index) != null) index++;
        u.NextIndex[type] = Math.Max(next, index + 1);
        return index;
    }

    /// <summary>The UGC battle-season week flag: Monday-based week number (UgcService constants SECONDS_PER_WEEK 604800,
    /// DIFF_SECONDS_OF_WEEK 259200). INFERRED as the GetBattleSeasonMapStatus.timeFlag value.</summary>
    public static uint WeekFlag(ulong now) => (uint)((now + 259_200) / 604_800);
}

/// <summary>Encoders for the UGC messages (riovox.protocol.ugc.client; field numbers from all.fds).</summary>
public static class UgcCodec
{
    public const string Pkg = ProfileApiCodec.UgcPkg;

    /// <summary>UserFileData{1 type, 2 index, 3 creatorId, 4 md5, 5 createTime, 6 updateTime, 7 isDownloaded, 8 shareId, 9 shareVersion,
    /// 10 isShareUpdatable, 11 description, 14 suitId, 15 name, 16 size, 17 checkStatus, 18 checkResult}.</summary>
    public static byte[] UserFileData(ulong avatarId, UgcFile f)
    {
        var w = new ProtoWriter();
        w.VarintField(1, f.Type);
        w.VarintField(2, f.Index);
        w.OptVarint(3, avatarId);
        w.OptString(4, f.Md5);
        w.OptInt32(5, (int)f.CreateTime);
        w.OptInt32(6, (int)f.UpdateTime);
        w.OptBool(7, f.IsDownloaded);
        w.OptVarint(8, f.ShareId);
        w.OptVarint(9, f.ShareVersion);
        w.OptBool(10, f.IsShareUpdatable);
        w.OptString(11, f.Description);
        w.OptVarint(14, f.SuitId);
        w.OptString(15, f.Name);
        w.OptInt32(16, f.Size);
        w.OptInt32(17, f.CheckStatus);
        w.OptString(18, f.CheckResult);
        return w.ToArray();
    }

    /// <summary>UserInfoData{7 follows, 9 details AvatarInfo, 12 rewardScore} for the player.</summary>
    public static byte[] UserInfo(LocalAccount a)
    {
        var u = a.Online.Ugc;
        var w = new ProtoWriter();
        var ownShares = u.Shares.Select(s => s.ShareId).ToHashSet();
        w.OptVarint(7, (ulong)u.Follows.Count(f => f.Type == 1 && ownShares.Contains(f.FollowId)));
        w.LenField(9, ProfileApiCodec.AvatarInfo(a));
        w.OptVarint(12, u.RewardScore);
        return w.ToArray();
    }

    /// <summary>ShareFileData{1 id, 2 creator, 3 createTime, 4 updateTime, 5 name, 6 type, 8 isShareMould, 9 version,
    /// 10 editVersion, 11 size, 12 detail, 13 previewMd5, 15 downloads, 16 reviews, 17 score, 18 avgScore, 19 views,
    /// 22 property, 27 hotScore, 28 extraData{1 systemTags}, 29 recommends}. extraData is ALWAYS written (empty when the
    /// share has no tags): four stock methods read <c>ugc.extraData.couponPrice</c> without a null check (live_nre).
    /// The stored couponPrice is never sent: a non-zero price opens the coupon purchase dialog on download, and the
    /// local copy is free. A weapon's property always carries <c>16 extraData</c> (ShowDetailPanel reads
    /// <c>WeaponProperty.extraData.level</c> unchecked; <see cref="WeaponPropertyForServe"/>).</summary>
    public static byte[] ShareFileData(LocalAccount a, UgcShare s)
    {
        var w = new ProtoWriter();
        w.VarintField(1, s.ShareId);
        w.LenField(2, UserInfo(a));
        w.OptInt32(3, (int)s.CreateTime);
        w.OptInt32(4, (int)s.UpdateTime);
        w.OptString(5, s.Name);
        w.VarintField(6, s.Type);
        w.OptBool(8, s.IsShareMould);
        w.OptVarint(9, s.Version);
        w.OptString(10, s.EditVersion);
        w.OptInt32(11, s.Size);
        w.OptString(12, s.Detail);
        w.OptString(13, s.PreviewMd5);
        w.OptVarint(15, s.Downloads);
        w.OptVarint(16, s.Reviews);
        w.OptInt32(17, s.ScoreSum);
        w.OptFloat(18, s.Reviews == 0 ? 0f : (float)s.ScoreSum / s.Reviews);
        w.OptVarint(19, s.Views);
        var property = s.Type == UgcRules.Weapon ? WeaponPropertyForServe(s.Property) : s.Property;
        if (property.Length > 0) w.LenField(22, property);
        w.OptVarint(27, HotScore(s));
        w.LenField(28, ShareExtraData(s.SystemTags));
        w.OptVarint(29, s.Recommends);
        return w.ToArray();
    }

    /// <summary>ShareFileExtraData{1 packed systemTags} (no couponPrice); zero bytes for no tags (still a present,
    /// non-null message once written as field 28).</summary>
    public static byte[] ShareExtraData(IReadOnlyList<uint> systemTags)
    {
        var e = new ProtoWriter();
        e.PackedUInt32(1, systemTags);
        return e.ToArray();
    }

    /// <summary>A weapon share's WeaponProperty as served: the stored bytes, plus an empty <c>16 extraData</c> when they
    /// have none (UGCPreviewWindow.ShowDetailPanel reads <c>WeaponProperty.ParseFrom(property).extraData.level</c>
    /// without a null check; our share path stores whatever property the client saved). Bytes that do not parse are
    /// served unchanged. The stored property is never changed.</summary>
    public static byte[] WeaponPropertyForServe(byte[] property)
    {
        try
        {
            if (CommonCodec.ReadFields(property).Any(f => f.Field == 16 && f.Wire == 2)) return property;
        }
        catch (FormatException) { return property; }
        var w = new ProtoWriter();
        w.Raw(property);
        w.LenField(16, []);
        return w.ToArray();
    }

    /// <summary>A local hot score (downloads x 10 + views + recommends x 20); only orders the player's own shares.</summary>
    public static uint HotScore(UgcShare s) => (uint)Math.Min(uint.MaxValue, (ulong)s.Downloads * 10 + s.Views + (ulong)s.Recommends * 20);

    /// <summary>ShadowFileData{1 id, 2 type, 3 creatorId, 4 createTime, 5 ownerId, 6 shareId, 7 shareVersion, 9 property,
    /// 10 name, 11 size, 14 contentMd5}.</summary>
    public static byte[] ShadowFileData(ulong avatarId, UgcShadow s)
    {
        var w = new ProtoWriter();
        w.VarintField(1, s.ShadowId);
        w.VarintField(2, s.Type);
        w.OptVarint(3, avatarId);
        w.OptInt32(4, (int)s.CreateTime);
        w.OptVarint(5, avatarId);
        w.OptVarint(6, s.ShareId);
        w.OptVarint(7, s.ShareVersion);
        if (s.Property.Length > 0) w.LenField(9, s.Property);
        w.OptString(10, s.Name);
        w.OptInt32(11, s.Size);
        w.OptString(14, s.ContentMd5);
        return w.ToArray();
    }

    /// <summary>Most bytes of UGC properties one login's AvatarData 8 carries (<see cref="UgcItemValue(uint, uint, UgcIndexRef?, ref int)"/>).
    /// The whole login goes out as one KBE frame (65534-byte payload limit, KbeListener.MaxPayload; a bigger one is
    /// dropped and the client stalls on loading), so the properties get a fixed share of it.</summary>
    public const int LoginPropertyBudget = 16 * 1024;

    /// <summary>
    /// The value of one AvatarData.ugcItems entry: UgcItemData{1 limit, 2 nextId, &lt;oneof&gt;{1 properties: map&lt;uint32
    /// index, XxxProperty&gt;}}. nextId only once the type has handed out an index; the oneof only for a type that has one
    /// and holds files (entries in ascending index; an empty property is a valid default XxxProperty). With no UGC
    /// state this is exactly the old <c>{limit}</c> value. No byte budget (single-type callers).
    /// </summary>
    public static byte[] UgcItemValue(uint type, uint limit, UgcIndexRef? ugc)
    {
        int unlimited = int.MaxValue;
        return UgcItemValue(type, limit, ugc, ref unlimited);
    }

    /// <summary>As <see cref="UgcItemValue(uint, uint, UgcIndexRef?)"/>, but the type's properties map is written only when
    /// it fits <paramref name="budget"/> (then subtracted); otherwise the value is just {limit, nextId} and the client
    /// has to fetch those files through GetUserFile. Expected; to be confirmed on a device.</summary>
    public static byte[] UgcItemValue(uint type, uint limit, UgcIndexRef? ugc, ref int budget)
    {
        var value = new ProtoWriter();
        value.OptVarint(1, limit);
        if (ugc == null) return value.ToArray();
        value.OptVarint(2, ugc.NextIndex.GetValueOrDefault(type));
        var files = ugc.Files.Where(f => f.Type == type).OrderBy(f => f.Index).ToList();
        if (files.Count > 0 && UgcRules.OneofField(type) is { } oneof)
        {
            var props = new ProtoWriter();
            foreach (var f in files)
            {
                var e = new ProtoWriter();
                e.VarintField(1, f.Index);
                e.LenField(2, f.Property);
                props.LenField(1, e.ToArray());
            }
            var bytes = props.ToArray();
            if (bytes.Length <= budget)
            {
                budget -= bytes.Length;
                value.LenField(oneof, bytes);
            }
        }
        return value.ToArray();
    }

    /// <summary>The types the login emits: the seeded ones always, plus every other type that holds files.</summary>
    public static IEnumerable<uint> EmittedTypes(IEnumerable<uint> seeded, UgcIndexRef? ugc)
    {
        var set = new SortedSet<uint>(seeded);
        if (ugc != null) foreach (var f in ugc.Files) if (UgcRules.IsValidType(f.Type)) set.Add(f.Type);
        return set;
    }

    // ---- property edits (KBE write-through) ---------------------------------------------------------------------------

    /// <summary><paramref name="msg"/> with the varint fields in <paramref name="set"/> replaced (int32 values, negative ones
    /// sign-extended). Null when the bytes are not a well-formed message.</summary>
    public static byte[]? SetInt32Fields(byte[] msg, params (int Field, int Value)[] set)
    {
        FieldChunks fc;
        try { fc = FieldChunks.Split(msg); } catch (FormatException) { return null; }
        foreach (var (field, value) in set)
        {
            fc.Remove(field);
            fc.Write(field, w => CommonCodec.WriteInt32(w, field, value));
        }
        return fc.ToArray();
    }

    /// <summary><paramref name="msg"/> with the sub-message <paramref name="field"/> edited by <paramref name="edit"/> (an
    /// absent sub-message is edited from empty). Null when malformed.</summary>
    public static byte[]? EditMessageField(byte[] msg, int field, Func<byte[], byte[]?> edit)
    {
        FieldChunks fc;
        try { fc = FieldChunks.Split(msg); } catch (FormatException) { return null; }
        var inner = fc.Items.Where(c => c.Field == field).Select(c => FieldChunks.Payload(c.Raw)).LastOrDefault() ?? [];
        var edited = edit(inner);
        if (edited == null) return null;
        fc.Remove(field);
        fc.Len(field, edited);
        return fc.ToArray();
    }
}
