using Cnr.Services.Account;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Kbe;

/// <summary>
/// Serialises a player's owned items into the <c>riovox.protocol.common.client.AvatarData</c> protobuf that
/// the server delivers in <c>onConnectInitSuccessNew(datas)</c>. This is the authoritative inventory the client
/// loads at login: without it the owned lists are empty, so a purchase the client adds locally (on a buy
/// result==200) is lost on the next login. Field numbers and the map-entry layout are from the client's own
/// AvatarData descriptor (recovered proto; see docs/research/04-kbengine.md). Map entries always emit the value
/// field even when the value message is empty, matching canonical protobuf output.
/// </summary>
public static class AvatarDataBuilder
{
    // AvatarData field numbers.
    private const int FSystemWeapons = 1;     // map<uint32, WeaponExtraData>
    private const int FSystemSkins = 2;       // repeated uint32 (packed)
    private const int FProps = 3;             // AvatarPropsData
    private const int FEquippeds = 6;         // EquippedData (equipped loadout)
    private const int FTexturePkgs = 7;       // repeated uint32 (packed)
                                              // 8 ugcItems: AvatarProfileCodec.WriteUgcItems
    private const int FSystemArmors = 10;     // map<uint32, SystemArmorExtraData>
    private const int FSystemWeaponSkins = 14;// repeated uint32 (packed)
    private const int FFlyEffects = 21;       // repeated uint32 (packed)
    private const int FMutationMonsterItems = 23; // repeated uint32 (packed)
    private const int FCharacterItems = 24;   // repeated uint32 (packed)
    private const int FSurvivalModeProps = 26;// SurvivalModeProps

    // SurvivalModeProps field numbers.
    private const int FSurvStrategyTools = 1; // map<uint32 id, StrategyTool{level=1, skinId=2}>
    private const int FSurvStrategyToolSkins = 2; // repeated uint32 (packed)
    private const int FSurvGuards = 3;        // repeated uint32 (packed)
    private const int FSurvGliders = 4;       // repeated uint32 (packed)
    private const int FSurvDiveEffects = 5;   // repeated uint32 (packed)
    private const int FStrategyToolLevel = 1; // uint32
    private const int FStrategyToolSkinId = 2; // uint32 (the equipped tool skin; 0 = none, omitted)

    // WeaponExtraData field numbers.
    private const int FWeaponGrade = 1;       // GradeType enum (varint); 0 = Grade_Empty, which the inventory
                                              // treats as not-owned, so a newly-owned weapon MUST carry its
                                              // config grade (defaultGrade), exactly as the client's own buy
                                              // handler sets it from GetSystemWeaponProps.
    private const int FWeaponLevel = 2;       // uint32 (the weapon's minimum level, from GetSystemWeaponMinLv)

    // AvatarPropsData field numbers.
    private const int FNickNameCard = 2;      // uint32 (rename cards; written only when non-zero)
    private const int FWeaponEffects = 8;     // map<uint32, uint32>
    private const int FWeaponGradeCores = 15; // map<uint32 coreId, uint32 count>
    private const int FWeaponGradeStones = 16;// uint32

    /// <summary>The unlocked weapon-slot count the login carries (EquippedData.weaponLimitNum): the persisted value,
    /// else the default, never fewer than the equipped weapons.</summary>
    public static uint WeaponLimit(LocalAccount a)
        => a.WeaponLimitNum != 0 ? a.WeaponLimitNum : Math.Max(EquipCodec.DefaultWeaponSlots, (uint)a.EquippedWeapons.Count);

    public static byte[] Build(LocalAccount a) => Build(a, WeaponGrades.For);

    /// <summary>The login AvatarData: the base fields below (weapon grades / levels from the runtime system_weapon when the
    /// config has the weapon, else the build-time table) plus every online feature's contribution
    /// (<see cref="OnlineContributors.All"/>, merged in ascending field order; a feature with nothing to say adds no byte).</summary>
    public static byte[] Build(LocalAccount a, LoginContext ctx) => Build(a, ctx, int.MaxValue);

