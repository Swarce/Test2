using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Badges;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Equip;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Single;

namespace Cnr.Tests;

/// <summary>A store + account + synthetic config for the step-2 handler tests (equip, badges, weapons, single mode).</summary>
internal sealed class OnlineKit
{
    /// <summary>Tuesday 2026-12-08 10:00:00 UTC.</summary>
    public const long T0 = 1_796_724_000;

    public sealed class Clock(long unix) : IClock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(unix);
    }

    public readonly AccountStore Store;
    public readonly ulong Id;
    public readonly GameConfig Config;
    public OnlineSettings Settings = new();
    public readonly Clock Time = new(T0);
    public readonly string Dir;

    /// <param name="config">The config the handlers see; a source-less one (filled with Preload) by default.</param>
    public OnlineKit(GameConfig? config = null)
    {
        Config = config ?? new GameConfig(null);
        Dir = TestData.TempDir();
        Store = new AccountStore(Dir, Time);
        Id = Store.ForWorld("tester").AccountId;
    }

    public static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    public LocalAccount Acc => Store.Get(Id)!;
    public void Edit(Action<LocalAccount> change) => Store.Mutate(Id, change);

    public CommonReply Common(string kind, Action<ProtoWriter>? body = null)
    {
        var w = new ProtoWriter();
        body?.Invoke(w);
        var reply = CommonRegistry.Default().Handle(new CommonCtx(Id, Store, Time, Config, Settings), kind, w.ToArray());
        Assert.NotNull(reply);
        Assert.Equal(CommonCodec.ResponseFor(kind), reply!.TypeUrl);
        return reply;
    }

    public KbeMethodResult Method(ushort utype, Action<KbeWriter>? args = null)
    {
        var w = new KbeWriter();
        args?.Invoke(w);
        var b = w.ToArray();
        var reg = new KbeMethodRegistry(OnlineHandlers.KbeMethods);
        Assert.True(reg.Handles(utype));
        return reg.Handle(new KbeMethodCtx(Id, 1, Store, Time, Config, Settings), utype, new KbeReader(b, 0, b.Length))!;
    }

    public byte[] Login() => AvatarDataBuilder.Build(Acc, new LoginContext((ulong)T0, Config, Settings));

    public static byte[] Field(byte[] msg, int field) => FieldChunks.Payload(FieldChunks.Split(msg).Items.First(c => c.Field == field).Raw);
    public static string Chunks(byte[] msg, int field) => string.Concat(FieldChunks.Split(msg).Items.Where(c => c.Field == field).Select(c => Hex(c.Raw)));

    public string Equipped() => Hex(Field(Login(), 6));
    public string Props() => Hex(Field(Login(), 3));

    public static string Args(KbePush p) => Hex(p.Args);
}

