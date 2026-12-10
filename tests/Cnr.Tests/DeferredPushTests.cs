using System.Net.Sockets;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Profile;

namespace Cnr.Tests;

/// <summary>
/// Deferred avatar research items R-2 (alias 42 onModeAchievementUpdate), R-6 (alias 79 BattleSeason RemoveConfig and
/// the PhotonBattleResult.scores prerequisite) and R-4 (alias 87 onSyncPlayerLogins, utype 117 / alias 70, AvatarPropsData
/// fields 15/16, the utype 98 upgrade-cost mirror). Byte vectors are the ones in the research notes (generated with the
/// protobuf runtime over the client's descriptors and re-encoded independently by their verifiers). Ids: avatar_table.txt
/// lines 147 (42), 175 (70), 184 (79), 192 (87), 95 (117), 77 (98). Data is synthetic. Expected client behaviour comes
/// from its disassembly; to be confirmed on a device.
/// </summary>
public sealed class DeferredPushTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    /// <summary>2026-12-08T10:00:00Z; its UTC midnight is 1796688000 (0x6B174880).</summary>
    private const long T0 = 1_796_724_000;
    private const uint Today = 1_796_688_000;

    private sealed class TestClock(long unix) : IClock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(unix);
    }

    private sealed class Capture : IKbeOut
    {
        public readonly List<string> Frames = [];
        public Task Send(ushort msgId, byte[] payload)
        {
            var w = new KbeWriter(); w.U16(msgId); w.U16((ushort)payload.Length); w.Raw(payload);
            Frames.Add(Hex(w.ToArray()));
            return Task.CompletedTask;
        }
    }

    /// <summary>The 506 frame for an Avatar method on eid 1, framed as KbeListener frames it.</summary>
    private static string Frame(byte alias, byte[] args)
    {
        var payload = KbeMsg.RemoteMethodCall(1, AvatarDef.UseMethodAlias, alias, args);
        var w = new KbeWriter(); w.U16(KbeMsg.Client_onRemoteMethodCall); w.U16((ushort)payload.Length); w.Raw(payload);
        return Hex(w.ToArray());
    }

    private static string FrameHex(ushort id, KbeReader r)
    {
        var w = new KbeWriter(); w.U16(id); w.U16((ushort)(r.End - r.Pos)); while (r.Pos < r.End) w.U8(r.U8());
        return Hex(w.ToArray());
    }

    // ---- R-2: alias 42 onModeAchievementUpdate ----------------------------------------------------------------

    private static readonly MatchTotals Sample1 = new(Total: 3, Wins: 2, Kills: 75, Deaths: 20, Assists: 0, Time: 1260, Mvp: 1, LastShownTime: 0);

    [Fact]
    public void Mode_achievement_blob_and_frame_match_R2_sample_1()
    {
        Assert.Equal("08031002184b281430ec093801", Hex(AvatarProfileCodec.ModeAchievementDataBytes(Sample1)));
        Assert.Equal("020000000d00000008031002184b281430ec093801", Hex(AvatarProfileCodec.ModeAchievementUpdateArgs(2, Sample1)));
        Assert.Equal("fa011a00010000002a020000000d00000008031002184b281430ec093801",
            Frame(AvatarDef.Method_onModeAchievementUpdate, AvatarProfileCodec.ModeAchievementUpdateArgs(2, Sample1)));
        // The empty-blob edge (all zeros, mode 5) is legal: the client stores an all-zero entry.
        Assert.Equal("fa010d00010000002a0500000000000000",
            Frame(AvatarDef.Method_onModeAchievementUpdate, AvatarProfileCodec.ModeAchievementUpdateArgs(5, default)));
    }

    [Fact]
    public void Mode_achievement_blob_is_byte_identical_to_the_login_field_5_entry_value()
    {
        var w = new ProtoWriter();
        AvatarProfileCodec.WriteAchievements(w, new SortedDictionary<uint, MatchTotals> { [2] = Sample1 });
        Assert.Equal("2a130a110802120d08031002184b281430ec093801", Hex(w.ToArray()));   // entry = 08 02 12 0d + the same 13 bytes
        Assert.EndsWith(Hex(AvatarProfileCodec.ModeAchievementDataBytes(Sample1)), Hex(w.ToArray()));
    }

    private static ResultCodec.MatchResult Match(uint mode, bool win, ulong createTime) =>
        new(win, 1, 0) { Mode = mode, Deaths = 1, LastTime = 10, CreateTime = createTime };

    [Fact]
    public void Mode_totals_keep_counting_past_the_200_stored_matches()
    {
        var (store, acc, _, _, dir) = NewProfile();
        // 200 mode-2 matches, the oldest the only win; then match 201, a loss, pushes the win out of the history.
        for (ulong i = 1; i <= MatchHistory.Max; i++) Assert.True(MatchHistory.Record(store, acc.AccountId, Match(2, i == 1, 1_700_000_000 + i)));
        Assert.True(MatchHistory.Record(store, acc.AccountId, Match(2, false, 1_700_001_000)));
        var a = store.Get(acc.AccountId)!;
        Assert.Equal(MatchHistory.Max, a.MatchHistory.Count);
        Assert.Equal(0u, MatchHistory.ByMode(a.MatchHistory)[2].Wins);                    // the trimmed window lost the win
        var t = MatchHistory.ModeTotalsOf(a)[2];
        Assert.Equal((201u, 1u, 201u, 201u, 2010u, 0u), (t.Total, t.Wins, t.Kills, t.Deaths, t.Time, t.Mvp));
        // alias 42 args (python-checked): mode 2, blob {1:201, 2:1, 3:201, 5:201, 6:2010}.
        Assert.Equal("020000000e00000008c901100118c90128c90130da0f", Hex(AvatarProfileCodec.ModeAchievementUpdateArgs(2, t)));
        // The login field 5 carries the same totals.
        Assert.Contains("2a140a120802120e08c901100118c90128c90130da0f", Hex(AvatarDataBuilder.Build(a)));
        // A resend changes nothing (no double count); the counters survive a reload; snapshots are deep.
        Assert.False(MatchHistory.Record(store, acc.AccountId, Match(2, false, 1_700_001_000)));
        var again = new AccountStore(dir, new TestClock(T0)).Get(acc.AccountId)!;
        Assert.Equal(t, MatchHistory.ModeTotalsOf(again)[2]);
        again.ModeCounters![2].Total = 1;
        Assert.Equal(201u, store.Get(acc.AccountId)!.ModeCounters![2].Total);
        // AllMode 0 is recorded in the history but never counted.
        Assert.True(MatchHistory.Record(store, acc.AccountId, Match(0, true, 1_700_002_000)));
        Assert.Equal([2u], MatchHistory.ModeTotalsOf(store.Get(acc.AccountId)!).Keys.ToArray());
    }

    [Fact]
    public void An_old_save_reads_its_history_until_the_next_match_seeds_the_running_totals()
    {
        var dir = TestData.TempDir();
        File.WriteAllText(Path.Combine(dir, "accounts.json"), """
            {"Version":1,"NextId":10000002,"Accounts":[{"AccountId":10000001,"AvatarId":10000001,"AccountName":"tester",
             "NextMatchId":3,"MatchHistory":[
              {"Id":1,"Mode":2,"IsWin":true,"Kills":1,"Deaths":1,"CreateTime":1700000001,"LastTime":10,"RecordedAt":1700000001},
              {"Id":2,"Mode":2,"IsWin":false,"Kills":1,"Deaths":1,"CreateTime":1700000002,"LastTime":10,"RecordedAt":1700000002}]}]}
            """);
        var store = new AccountStore(dir, new TestClock(T0));
        var legacy = store.Get(10_000_001)!;
        Assert.Null(legacy.ModeCounters);
        Assert.Equal(MatchHistory.ByMode(legacy.MatchHistory)[2], MatchHistory.ModeTotalsOf(legacy)[2]);
        Assert.Contains("2a100a0e0802120a08021001180228023014", Hex(AvatarDataBuilder.Build(legacy)));   // {1:2,2:1,3:2,5:2,6:20}

        Assert.True(MatchHistory.Record(store, 10_000_001, Match(2, false, 1_700_000_003)));
        var a = new AccountStore(dir, new TestClock(T0)).Get(10_000_001)!;
        Assert.NotNull(a.ModeCounters);
        Assert.Equal("0803100118032803301e", Hex(AvatarProfileCodec.ModeAchievementDataBytes(MatchHistory.ModeTotalsOf(a)[2])));
    }

    // ---- R-6: alias 79 BattleSeason RemoveConfig, PhotonBattleResult.scores -----------------------------------

    [Fact]
    public void Battle_season_remove_config_matches_V20_and_V21()
    {
        Assert.Equal("0a1222100a0e0a0c426174746c65536561736f6e", Hex(ServerNotifyCodec.RemoveConfigList("BattleSeason")));
        Assert.Equal("fa011d00010000004f140000000a1222100a0e0a0c426174746c65536561736f6e",
            Frame(AvatarDef.Method_onServerNotifyList, ServerNotifyCodec.BattleSeasonRemovedArgs()));
    }

    /// <summary>Every field-4 (scores) map entry of one PhotonBattleResult, in wire order.</summary>
    private static List<(ulong Key, ulong Value)> Scores(byte[] result)
    {
        var list = new List<(ulong, ulong)>();
        var r = new ProtoReader(result);
        while (r.ReadTag(out int f, out int wt))
        {
            if (f != 4 || wt != 2) { r.Skip(wt); continue; }
            var e = new ProtoReader(r.Bytes());
            ulong k = ulong.MaxValue, v = ulong.MaxValue;
            while (e.ReadTag(out int ef, out int ew))
            {
                if (ef == 1 && ew == 0) k = e.Varint();
                else if (ef == 2 && ew == 0) v = e.Varint();
                else e.Skip(ew);
            }
            list.Add((k, v));
        }
        return list;
    }

    [Fact]
    public void Every_battle_result_carries_scores_with_the_own_team_key_0()
    {
        var a = new LocalAccount { AvatarId = 10_000_001 };
        var win = new MatchRecord { Id = 1, Mode = 2, IsWin = true, Kills = 5, Deaths = 2, CreateTime = 1_700_000_000 };
        var loss = new MatchRecord { Id = 2, Mode = 2, IsWin = false, Kills = 5, Deaths = 2, CreateTime = 1_700_000_000 };
        // win -> result sign(1 - 0) = Victory; loss -> sign(0 - 1) = Lost. Both keys written explicitly (also 0 values).
        Assert.Equal([(0ul, 1ul), (1ul, 0ul)], Scores(ProfileApiCodec.PhotonBattleResult(a, win, 0)));
        Assert.Equal([(0ul, 0ul), (1ul, 1ul)], Scores(ProfileApiCodec.PhotonBattleResult(a, loss, 0)));
        Assert.Contains("220408001001220408011000", Hex(ProfileApiCodec.PhotonBattleResult(a, win, 0)));
        Assert.Contains("220408001000220408011001", Hex(ProfileApiCodec.PhotonBattleResult(a, loss, 0)));
    }

    // ---- R-4: alias 87, utype 117 / alias 70 --------------------------------------------------------------------

    [Fact]
    public void Sync_player_logins_frames_match_V_R4_1_and_2()
    {
        var fresh = new LocalAccount { LoginsYear = 2026, LoginsMonth = 12 };
        Assert.Equal("fa01150001000000570000000000000000ea0700000c000000", Frame(AvatarDef.Method_onSyncPlayerLogins, PlayerLogins.SyncArgs(fresh)));
        var three = new LocalAccount { LoginsLastReceivedDate = Today, LoginsCount = 3, LoginsYear = 2026, LoginsMonth = 12 };
        Assert.Equal("fa01150001000000578048176b03000000ea0700000c000000", Frame(AvatarDef.Method_onSyncPlayerLogins, PlayerLogins.SyncArgs(three)));
    }

    [Fact]
    public void Reward_list_bodies_and_reply_frames_match_V_R4_3_to_5()
    {
        Assert.Equal("0a05080110ac02", Hex(PlayerLogins.RewardList(PlayerLogins.Table[0])));           // day 1 Coin 300
        Assert.Equal("0a060820100c1804", Hex(PlayerLogins.RewardList(PlayerLogins.Table[3])));         // day 4 Core 12, item 4
        Assert.Equal("0a06082610011802", Hex(PlayerLogins.RewardList(PlayerLogins.Table[5])));         // day 6 Box 1, item 2
        Assert.Equal("0a080826100118032802", Hex(PlayerLogins.RewardList(PlayerLogins.Table[11])));    // day 12 level 2
        Assert.Equal("0a080826100118032801", Hex(PlayerLogins.RewardList(PlayerLogins.Table[29])));    // day 30 level 1

        var s1 = new LocalAccount { LoginsLastReceivedDate = Today, LoginsCount = 1, LoginsYear = 2026, LoginsMonth = 12 };
        Assert.Equal("fa0124000100000046c80000008048176b01000000ea0700000c000000070000000a05080110ac02",
            Frame(AvatarDef.Method_onReqReceivePlayerLoginsRewards, PlayerLogins.ResultArgs(200, s1, PlayerLogins.RewardList(PlayerLogins.Table[0]))));
        var s6 = new LocalAccount { LoginsLastReceivedDate = Today, LoginsCount = 6, LoginsYear = 2026, LoginsMonth = 12 };
        Assert.Equal("fa0125000100000046c80000008048176b06000000ea0700000c000000080000000a06082610011802",
            Frame(AvatarDef.Method_onReqReceivePlayerLoginsRewards, PlayerLogins.ResultArgs(200, s6, PlayerLogins.RewardList(PlayerLogins.Table[5]))));
        Assert.Equal("fa011d000100000046ffffffff8048176b06000000ea0700000c00000000000000",
            Frame(AvatarDef.Method_onReqReceivePlayerLoginsRewards, PlayerLogins.ResultArgs(PlayerLogins.FailCode, s6, [])));
    }

    [Fact]
    public void Table_has_30_days_and_one_month_of_materials_is_one_grade_4_upgrade()
    {
        Assert.Equal(30, PlayerLogins.Table.Length);
        Assert.Equal(2000u, (uint)PlayerLogins.Table.Where(r => r.Type == PlayerLogins.PropsWeaponGradeStone).Sum(r => r.Num));
        Assert.Equal(100u, (uint)PlayerLogins.Table.Where(r => r.Type == PlayerLogins.PropsWeaponGradeCore && r.ItemId == 4).Sum(r => r.Num));
        Assert.All(new[] { 5, 11, 17, 23, 29 }, i => Assert.Equal(PlayerLogins.PropsTreasureBox, PlayerLogins.Table[i].Type));
    }

    [Fact]
    public void Normalize_resets_a_stale_month_like_the_client()
    {
        var a = new LocalAccount { LoginsLastReceivedDate = 1_794_000_000, LoginsCount = 17, LoginsYear = 2026, LoginsMonth = 11 };
        Assert.True(PlayerLogins.Normalize(a, DateTimeOffset.FromUnixTimeSeconds(T0)));
        Assert.Equal((0u, 0u, 2026u, 12u), (a.LoginsLastReceivedDate, a.LoginsCount, a.LoginsYear, a.LoginsMonth));
        Assert.False(PlayerLogins.Normalize(a, DateTimeOffset.FromUnixTimeSeconds(T0)));          // same month: unchanged
        var old = new LocalAccount();                                                          // a save from before: 0/0
        Assert.True(PlayerLogins.Normalize(old, DateTimeOffset.FromUnixTimeSeconds(T0)));
        Assert.Equal((0u, 0u, 2026u, 12u), (old.LoginsLastReceivedDate, old.LoginsCount, old.LoginsYear, old.LoginsMonth));
    }

    private static (AccountStore store, LocalAccount acc, AvatarProfileHandlers h, TestClock clock, string dir) NewProfile(long t = T0)
    {
        var dir = TestData.TempDir();
        var clock = new TestClock(t);
        var store = new AccountStore(dir, clock);
        return (store, store.ForWorld("tester"), new AvatarProfileHandlers(store), clock, dir);
    }

    private static async Task<string> Claim(AvatarProfileHandlers h, ulong accountId)
    {
        var body = Bytes("010000007500");                                  // eid 1, utype 117, no args
        var r = new KbeReader(body, 0, body.Length);
        int eid = r.I32(); ushort utype = r.U16();
        Assert.Equal(AvatarDef.Req.ReceivePlayerLoginsRewards, utype);
        var cap = new Capture();
        await h.Handle(cap, accountId, eid, utype, r);
        return Assert.Single(cap.Frames);
    }

    [Fact]
    public async Task Claim_once_per_utc_day_persisted_before_the_reply()
    {
        var (store, acc, h, _, dir) = NewProfile();
        Assert.Equal("fa0124000100000046c80000008048176b01000000ea0700000c000000070000000a05080110ac02", await Claim(h, acc.AccountId));
        var saved = new AccountStore(dir, new TestClock(T0)).Get(acc.AccountId)!;
        Assert.Equal((Today, 1u, 2026u, 12u), (saved.LoginsLastReceivedDate, saved.LoginsCount, saved.LoginsYear, saved.LoginsMonth));

        // Second claim the same day: -1 with the same (real) state, nothing saved.
        var before = File.ReadAllBytes(Path.Combine(dir, "accounts.json"));
        Assert.Equal("fa011d000100000046ffffffff8048176b01000000ea0700000c00000000000000", await Claim(h, acc.AccountId));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(dir, "accounts.json")));
        Assert.Equal(1u, store.Get(acc.AccountId)!.LoginsCount);
    }

    [Fact]
    public async Task Claims_across_utc_midnight_both_succeed()
    {
        var (store, acc, h, clock, _) = NewProfile(Today + 86400 - 1);   // 2026-12-08T23:59:59Z
        Assert.StartsWith("fa0124000100000046c8000000" + "8048176b01000000", await Claim(h, acc.AccountId));
        clock.Now = clock.Now.AddSeconds(1);                              // 2026-12-09T00:00:00Z
        var f = await Claim(h, acc.AccountId);
        Assert.StartsWith("fa012400010000004" + "6c8000000" + "009a186b02000000", f);       // date + 86400 (0x6B189A00), day 2
        Assert.EndsWith("0a05081c10f001", f);                                                // Stone 240
        Assert.Equal(240u, store.Get(acc.AccountId)!.WeaponGradeStones);
    }

    [Fact]
    public async Task Thirty_claims_then_refused_and_a_new_month_starts_at_day_1()
    {
        var (store, acc, h, clock, _) = NewProfile(1_796_083_200 + 3600);  // 2026-12-01T01:00Z
        for (int day = 1; day <= 30; day++)
        {
            Assert.Contains("46c8000000", await Claim(h, acc.AccountId));
            clock.Now = clock.Now.AddDays(1);
        }
        // Dec 31: the 30 days are used.
        Assert.Contains("46ffffffff", await Claim(h, acc.AccountId));
        var a = store.Get(acc.AccountId)!;
        Assert.Equal(30u, a.LoginsCount);
        Assert.Equal(2000u, a.WeaponGradeStones);
        Assert.Equal(new Dictionary<uint, uint> { [4] = 100 }, a.WeaponGradeCores);   // debris / coin / box persist nothing

        // 2027-01-01: the month resets first, then day 1 is granted.
        clock.Now = clock.Now.AddDays(1);
        var f = await Claim(h, acc.AccountId);
        Assert.Equal(Frame(AvatarDef.Method_onReqReceivePlayerLoginsRewards, PlayerLogins.ResultArgs(200,
            new LocalAccount { LoginsLastReceivedDate = PlayerLogins.TodayUtc(clock.Now), LoginsCount = 1, LoginsYear = 2027, LoginsMonth = 1 },
            PlayerLogins.RewardList(PlayerLogins.Table[0]))), f);
        Assert.Equal((1u, 2027u, 1u), (store.Get(acc.AccountId)!.LoginsCount, store.Get(acc.AccountId)!.LoginsYear, store.Get(acc.AccountId)!.LoginsMonth));
    }

    [Fact]
    public void Grants_persist_only_stones_and_cores()
    {
        var a = new LocalAccount();
        foreach (var r in PlayerLogins.Table.Take(6)) PlayerLogins.Grant(a, r);   // coin, stone 240, skin debris, core 12, weapon debris, box
        Assert.Equal(240u, a.WeaponGradeStones);
        Assert.Equal(new Dictionary<uint, uint> { [4] = 12 }, a.WeaponGradeCores);
    }

    // ---- R-4: AvatarPropsData 15/16 and the utype 98 mirror ---------------------------------------------------

    [Fact]
    public void Props_carry_grade_cores_and_stones_after_weapon_effects()
    {
        var a = new LocalAccount { WeaponGradeStones = 240 };
        a.WeaponGradeCores[4] = 12;
        Assert.StartsWith("1a0a7a040804100c8001f001", Hex(AvatarDataBuilder.Build(a, _ => (1, 1))));   // verifier vector
        a.WeaponEffects.Add(7);
        a.WeaponGradeCores[2] = 3;
        // weaponEffects (8) first, then cores ascending by id, then stones.
        Assert.StartsWith("1a16" + "420408071001" + "7a0408021003" + "7a040804100c" + "8001f001", Hex(AvatarDataBuilder.Build(a, _ => (1, 1))));
        Assert.StartsWith("1a00", Hex(AvatarDataBuilder.Build(new LocalAccount(), _ => (1, 1))));       // omitted while 0 / empty
    }

    private static async Task<string> Upgrade(AvatarStoreHandlers h, ulong accountId, uint weaponId)
    {
        var w = new KbeWriter(); w.I32(1); w.U16(98); w.U8(1); w.U32(weaponId);
        var body = w.ToArray();
        var r = new KbeReader(body, 0, body.Length);
        int eid = r.I32(); ushort utype = r.U16();
        var cap = new Capture();
        await h.Handle(cap, accountId, eid, utype, r);
        return Assert.Single(cap.Frames);
    }

    [Theory]
    [InlineData(2u, 3u, 2000u, 100u, 100u, 1000u, 100u, 100u)]   // -> grade 3: 1000 stones only
    [InlineData(3u, 4u, 2000u, 100u, 100u, 1000u, 0u, 100u)]     // -> grade 4: 1000 stones, core 4 at 100 is removed
    [InlineData(3u, 4u, 500u, 150u, 0u, 0u, 50u, 0u)]            // stones clamp at 0, core 4 150 -> 50
    [InlineData(4u, 5u, 2500u, 100u, 250u, 500u, 100u, 150u)]    // -> grade 5: 2000 stones and 100 of core 5
    [InlineData(5u, 6u, 2000u, 100u, 100u, 2000u, 100u, 100u)]   // -> grade 6: no cost
    public async Task Upgrade_spends_the_clients_materials_on_the_persisted_totals(
        uint cfgGrade, uint next, uint stones, uint core4, uint core5, uint stonesAfter, uint core4After, uint core5After)
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new SystemClock());
        var acc = store.ForWorld("tester");
        store.Mutate(acc.AccountId, a =>
        {
            a.SystemWeapons.Add(7); a.WeaponGradeStones = stones;
            if (core4 != 0) a.WeaponGradeCores[4] = core4;
            if (core5 != 0) a.WeaponGradeCores[5] = core5;
        });
        var h = new AvatarStoreHandlers(store, _ => (cfgGrade, 1));
        var f = await Upgrade(h, acc.AccountId, 7);
        Assert.EndsWith(Hex(BitConverter.GetBytes(next)), f);                             // echoed new grade
        var saved = new AccountStore(dir, new SystemClock()).Get(acc.AccountId)!;
        Assert.Equal(stonesAfter, saved.WeaponGradeStones);
        Assert.Equal(core4After, saved.WeaponGradeCores.GetValueOrDefault(4u));
        Assert.Equal(core4After != 0, saved.WeaponGradeCores.ContainsKey(4));
        Assert.Equal(core5After, saved.WeaponGradeCores.GetValueOrDefault(5u));
    }

    [Fact]
    public async Task Upgrade_of_an_unowned_weapon_spends_nothing()
    {
        var store = new AccountStore(TestData.TempDir(), new SystemClock());
        var acc = store.ForWorld("tester");
        store.Mutate(acc.AccountId, a => { a.WeaponGradeStones = 2000; a.WeaponGradeCores[4] = 100; });
        var h = new AvatarStoreHandlers(store, _ => (3, 1));
        Assert.Contains("c8000000", await Upgrade(h, acc.AccountId, 9));                // still the 200 echo
        var a = store.Get(acc.AccountId)!;
        Assert.Equal(2000u, a.WeaponGradeStones);
        Assert.Equal(100u, a.WeaponGradeCores[4]);
    }

    [Fact]
    public void New_fields_survive_a_save_snapshots_are_deep_and_old_saves_load_with_zeros()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new TestClock(T0));
        var acc = store.ForWorld("tester");
        store.Mutate(acc.AccountId, a =>
        {
            a.LoginsLastReceivedDate = Today; a.LoginsCount = 4; a.LoginsYear = 2026; a.LoginsMonth = 12;
            a.WeaponGradeStones = 560; a.WeaponGradeCores[4] = 28;
        });
        var again = new AccountStore(dir, new TestClock(T0)).Get(acc.AccountId)!;
        Assert.Equal((Today, 4u, 2026u, 12u, 560u, 28u),
            (again.LoginsLastReceivedDate, again.LoginsCount, again.LoginsYear, again.LoginsMonth, again.WeaponGradeStones, again.WeaponGradeCores[4]));
        again.WeaponGradeCores[4] = 1;
        Assert.Equal(28u, store.Get(acc.AccountId)!.WeaponGradeCores[4]);

        var old = TestData.TempDir();
        File.WriteAllText(Path.Combine(old, "accounts.json"),
            """{"Version":1,"NextId":10000002,"Accounts":[{"AccountId":10000001,"AvatarId":10000001,"AccountName":"tester"}]}""");
        var legacy = new AccountStore(old, new TestClock(T0)).Get(10_000_001)!;
        Assert.Equal((0u, 0u, 0u, 0u, 0u), (legacy.LoginsLastReceivedDate, legacy.LoginsCount, legacy.LoginsYear, legacy.LoginsMonth, legacy.WeaponGradeStones));
        Assert.Empty(legacy.WeaponGradeCores);
    }

    // ---- end to end over the socket ------------------------------------------------------------------------

    private static async Task<(TcpClient c, NetworkStream s)> Login(int port)
    {
        var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);   // proxies, propertys, enterWorld, alias 23
        return (c, s);
    }

    private static async Task<string> Next(NetworkStream s)
    {
        var (id, r) = await KbeHandshakeTests.ReadVar(s);
        return FrameHex(id, r);
    }

    /// <summary>The alias byte of a 506 frame (after u16 id, u16 len, i32 eid).</summary>
    private static string AliasOf(string frame) => frame.Substring(16, 2);

    private static byte[] ResultBody(uint mode, bool win, uint kills, uint deaths, ulong createTime, uint lastTime, bool mvp)
    {
        var r = new ProtoWriter();
        r.OptVarint(1, mode); r.OptBool(4, win); r.OptVarint(5, kills); r.OptVarint(10, deaths);
        r.OptVarint(16, createTime); r.OptVarint(17, lastTime); r.OptBool(24, mvp);
        var w = new ProtoWriter(); w.LenField(1, r.ToArray());
        return w.ToArray();
    }

    private static Task SendCommon(NetworkStream s, ulong callId, string method, byte[] value)
        => KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
            b.Blob(AvatarProfileTests.CommonRequest(callId, method, method, value));
        });

    private static Task SendClaim(NetworkStream s)
        => KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b => { b.I32(1); b.U16(AvatarDef.Req.ReceivePlayerLoginsRewards); });

    [Fact]
    public async Task Login_task_ends_with_alias_87_and_79_and_a_recorded_match_pushes_42_then_79()
    {
        KbeListener.GuildInitDelayMs = 50;
        try
        {
            var dir = TestData.TempDir();
            var store = new AccountStore(dir, new TestClock(T0));
            await using var kbe = new KbeListener(store);
            int port = kbe.Start("127.0.0.1", 0);

            var (c1, s) = await Login(port);
            using (c1)
            {
                // Delayed task (LoginPushPlan): guild-init release (frame 5, unchanged), no weapon to replay, alias 87
                // with the normalized fresh state (V-R4-1), alias 26 onDailyContent{createTime = DayStart(T0)} (no counter
                // yet), alias 86 onSyncNewbieGiftPacks{version 11}, the alias 79 ServerSwitches batch, and last the
                // BattleSeason removal in its own push, unchanged (V21).
                Assert.Equal(AvatarDef.Method_onEnterGuildResult.ToString("x2"), AliasOf(await Next(s)));
                Assert.Equal("fa01150001000000570000000000000000ea0700000c000000", await Next(s));
                Assert.Equal("fa010f00010000001a06000000088091ddd806", await Next(s));
                Assert.Equal("fa010b00010000005602000000200b", await Next(s));
                Assert.Equal(AvatarDef.Method_onServerNotifyList.ToString("x2"), AliasOf(await Next(s)));
                Assert.Equal("fa011d00010000004f140000000a1222100a0e0a0c426174746c65536561736f6e", await Next(s));
                var persisted = store.Get(10_000_001)!;
                Assert.Equal((2026u, 12u), (persisted.LoginsYear, persisted.LoginsMonth));         // normalized and saved

                // utype 117: day 1 (V-R4-3), then a refusal with the same state.
                await SendClaim(s);
                Assert.Equal("fa0124000100000046c80000008048176b01000000ea0700000c000000070000000a05080110ac02", await Next(s));
                await SendClaim(s);
                Assert.Equal("fa011d000100000046ffffffff8048176b01000000ea0700000c00000000000000", await Next(s));

                // A match: the CommonResponse first, then alias 42 with the mode's cumulative totals, then alias 79.
                var body = ResultBody(2, true, 5, 2, 1_765_000_000, 300, true);
                await SendCommon(s, 1, "CompetitionResultRequest", body);
                Assert.Equal(AvatarDef.Method_onCommonResponse.ToString("x2"), AliasOf(await Next(s)));
                Assert.Equal("fa011a00010000002a020000000d000000080110011805280230ac023801", await Next(s));
                // The online match hooks (step 4: game battle counter and level speed-up key 4 changed), then the 79.
                Assert.Equal(AvatarDef.Method_onServerNotifyList.ToString("x2"), AliasOf(await Next(s)));
                Assert.Equal("fa011d00010000004f140000000a1222100a0e0a0c426174746c65536561736f6e", await Next(s));
                // The resend gets its response only: the next frame after it answers the 117 sent behind it.
                await SendCommon(s, 2, "CompetitionResultRequest", body);
                Assert.Equal(AvatarDef.Method_onCommonResponse.ToString("x2"), AliasOf(await Next(s)));
                await SendClaim(s);
                Assert.Equal(AvatarDef.Method_onReqReceivePlayerLoginsRewards.ToString("x2"), AliasOf(await Next(s)));
                // A second match in the same mode: the push carries both (REPLACE semantics on the client).
                await SendCommon(s, 3, "CompetitionResultRequest", ResultBody(2, false, 3, 4, 1_765_000_900, 200, false));
                Assert.Equal(AvatarDef.Method_onCommonResponse.ToString("x2"), AliasOf(await Next(s)));
                // {total 2, win 1, killed 8, death 6, time 500, mvp 1} (python protobuf over all.fds: 080210011808280630f4033801).
                Assert.Equal("fa011a00010000002a020000000d000000080210011808280630f4033801", await Next(s));
                Assert.Equal(AvatarDef.Method_onServerNotifyList.ToString("x2"), AliasOf(await Next(s)));   // match hooks
                Assert.Equal(AvatarDef.Method_onServerNotifyList.ToString("x2"), AliasOf(await Next(s)));
                // AllMode (0) is recorded but has no mode entry: no alias 42, no counter (no hook push), only the 79.
                await SendCommon(s, 4, "CompetitionResultRequest", ResultBody(0, true, 1, 0, 1_765_001_800, 60, false));
                Assert.Equal(AvatarDef.Method_onCommonResponse.ToString("x2"), AliasOf(await Next(s)));
                Assert.Equal(AvatarDef.Method_onServerNotifyList.ToString("x2"), AliasOf(await Next(s)));
            }

            // Relogin: alias 87 hands back the persisted claim (V-R4-2 shape with count 1).
            var (c2, s2) = await Login(port);
            using (c2)
            {
                await Next(s2);                                                   // guild-init release
                Assert.Equal("fa01150001000000578048176b01000000ea0700000c000000", await Next(s2));
                Assert.Equal(AvatarDef.Method_onDailyContent.ToString("x2"), AliasOf(await Next(s2)));
                Assert.Equal(AvatarDef.Method_onSyncNewbieGiftPacks.ToString("x2"), AliasOf(await Next(s2)));
                Assert.Equal(AvatarDef.Method_onServerNotifyList.ToString("x2"), AliasOf(await Next(s2)));   // ServerSwitches
                Assert.Equal("fa011d00010000004f140000000a1222100a0e0a0c426174746c65536561736f6e", await Next(s2));
            }
        }
        finally { KbeListener.GuildInitDelayMs = 60_000; }
    }
}