    /// <summary>The login AvatarData within <paramref name="maxBytes"/> (see the budgeted overload). The runtime
    /// system_weapon table is read once, guarded: when it cannot be read the build-time table is used, as before the
    /// online wave.</summary>
    public static byte[] Build(LocalAccount a, LoginContext ctx, int maxBytes)
    {
        var table = FeatureGuard.Run<IReadOnlyDictionary<uint, Online.Config.SystemWeaponRow>?>(
            "login weapon grades (system_weapon config)", () => ctx.Config.SystemWeapons, null);
        Func<uint, (uint grade, uint level)> info = table == null ? WeaponGrades.For : id => WeaponGrades.For(table, id);
        return Build(a, info, ctx, OnlineContributors.All, maxBytes);
    }

    /// <summary>Upper bound on a stored weapon-effect count (the reply's num is an INT32).</summary>
    public const uint MaxWeaponEffectCount = int.MaxValue;

    /// <summary>The count AvatarData carries for an owned weapon effect: the stored count, else 1 (saves written before
    /// counts were kept, and what AvatarData always sent before).</summary>
    public static uint WeaponEffectCount(LocalAccount a, uint effectId)
        => a.WeaponEffectCounts.TryGetValue(effectId, out var n) && n > 0 ? n : 1;

    /// <summary>Add a bought <paramref name="num"/> to an effect's stored count the way the client adds the reward
    /// in-session (a newly owned effect starts from 0), clamped to 1..<see cref="MaxWeaponEffectCount"/>; returns the new
    /// count. Called under the store lock.</summary>
    public static uint AddWeaponEffectCount(LocalAccount a, uint effectId, bool newlyOwned, int num)
    {
        ulong prev = newlyOwned ? 0 : WeaponEffectCount(a, effectId);
        uint count = (uint)Math.Clamp(prev + (ulong)Math.Max(num, 0), 1UL, MaxWeaponEffectCount);
        a.WeaponEffectCounts[effectId] = count;
        return count;
    }

    /// <param name="weaponInfo">Resolves a weapon id to its (grade, level) as the client would stamp on a
    /// freshly-owned weapon. Injectable for tests; production uses the config table in <see cref="WeaponGrades"/>.</param>
    public static byte[] Build(LocalAccount a, Func<uint, (uint grade, uint level)> weaponInfo) => Build(a, weaponInfo, LoginContext.Default());

    /// <summary>The base fields from <paramref name="weaponInfo"/>, plus the online contributions for <paramref name="ctx"/>.</summary>
    public static byte[] Build(LocalAccount a, Func<uint, (uint grade, uint level)> weaponInfo, LoginContext ctx)
        => Build(a, weaponInfo, ctx, OnlineContributors.All, int.MaxValue);

