using Cnr.Core;
using Cnr.Services.Account;

namespace Cnr.Services.Kbe;

/// <summary>A KBEngine argument type, spelled as in the extracted entitydef table (kbe-extract/avatar_table.txt).</summary>
public enum KbeArgType : byte { UInt8, Int32, UInt32, UInt64, Unicode, Blob }

/// <summary>One decoded KBE argument: integers in <see cref="Num"/>, a UNICODE string in <see cref="Str"/>, a BLOB in
/// <see cref="Bytes"/>.</summary>
public readonly record struct KbeVal(long Num, string? Str = null, byte[]? Bytes = null)
{
    public static KbeVal N(long n) => new(n);
    public static KbeVal S(string s) => new(0, s);
    public static KbeVal B(byte[] b) => new(0, null, b);
    public static readonly KbeVal EmptyBlob = B(Array.Empty<byte>());
    public byte U8 => (byte)Num;
    public uint U32 => (uint)Num;
    public int I32 => (int)Num;

    /// <summary>Log form: numbers as-is, strings and blobs by length only (no user text in the log).</summary>
    public override string ToString() => Str != null ? $"len={Str.Length}" : Bytes != null ? $"blob={Bytes.Length}B" : Num.ToString();
}

/// <summary>Reads and writes KBE argument lists from a type list in the table's own spelling ("UINT32,UINT8,BLOB").</summary>
public static class KbeArgs
{
    /// <summary>A UNICODE argument that is echoed back is clamped to this many UTF-8 bytes (code-point boundary).</summary>
    public const int EchoStringMaxBytes = 256;

    public static KbeArgType[] Parse(string spec) => spec.Length == 0 ? [] : spec.Split(',').Select(t => t switch
    {
        "UINT8" => KbeArgType.UInt8,
        "INT32" => KbeArgType.Int32,
        "UINT32" => KbeArgType.UInt32,
        "UINT64" => KbeArgType.UInt64,
        "UNICODE" => KbeArgType.Unicode,
        "BLOB" => KbeArgType.Blob,
        _ => throw new ArgumentException($"unsupported KBE type {t}", nameof(spec)),
    }).ToArray();

    /// <summary>Read <paramref name="types"/> in order. A short body throws <see cref="KbeShort"/>, an over-long
    /// UNICODE/BLOB length <see cref="FormatException"/> or KbeShort, before anything is persisted or sent.</summary>
    public static KbeVal[] Read(ref KbeReader r, KbeArgType[] types)
    {
        var v = new KbeVal[types.Length];
        for (int i = 0; i < types.Length; i++)
            v[i] = types[i] switch
            {
                KbeArgType.UInt8 => KbeVal.N(r.U8()),
                KbeArgType.Int32 => KbeVal.N(r.I32()),
                KbeArgType.UInt32 => KbeVal.N(r.U32()),
                KbeArgType.UInt64 => KbeVal.N((long)r.U64()),
                KbeArgType.Unicode => KbeVal.S(KbeMsg.ClampUtf8(r.Unicode(), EchoStringMaxBytes)),
                _ => KbeVal.B(r.Blob()),
            };
        return v;
    }

    public static byte[] Write(KbeArgType[] types, KbeVal[] vals)
    {
        if (vals.Length != types.Length) throw new ArgumentException($"{vals.Length} values for {types.Length} arguments", nameof(vals));
        var w = new KbeWriter();
        for (int i = 0; i < types.Length; i++)
        {
            var v = vals[i];
            switch (types[i])
            {
                case KbeArgType.UInt8: w.U8(v.U8); break;
                case KbeArgType.Int32: w.I32(v.I32); break;
                case KbeArgType.UInt32: w.U32(v.U32); break;
                case KbeArgType.UInt64: w.U64((ulong)v.Num); break;
                case KbeArgType.Unicode: w.Unicode(v.Str ?? ""); break;
                default: w.Blob(v.Bytes ?? Array.Empty<byte>()); break;
            }
        }
        return w.ToArray();
    }
}

/// <summary>What a row answers: an echo with 200, a fail-closed non-200, or the guild "name exists" code.</summary>
public enum StoreOutcome { Echo, FailClosed, GuildNameExists }

/// <summary>What an answer function can touch: the store, the caller's account, the weapon config lookup and the game
/// config (empty when none is attached).</summary>
public sealed record StoreCtx(AccountStore Store, ulong AccountId, Func<uint, (uint grade, uint level)> WeaponInfo,
    Online.Config.GameConfig? Config = null)
{
    public Online.Config.GameConfig Cfg => Config ?? Online.Config.GameConfig.Empty;
}

/// <summary>
/// One Wave-6 base method: the request utype and its argument list, the reply client-method alias and its argument
/// list (both copied from kbe-extract/avatar_table.txt, line numbers in <see cref="AvatarStoreHandlers.Rows"/>), the
/// outcome class, and the answer (request values -&gt; reply values, persisting first where the row says so).
/// </summary>
public sealed record StoreRow(
    ushort Utype, string Name, string Request,
    byte Alias, string ReplyName, string Reply,
    StoreOutcome Outcome, Func<StoreCtx, KbeVal[], (KbeVal[] Reply, string Note)> Answer)
{
    public KbeArgType[] RequestTypes { get; } = KbeArgs.Parse(Request);
    public KbeArgType[] ReplyTypes { get; } = KbeArgs.Parse(Reply);
}

