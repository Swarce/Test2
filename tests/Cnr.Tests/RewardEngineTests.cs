using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Rewards;

namespace Cnr.Tests;

/// <summary>
/// The reward engine (online-full.md §1.3): one vector per PropsType row — apply, check the persisted state, and check that the
/// login AvatarData carries the field (or, for state that is not in AvatarData, the push that refreshes it). The rows
/// mirror the client's AddRewardsToUserData switch as the research verifiers decoded it. Synthetic data only.
/// </summary>
public sealed class RewardEngineTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_796_724_000);
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    private static AppliedRewards Apply(LocalAccount a, params Reward[] rewards) => Apply(a, GameConfig.Empty, RewardSource.ClientApplies, rewards);

    private static AppliedRewards Apply(LocalAccount a, GameConfig cfg, RewardSource src, params Reward[] rewards)
        => RewardEngine.Apply(a, rewards, src, Now, cfg);

    private static Reward R(uint type, uint num, uint item = 0, uint level = 0) => new(type, num, item, level);

    /// <summary>The raw chunks of <paramref name="field"/> in a message (concatenated, hex).</summary>
    private static string Field(byte[] msg, int field)
        => string.Concat(FieldChunks.Split(msg).Items.Where(c => c.Field == field).Select(c => Hex(c.Raw)));

    private static byte[] Datas(LocalAccount a) => AvatarDataBuilder.Build(a, _ => (1, 1));
    private static byte[] Props(LocalAccount a) => FieldChunks.Payload(FieldChunks.Split(Datas(a)).Items.First(c => c.Field == 3).Raw);
    private static string PropsField(LocalAccount a, int field) => Field(Props(a), field);
    private static string TopField(LocalAccount a, int field) => Field(Datas(a), field);

    [Theory]
    [InlineData(1u)] [InlineData(2u)] [InlineData(3u)] [InlineData(10u)] [InlineData(12u)]   // pinned KBE props
    [InlineData(15u)] [InlineData(25u)] [InlineData(38u)] [InlineData(47u)] [InlineData(78u)] // skipped by the client too
    public void Pinned_and_skipped_types_are_echoed_only(uint type)
    {
        var a = new LocalAccount();
        var before = Hex(Datas(a));
        var res = Apply(a, R(type, 500, 3));
        Assert.Single(res.Granted);
        Assert.Equal(type, res.Granted[0].Type);
        Assert.Empty(res.Before); Assert.Empty(res.After);
        Assert.Equal(before, Hex(Datas(a)));
    }

    [Fact]
    public void Weapon_is_owned_with_its_level_and_retires_try_and_cut_cards()
    {
        var a = new LocalAccount();
        a.Online.Props.TryCards[45] = new TryCard { Level = 1, Expire = 9 };
        a.Online.Props.CutCards[45] = new CutCard { Cut = 0.5f, Expire = 9 };
        Apply(a, R(4, 1, 45, 3));
        Assert.Equal([45u], a.SystemWeapons);
        Assert.Equal(3u, a.WeaponLevels[45]);
        Assert.Empty(a.Online.Props.TryCards); Assert.Empty(a.Online.Props.CutCards);
        Assert.Equal("0a08082d120408011003", TopField(a, 1));                       // {45: WeaponExtraData{grade 1, level 3}}
    }

    [Fact]
    public void Skin_armor_weapon_skin_fly_effect_monster_and_character_items_join_their_lists()
    {
        var a = new LocalAccount();
        Apply(a, R(5, 1, 100), R(16, 1, 417), R(31, 1, 552), R(43, 1, 69), R(50, 1, 3), R(51, 1, 75), R(5, 1, 100));
        Assert.Equal([100u], a.SystemSkins);
        Assert.Equal("120164", TopField(a, 2));
        Assert.Equal([417u], a.SystemArmors);
        Assert.Equal(TestData.SystemArmorEntry(a.AvatarId, 417), TopField(a, 10));
        Assert.Equal("7202a804", TopField(a, 14));
        Assert.Equal("aa010145", TopField(a, 21));
        Assert.Equal("ba010103", TopField(a, 23));
        Assert.Equal("c201014b", TopField(a, 24));
    }

    [Fact]
    public void Try_card_sets_level_and_expiry_extends_and_is_skipped_below_the_owned_level()
    {
        var a = new LocalAccount();
        Apply(a, R(6, 3600, 45, 2));
        var card = a.Online.Props.TryCards[45];
        Assert.Equal((2u, 1_796_727_600UL), (card.Level, card.Expire));
        Apply(a, R(6, 600, 45, 1));                                                     // extends, keeps the higher level
        Assert.Equal((2u, 1_796_728_200UL), (a.Online.Props.TryCards[45].Level, a.Online.Props.TryCards[45].Expire));
        // props 3: {45: WeaponTryCard{1 level 2, 2 expire}}
        Assert.Equal("1a0c082d120808021088cbdfd806", PropsField(a, 3));
        var owner = new LocalAccount(); owner.SystemWeapons.Add(45); owner.WeaponLevels[45] = 5;
        Apply(owner, R(6, 3600, 45, 3));
        Assert.Empty(owner.Online.Props.TryCards);
    }

    [Fact]
    public void Cut_card_carries_the_float_cut()
    {
        var a = new LocalAccount();
        Apply(a, new Reward(7, 60, 45) { Cut = 0.5f });
        Assert.Equal(0.5f, a.Online.Props.CutCards[45].Cut);
        Assert.Equal("220f082d120b0d0000003f10dcaadfd806", PropsField(a, 4)); // {1 cut 0.5f, 2 expire now+60}
    }

    [Fact]
    public void Counter_props_add_up_and_come_back_in_props()
    {
        var a = new LocalAccount();
        Apply(a, R(8, 2), R(9, 1), R(45, 7), R(55, 5), R(28, 100), R(28, 50));
        Assert.Equal("0802", PropsField(a, 1));
        Assert.Equal("1001", PropsField(a, 2));
        Assert.Equal("8001" + "96", PropsField(a, 16)[..6]);                             // grade stones 150
        Assert.Equal("9001" + "07", PropsField(a, 18));
        Assert.Equal("a001" + "05", PropsField(a, 20));
    }

    [Fact]
    public void Guild_fund_and_atp_go_to_the_guild_record_only_in_a_guild()
    {
        var a = new LocalAccount();
        Apply(a, R(11, 100), R(14, 10));
        Assert.Null(a.Online.Guild);
        a.Online.Guild = new GuildState();
        Apply(a, R(11, 100), R(14, 10));
        Assert.Equal((100, 10), (a.Online.Guild.Funds, a.Online.Guild.Atp));
    }

    [Theory]
    [InlineData(17u, 5)] [InlineData(18u, 6)] [InlineData(19u, 7)]
    public void Debris_17_18_19_are_persisted_and_refreshed_by_alias_46_after_the_reply(uint type, int field)
    {
        var a = new LocalAccount();
        Apply(a, R(type, 30));
        var res = Apply(a, R(type, 10));
        var push = Assert.Single(res.After);
        Assert.Equal(AvatarDef.Method_onPropsChanged, push.Alias);
        var r = new KbeReader(push.Args, 0, push.Args.Length);
        Assert.Equal(((int)type, 40), (r.I32(), r.I32()));                               // absolute, not the delta
        Assert.Equal(Hex([(byte)(field << 3), 40]), PropsField(a, field));
    }

    [Fact]
    public void Weapon_effect_armor_effect_and_debris_maps()
    {
        var a = new LocalAccount();
        Apply(a, R(21, 3, 9), R(22, 2, 4), R(26, 5, 1), R(29, 6, 2), R(56, 1, 75), R(57, 2, 69));
        Assert.Equal([9u], a.WeaponEffects);
        Assert.Equal(3u, a.WeaponEffectCounts[9]);
        Assert.Equal("4204080910" + "03", PropsField(a, 8));
        Assert.Equal("4a0408041002", PropsField(a, 9));
        Assert.Equal("6a0408011005", PropsField(a, 13));
        Assert.Equal("720408021006", PropsField(a, 14));
        Assert.Equal("b20104084b1001", PropsField(a, 22));
        Assert.Equal("aa0104084510" + "02", PropsField(a, 21));
    }

    [Fact]
    public void Armor_inlay_card_counts_and_marks_it_new()
    {
        var a = new LocalAccount();
        Apply(a, R(23, 2, 1101));
        Assert.Equal(2u, a.Online.Props.ArmorInlayCards[1101]);
        Assert.True(a.Online.Props.NewArmorInlayCards[1101]);
        Assert.Equal("520508cd081002", PropsField(a, 10));
        Assert.Equal("fa010508cd081001", PropsField(a, 31));
    }

    [Fact]
    public void Weapon_inlay_debris_is_refreshed_by_alias_46_and_cards_and_cores_and_components_count()
    {
        var a = new LocalAccount();
        var res = Apply(a, R(27, 50), R(30, 1, 7), R(30, 2, 7), R(32, 5, 4), R(33, 3, 5));
        Assert.Equal(AvatarDef.Method_onPropsChanged, Assert.Single(res.After).Alias);
        Assert.Equal("6032", PropsField(a, 12));
        Assert.Equal("5a0408071003", PropsField(a, 11));
        Assert.Equal("7a0408041005", PropsField(a, 15));
        Assert.Equal("8a010408051003", PropsField(a, 17));
    }

    [Fact]
    public void Vip_day_extends_the_social_vip()
    {
        var a = new LocalAccount();
        Apply(a, R(35, 30));
        Apply(a, R(35, 1));
        Assert.Equal((uint)(1_796_724_000 + 31 * 86400), a.Online.Benefit.Vips[RewardEngine.VipSocial]);
        Assert.StartsWith("8a01", TopField(a, 17));                                     // map<int32 VIPType, uint32 expire>
    }

    [Fact]
    public void Icon_frames_and_chat_bubbles_join_the_existing_lists()
    {
        var a = new LocalAccount();
        Apply(a, R(36, 1, 146), R(39, 1, 12));
        Assert.Equal("820102920" + "1", TopField(a, 16));
        Assert.Equal("9201010c", TopField(a, 18));
    }

    [Fact]
    public void Energy_and_battle_pass_exp_persist_and_push_props_notifies_after()
    {
        var a = new LocalAccount();
        var res = Apply(a, R(37, 5), R(41, 100));
        Assert.Equal((5u, 100u), (a.Online.BattlePass.EnergyPoints, a.Online.BattlePass.Exp));
        Assert.True(res.EnergyChanged); Assert.True(res.BpExpChanged);
        var push = Assert.Single(res.After);
        Assert.Equal(AvatarDef.Method_onServerNotifyList, push.Alias);
        // ServerNotifyList{ {6 props{1: 37}}, {6 props{1: 41}} }
        Assert.Equal("0c000000" + "0a0432020825" + "0a0432020829", Hex(push.Args));
    }

    [Fact]
    public void Achievement_points_and_event_vip_items_go_to_their_states_and_light_event_items_are_echoed_only()
    {
        var a = new LocalAccount();
        var before = Hex(Datas(a));
        var res = Apply(a, R(86, 50, 1), R(86, 7, 2));                 // the Halloween light event is removed: no state
        Assert.Equal(2, res.Granted.Count);
        Assert.Equal(before, Hex(Datas(a)));
        Apply(a, R(40, 20), R(44, 3));
        Assert.Equal(20, a.Online.Tasks.AchievementPoint);
        Assert.Equal(3u, a.Online.Events.Vip.ItemCount);
    }

    [Fact]
    public void Cosmetic_families_are_owned_and_emitted()
    {
        var a = new LocalAccount();
        Apply(a, R(42, 1, 55), R(73, 1, 2), R(74, 1, 10), R(81, 1, 12), R(70, 1, 5), R(76, 1, 3), R(80, 1, 2), R(85, 1, 1), R(42, 1, 55));
        Assert.Equal("9a010137", TopField(a, 19));
        Assert.Equal("8a020102", TopField(a, 33));
        Assert.Equal("9202010a", TopField(a, 34));
        Assert.Equal("aa02010c", TopField(a, 37));
        Assert.Equal("e2010105", PropsField(a, 28));
        Assert.Equal("f2010103", PropsField(a, 30));
        Assert.Equal("8a020102", PropsField(a, 33));
        Assert.Equal("a2020101", PropsField(a, 36));
    }

    [Fact]
    public void Badge_new_raised_or_debris_and_badge_debris()
    {
        var cfg = new GameConfig(null).Preload<IReadOnlyDictionary<uint, BadgeRow>>("badge", new Dictionary<uint, BadgeRow>
        {
            [7] = new(7, new Dictionary<uint, BadgeGradeRow> { [2] = new(50, 10), [3] = new(80, 20) }),
        });
        var a = new LocalAccount();
        Apply(a, cfg, RewardSource.ClientApplies, R(53, 1, 7, 2));
        Assert.Equal((2u, 50u, 0u), (a.Online.Badges.Owned[7].Grade, a.Online.Badges.Owned[7].Durability, a.Online.Badges.Owned[7].Debris));
        Apply(a, cfg, RewardSource.ClientApplies, R(53, 1, 7, 3));                     // higher grade: raised
        Assert.Equal((3u, 80u), (a.Online.Badges.Owned[7].Grade, a.Online.Badges.Owned[7].Durability));
        Apply(a, cfg, RewardSource.ClientApplies, R(53, 1, 7, 2), R(54, 4, 7));          // lower grade: debris; + 4 debris
        Assert.Equal(5u, a.Online.Badges.Owned[7].Debris);
        Assert.Equal("9a010a08071206080310501805", PropsField(a, 19));
    }

    [Fact]
    public void Homeland_items_coins_crystals_baits_and_fish()
    {
        var a = new LocalAccount();
        var res = Apply(a, R(58, 1, 3030), R(60, 200), R(65, 20), R(67, 20, 1), R(68, 2, 18));
        var h = a.Online.Homeland;
        Assert.True(res.HomelandChanged);
        Assert.Equal((1u, 200u, 20u, 20u, 2u), (h.Props[3030], h.Coins, h.Crystals, h.Baits[1], h.Fishes[18]));
        Assert.Empty(res.Before); Assert.Empty(res.After);
    }

    [Fact]
    public void Fishing_rods_get_new_seq_ids_and_the_notice_goes_before_the_reply()
    {
        var a = new LocalAccount();
        var res = Apply(a, R(66, 2, 3));
        Assert.Equal(3u, a.Online.Homeland.NextRodSeq);
        Assert.Equal((3u, RewardEngine.DefaultRodPersistance), (a.Online.Homeland.Rods[1].RodId, a.Online.Homeland.Rods[2].Persistance));
        var push = Assert.Single(res.Before);
        Assert.Equal(AvatarDef.Method_onServerNotifyList, push.Alias);
        var body = Hex(push.Args);
        Assert.Contains(Hex("AddFishingRodsNotice"u8.ToArray()), body);
        Assert.Contains(Hex("type.googleapis.com/riovox.protocol.homeland.client.AddFishingRodsNotice"u8.ToArray()), body);
        Assert.EndsWith("1208" + "0803" + "1014" + "1a020102", body);                    // Any.value {1 rodId 3, 2 persistance 20, 3 seqIds [1,2]}
    }

    [Fact]
    public void Survival_props_and_tool_skins()
    {
        var a = new LocalAccount();
        Apply(a, R(59, 1, 5), R(61, 1, 501), R(62, 1, 2), R(63, 1, 18), R(64, 1, 4));
        Assert.Equal(1u, a.SurvivalStrategyTools[5]);
        Assert.Equal([501u], a.Online.Cosmetics.SurvivalToolSkins);
        Assert.Equal("d201150a060805120208011202f5031a01022201122a0104", TopField(a, 26));
    }

    [Fact]
    public void Gift_box_in_bank_is_set_not_added()
    {
        var a = new LocalAccount();
        Apply(a, R(72, 5), R(72, 3));
        Assert.Equal("e80103", PropsField(a, 29));
    }

    [Fact]
    public void Weapon_plates_defense_modules_and_coupons_and_modifiers()
    {
        var a = new LocalAccount();
        Apply(a, R(75, 1, 45, 7), R(75, 1, 45, 9), R(77, 1, 3, 0), R(77, 1, 3, 2), R(83, 100), R(84, 10, 3));
        Assert.Equal([7u, 9u], a.Online.Weapons.Plates[45]);
        Assert.Equal("fa0108082d12040a020709", TopField(a, 31));
        Assert.Equal(2u, a.Online.Props.DefenseModules[3]);                               // max(level, 1), never lowered
        Assert.Equal("82020408031002", PropsField(a, 32));
        Assert.Equal("900264", PropsField(a, 34));
        Assert.Equal("9a020408031" + "00a", PropsField(a, 35));
    }

    [Fact]
    public void Weapon_relation_is_clamped_and_only_for_weapons_with_relations()
    {
        var cfg = new GameConfig(null).Preload<IReadOnlyDictionary<uint, SystemWeaponRow>>("system_weapon", new Dictionary<uint, SystemWeaponRow>
        {
            [512] = new(512, 17, 1, 4, [new(1, 100, []), new(2, 300, [])]),
            [45] = new(45, 2, 1, 1, []),
        });
        var a = new LocalAccount();
        Apply(a, cfg, RewardSource.ClientApplies, R(82, 140, 512), R(82, 40, 45));
        Assert.Equal(140u, a.Online.Weapons.Relations[512].Value);
        Assert.False(a.Online.Weapons.Relations.ContainsKey(45));
        Apply(a, cfg, RewardSource.ClientApplies, R(82, 1000, 512));
        Assert.Equal(300u, a.Online.Weapons.Relations[512].Value);
        Assert.Equal("b20208088004120308ac02", TopField(a, 38));
    }

    [Fact]
    public void Server_push_source_adds_alias_1_before_and_client_applies_does_not()
    {
        var a = new LocalAccount();
        var res = Apply(a, GameConfig.Empty, RewardSource.ServerPush, R(9, 1), R(28, 1000));
        var push = Assert.Single(res.Before);
        Assert.Equal(AvatarDef.Method_notifyReceiveReward, push.Alias);
        // BLOB RewardList{ {type 9, num 1}, {type 28, num 1000} }
        Assert.Equal("0d000000" + "0a0408091001" + "0a05081c10e807", Hex(push.Args));
        Assert.Empty(Apply(a, R(9, 1)).Before);
    }

    [Fact]
    public void Reward_list_round_trips()
    {
        var list = new List<Reward> { new(4, 1, 45, 3), new(7, 60, 45) { Cut = 0.25f, FixedLimit = true }, new(28, 0) };
        var bytes = RewardList.Encode(list);
        var back = RewardList.Decode(bytes);
        Assert.Equal(Hex(bytes), Hex(RewardList.Encode(back)));
        Assert.Equal(0.25f, back[1].Cut);
        Assert.True(back[1].FixedLimit);
    }
}