    /// <summary>
    /// The login AvatarData with fault isolation and a size budget (review LOGIN-1, LOGIN-2):
    /// <list type="bullet">
    /// <item>Each contributor writes into its own parts; one that throws is logged and skipped (its partial output is
    /// discarded), so the base inventory bytes never depend on a feature. A failed merge falls back to the base bytes.</item>
    /// <item>The result is kept within <paramref name="maxBytes"/> (the room left in the onConnectInitSuccessNew frame) by
    /// dropping optional contributions in a fixed order: the UGC properties, then the ownership seed, then the per-weapon
    /// extras, then every contribution. Each drop is logged. The base frame (owned inventory) is always returned.</item>
    /// </list>
    /// </summary>
    public static byte[] Build(LocalAccount a, Func<uint, (uint grade, uint level)> weaponInfo, LoginContext ctx,
        IReadOnlyList<IAvatarDataContributor> contributors, int maxBytes)
    {
        // Per-contributor isolation: the ownership seed is kept apart so it can be dropped for size.
        var parts = new AvatarDataParts(ctx);
        var seed = new AvatarDataParts(ctx);
        foreach (var c in contributors)
        {
            var own = new AvatarDataParts(ctx);
            if (FeatureGuard.Run($"login AvatarData contributor {FeatureGuard.Name(c)}", () => c.Contribute(a, own)))
                (c is Online.Equip.OwnershipSeedContributor ? seed : parts).MergeFrom(own);
        }

        var full = new AvatarDataParts(ctx);
        full.MergeFrom(parts);
        full.MergeFrom(seed);
        var baseBytes = BuildBase(a, weaponInfo);
        var datas = MergeOrBase(baseBytes, full);
        if (datas.Length <= maxBytes) return datas;

        // Over budget: drop the optional contributions in order.
        var trimmedBase = BuildBase(a, weaponInfo, ugcBudget: 0);
        datas = MergeOrBase(trimmedBase, full);
        Cnr.Core.Log.Warn("login", $"AvatarData {baseBytes.Length}B base + contributions over the {maxBytes} B login budget: UGC properties left out ({datas.Length} B now)");
        if (datas.Length <= maxBytes) return datas;

        datas = MergeOrBase(trimmedBase, parts);
        Cnr.Core.Log.Warn("login", $"AvatarData still over {maxBytes} B: ownership seed left out ({datas.Length} B now)");
        if (datas.Length <= maxBytes) return datas;

        parts.WeaponExtra.Clear();
        datas = MergeOrBase(trimmedBase, parts);
        Cnr.Core.Log.Warn("login", $"AvatarData still over {maxBytes} B: per-weapon extras left out ({datas.Length} B now)");
        if (datas.Length <= maxBytes) return datas;

        Cnr.Core.Log.Warn("login", $"AvatarData still over {maxBytes} B: every online contribution left out ({trimmedBase.Length} B base)");
        return trimmedBase;
    }

    private static byte[] MergeOrBase(byte[] baseBytes, AvatarDataParts parts)
        => FeatureGuard.Run("login AvatarData merge", () => AvatarDataMerge.Merge(baseBytes, parts), baseBytes);

    /// <summary>The AvatarData fields this builder owns (before the online contributions).</summary>
    public static byte[] BuildBase(LocalAccount a, Func<uint, (uint grade, uint level)> weaponInfo)
        => BuildBase(a, weaponInfo, Online.Ugc.UgcCodec.LoginPropertyBudget);