/// <summary>
/// Wave 6 (design "avatar track"): table-driven answers for the LIVE rest-of-table Avatar base methods (store,
/// armor, custom weapon, inlay cards, event and promo rows, createGuild).
/// <list type="bullet">
/// <item>Echo rows: the client edits its own cache on 200, so the reply is 200 plus the request arguments. 105 and 107
/// also persist ownership and mirror the client's debris deduction (props 13 / 14 / 17), 106 the equipped skin, 98 the weapon grade, 103/104 the inlay card per slot (and move it out of /
/// back into the stored card bag), 74 the active mould. 70 (custom armor) answers a fresh ArmorProperty and stores the
/// armor type; 108 (component exchange) converts stored components into stones / cores (-1 when short). 41 (save /
/// discard a reforge) answers the system armor's attributes after the change; 42 / 43 mirror the attribute exchange and
/// the card inlay on system armors (Online/Equip/ArmorReforge.cs).</item>
/// <item>Fail-closed rows: an empty success would wipe client state, or there is no server data to give. They answer
/// -1. In every one of them the client's CommonCtrl handler calls RequestServerResultCtrl::Exit before any result test
/// (spinner closes) and the Avatar handler skips its 200 branch straight to fireOut (cache untouched).</item>
/// <item>createGuild (10) answers -103 ("Guild_NameExist"), the only guild call reachable without a guild.</item>
/// </list>
/// The 11 DEAD utypes (29, 40, 44, 52, 90, 100, 102, 112, 115, 120, 123) and the guild-only rows are not here, nor 99 / 101
/// (inlay-card exchange and chest: they draw from the game config, Online/Weapons/WeaponKbeMethods.cs).
/// Every handled request logs one line "&lt;- name(args) -&gt; reply(code) note". Expected client behaviour is from the
/// client's disassembly; to be confirmed on a device.
/// </summary>
public sealed class AvatarStoreHandlers(AccountStore store, Func<uint, (uint grade, uint level)>? weaponInfo = null,
    Online.Config.GameConfig? config = null)
{
    private const int Ok = AvatarDef.SuccessCode;
    /// <summary>The non-200 code the fail-closed rows send. Any non-200 works (the client tests == 200 only).</summary>
    public const int FailClosedCode = -1;
    /// <summary>GuildCtrl::OnCreateGuildResult shows "Guild_NameExist" for -103.</summary>
    public const int GuildNameExistCode = -103;
    /// <summary>GradeType.GradeSs, the highest grade in the enum; the client UI caps at the weapon's own maxGrade.</summary>
    public const uint MaxGrade = 6;
    /// <summary>Bound on the persisted equipped weapon-skin list.</summary>
    public const int MaxEquippedWeaponSkins = 256;
    /// <summary>Inlay-card slot indices persisted for 103: 0..7. The client's own maximum is 2
    /// (WeaponInlayCardConfigManager::GetMaxWeaponInlayCardSlots 0x3103BD0: table at rodata 0x12ABC48 = 1,1,2,2,2 for
    /// grades 2..6), so 8 leaves headroom; a larger index is echoed but not stored.</summary>
    public const int MaxInlaySlots = 8;
    /// <summary>Bound on the persisted inlay-card entries (8 slots x 256 weapons); a new entry over it is not stored.</summary>
    public const int MaxInlayCardEntries = MaxInlaySlots * 256;
    /// <summary>Largest WeaponProperty blob 67 echoes. The reply is 2 bytes longer than the request (17+n vs 15+n), so a
    /// maximal request would not fit a KBE frame; the real WeaponProperty is small, and a larger one fails closed.</summary>
    public const int MaxEchoBlobBytes = 4096;

    private readonly Func<uint, (uint grade, uint level)> _weaponInfo = weaponInfo ?? WeaponGrades.For;
    private readonly Online.Config.GameConfig _config = config ?? Online.Config.GameConfig.Empty;

    private static KbeVal N(long n) => KbeVal.N(n);
    private static readonly KbeVal Empty = KbeVal.EmptyBlob;

    private static (KbeVal[], string) Echo(KbeVal[] a, string note = "echo") => ([N(Ok), .. a], note);
    private static (KbeVal[], string) Fail(string why, params KbeVal[] rest) => ([N(FailClosedCode), .. rest], "fail closed: " + why);

    /// <summary>The rows. Request and reply argument lists are copied verbatim from avatar_table.txt (the cited lines);
    /// a test pins every number and list.</summary>
    public static readonly StoreRow[] Rows =
    [
        // utype, name, request args (table line) | alias, reply name, reply args (table line)
        new(10, "reqCreateGuild", "UNICODE,UNICODE",                         // avatar_table.txt:26
            24, "onCreateGuildResult", "INT32",                              // avatar_table.txt:129
            StoreOutcome.GuildNameExists, (_, a) => ([N(GuildNameExistCode)], "no offline guilds (Guild_NameExist)")),
        new(41, "reqReplaceArmorReforge", "UINT32,UINT8,UINT8",              // avatar_table.txt:43
            49, "onReplaceArmorReforgeResult", "INT32,UINT32,UINT8,BLOB",    // avatar_table.txt:154
            StoreOutcome.Echo, ReplaceArmorReforge),
        new(42, "reqExchangeArmorProperties", "UINT32,UINT8,UINT32,UINT8,UINT8",          // avatar_table.txt:44
            32, "onExchangeArmorPropertiesResult", "INT32,UINT32,UINT8,UINT32,UINT8,UINT8", // avatar_table.txt:137
            StoreOutcome.Echo, ExchangeArmorProperties),
        new(43, "reqArmorInlay", "UINT32,UINT8,UINT32,UINT8",                // avatar_table.txt:45
            8, "onArmorInlayResult", "INT32,UINT32,UINT8,UINT32,UINT8",      // avatar_table.txt:113
            StoreOutcome.Echo, ArmorInlay),
        // 45: the -1 closes the spinner (CommonCtrl::OnSlotsResult runs RequestServerResultCtrl::Exit at 0x3F3460C), but the
        // Avatar layer hands a null RewardList on non-200 (onNewSlotsResult 0x3D699A4) and both branches after Exit then
        // dereference it (cbz x20 at 0x3F34614 / 0x3F346F0 -> NRE stub). Event::processOutEvents catches it, so a device log
        // is expected to show one "Event::processOutEvents: event=onSlotsResult ... NullReferenceException" ERROR line per
        // tap after the spinner closes; no crash. Inherent to any non-200 answer (to be confirmed on a device).
        new(45, "reqNewSlots", "UINT8",                                      // avatar_table.txt:47
            44, "onNewSlotsResult", "INT32,UINT8,BLOB,INT32,BLOB",           // avatar_table.txt:149
            StoreOutcome.FailClosed, (_, a) => Fail("LuckGift promo chest, no reward table", a[0], Empty, N(0), Empty)),
        new(66, "reqUpgradeCustomWeaponAimRate", "UINT32,INT32",             // avatar_table.txt:58
            94, "onUpgradeCustomWeaponAimRateResult", "INT32,UINT32,INT32",  // avatar_table.txt:199
            StoreOutcome.Echo, (_, a) => Echo(a)),
        new(67, "reqResetCustomWeaponAttribute", "UINT32,UINT8,BLOB",        // avatar_table.txt:59
            77, "onResetCustomWeaponAttributeResult", "INT32,UINT32,BLOB",   // avatar_table.txt:182
            StoreOutcome.Echo, (_, a) => a[2].Bytes!.Length <= MaxEchoBlobBytes
                ? Echo([a[0], a[2]], "echo (id + the request WeaponProperty)")
                : Fail($"WeaponProperty over {MaxEchoBlobBytes} B is not echoed", a[0], Empty)),
        new(68, "reqUpgradeCustomWeaponNew", "UINT32,INT32,INT32",           // avatar_table.txt:60
            95, "onUpgradeCustomWeaponNewResult", "INT32,UINT32,INT32",      // avatar_table.txt:200
            StoreOutcome.Echo, (_, a) => Echo([a[0], a[1]], "echo (id + lv)")),
        new(69, "reqActiveCustomSkinNew", "UINT32,INT32",                    // avatar_table.txt:61
            4, "onActiveCustomSkinNewResult", "INT32,UINT32",                // avatar_table.txt:109
            StoreOutcome.Echo, (_, a) => Echo([a[0]])),
        new(70, "reqActiveCustomArmorNew", "UINT32,INT32",                   // avatar_table.txt:62
            2, "onActiveCustomArmorNewResult", "INT32,UINT32,BLOB",          // avatar_table.txt:107
            StoreOutcome.Echo, ActiveCustomArmor),
        new(72, "reqUseWeaponEffect", "UINT32,UINT8,UINT32,UINT8",           // avatar_table.txt:64
            97, "onUseWeaponEffectResult", "INT32,UINT32,UINT8,UINT32,UINT8", // avatar_table.txt:202
            StoreOutcome.Echo, (_, a) => Echo(a)),
        new(73, "reqActiveCustomMapBlock", "UINT32",                         // avatar_table.txt:65
            3, "onActiveCustomMapBlockResult", "INT32,UINT32",               // avatar_table.txt:108
            StoreOutcome.Echo, (_, a) => Echo(a)),
        new(74, "reqActiveSystemMould", "UINT32",                            // avatar_table.txt:66
            5, "onActiveSystemMouldResult", "INT32,UINT32",                  // avatar_table.txt:110
            StoreOutcome.Echo, ActiveSystemMould),
        new(89, "reqTakeRechargeEncourageRewards", "UINT32,UINT32",          // avatar_table.txt:72
            90, "onTakeRechargeEncourageRewards", "INT32,BLOB",              // avatar_table.txt:195
            StoreOutcome.FailClosed, (_, a) => Fail("recharge event, no rewards offline", Empty)),
        new(98, "reqUpgradeWeaponGrade", "UINT8,UINT32",                     // avatar_table.txt:77
            76, "onReqUpgradeWeaponGrade", "INT32,UINT8,UINT32,UINT32",      // avatar_table.txt:181
            StoreOutcome.Echo, UpgradeWeaponGrade),
        // 99 reqExchangeWeaponInlayDebrisForCards and 101 reqSlotWeaponInlayCardOrDebris draw from the weapon_inlay config
        // with the account RNG: answered by the online registry (Online/Weapons/WeaponKbeMethods.cs).
        new(103, "reqEquippedWeaponInlayCard", "UINT8,UINT32,UINT32,INT32",  // avatar_table.txt:82
            58, "onReqEquippedWeaponInlayCard", "INT32,UINT8,UINT32,UINT32,INT32", // avatar_table.txt:163
            StoreOutcome.Echo, EquipInlayCard),
        new(104, "reqUnEquippedWeaponInlayCard", "UINT8,UINT32,INT32,INT32", // avatar_table.txt:83
            75, "onReqUnEquippedWeaponInlayCard", "INT32,UINT8,UINT32,INT32,INT32,UINT32", // avatar_table.txt:180
            StoreOutcome.Echo, UnEquipInlayCard),
        new(105, "reqActiveSystemWeaponSkin", "UINT32,UINT8",                // avatar_table.txt:84
            51, "onReqActiveSystemWeaponSkin", "INT32,UINT32,UINT8",         // avatar_table.txt:156
            StoreOutcome.Echo, ActiveSystemWeaponSkin),
        new(106, "reqEquippedSystemWeaponSkin", "UINT32",                    // avatar_table.txt:85
            57, "onReqEquippedSystemWeaponSkin", "INT32,UINT32",             // avatar_table.txt:162
            StoreOutcome.Echo, EquipSystemWeaponSkin),
        new(107, "reqExchangeSystemWeapon", "UINT32",                        // avatar_table.txt:86
            60, "onReqExchangeSystemWeapon", "INT32,UINT32",                 // avatar_table.txt:165
            StoreOutcome.Echo, ExchangeSystemWeapon),
        new(108, "reqExchangeSystemWeaponComponent", "UINT32,INT32,UINT32,UINT32", // avatar_table.txt:87
            61, "onReqExchangeSystemWeaponComponent", "INT32,UINT32,INT32,UINT32,UINT32,INT32", // avatar_table.txt:166
            StoreOutcome.Echo, ExchangeComponent),
        new(110, "reqAbyssSlot", "UNICODE,INT32",                            // avatar_table.txt:88
            50, "onReqAbyssSlot", "INT32,UNICODE,INT32,INT32,BLOB",          // avatar_table.txt:155
            StoreOutcome.FailClosed, (_, a) => Fail("no Abyss reward table", a[0], a[1], N(0), Empty)),
        new(111, "reqReceiveFirstRechargeRewards", "",                       // avatar_table.txt:89
            68, "onReqReceiveFirstRechargeRewards", "INT32,BLOB",            // avatar_table.txt:173
            StoreOutcome.FailClosed, (_, a) => Fail("first-recharge promo, no IAP offline", Empty)),
        new(113, "reqExchange2019EasterEggs", "INT32",                       // avatar_table.txt:91
            59, "onReqExchange2019EasterEggs", "INT32,INT32,UINT32,BLOB",    // avatar_table.txt:164
            StoreOutcome.FailClosed, (_, a) => Fail("2019 event", a[0], N(0), Empty)),
        new(114, "reqBuySakuraFestival2019Items", "INT32",                   // avatar_table.txt:92
            55, "onReqBuySakuraFestival2019Items", "INT32,INT32,BLOB",       // avatar_table.txt:160
            StoreOutcome.FailClosed, (_, a) => Fail("2019 event", a[0], Empty)),
        new(116, "reqBuyNewbitPurchase", "INT32,INT32",                      // avatar_table.txt:94
            54, "onReqBuyNewbitPurchase", "INT32,INT32,INT32,BLOB",          // avatar_table.txt:159
            StoreOutcome.FailClosed, (_, a) => Fail("newbie IAP pack, no pack contents", a[0], a[1], Empty)),
        new(121, "reqBuyAnniversary2019Collection", "INT32,UINT8",           // avatar_table.txt:98
            52, "onReqBuyAnniversary2019Collection", "INT32,BLOB",           // avatar_table.txt:157
            StoreOutcome.FailClosed, (_, a) => Fail("2019 event", Empty)),
        new(122, "reqBuyAnniversary2019EventWeapon", "INT32",                // avatar_table.txt:99
            53, "onReqBuyAnniversary2019EventWeapon", "INT32,BLOB",          // avatar_table.txt:158
            StoreOutcome.FailClosed, (_, a) => Fail("2019 event", Empty)),
    ];

    private static readonly Dictionary<ushort, StoreRow> ByUtype = Rows.ToDictionary(r => r.Utype);

    /// <summary>True for the utypes this class answers.</summary>
    public static bool Handles(ushort utype) => ByUtype.ContainsKey(utype);

    public static StoreRow Row(ushort utype) => ByUtype[utype];

    /// <summary>
    /// Handle one base call whose utype <see cref="Handles"/> accepted; <paramref name="r"/> is at the arguments. The
    /// arguments are parsed before anything is persisted or sent (a short or malformed body throws to the caller, which
    /// logs and ignores it); then the answer persists what the row persists and the one reply is sent.
    /// </summary>
    public async Task Handle(IKbeOut o, ulong accountId, int eid, ushort utype, KbeReader r)
    {
        var row = ByUtype[utype];
        var args = KbeArgs.Read(ref r, row.RequestTypes);
        var (reply, note) = row.Answer(new StoreCtx(store, accountId, _weaponInfo, _config), args);
        var payload = KbeArgs.Write(row.ReplyTypes, reply);
        await o.Send(KbeMsg.Client_onRemoteMethodCall, KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, row.Alias, payload));
        Log.Info("kbe", $"<- {row.Name}({string.Join(", ", args)}) -> {row.ReplyName}({reply[0].Num}) {note}");
    }

    // ---- stateful answers --------------------------------------------------------------------------------------

    /// <summary>98: on 200 the client sets WeaponExtraData.grade to the reply grade, grows the inlay slots and deducts the
    /// upgrade cost itself. The server persists the new grade (AvatarData sends max(config, stored) at login). A custom
    /// weapon (isSystem 0) has no server-side grade, and a weapon already at the top grade cannot go up: both fail closed.
    /// The client's deduction (Avatar::onReqUpgradeWeaponGrade, only for a weapon it finds in its systemWeapons) is
    /// mirrored on the persisted stones / cores when the weapon is owned (<see cref="WeaponGradeMaterials"/>), so the
    /// login AvatarPropsData fields 15/16 do not hand back what was spent (research R-4 verifier, correction 1).</summary>
    private static (KbeVal[], string) UpgradeWeaponGrade(StoreCtx c, KbeVal[] a)
    {
        byte isSystem = a[0].U8; uint id = a[1].U32;
        if (isSystem == 0) return Fail("custom weapon grade is not stored server-side", a[0], a[1], N(0));
        uint current = 0, next = 0, stonesBefore = 0, stonesAfter = 0;
        bool spent = false;
        bool known = c.Store.MutateIf(c.AccountId, acc =>
        {
            current = Math.Max(c.WeaponInfo(id).grade, acc.SystemWeaponGrades.GetValueOrDefault(id));
            if (current >= MaxGrade) return false;                  // top grade: nothing changes, nothing saved
            next = current + 1;
            acc.SystemWeaponGrades[id] = next;
            stonesBefore = acc.WeaponGradeStones;
            if (acc.SystemWeapons.Contains(id)) spent = WeaponGradeMaterials.Spend(acc, next);
            stonesAfter = acc.WeaponGradeStones;
            return true;
        });
        if (!known) { current = c.WeaponInfo(id).grade; next = current >= MaxGrade ? 0 : current + 1; }
        if (next == 0) return Fail($"grade {current} is already the top grade", a[0], a[1], N(current));
        return Echo([a[0], a[1], N(next)], $"grade {current}->{next}" + (spent ? $" (materials spent: stones {stonesBefore}->{stonesAfter})" : ""));
    }

    /// <summary>PropsType 29 (SystemWeaponDebris) and 33 (WeaponComponent): the two exchangeType values of system_weapon
    /// that Avatar::onReqExchangeSystemWeapon (0x3D70198) spends from (cmp #0x1d / #0x21).</summary>
    public const uint ExchangeTypeSystemWeaponDebris = 29, ExchangeTypeWeaponComponent = 33;

    /// <summary>Subtract <paramref name="cost"/> from <paramref name="map"/>[<paramref name="key"/>] the way the client's
    /// handlers do: nothing when the key is absent; the entry is removed when the count is not above the cost
    /// (<c>subs; b.ls -> Remove</c>), else it keeps the difference. Returns (before, after) or null when absent.</summary>
    internal static (uint Before, uint After)? SpendLikeClient(Dictionary<uint, uint> map, uint key, uint cost)
    {
        if (!map.TryGetValue(key, out var have)) return null;
        if (have <= cost) { map.Remove(key); return (have, 0); }
        map[key] = have - cost;
        return (have, have - cost);
    }

    /// <summary>105: on 200 Avatar::onReqActiveSystemWeaponSkin (0x3D6FC14) adds the skin to its owned list and, when the
    /// isDebrisExchange byte is not 0, spends GPSystemWeaponSkin.Debris (system_weapon_skin field 41) from
    /// props.weaponSkinDebris[skinId] (AvatarPropsData 13). The server mirrors both so a relogin does not hand the spent
    /// debris back. Without the skin's config row (no game config) the client's lookup would also fail, but the
    /// client has the row: the debris is then left as stored and the note says so.</summary>
    private static (KbeVal[], string) ActiveSystemWeaponSkin(StoreCtx c, KbeVal[] a)
    {
        uint skinId = a[0].U32; bool debrisExchange = a[1].U8 != 0;
        var skin = debrisExchange ? c.Cfg.WeaponSkins.GetValueOrDefault(skinId) : null;
        bool added = false; (uint Before, uint After)? spent = null;
        c.Store.MutateIf(c.AccountId, acc =>
        {
            if (!acc.SystemWeaponSkins.Contains(skinId)) { acc.SystemWeaponSkins.Add(skinId); added = true; }
            if (skin != null) spent = SpendLikeClient(acc.Online.Props.WeaponSkinDebris, skinId, skin.Debris);
            return added || spent != null;
        });
        string note = added ? "echo +owned weapon skin" : "echo (already owned)";
        if (debrisExchange)
            note += skin == null ? " (debris exchange: skin not in the game config, debris not mirrored)"
                : spent is { } s ? $" (skin debris {s.Before}->{s.After})" : " (debris exchange: no stored skin debris)";
        return Echo(a, note);
    }

    /// <summary>107: on 200 Avatar::onReqExchangeSystemWeapon (0x3D70198) adds the weapon to its systemWeapons map and,
    /// by the weapon's exchangeType (system_weapon field 17), spends its debris (field 18) from props.systemWeaponDebris
    /// [weaponId] (29, AvatarPropsData 14) or from props.weaponComponents[defaultGrade] (33, AvatarPropsData 17); any
    /// other exchangeType spends nothing there. The server mirrors it (the weapon config row is needed for both).</summary>
    private static (KbeVal[], string) ExchangeSystemWeapon(StoreCtx c, KbeVal[] a)
    {
        uint id = a[0].U32;
        var w = c.Cfg.SystemWeapons.GetValueOrDefault(id);
        bool added = false; (uint Before, uint After)? spent = null;
        c.Store.MutateIf(c.AccountId, acc =>
        {
            if (!acc.SystemWeapons.Contains(id)) { acc.SystemWeapons.Add(id); added = true; }
            if (w != null)
                spent = w.ExchangeType switch
                {
                    ExchangeTypeSystemWeaponDebris => SpendLikeClient(acc.Online.Props.SystemWeaponDebris, id, w.Debris),
                    ExchangeTypeWeaponComponent => SpendLikeClient(acc.Online.Props.WeaponComponents, w.DefaultGrade, w.Debris),
                    _ => null,
                };
            return added || spent != null;
        });
        string note = added ? "echo +owned weapon" : "echo (already owned)";
        if (w == null) note += " (weapon not in the game config, debris not mirrored)";
        else if (spent is { } s)
            note += w.ExchangeType == ExchangeTypeWeaponComponent
                ? $" (grade-{w.DefaultGrade} components {s.Before}->{s.After})" : $" (weapon debris {s.Before}->{s.After})";
        return Echo(a, note);
    }

    /// <summary>103: on 200 the client writes inlayCards[index] = cardId and moves the card out of its card bag. The slot is
    /// persisted so 104 can name the card it returns, and the stored bag (AvatarPropsData 11) loses the card too, so the
    /// login counts match (emitted per weapon as WeaponExtraData 3 by the online weapon contributor).</summary>
    private static (KbeVal[], string) EquipInlayCard(StoreCtx c, KbeVal[] a)
    {
        bool isSystem = a[0].U8 != 0; uint weaponId = a[1].U32, cardId = a[2].U32; int index = a[3].I32;
        bool stored = false;
        if (index is >= 0 and < MaxInlaySlots)
        {
            c.Store.MutateIf(c.AccountId, acc =>
            {
                int removed = acc.WeaponInlayCards.RemoveAll(x => x.IsSystem == isSystem && x.WeaponId == weaponId && x.Index == index);
                if (cardId != 0 && acc.WeaponInlayCards.Count < MaxInlayCardEntries)
                {
                    acc.WeaponInlayCards.Add(new WeaponInlayCard { IsSystem = isSystem, WeaponId = weaponId, Index = index, CardId = cardId });
                    stored = true;
                    TakeCard(acc, cardId);                           // the client moves the card out of its bag (props 11)
                }
                return removed > 0 || stored;
            });
        }
        return Echo(a, stored || cardId == 0 ? "echo (slot stored)" : "echo (slot not stored: index or entry cap)");
    }

    /// <summary>104: on 200 the client clears inlayCards[index] and puts the reply's cardId back in its card bag. The card is
    /// the one 103 stored for that slot (returned to the stored bag as well); 0 when unknown, so nothing is invented.</summary>
    private static (KbeVal[], string) UnEquipInlayCard(StoreCtx c, KbeVal[] a)
    {
        bool isSystem = a[0].U8 != 0; uint weaponId = a[1].U32; int index = a[3].I32;
        uint cardId = 0;
        c.Store.MutateIf(c.AccountId, acc =>
        {
            int i = acc.WeaponInlayCards.FindIndex(x => x.IsSystem == isSystem && x.WeaponId == weaponId && x.Index == index);
            if (i < 0) return false;                                // no stored card: nothing changes, nothing saved
            cardId = acc.WeaponInlayCards[i].CardId;
            acc.WeaponInlayCards.RemoveAt(i);
            if (cardId != 0) ReturnCard(acc, cardId);                // and back into the bag on unequip
            return true;
        });
        return Echo([.. a, N(cardId)], cardId != 0 ? $"echo, card {cardId} returned" : "echo, no stored card for the slot");
    }

    /// <summary>106: on 200 the client looks the skin up in its config and sets that weapon's WeaponExtraData skin. The
    /// request carries only the skin id and the server has no skin -&gt; weapon table, so the skin id is persisted (most
    /// recent last); emitting it per weapon at login is an open item.</summary>
    private static (KbeVal[], string) EquipSystemWeaponSkin(StoreCtx c, KbeVal[] a)
    {
        uint skinId = a[0].U32;
        c.Store.MutateIf(c.AccountId, acc =>
        {
            var list = acc.EquippedWeaponSkins;
            if (list.Count > 0 && list[^1] == skinId) return false;  // already the most recent: no change, no save
            list.Remove(skinId);
            list.Add(skinId);
            if (list.Count > MaxEquippedWeaponSkins) list.RemoveAt(0);
            return true;
        });
        return Echo(a, "echo (equipped skin stored)");
    }

    private static void TakeCard(LocalAccount acc, uint cardId)
    {
        var bag = acc.Online.Props.WeaponInlayCards;
        uint n = bag.GetValueOrDefault(cardId);
        if (n > 1) bag[cardId] = n - 1; else bag.Remove(cardId);
    }

    private static void ReturnCard(LocalAccount acc, uint cardId)
    {
        var bag = acc.Online.Props.WeaponInlayCards;
        bag[cardId] = bag.GetValueOrDefault(cardId) + 1;
    }

    // ---- system-armor attributes (Online/Equip/ArmorReforge.cs) ---------------------------------------------------

    /// <summary>41 reqReplaceArmorReforge(armorId, isSystem, replace): the reforge window's Save sends replace=1, leaving
    /// without saving (OnClick_QuiteOKBtn) replace=0. On 200 Avatar::onReplaceArmorReforgeResult (0x3D675EC) parses the
    /// BLOB as a SystemArmorExtraData (isSystem) and replaces the armor's cached attributes with it, so the reply carries
    /// the armor's attributes after the save / discard, with no pending ones. Custom armors (isSystem 0) keep their
    /// attributes in the UGC file: they fail closed (an empty 200 would parse as an empty ArmorProperty and wipe it).</summary>
    private static (KbeVal[], string) ReplaceArmorReforge(StoreCtx c, KbeVal[] a)
    {
        uint id = a[0].U32; bool isSystem = a[1].U8 != 0, save = a[2].U8 != 0;
        if (!isSystem) return Fail("custom armor attributes live in the UGC file", a[0], a[1], Empty);
        byte[]? blob = null;
        string note = "";
        c.Store.MutateIf(c.AccountId, acc =>
        {
            var e = Online.Equip.ArmorReforge.Replace(acc, id, save);
            if (e == null) return false;
            blob = Online.Equip.ArmorReforge.ExtraData(e, withTemp: false);
            note = Online.Equip.ArmorReforge.Describe(e.Properties);
            return true;
        });
        if (blob == null) return Fail("unknown account or armor attribute store full", a[0], a[1], Empty);
        return ([N(Ok), a[0], a[1], KbeVal.B(blob)], $"armor {id} {(save ? "saved" : "discarded")}: {note}");
    }

    /// <summary>42 reqExchangeArmorProperties(armorA, isSystemA, armorB, isSystemB, flag): on 200 the client swaps the
    /// normal attributes of the two armors in its cache (specials stay; Online/Equip/ArmorReforge.Exchange). The echo is
    /// unchanged; the swap is mirrored when both armors are system armors (custom ones live in UGC files).</summary>
    private static (KbeVal[], string) ExchangeArmorProperties(StoreCtx c, KbeVal[] a)
    {
        uint idA = a[0].U32, idB = a[2].U32;
        if (a[1].U8 == 0 || a[3].U8 == 0) return Echo(a, "echo (custom armor: not mirrored)");
        bool done = false;
        c.Store.MutateIf(c.AccountId, acc => done = Online.Equip.ArmorReforge.Exchange(acc, idA, idB));
        return Echo(a, done ? $"echo, armors {idA} and {idB} swapped their attributes" : "echo (not mirrored: store full)");
    }

    /// <summary>43 reqArmorInlay(armorId, isSystem, cardId, flag): on 200 the client writes the card into the armor's
    /// Special_1 attribute (Online/Equip/ArmorReforge.Inlay). The echo is unchanged; the attribute is mirrored for a
    /// system armor.</summary>
    private static (KbeVal[], string) ArmorInlay(StoreCtx c, KbeVal[] a)
    {
        uint id = a[0].U32, card = a[2].U32;
        if (a[1].U8 == 0) return Echo(a, "echo (custom armor: not mirrored)");
        bool done = false;
        c.Store.MutateIf(c.AccountId, acc => done = Online.Equip.ArmorReforge.Inlay(acc, id, card) != null);
        return Echo(a, done ? $"echo, card {card} inlaid in armor {id}" : "echo (not mirrored: store full)");
    }

    /// <summary>ArmorProperty.maxItemNum a newly activated custom armor gets (INFERRED; the client shows that many
    /// property slots).</summary>
    public const uint CustomArmorMaxItems = 3;

    /// <summary>70: on 200 the client writes the ArmorProperty blob into its custom-armor cache. The reply is a fresh
    /// ArmorProperty{1 level=1, 2 type=request type, 5 maxItemNum=3} (empty properties are valid); the armor type is
    /// persisted so EquipPlannedArmorRequest can place the custom armor (Online/Equip). The UGC file itself is the UGC
    /// feature's (online-full.md §3.9).</summary>
    private static (KbeVal[], string) ActiveCustomArmor(StoreCtx c, KbeVal[] a)
    {
        uint id = a[0].U32; int type = a[1].I32;
        if (type is < 1 or > 5) return Fail($"armor type {type}", a[0], Empty);
        c.Store.MutateIf(c.AccountId, acc =>
        {
            var types = acc.Online.Equip.CustomArmorTypes;
            if (types.GetValueOrDefault(id) == (uint)type || types.Count >= MaxInlayCardEntries) return false;
            types[id] = (uint)type;
            return true;
        });
        var p = new ProtoWriter();
        p.VarintField(1, 1);                                        // level
        p.VarintField(2, (ulong)type);                              // type (ArmorType)
        p.VarintField(5, CustomArmorMaxItems);                      // maxItemNum
        return Echo([a[0], KbeVal.B(p.ToArray())], $"custom armor {id} type {type} active");
    }

    /// <summary>74: echo, and the mould joins AvatarData.activedSystemMoulds (11) like ActiveSystemMouldRequest.</summary>
    private static (KbeVal[], string) ActiveSystemMould(StoreCtx c, KbeVal[] a)
    {
        uint id = a[0].U32;
        bool added = false;
        c.Store.MutateIf(c.AccountId, acc =>
        {
            var l = acc.Online.Cosmetics.SystemMoulds;
            if (id == 0 || l.Contains(id)) return false;
            l.Add(id);
            return added = true;
        });
        return Echo(a, added ? "echo +mould" : "echo (already active)");
    }

    /// <summary>108 (componentGrade, num, targetType, targetGrade): on 200 the client adds the result to grade stones
    /// (targetType 28) or to the cores of targetGrade (32) and removes num components of that grade. Rates per component
    /// (INFERRED from the window labels): Grade_A 120 stones / 12 A cores / 6 S cores, Grade_S 300 / 30 / 15. The
    /// stored components (AvatarPropsData 17), stones and cores are updated the same way. Short of components, an unknown
    /// grade or target: -1.</summary>
    private static (KbeVal[], string) ExchangeComponent(StoreCtx c, KbeVal[] a)
    {
        uint grade = a[0].U32, targetType = a[2].U32, targetGrade = a[3].U32; int num = a[1].I32;
        var rate = Online.Weapons.WeaponTables.ComponentRate(grade);
        uint per = rate is not { } r ? 0 : targetType switch
        {
            Online.Rewards.RewardEngine.WeaponGradeStone => r.Stones,
            Online.Rewards.RewardEngine.WeaponGradeCore => targetGrade switch { 4 => r.CoreA, 5 => r.CoreS, _ => 0 },
            _ => 0,
        };
        if (per == 0 || num <= 0) return Fail($"component grade {grade} -> type {targetType} grade {targetGrade}", a[0], a[1], a[2], a[3], N(0));
        uint result = (uint)Math.Min((ulong)per * (uint)num, int.MaxValue);
        bool done = false;
        c.Store.MutateIf(c.AccountId, acc =>
        {
            var comps = acc.Online.Props.WeaponComponents;
            uint have = comps.GetValueOrDefault(grade);
            if (have < (uint)num) return false;
            done = true;
            if (have == (uint)num) comps.Remove(grade); else comps[grade] = have - (uint)num;
            if (targetType == Online.Rewards.RewardEngine.WeaponGradeStone)
                acc.WeaponGradeStones = (uint)Math.Min((ulong)acc.WeaponGradeStones + result, uint.MaxValue);
            else acc.WeaponGradeCores[targetGrade] = (uint)Math.Min((ulong)acc.WeaponGradeCores.GetValueOrDefault(targetGrade) + result, uint.MaxValue);
            return true;
        });
        if (!done) return Fail($"fewer than {num} grade-{grade} components", a[0], a[1], a[2], a[3], N(0));
        return Echo([a[0], a[1], a[2], a[3], N(result)], $"{num} grade-{grade} component(s) -> {result} of type {targetType}");
    }
}