/// <summary>
/// Step 2, online-full.md §3.1 / §3.3 / §3.10: the equip and cosmetics CommonRequests, the badge kinds, KBE 48 / 50, the
/// ownership seed and the EquippedData login fields, and single mode (KBE 80/81/82). Vectors from the design tables;
/// synthetic config rows only. The client behaviour is expected, to be confirmed on a device.
/// </summary>
public sealed class EquipOnlineTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);

    [Fact]
    public void Spray_equip_answers_code_1_and_comes_back_as_EquippedData_16()
    {
        var k = new OnlineKit();
        var r = k.Common("EquipSprayRequest", w => w.VarintField(1, 5));
        Assert.Equal("0801", Hex(r.Value));
        Assert.Equal(1, r.ErrorCode);
        Assert.Contains("800105", k.Equipped());
        // The seed off and the spray not granted: NotOwned (2), nothing stored.
        k.Settings = new OnlineSettings { OwnAllCosmetics = false };
        Assert.Equal("0802", Hex(k.Common("EquipSprayRequest", w => w.VarintField(1, 9)).Value));
        Assert.Equal(5u, k.Acc.Online.Equip.SprayId);
    }

    [Fact]
    public void Every_login_carries_plan_in_use_1_and_two_armor_plans()
    {
        var k = new OnlineKit();
        Assert.EndsWith("900101" + "9a0100" + "9a0100", k.Equipped());
    }

    [Fact]
    public void Planned_armor_equip_replies_the_whole_plan_and_persists_it()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, SystemArmorRow>>("system_armor", new Dictionary<uint, SystemArmorRow>
        {
            [417] = new(417, 1), [500] = new(500, 4),
        });
        var r = k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 1); w.VarintField(2, 417); w.VarintField(3, 1); w.VarintField(4, 1); });
        // isSuccess + armors = {Helmet(1): {417, isSystem}}
        Assert.Equal("0801" + "120b" + "0a09" + "0801" + "1205" + "08a1031001", Hex(r.Value));
        k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 1); w.VarintField(2, 500); w.VarintField(3, 1); w.VarintField(4, 1); });
        Assert.EndsWith("900101" + "9a0116" + "0a0908011205" + "08a1031001" + "0a0908041205" + "08f4031001" + "9a0100", k.Equipped());
        // Unequip 417: only Boot stays; an empty field 2 is still written when the plan empties.
        r = k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 1); w.VarintField(2, 417); w.VarintField(4, 1); });
        Assert.Equal("0801" + "120b" + "0a0908041205" + "08f4031001", Hex(r.Value));
        r = k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 1); w.VarintField(2, 500); w.VarintField(4, 1); });
        Assert.Equal("08011200", Hex(r.Value));
        // Plan index 0 or 3, or an armor with no known type: isSuccess=false (empty value), nothing stored.
        Assert.Empty(k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 0); w.VarintField(2, 417); w.VarintField(3, 1); w.VarintField(4, 1); }).Value);
        Assert.Empty(k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 3); w.VarintField(2, 417); w.VarintField(3, 1); w.VarintField(4, 1); }).Value);
        Assert.Empty(k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 2); w.VarintField(2, 999); w.VarintField(3, 1); w.VarintField(4, 1); }).Value);
        // Plan 2 in use comes back as field 18.
        Assert.Equal("0801", Hex(k.Common("UseArmorPlanRequest", w => w.VarintField(1, 2)).Value));
        Assert.Contains("900102", k.Equipped());
        Assert.Empty(k.Common("UseArmorPlanRequest", w => w.VarintField(1, 3)).Value);
    }

    [Fact]
    public void System_armor_type_falls_back_to_the_build_snapshot_only_when_the_runtime_table_is_empty()
    {
        var runtime = new Dictionary<uint, SystemArmorRow> { [417] = new(417, 1) };
        Assert.Equal(1u, EquipHandlers.SystemArmorTypeOf(runtime, 417));
        Assert.Equal(0u, EquipHandlers.SystemArmorTypeOf(runtime, 1));          // a non-empty table is authoritative
        var none = new Dictionary<uint, SystemArmorRow>();
        if (!SystemArmorTypes.IsAvailable)
        {
            Assert.Equal(0u, EquipHandlers.SystemArmorTypeOf(none, 1));         // no snapshot generated: unknown
            // and the plan equip refuses (isSuccess=false), it does not hang
            var k = new OnlineKit();
            Assert.Empty(k.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); w.VarintField(3, 1); w.VarintField(4, 1); }).Value);
            return;
        }
        var (id, type) = SystemArmorTypes.Table.First();
        Assert.Equal(type, EquipHandlers.SystemArmorTypeOf(none, id));
        var kit = new OnlineKit();                                                // config with no system_armor table
        Assert.StartsWith("0801", Hex(kit.Common("EquipPlannedArmorRequest", w => { w.VarintField(1, 1); w.VarintField(2, id); w.VarintField(3, 1); w.VarintField(4, 1); }).Value));
    }

    [Fact]
    public async Task Custom_armor_activation_stores_its_type_for_the_plan_equip()
    {
        var k = new OnlineKit();
        var store = new AvatarStoreHandlers(k.Store, _ => (2, 1));
        var cap = new List<byte[]>();
        var w = new KbeWriter(); w.U32(9001); w.I32(5);
        var b = w.ToArray();
        await store.Handle(new Out(cap), k.Id, 1, 70, new KbeReader(b, 0, b.Length));
        Assert.Equal(5u, k.Acc.Online.Equip.CustomArmorTypes[9001]);
        var r = k.Common("EquipPlannedArmorRequest", q => { q.VarintField(1, 1); q.VarintField(2, 9001); q.VarintField(3, 1); });
        Assert.Equal("0801" + "1209" + "0a07" + "0805" + "1203" + "08a946", Hex(r.Value)); // Cape(5): {9001, custom}
    }

    private sealed class Out(List<byte[]> frames) : IKbeOut
    {
        public Task Send(ushort msgId, byte[] payload) { frames.Add(payload); return Task.CompletedTask; }
    }

    [Fact]
    public void Hidden_armor_types_echo_an_empty_message_and_persist()
    {
        var k = new OnlineKit();
        var r = k.Common("SetHiddenArmorTypesRequest", w => w.PackedUInt32(1, [1, 3]));
        Assert.Empty(r.Value);
        Assert.Equal(1, r.ErrorCode);
        Assert.EndsWith("da01020103", k.Equipped());
    }

    [Fact]
    public void Defense_module_upgrade_levels_up_and_spends_the_grade_materials()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, DefenseModuleRow>>("AllDefenseModules", new Dictionary<uint, DefenseModuleRow> { [3] = new(3, 2, 10) });
        // 0 -> 1 is the activation (nothing spent).
        Assert.Equal("08011001", Hex(k.Common("UpgradeDefenseModuleRequest", w => w.VarintField(1, 3)).Value));
        // Design vector: stored 10, gap 10 -> L 11, 250 stones spent.
        k.Edit(a => { a.Online.Props.DefenseModules[3] = 10; a.WeaponGradeStones = 300; a.WeaponGradeCores[4] = 60; });
        Assert.Equal("0801100b", Hex(k.Common("UpgradeDefenseModuleRequest", w => w.VarintField(1, 3)).Value));
        Assert.Equal(50u, k.Acc.WeaponGradeStones);
        k.Edit(a => a.Online.Props.DefenseModules[3] = 30);
        k.Common("UpgradeDefenseModuleRequest", w => w.VarintField(1, 3));               // L 31: q = 3, 50 Grade_A cores
        Assert.Equal(10u, k.Acc.WeaponGradeCores[4]);
        k.Edit(a => a.Online.Props.DefenseModules[3] = 20);
        k.Common("UpgradeDefenseModuleRequest", w => w.VarintField(1, 3));               // L 21: q = 2, floored at 0
        Assert.Equal(0u, k.Acc.WeaponGradeStones);
        // At the cap (5 x gap = 50): isSuccess=false, level unchanged.
        k.Edit(a => a.Online.Props.DefenseModules[3] = 50);
        Assert.Empty(k.Common("UpgradeDefenseModuleRequest", w => w.VarintField(1, 3)).Value);
        Assert.Equal(50u, k.Acc.Online.Props.DefenseModules[3]);
        Assert.Contains("820204080310" + "32", k.Props());                                 // props 32 {3: 50}
        // An activated module equips into EquippedData 24; an unactivated one is refused.
        Assert.Equal("0801", Hex(k.Common("EquipDefenseModuleRequest", w => { w.VarintField(1, 2); w.VarintField(2, 3); }).Value));
        Assert.Contains("c201" + "08" + "0a0608021202" + "0803", k.Equipped());
        Assert.Empty(k.Common("EquipDefenseModuleRequest", w => { w.VarintField(1, 2); w.VarintField(2, 4); }).Value);
    }

    [Fact]
    public void Personalisation_and_warehouse_equips_reach_the_login()
    {
        var k = new OnlineKit();
        k.Edit(a => { a.Online.Badges.Owned[7] = new BadgeEntry { Grade = 2 }; a.Online.Weapons.Plates[45] = [3]; a.SystemWeapons.Add(45); });
        Assert.Equal("0801", Hex(k.Common("EquipBackgroundFrameRequest", w => w.VarintField(1, 2)).Value));
        Assert.Equal("0801", Hex(k.Common("EquipEntranceEffectRequest", w => w.VarintField(1, 3)).Value));
        Assert.Equal("0801", Hex(k.Common("EquipKillIconRequest", w => w.VarintField(1, 1)).Value));
        Assert.Equal("0801", Hex(k.Common("EquipHunterItemRequest", w => w.VarintField(1, 1)).Value));
        Assert.Equal("0801120206" + "07", Hex(k.Common("UpdateEquippedHonorMedalsRequest", w => w.PackedUInt32(1, [6, 7])).Value));
        Assert.Equal("0801", Hex(k.Common("ModifyEquippedPlayerBadgeRequest", w => w.VarintField(1, 7)).Value));
        Assert.Equal("0802", Hex(k.Common("ModifyEquippedMonsterBadgeRequest", w => w.VarintField(1, 8)).Value));   // not owned
        Assert.Equal("0801", Hex(k.Common("UpdateEquippedWeapons_2_Request", w => w.LenField(1, EquipCodec.EquippedItem(45, true))).Value));
        Assert.Equal("0801", Hex(k.Common("EquipSystemWeaponPlateRequest", w => { w.VarintField(1, 45); w.VarintField(2, 3); }).Value));
        Assert.Empty(k.Common("EquipSystemWeaponPlateRequest", w => { w.VarintField(1, 45); w.VarintField(2, 4); }).Value);
        Assert.Equal("0801", Hex(k.Common("ActiveSystemMouldRequest", w => w.VarintField(1, 12)).Value));
        Assert.Equal("0801", Hex(k.Common("EquipMonsterSkinRequest", w => { w.VarintField(1, 2); w.VarintField(2, 6); }).Value));
        var eq = k.Equipped();
        // 10 player badge, 17 weapons_2, 20 hunter, 21 frame, 22 medals, 25 entrance, 26 kill icon (ascending)
        Assert.Contains("5007" + "8a0106" + "0a04082d1001" + "900101", eq);
        Assert.Contains("a00101" + "a80102" + "b201020607" + "c80103" + "d00101", eq);
        var datas = k.Login();
        Assert.Equal("5a010c", OnlineKit.Chunks(datas, 11));                              // activedSystemMoulds [12]
        Assert.Equal("ca010608021202" + "1806", OnlineKit.Chunks(datas, 25));             // monster 2 skin 6
        Assert.EndsWith("2803", Hex(OnlineKit.Field(OnlineKit.Field(datas, 1), 2)));       // weapon 45: plateNumber 3 (field 5)
    }

    [Fact]
    public void Survival_tool_skin_unlock_persists_and_equips_onto_its_tool()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, uint>>("AllSurvivalModeStrategyToolSkin", new Dictionary<uint, uint> { [31] = 2 });
        var store = new StoreCommonHandlers(k.Store);
        var u = new ProtoWriter(); u.VarintField(1, 59); u.VarintField(2, 2);
        store.Handle(k.Id, "UnlockOrUpgradeSurvivalPropsRequest", u.ToArray());
        u = new ProtoWriter(); u.VarintField(1, 61); u.VarintField(2, 31);
        store.Handle(k.Id, "UnlockOrUpgradeSurvivalPropsRequest", u.ToArray());
        Assert.Equal([31u], k.Acc.Online.Cosmetics.SurvivalToolSkins);
        Assert.Equal("0801", Hex(k.Common("EquipSurvivalPropsRequest", w => { w.VarintField(1, 61); w.VarintField(2, 31); }).Value));
        Assert.Equal("0801", Hex(k.Common("EquipSurvivalPropsRequest", w => { w.VarintField(1, 59); w.VarintField(2, 2); }).Value));
        Assert.Equal("0802", Hex(k.Common("EquipSurvivalPropsRequest", w => { w.VarintField(1, 62); w.VarintField(2, 4); }).Value));  // guard not owned
        // SurvivalModeProps{1 {2: StrategyTool{level 1, skinId 31}}, 2 [31]} and EquippedData 12 = 2.
        Assert.Equal("d2010d" + "0a0808021204" + "0801101f" + "12011f", OnlineKit.Chunks(k.Login(), 26));
        Assert.Contains("6002", k.Equipped());
        Assert.Equal("0801", Hex(k.Common("UnEquipSurvivalPropsRequest", w => { w.VarintField(1, 61); w.VarintField(2, 31); }).Value));
        Assert.Empty(k.Acc.Online.Equip.ToolSkins);
    }

    [Fact]
    public void Unlock_new_emotes_pushes_alias_1_before_the_reply_and_persists()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, ChatPhizRow>>("chat_phiz", new Dictionary<uint, ChatPhizRow>
        {
            [55] = new(55, "Package_1", false), [56] = new(56, "Package_1", false), [75] = new(75, "Weapon_512", false),
        });
        var r = k.Common("UnlockNewEmotesRequest", w => w.LenField(2, "Package_1"u8.ToArray()));
        string list = Hex(RewardList.Encode([new Reward(42, 1, 55), new Reward(42, 1, 56)]));
        Assert.Equal("0801" + "12" + (list.Length / 2).ToString("x2") + list, Hex(r.Value));
        var push = Assert.Single(r.Before);
        Assert.Equal(AvatarDef.Method_notifyReceiveReward, push.Alias);
        Assert.EndsWith(list, OnlineKit.Args(push));
        Assert.Equal([55u, 56u], k.Acc.Online.Cosmetics.ChatPhizs);
        // Unknown package: isSuccess=false, no push, nothing stored.
        r = k.Common("UnlockNewEmotesRequest", w => w.LenField(2, "Nope"u8.ToArray()));
        Assert.Empty(r.Value);
        Assert.Empty(r.Before);
    }

    [Fact]
    public void Skin_equip_answers_alias_30_with_one_item_and_comes_back_at_login()
    {
        var k = new OnlineKit();
        // F1: the wire byte is isSystem (the client sends !IsCustom): a system skin arrives as 1.
        var res = k.Method(AvatarDef.Req.EquippedSkin, w => { w.U32(7); w.U8(1); });   // system skin -> isSystem true
        var p = Assert.Single(res.Pushes);
        Assert.Equal(AvatarDef.Method_onEquippedListChanged, p.Alias);
        Assert.Equal("05000000" + "06000000" + "0a0408071001", OnlineKit.Args(p));
        Assert.True(k.Acc.Online.Equip.SkinIsSystem);
        Assert.StartsWith("080812001a060a0408071001", k.Equipped());                       // skins replaced
        p = Assert.Single(k.Method(AvatarDef.Req.EquippedSkin, w => { w.U32(8); w.U8(0); }).Pushes);
        Assert.Equal("05000000" + "04000000" + "0a020808", OnlineKit.Args(p));            // custom skin (wire 0): isSystem false
        Assert.False(k.Acc.Online.Equip.SkinIsSystem);
    }

    [Fact]
    public void Texture_pkg_equip_answers_200_only_for_an_owned_pack()
    {
        var k = new OnlineKit();
        Assert.Equal("ffffffff" + "05000000", OnlineKit.Args(Assert.Single(k.Method(AvatarDef.Req.EquippedTexturePkg, w => w.U32(5)).Pushes)));
        k.Edit(a => a.TexturePkgs.Add(5));
        var p = Assert.Single(k.Method(AvatarDef.Req.EquippedTexturePkg, w => w.U32(5)).Pushes);
        Assert.Equal(AvatarDef.Method_onEquippedTexturePkgResult, p.Alias);
        Assert.Equal("c8000000" + "05000000", OnlineKit.Args(p));
        Assert.Contains("080812001a002005", k.Equipped());
    }

    [Fact]
    public void Ownership_seed_adds_only_the_ids_not_already_granted()
    {
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyList<IdRow>>("AllSprayProps", new List<IdRow> { new(1, true), new(2, false), new(3, false) });
        k.Config.Preload<IReadOnlyList<IdRow>>("user_icon_frame", new List<IdRow> { new(1, true), new(146, false) });
        k.Config.Preload<IReadOnlyDictionary<uint, ArmorInlayRow>>("armor_inlay", new Dictionary<uint, ArmorInlayRow> { [110] = new(110, 5) });
        k.Config.Preload<IReadOnlyDictionary<uint, ChatPhizRow>>("chat_phiz", new Dictionary<uint, ChatPhizRow> { [1] = new(1, "", true) });
        k.Edit(a => { a.Online.Cosmetics.Sprays.Add(2); a.UserIconFrames.Add(1); });
        var datas = k.Login();
        var props = OnlineKit.Field(datas, 3);
        Assert.Equal("e2010102" + "e201020103", OnlineKit.Chunks(props, 28));          // granted [2], then the seed [1, 3]
        Assert.Equal("520408" + "6e1001", OnlineKit.Chunks(props, 10));                  // card 110 -> count 1
        Assert.Equal("fa010408" + "6e1000", OnlineKit.Chunks(props, 31));                // card 110 -> owned, not "new"
        Assert.Equal("82010101" + "82010292" + "01", OnlineKit.Chunks(datas, 16));       // frame 1 (equipped), seed 146
        Assert.Equal("9a010101", OnlineKit.Chunks(datas, 19));
        // Seed off: only the granted ids.
        k.Settings = new OnlineSettings { OwnAllCosmetics = false };
        Assert.Equal("e2010102", OnlineKit.Chunks(OnlineKit.Field(k.Login(), 3), 28));
        Assert.Equal("", OnlineKit.Chunks(k.Login(), 19));
    }

    // ---- badges ------------------------------------------------------------------------------------------------

    private static void BadgeTable(OnlineKit k) =>
        k.Config.Preload<IReadOnlyDictionary<uint, BadgeRow>>("badge", new Dictionary<uint, BadgeRow>
        {
            [7] = new(7, new Dictionary<uint, BadgeGradeRow> { [2] = new(100, 10), [3] = new(150, 20) }),
            [8] = new(8, new Dictionary<uint, BadgeGradeRow> { [2] = new(90, 10) }),
        });

    [Fact]
    public void Badge_chest_rolls_are_applied_once_server_side_without_alias_1()
    {
        var k = new OnlineKit();
        Assert.Equal("0802", Hex(k.Common("BadgeSlotRequest", w => w.VarintField(2, 1)).Value));   // no table: Limited
        BadgeTable(k);
        k.Edit(a => a.Online.Props.MonsterFactors = 7);
        var r = k.Common("BadgeSlotRequest", w => { w.VarintField(2, 10); w.VarintField(3, 55); });
        Assert.StartsWith("0801", Hex(r.Value));
        Assert.DoesNotContain(r.Before.Concat(r.After), p => p.Alias == AvatarDef.Method_notifyReceiveReward);
        var rewards = RewardList.Decode(OnlineKit.Field(r.Value, 2));
        Assert.Equal(10, rewards.Count);
        Assert.All(rewards, x => Assert.True(x.Type is 53 or 54 && x.ItemId is 7 or 8));
        Assert.Equal(2u, k.Acc.Online.Props.MonsterFactors);                               // 7 - 5
        Assert.All(rewards.Where(x => x.Type == 53), x => Assert.True(k.Acc.Online.Badges.Owned[x.ItemId].Grade >= 2));
    }

    [Fact]
    public void Badge_compose_recover_consume_and_chance_up()
    {
        var k = new OnlineKit();
        BadgeTable(k);
        k.Edit(a => a.Online.Badges.Owned[7] = new BadgeEntry { Grade = 2, Durability = 40, Debris = 25 });
        Assert.Equal("0801" + "1207" + "0803" + "109601" + "1805", Hex(k.Common("ComposeBadgeRequest", w => { w.VarintField(1, 7); w.VarintField(2, 3); }).Value));
        Assert.Equal("0803", Hex(k.Common("ComposeBadgeRequest", w => { w.VarintField(1, 7); w.VarintField(2, 3); }).Value)); // debris short
        Assert.Equal("0802", Hex(k.Common("ComposeBadgeRequest", w => { w.VarintField(1, 7); w.VarintField(2, 5); }).Value)); // unknown grade
        var c = k.Common("ConsumeBadgeDurabilityRequest", w => w.LenField(1, [0x08, 0x07, 0x10, 0xc8, 0x01]));   // {7: 200}
        Assert.Empty(c.Value);
        Assert.Equal(0u, k.Acc.Online.Badges.Owned[7].Durability);                          // floored
        Assert.Equal("0801" + "1207" + "0803" + "109601" + "1802", Hex(k.Common("RecoverBadgeDurabilityRequest", w => { w.VarintField(1, 7); w.VarintField(3, 3); }).Value));
        var p = k.Common("SetBadgeSlotPriorityRequest", w => w.VarintField(1, 8));
        Assert.Equal("08" + "a0aadfd806", Hex(p.Value));                                    // timestamp = now
        Assert.Equal(8u, k.Acc.Records[14]);
        Assert.Equal((uint)OnlineKit.T0, k.Acc.Records[15]);
        Assert.Contains("9a010b" + "0807" + "1207" + "0803109601" + "1802", k.Props());       // props 19 {7: {3, 150, 2}}
    }

    // ---- single mode -------------------------------------------------------------------------------------------

    [Fact]
    public void Single_mode_actions_always_echo_200_and_mirror_the_client_rules()
    {
        var k = new OnlineKit();
        var load = Assert.Single(k.Method(AvatarDef.Req.ReqLoadSingleGame, w => { w.U8(0); w.I32(2); }).Pushes);
        Assert.Equal(AvatarDef.Method_onLoadSingleGameResult, load.Alias);
        Assert.Equal("c8000000" + "00" + "02000000", OnlineKit.Args(load));
        KbePush Act(int action, int value) => Assert.Single(k.Method(AvatarDef.Req.NotifySingleModeAction, w => { w.I32(action); w.I32(value); }).Pushes);
        var p = Act(SingleModeRules.PickBloodPak, 0);
        Assert.Equal(AvatarDef.Method_onSingleModeActionResult, p.Alias);
        Assert.Equal("c8000000" + "05000000" + "00000000", OnlineKit.Args(p));
        Act(SingleModeRules.UseBloodPak, 0);
        Act(SingleModeRules.Respawn, 0);                                                    // device-seen soft lock: (7, 0)
        Act(SingleModeRules.LevelFinished, 0);                                              // (5*1+10)*2 = 30 points
        Act(SingleModeRules.KillEnemy, 4);                                                  // exp += 2*4, points += 4
        var s = k.Acc.Online.Single;
        Assert.Equal(new SingleModeRecordState { Level = 2, Difficulty = 2, Point = 34, RespawnLimit = 4, Exp = 8 },
            s.Record!, new RecordEq());
        Assert.Equal(34, s.TotalPoint);
        Assert.Equal(34, k.Acc.Online.Daily.Values[DailyKeys.SinglePoints]);
        // AvatarData 12 = {2 totalPoint 34, 4 record{1 level 2, 2 difficulty 2, 3 point 34, 4 respawn 4, 7 exp 8}}
        Assert.Equal("620e" + "1022" + "220a" + "0802" + "1002" + "1822" + "2004" + "3808", OnlineKit.Chunks(k.Login(), 12));
        // Cash gift box needs 300 points.
        Assert.Equal("ffffffff", OnlineKit.Args(Assert.Single(k.Method(AvatarDef.Req.ReqSingleModeCashGiftbox).Pushes)));
        k.Edit(a => a.Online.Single.TotalPoint = 310);
        Assert.Equal("c8000000", OnlineKit.Args(Assert.Single(k.Method(AvatarDef.Req.ReqSingleModeCashGiftbox).Pushes)));
        Assert.Equal(10, k.Acc.Online.Single.TotalPoint);
        Act(SingleModeRules.GameOver, 0);
        Assert.Null(k.Acc.Online.Single.Record);
    }

    [Fact]
    public void Single_mode_points_respect_the_daily_cap_and_level_4_passes()
    {
        var k = new OnlineKit();
        k.Config.Preload("const", new ConstRow(1, 3, 10, 50, 50));
        k.Method(AvatarDef.Req.ReqLoadSingleGame, w => { w.U8(0); w.I32(3); });
        k.Edit(a => a.Online.Single.Record!.Level = 4);
        k.Method(AvatarDef.Req.NotifySingleModeAction, w => { w.I32(SingleModeRules.LevelFinished); w.I32(0); });   // (20+10)*3 = 90, cap 50
        var s = k.Acc.Online.Single;
        Assert.Equal(50, s.TotalPoint);
        Assert.Equal(3, s.PassDifficulty);
        Assert.Equal(250, s.HighestScore);
        Assert.Equal(0, s.Record!.Level);
        k.Method(AvatarDef.Req.NotifySingleModeAction, w => { w.I32(SingleModeRules.KillEnemy); w.I32(9); });
        Assert.Equal(50, k.Acc.Online.Single.TotalPoint);                                   // cap reached today
    }

    [Fact]
    public void Single_mode_rules_report_a_change_only_when_a_field_moved()
    {
        var s = new SingleModeState();
        int Take(int want) => want;
        Assert.False(SingleModeRules.Apply(s, SingleModeRules.KillEnemy, 4, Take));          // no record
        Assert.False(SingleModeRules.Apply(s, SingleModeRules.GameOver, 0, Take));           // nothing to clear
        SingleModeRules.NewRecord(s, 2);
        Assert.False(SingleModeRules.Apply(s, SingleModeRules.PickCoin, 1, Take));
        Assert.False(SingleModeRules.Apply(s, 99, 1, Take));                                  // unknown action
        Assert.False(SingleModeRules.Apply(s, SingleModeRules.KillEnemy, 0, Take));          // nothing granted
        Assert.False(SingleModeRules.Apply(s, SingleModeRules.KillEnemy, -3, Take));
        Assert.True(SingleModeRules.Apply(s, SingleModeRules.PickBloodPak, 0, Take));
        Assert.True(SingleModeRules.Apply(s, SingleModeRules.KillEnemy, 4, _ => 0));         // exp moves at the cap
        Assert.True(SingleModeRules.Apply(s, SingleModeRules.GameOver, 0, Take));
        Assert.Null(s.Record);
    }

    [Fact]
    public void Cancel_match_and_req_match_close_their_spinners()
    {
        var k = new OnlineKit();
        var c = Assert.Single(k.Method(AvatarDef.Req.ReqCancelMatch).Pushes);
        Assert.Equal((AvatarDef.Method_onCancelMatchResult, "c8000000"), (c.Alias, OnlineKit.Args(c)));
        var m = Assert.Single(k.Method(AvatarDef.Req.ReqMatch, w => { w.I32(1); w.U32(2); w.I32(3); w.Unicode("v"); }).Pushes);
        Assert.Equal((AvatarDef.Method_onReqMatchResult, "ffffffff0000000000000000"), (m.Alias, OnlineKit.Args(m)));
    }

    [Fact]
    public void Custom_mode_result_answers_alias_22_and_records_the_match()
    {
        var k = new OnlineKit();
        var r = new ProtoWriter(); r.VarintField(1, 11); r.VarintField(4, 1); r.VarintField(5, 2); r.VarintField(16, 1_796_700_000);
        var p = Assert.Single(k.Method(AvatarDef.Req.CompetitionResult, w => w.Blob(r.ToArray())).Pushes);
        Assert.Equal(AvatarDef.Method_onCompetitionResult, p.Alias);
        // 200, rating S (1), coins 100+20+100 = 220, exp 50+10+50 = 110, flag 0
        Assert.Equal("c8000000" + "01000000" + "dc000000" + "6e000000" + "00", OnlineKit.Args(p));
        Assert.Single(k.Acc.MatchHistory);
    }

    private sealed class RecordEq : IEqualityComparer<SingleModeRecordState>
    {
        public bool Equals(SingleModeRecordState? a, SingleModeRecordState? b) => a != null && b != null &&
            (a.Level, a.Difficulty, a.Point, a.RespawnLimit, a.BloodPakNum, a.BulletPakNum, a.Exp) ==
            (b.Level, b.Difficulty, b.Point, b.RespawnLimit, b.BloodPakNum, b.BulletPakNum, b.Exp);
        public int GetHashCode(SingleModeRecordState o) => o.Level;
    }
}