    /// <summary>As above; the UGC properties share <paramref name="ugcBudget"/> bytes (0 = none, only {limit, nextId}).</summary>
    public static byte[] BuildBase(LocalAccount a, Func<uint, (uint grade, uint level)> weaponInfo, int ugcBudget)
    {
        var w = new ProtoWriter();

        // field 1: systemWeapons map<uint32 weaponId, WeaponExtraData{grade, level}>. grade = max(config defaultGrade,
        // the grade the player upgraded to); level = max(config minimum, the level the player upgraded to) — the same
        // Max(GetSystemWeaponMinLv, lv) the client's buy handler stores.
        foreach (var id in a.SystemWeapons)
        {
            var (cfgGrade, minLevel) = weaponInfo(id);
            uint grade = Math.Max(cfgGrade, a.SystemWeaponGrades.GetValueOrDefault(id)); // raised by reqUpgradeWeaponGrade
            uint level = Math.Max(minLevel, a.WeaponLevels.GetValueOrDefault(id));
            var value = new ProtoWriter();
            value.VarintField(FWeaponGrade, grade);   // non-zero so the inventory counts it as owned
            value.VarintField(FWeaponLevel, level);
            var entry = new ProtoWriter();
            entry.VarintField(1, id);                 // map key
            entry.LenField(2, value.ToArray());       // map value (always present)
            w.LenField(FSystemWeapons, entry.ToArray());
        }

        // field 2: systemSkins (packed uint32)
        w.PackedUInt32(FSystemSkins, a.SystemSkins);

        // field 3: props (AvatarPropsData) — only the parts we grant (nickNameCard, weaponEffects map<uint32 id, uint32 count>,
        // weaponGradeCores, weaponGradeStones).
        // ALWAYS written, even empty: several lobby readers dereference AvatarData.props without a null check
        // (IsHonorMedalActived, GetFlyEffectDebrisCount, GetCharacterItemDebrisCount, the badge and defense-module
        // getters), and AvatarPropsData has no singular message fields, so an empty message is complete. Every other
        // reader treats null and empty alike, so absent and empty differ only in whether those readers crash.
        {
            var props = new ProtoWriter();
            if (a.NickNameCards != 0) props.VarintField(FNickNameCard, a.NickNameCards);
            foreach (var id in a.WeaponEffects)
            {
                var entry = new ProtoWriter();
                entry.VarintField(1, id);             // key
                entry.VarintField(2, WeaponEffectCount(a, id)); // value: the bought count (1 for older saves)
                props.LenField(FWeaponEffects, entry.ToArray());
            }
            // 15 weaponGradeCores / 16 weaponGradeStones: the upgrade materials the daily login rewards granted, net of
            // what grade upgrades spent (PlayerLogins, WeaponGradeMaterials). Omitted while empty / 0; keys ascending,
            // key and value always written.
            foreach (var (id, n) in a.WeaponGradeCores.Where(kv => kv.Value != 0).OrderBy(kv => kv.Key))
            {
                var entry = new ProtoWriter();
                entry.VarintField(1, id);
                entry.VarintField(2, n);
                props.LenField(FWeaponGradeCores, entry.ToArray());
            }
            props.OptVarint(FWeaponGradeStones, a.WeaponGradeStones);
            w.LenField(FProps, props.ToArray());
        }

        // field 4: records map<uint32, uint32> (ascending keys; key 10 is never emitted, see AvatarDef.PinnedRecordKey).
        AvatarProfileCodec.WriteRecords(w, a.Records);

        // field 5: achievements (AchievementData{modeAchievements map<uint32 mode, ModeAchievementData>}): the running
        // per-mode totals (MatchHistory.ModeTotalsOf; the history itself for a save that predates them); omitted while
        // there is no recorded match. The profile's classic-mode record rows read it.
        AvatarProfileCodec.WriteAchievements(w, MatchHistory.ModeTotalsOf(a));

        // field 6: equippeds (EquippedData{weaponLimitNum, weapons=EquippedList{repeated EquippedItem{id,isSystem}},
        // skins=EquippedList}). Always emitted — the real server always carries EquippedData{weaponLimitNum,...}, and
        // a fresh account needs the slot count delivered so it can make its FIRST equip. weapons and skins are always
        // written, empty when there is nothing equipped (see EquipCodec.EquippedData: the client crashes on a null
        // list). The equipped loadout survives relogin (slot = list position; isSystem preserved).
        // EquippedData.chatBubbleId (field 6) carries the equipped chat bubble when there is one.
        // EquippedData.flyEffectId (7) / mutationMonsterIds (8) / characterItemId (9) carry the equipped fly effect /
        // monster items / character item when set.
        w.LenField(FEquippeds, EquipCodec.EquippedData(WeaponLimit(a), a.EquippedWeapons, a.ChatBubbleId, a.FlyEffectId, a.CharacterItemId,
            a.EquippedMutationMonsters));

        // field 7: texturePkgs (packed uint32)
        w.PackedUInt32(FTexturePkgs, a.TexturePkgs);

        // field 8: ugcItems map<uint32 UserFileType, UgcItemData{limit}>, always the seeded types {1,2,3,7,9,12} with the
        // stored limit (0 = locked, which reads exactly like a missing key). Seeded at every login so a code=1
        // NewExtendUgcItemLimit reply never hits the client's KeyNotFound (see AvatarProfileCodec.WriteUgcItems).
        // The online wave adds nextId and the per-type property maps of the player's own UGC files (online-full.md §3.9).
        // The properties share a fixed login budget; types over it are logged (the client then fetches them itself).
        var leftOut = AvatarProfileCodec.WriteUgcItems(w, a.UgcLimits, a.Online?.Ugc, ugcBudget);
        if (leftOut.Count > 0 && ugcBudget > 0)
            Cnr.Core.Log.Warn("login", $"ugcItems: properties of type(s) {string.Join(",", leftOut)} left out (over the {Online.Ugc.UgcCodec.LoginPropertyBudget} B login budget)");

        // field 10: systemArmors map<uint32 armorId, SystemArmorExtraData{properties, tempProperties, maxItemNum}>: the
        // armor's attributes (initial or stored, Online/Equip/ArmorReforge). An empty value left a rinseable armor without
        // attributes, and the reforge window's lock button then threw (ArmorReforge summary).
        foreach (var id in a.SystemArmors)
        {
            var entry = new ProtoWriter();
            entry.VarintField(1, id);                                           // key
            entry.LenField(2, Online.Equip.ArmorReforge.ExtraDataFor(a, id));   // value message
            w.LenField(FSystemArmors, entry.ToArray());
        }

        // field 14: systemWeaponSkins (packed uint32)
        w.PackedUInt32(FSystemWeaponSkins, a.SystemWeaponSkins);

        // field 16: userIconFrames (packed uint32) — must hold the current frame or the client zeroes iconFrameId.
        AvatarProfileCodec.WriteUserIconFrames(w, a);

        // field 18: chatBubbles (packed uint32) — the equipped bubble(s).
        AvatarProfileCodec.WriteChatBubbles(w, a);

        // fields 21 flyEffects / 23 mutationMonsterItems / 24 characterItems (packed uint32; PackedUInt32 writes nothing for
        // an empty list) and 26 survivalModeProps (only when something is owned), so an account without these items logs
        // in with exactly the bytes it had before they existed.
        w.PackedUInt32(FFlyEffects, a.FlyEffects);
        w.PackedUInt32(FMutationMonsterItems, a.MutationMonsterItems);
        w.PackedUInt32(FCharacterItems, a.CharacterItems);
        var survival = SurvivalModeProps(a);
        if (survival.Length != 0) w.LenField(FSurvivalModeProps, survival);

        return w.ToArray();
    }

    /// <summary>SurvivalModeProps{ 1 strategyTools map&lt;uint32, StrategyTool{level}&gt; (keys ascending, value always
    /// present), 2 strategyToolSkins, 3 guards, 4 gliders, 5 diveEffects (packed) }; empty when nothing is owned.
    /// StrategyTool.skinId (2) is the skin equipped on that tool (EquipState.ToolSkins), omitted when none.</summary>
    public static byte[] SurvivalModeProps(LocalAccount a)
    {
        var p = new ProtoWriter();
        foreach (var (id, level) in a.SurvivalStrategyTools.OrderBy(kv => kv.Key))
        {
            var tool = new ProtoWriter();
            tool.OptVarint(FStrategyToolLevel, level);
            tool.OptVarint(FStrategyToolSkinId, a.Online.Equip.ToolSkins.GetValueOrDefault(id)); // equipped tool skin (EquipSurvivalProps 61)
            var entry = new ProtoWriter();
            entry.VarintField(1, id);                 // map key
            entry.LenField(2, tool.ToArray());        // map value (always present)
            p.LenField(FSurvStrategyTools, entry.ToArray());
        }
        p.PackedUInt32(FSurvStrategyToolSkins, a.Online.Cosmetics.SurvivalToolSkins); // granted tool skins (PropsType 61)
        p.PackedUInt32(FSurvGuards, a.SurvivalGuards);
        p.PackedUInt32(FSurvGliders, a.SurvivalGliders);
        p.PackedUInt32(FSurvDiveEffects, a.SurvivalDiveEffects);
        return p.ToArray();
    }
}
