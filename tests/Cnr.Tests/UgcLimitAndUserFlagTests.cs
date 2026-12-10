using System.Net.Sockets;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;

namespace Cnr.Tests;

/// <summary>
/// Deferred avatar items R-1 (UGC slot limits: AvatarData.ugcItems seeding and NewExtendUgcItemLimit replies) and R-5
/// (user flags: daily/weekly buckets and LoginExtraData.clientRecord in alias 23's 4th blob). Every outgoing byte string
/// was cross-parsed with the client's own descriptors outside the repo (vector ids R1x / R5-x). Synthetic state only.
/// Expected client behaviour comes from the client's disassembly; to be confirmed on a device.
/// </summary>
public sealed class UgcLimitAndUserFlagTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    /// <summary>A settable clock (the store's IClock, shared by the flag handler and alias 23's now).</summary>
    private sealed class TestClock(long unix) : IClock
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.FromUnixTimeSeconds(unix);
    }

    /// <summary>The R-5 reference time: day 1796774400, week (Monday) 1796601600.</summary>
    private const long T0 = 1796849698;

    private static (AccountStore store, LocalAccount acc, AvatarProfileHandlers h, TestClock clock, string dir) New(long now = T0)
    {
        var dir = TestData.TempDir();
        var clock = new TestClock(now);
        var store = new AccountStore(dir, clock);
        return (store, store.ForWorld("tester"), new AvatarProfileHandlers(store), clock, dir);
    }

    private static byte[] Ugc(uint type) { var w = new ProtoWriter(); w.VarintField(1, type); return w.ToArray(); }

    private static byte[] Flag(int op, int flagType, int key, long value)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, (ulong)op); w.OptVarint(2, (ulong)flagType); w.OptInt32(3, key); w.OptVarint(4, unchecked((ulong)value));
        return w.ToArray();
    }

    // ---- R-1: AvatarData.ugcItems (field 8) ---------------------------------------------------------------

    [Fact]
    public void Ugc_seed_is_every_seeded_type_with_its_stored_limit()
    {
        var w = new ProtoWriter();
        AvatarProfileCodec.WriteUgcItems(w, new Dictionary<uint, uint>());
        Assert.Equal("4204080112004204080212004204080312004204080712004204080912004204080c1200", Hex(w.ToArray()));   // R1a
        Assert.Equal(TestData.UgcSeed, Hex(w.ToArray()));

        // Weapon unlocked (10) and MapPrefab unlocked (20); a stored limit for an unseeded type (Suit 8) is not emitted.
        w = new ProtoWriter();
        AvatarProfileCodec.WriteUgcItems(w, new Dictionary<uint, uint> { [9] = 20, [1] = 10, [8] = 100 });
        Assert.Equal("420608011202080a42040802120042040803120042040807120042060809120208144204080c1200", Hex(w.ToArray())); // R1c
    }

    [Fact]
    public void Ugc_seed_sits_between_texture_pkgs_and_system_armors()
    {
        var a = new LocalAccount(); a.TexturePkgs.Add(7); a.SystemArmors.Add(5); a.UgcLimits[1] = 5;
        Assert.Equal("1a00320f080812001a009001019a01009a0100" + "3a0107" +
                     "4206080112020805" + "420408021200420408031200420408071200420408091200" + "4204080c1200" +       // V18 for type 1
                     TestData.SystemArmorEntry(a.AvatarId, 5), Hex(AvatarDataBuilder.Build(a)));
    }

    [Theory]
    [InlineData(1u, 0u, 10u)] [InlineData(1u, 10u, 20u)] [InlineData(1u, 90u, 100u)] [InlineData(1u, 100u, 150u)]
    [InlineData(1u, 150u, null)] [InlineData(1u, 200u, null)]
    [InlineData(2u, 0u, 10u)] [InlineData(3u, 0u, 10u)] [InlineData(7u, 0u, 10u)] [InlineData(7u, 140u, null)]
    [InlineData(9u, 0u, 20u)] [InlineData(9u, 20u, 40u)] [InlineData(9u, 180u, 200u)] [InlineData(9u, 200u, 300u)] [InlineData(9u, 300u, null)]
    [InlineData(12u, 0u, 2u)] [InlineData(12u, 2u, 4u)] [InlineData(12u, 20u, 30u)] [InlineData(12u, 30u, null)]
    [InlineData(8u, 0u, null)] [InlineData(5u, 0u, null)] [InlineData(6u, 0u, null)] [InlineData(4u, 0u, null)]
    [InlineData(0u, 0u, null)] [InlineData(99u, 0u, null)]
    public void Ugc_state_machine(uint type, uint stored, uint? expected)
        => Assert.Equal(expected, AvatarProfileCodec.NextUgcLimit(type, stored));

    [Fact]
    public void Ugc_response_values()
    {
        Assert.Equal("0801100a", Hex(AvatarProfileCodec.ExtendUgcItemLimitSuccess(10)));     // R1f
        Assert.Equal("08011014", Hex(AvatarProfileCodec.ExtendUgcItemLimitSuccess(20)));     // R1g
        Assert.Equal("08011004", Hex(AvatarProfileCodec.ExtendUgcItemLimitSuccess(4)));      // R1h
        Assert.Equal("0801109601", Hex(AvatarProfileCodec.ExtendUgcItemLimitSuccess(150))); // R1i
        Assert.Equal("080610011a540a4c747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e6b62652e636c69656e742e4e6577457874656e645567634974656d4c696d6974526573706f6e736512040801100a",
            Hex(EquipCodec.CommonResponse(6, AvatarProfileCodec.ExtendUgcItemLimitResponseType, AvatarProfileCodec.ExtendUgcItemLimitSuccess(10)))); // R1j
    }

    [Fact]
    public void Ugc_handler_walks_the_limits_and_persists_each_step()
    {
        var (store, acc, h, _, _) = New();
        ulong id = acc.AccountId;
        Assert.Equal("0801100a", Hex(h.ExtendUgcItemLimit(id, 1, Ugc(1))));     // Weapon 0 -> 10 (unlock)
        Assert.Equal("08011014", Hex(h.ExtendUgcItemLimit(id, 2, Ugc(1))));     // 10 -> 20
        Assert.Equal("08011014", Hex(h.ExtendUgcItemLimit(id, 3, Ugc(9))));     // MapPrefab 0 -> 20
        Assert.Equal("08011028", Hex(h.ExtendUgcItemLimit(id, 4, Ugc(9))));     // 20 -> 40
        Assert.Equal("08011002", Hex(h.ExtendUgcItemLimit(id, 5, Ugc(12))));    // Sticker 0 -> 2
        Assert.Equal("08011004", Hex(h.ExtendUgcItemLimit(id, 6, Ugc(12))));    // 2 -> 4
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(id, 7, Ugc(8))));         // Suit: not seeded
        Assert.Equal(new Dictionary<uint, uint> { [1] = 20, [9] = 40, [12] = 4 }, store.Get(id)!.UgcLimits);

        store.Mutate(id, a => a.UgcLimits[3] = 90);
        Assert.Equal("08011064", Hex(h.ExtendUgcItemLimit(id, 8, Ugc(3))));     // 90 -> 100 (GemMax)
        Assert.Equal("0801109601", Hex(h.ExtendUgcItemLimit(id, 9, Ugc(3))));   // 100 -> 150 (score path)
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(id, 10, Ugc(3))));        // 150: VIP-gated, refused
        Assert.Equal(150u, store.Get(id)!.UgcLimits[3]);
        store.Mutate(id, a => a.UgcLimits[7] = 200);
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(id, 11, Ugc(7))));
        Assert.Equal(200u, store.Get(id)!.UgcLimits[7]);
    }

    [Fact]
    public void Ugc_limits_survive_a_reload_and_come_back_in_avatar_data()
    {
        var (_, acc, h, _, dir) = New();
        h.ExtendUgcItemLimit(acc.AccountId, 1, Ugc(1));
        h.ExtendUgcItemLimit(acc.AccountId, 2, Ugc(9));
        var again = new AccountStore(dir, new SystemClock()).Get(acc.AccountId)!;
        Assert.Equal(10u, again.UgcLimits[1]);
        Assert.Equal(TestData.MigratedHead + "320f080812001a009001019a01009a0100" + "420608011202080a42040802120042040803120042040807120042060809120208144204080c1200",
            Hex(AvatarDataBuilder.Build(again)));                                // R1c
        // The snapshot is deep.
        var snap = again.Snapshot(); snap.UgcLimits[1] = 99;
        Assert.Equal(10u, again.UgcLimits[1]);
    }

    [Fact]
    public void Ugc_refusals_do_not_save()
    {
        var (store, acc, h, _, dir) = New();
        store.Mutate(acc.AccountId, a => a.UgcLimits[1] = 200);
        var path = Path.Combine(dir, "accounts.json");
        var before = File.ReadAllBytes(path);
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(acc.AccountId, 1, Ugc(1))));
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(acc.AccountId, 2, Ugc(8))));
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(acc.AccountId, 3, [0x08])));      // malformed
        Assert.Equal("0802", Hex(h.ExtendUgcItemLimit(acc.AccountId, 4, [0x10, 0x02]))); // kind only, type 0
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    // ---- R-5: period functions and the flag handler -------------------------------------------------------

    [Fact]
    public void Period_starts_match_the_client_formulas()
    {
        Assert.Equal(1796774400UL, LoginExtraDataBuilder.DayStart(T0));
        Assert.Equal(1796601600UL, LoginExtraDataBuilder.WeekStart(T0));
        Assert.Equal(DayOfWeek.Monday, DateTimeOffset.FromUnixTimeSeconds(1796601600).DayOfWeek);
        Assert.Equal(1797379200UL, LoginExtraDataBuilder.DayStart(T0 + 7 * 86400));
        Assert.Equal(1797206400UL, LoginExtraDataBuilder.WeekStart(T0 + 7 * 86400));
        Assert.Equal(1796601600UL, LoginExtraDataBuilder.WeekStart(1796601600));          // Monday 00:00 is its own week
        Assert.Equal(1795996800UL, LoginExtraDataBuilder.WeekStart(1796601599));          // Sunday 23:59:59 is the week before
    }

    [Theory]
    [InlineData("0801180a2001", 0, 10, 1L)]
    [InlineData("0801180a2002", 0, 10, 2L)]
    [InlineData("0801181c2002", 0, 28, 2L)]                     // plausible device callId=1, not device-confirmed
    [InlineData("08011001180b2001", 1, 11, 1L)]
    [InlineData("0801100218142001", 2, 20, 1L)]
    [InlineData("0801180620a2badcd806", 0, 6, 1796676898L)]     // int64 above 2^31
    public void Flag_parse_vectors_store_the_flag(string req, int ft, int key, long value)
    {
        var (store, acc, h, _, _) = New();
        h.OperateUserFlags(acc.AccountId, 1, Convert.FromHexString(req));
        var f = Assert.Single(store.Get(acc.AccountId)!.UserFlags);
        Assert.Equal((ft, key, value), (f.FlagType, f.Key, f.Value));
    }

    [Fact]
    public void Flag_remove_vectors()
    {
        var (store, acc, h, _, _) = New();
        h.OperateUserFlags(acc.AccountId, 1, Convert.FromHexString("0801180a2001"));
        h.OperateUserFlags(acc.AccountId, 2, Convert.FromHexString("0801100218012001"));    // weekly key 1 = 1
        h.OperateUserFlags(acc.AccountId, 3, Convert.FromHexString("0802180a"));            // remove perm 10
        h.OperateUserFlags(acc.AccountId, 4, Convert.FromHexString("080210021801"));        // remove weekly 1
        var a = store.Get(acc.AccountId)!;
        Assert.Empty(a.UserFlags);
        Assert.Equal(1796601600UL, a.WeeklyFlagsStamp);
    }

    [Fact]
    public void A_daily_write_in_a_new_day_clears_the_old_daily_flags_first()
    {
        var (store, acc, h, clock, _) = New();
        h.OperateUserFlags(acc.AccountId, 1, Flag(1, 1, 11, 3));
        h.OperateUserFlags(acc.AccountId, 2, Flag(1, 1, 12, 1));
        h.OperateUserFlags(acc.AccountId, 3, Flag(1, 0, 10, 2));
        h.OperateUserFlags(acc.AccountId, 4, Flag(1, 2, 20, 1));
        Assert.Equal(1796774400UL, store.Get(acc.AccountId)!.DailyFlagsStamp);

        clock.Now = clock.Now.AddDays(1);
        h.OperateUserFlags(acc.AccountId, 5, Flag(1, 1, 12, 7));
        var a = store.Get(acc.AccountId)!;
        Assert.Equal(1796774400UL + 86400, a.DailyFlagsStamp);
        Assert.Equal(1796601600UL, a.WeeklyFlagsStamp);                                     // same week: untouched
        Assert.Equal([(0, 10, 2L), (1, 12, 7L), (2, 20, 1L)],
            a.UserFlags.Select(f => (f.FlagType, f.Key, f.Value)).OrderBy(x => x.FlagType).ToArray());
    }

    [Fact]
    public void An_unknown_op_still_rolls_the_bucket_and_flag_type_3_is_permanent()
    {
        var (store, acc, h, clock, _) = New();
        h.OperateUserFlags(acc.AccountId, 1, Flag(1, 2, 20, 1));
        clock.Now = clock.Now.AddDays(7);
        h.OperateUserFlags(acc.AccountId, 2, Flag(0, 2, 20, 5));                            // opType 0: no op, but rolls
        var a = store.Get(acc.AccountId)!;
        Assert.Empty(a.UserFlags);
        Assert.Equal(1797206400UL, a.WeeklyFlagsStamp);

        h.OperateUserFlags(acc.AccountId, 3, Flag(1, 3, 15, 4));                            // filed as permanent
        h.OperateUserFlags(acc.AccountId, 4, Flag(1, 0, 15, 6));                            // same flag: upsert
        var f = Assert.Single(store.Get(acc.AccountId)!.UserFlags);
        Assert.Equal((0, 15, 6L), (f.FlagType, f.Key, f.Value));
    }

    [Fact]
    public void Duplicate_rows_of_one_bucket_and_key_collapse_on_upsert_and_all_go_on_remove()
    {
        // Only a hand-edited save (or a raw flagType row) can hold two rows for the same normalised (bucket, key).
        var (store, acc, h, _, _) = New();
        store.Mutate(acc.AccountId, a =>
        {
            a.UserFlags.Add(new UserFlag { FlagType = 3, Key = 10, Value = 1 });          // raw ft 3 = permanent
            a.UserFlags.Add(new UserFlag { FlagType = 0, Key = 10, Value = 2 });
            a.UserFlags.Add(new UserFlag { FlagType = 0, Key = 11, Value = 4 });
        });
        h.OperateUserFlags(acc.AccountId, 1, Flag(1, 0, 10, 5));
        var a = store.Get(acc.AccountId)!;
        Assert.Equal([(0, 10, 5L), (0, 11, 4L)], a.UserFlags.Select(f => (f.FlagType, f.Key, f.Value)).ToArray());
        Assert.Equal("2a0c1a04080a10051a04080b1004" + TestData.EventsExtra(T0), Hex(LoginExtraDataBuilder.Build(a, T0)));   // 10:5, not the stale 10:2 (+ the step-3 event fields)

        // Same value already in the first row: the duplicate still goes (and the save changes).
        store.Mutate(acc.AccountId, x => x.UserFlags.Add(new UserFlag { FlagType = 0, Key = 10, Value = 2 }));
        h.OperateUserFlags(acc.AccountId, 2, Flag(1, 0, 10, 5));
        Assert.Equal([(0, 10, 5L), (0, 11, 4L)], store.Get(acc.AccountId)!.UserFlags.Select(f => (f.FlagType, f.Key, f.Value)).ToArray());

        store.Mutate(acc.AccountId, x => x.UserFlags.Add(new UserFlag { FlagType = 7, Key = 10, Value = 9 }));
        h.OperateUserFlags(acc.AccountId, 3, Flag(2, 0, 10, 0));                            // remove: every row of key 10
        var f = Assert.Single(store.Get(acc.AccountId)!.UserFlags);
        Assert.Equal((0, 11, 4L), (f.FlagType, f.Key, f.Value));
    }

    [Fact]
    public void At_the_cap_stale_daily_and_weekly_rows_are_dropped_before_a_new_flag_is_refused()
    {
        var (store, acc, h, _, dir) = New();
        store.Mutate(acc.AccountId, a =>
        {
            // A save from before the buckets were stamped (stamps 0): 100 daily + 100 weekly dead rows, 56 permanent.
            for (int k = 0; k < 100; k++) a.UserFlags.Add(new UserFlag { FlagType = 1, Key = k, Value = 1 });
            for (int k = 0; k < 100; k++) a.UserFlags.Add(new UserFlag { FlagType = 2, Key = k, Value = 1 });
            for (int k = 0; k < 56; k++) a.UserFlags.Add(new UserFlag { FlagType = 0, Key = k, Value = 1 });
        });
        Assert.Equal(AvatarProfileHandlers.MaxUserFlags, store.Get(acc.AccountId)!.UserFlags.Count);

        h.OperateUserFlags(acc.AccountId, 1, Flag(1, 0, 1000, 7));                          // permanent, new key
        var a = new AccountStore(dir, new TestClock(T0)).Get(acc.AccountId)!;                // persisted
        Assert.Equal(57, a.UserFlags.Count);
        Assert.All(a.UserFlags, x => Assert.Equal(0, x.FlagType));
        Assert.Contains(a.UserFlags, x => x.Key == 1000 && x.Value == 7);
        Assert.Equal((1796774400UL, 1796601600UL), (a.DailyFlagsStamp, a.WeeklyFlagsStamp));
        // The dead rows were never emitted: the login blob is the permanent flags alone, ending with 1000:7.
        var permOnly = new LocalAccount();
        for (int k = 0; k < 56; k++) permOnly.UserFlags.Add(new UserFlag { FlagType = 0, Key = k, Value = 1 });
        permOnly.UserFlags.Add(new UserFlag { FlagType = 0, Key = 1000, Value = 7 });
        string after = Hex(LoginExtraDataBuilder.Build(a, T0));
        Assert.Equal(Hex(LoginExtraDataBuilder.Build(permOnly, T0)) + TestData.EventsExtra(T0), after);   // + the step-3 event fields
        Assert.EndsWith("1a0508e8071007", Hex(LoginExtraDataBuilder.BuildClientRecord(a, T0)));

        // Live rows of the current period still count: a full set of current daily rows refuses a new key.
        store.Mutate(acc.AccountId, x =>
        {
            x.UserFlags.Clear();
            for (int k = 0; k < AvatarProfileHandlers.MaxUserFlags; k++) x.UserFlags.Add(new UserFlag { FlagType = 1, Key = k, Value = 1 });
        });
        h.OperateUserFlags(acc.AccountId, 2, Flag(1, 0, 2000, 1));
        var full = store.Get(acc.AccountId)!;
        Assert.Equal(AvatarProfileHandlers.MaxUserFlags, full.UserFlags.Count);
        Assert.DoesNotContain(full.UserFlags, x => x.Key == 2000);
    }

    [Fact]
    public void An_old_save_without_the_new_fields_loads_with_defaults()
    {
        const string oldSave = """
        {
          "Version": 1,
          "NextId": 10000002,
          "Accounts": [
            {
              "AccountId": 10000001,
              "AvatarId": 10000001,
              "AccountName": "tester",
              "UserFlags": [ { "FlagType": 1, "Key": 11, "Value": 3 }, { "FlagType": 0, "Key": 10, "Value": 2 } ]
            }
          ]
        }
        """;
        var dir = TestData.TempDir();
        File.WriteAllText(Path.Combine(dir, "accounts.json"), oldSave);
        var a = new AccountStore(dir, new TestClock(T0)).Get(10_000_001)!;
        Assert.Equal(0UL, a.DailyFlagsStamp);
        Assert.Equal(0UL, a.WeeklyFlagsStamp);
        Assert.NotNull(a.UgcLimits); Assert.Empty(a.UgcLimits);
        // The stamp-0 daily flag is stale: not emitted, so only the permanent flag goes out.
        Assert.Equal("2a061a04080a1002", Hex(LoginExtraDataBuilder.Build(a, T0)));
        Assert.Equal("1a00320f080812001a009001019a01009a0100" + TestData.UgcSeed, Hex(AvatarDataBuilder.Build(a)));
    }

    // ---- R-5: LoginExtraData ------------------------------------------------------------------------------

    private static LocalAccount StateB()
    {
        var a = new LocalAccount { DailyFlagsStamp = 1796774400, WeeklyFlagsStamp = 1796601600 };
        a.UserFlags.Add(new UserFlag { FlagType = 2, Key = 20, Value = 1 });   // insertion order is not key order
        a.UserFlags.Add(new UserFlag { FlagType = 0, Key = 10, Value = 2 });
        a.UserFlags.Add(new UserFlag { FlagType = 2, Key = 1, Value = 1 });
        a.UserFlags.Add(new UserFlag { FlagType = 1, Key = 11, Value = 3 });
        return a;
    }

    [Fact]
    public void Login_extra_data_vectors()
    {
        Assert.Empty(LoginExtraDataBuilder.Build(new LocalAccount(), T0));                                        // R5-E
        var a = new LocalAccount();
        a.UserFlags.Add(new UserFlag { FlagType = 0, Key = 28, Value = 2 });
        a.UserFlags.Add(new UserFlag { FlagType = 0, Key = 10, Value = 2 });
        Assert.Equal("2a0c1a04080a10021a04081c1002", Hex(LoginExtraDataBuilder.Build(a, T0)));                   // R5-A
        Assert.Equal("2a281a04080a1002220c0880b4e2d8061204080b10032a120880eed7d806120408011001120408141001",
            Hex(LoginExtraDataBuilder.Build(StateB(), T0)));                                                    // R5-B
        var c = new LocalAccount();
        c.UserFlags.Add(new UserFlag { FlagType = 0, Key = 15, Value = -1 });
        Assert.Equal("2a0f1a0d080f10ffffffffffffffffff01", Hex(LoginExtraDataBuilder.Build(c, T0)));             // R5-C
        Assert.Equal("2a061a04080a1002", Hex(LoginExtraDataBuilder.Build(StateB(), T0 + 7 * 86400)));            // R5-S
        // A raw flagType outside 0..2 (only from a hand-edited save) is read as permanent, like the client files it.
        var d = new LocalAccount();
        d.UserFlags.Add(new UserFlag { FlagType = 3, Key = 10, Value = 2 });
        Assert.Equal("2a061a04080a1002", Hex(LoginExtraDataBuilder.Build(d, T0)));
        // A current-period stamp with no flags in that bucket emits nothing for it.
        Assert.Empty(LoginExtraDataBuilder.Build(new LocalAccount { DailyFlagsStamp = 1796774400 }, T0));
    }

    // ---- end to end over a socket -------------------------------------------------------------------------

    /// <summary>Log in as "tester" and return (now, datas, extra) from the alias-23 onConnectInitSuccessNew frame.</summary>
    private static async Task<(TcpClient c, NetworkStream s, ulong now, byte[] datas, byte[] extra, string extraWire)> Login(int port)
    {
        var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob(Array.Empty<byte>()); });
        await KbeHandshakeTests.ReadVar(s);                                       // onHelloCB
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 3; i++) await KbeHandshakeTests.ReadVar(s);           // proxies, propertys, enterWorld
        var (id, rm) = await KbeHandshakeTests.ReadVar(s);
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
        Assert.Equal(1, rm.I32());
        Assert.Equal(AvatarDef.Method_onConnectInitSuccessNew, rm.U8());
        rm.U64();
        ulong now = rm.U64();
        var datas = rm.Blob();
        var extra = rm.Blob();
        var wire = new KbeWriter(); wire.Blob(extra);
        Assert.Equal(rm.End, rm.Pos);
        return (c, s, now, datas, extra, Hex(wire.ToArray()));
    }

    private static Task SendCommon(NetworkStream s, ulong callId, string method, byte[] value)
        => KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
            b.Blob(AvatarProfileTests.CommonRequest(callId, method, method, value));
        });

    [Fact]
    public async Task Flags_set_over_the_socket_come_back_in_alias_23_with_the_shared_clock()
    {
        KbeListener.GuildInitDelayMs = 60_000; // keep the delayed guild-init push out of this test's frames
        var dir = TestData.TempDir();
        var clock = new TestClock(T0);
        var store = new AccountStore(dir, clock);
        await using var kbe = new KbeListener(store);
        int port = kbe.Start("127.0.0.1", 0);

        var (c1, s, now1, _, extra1, wire1) = await Login(port);
        using (c1)
        {
            Assert.Equal((ulong)T0, now1);                                       // alias 23 now = the store's clock
            // R5-E: no clientRecord; only the always-on event fields of step 3 (a migrated account, events on).
            Assert.Equal(TestData.EventsExtra(T0), Hex(extra1));
            Assert.Equal(Wire(TestData.EventsExtra(T0)), wire1);
            await SendCommon(s, 1, "OperateUserFlagsRequest", Flag(1, 0, 10, 1));
            await SendCommon(s, 2, "OperateUserFlagsRequest", Flag(1, 0, 10, 2));
            await SendCommon(s, 3, "OperateUserFlagsRequest", Flag(1, 1, 11, 3));
            await SendCommon(s, 4, "OperateUserFlagsRequest", Flag(1, 2, 20, 1));
            await SendCommon(s, 5, "OperateUserFlagsRequest", Flag(1, 2, 1, 1));
            // No reply to any of them: the next frame answers this UGC unlock (Weapon 0 -> 10, vector R1k).
            await SendCommon(s, 6, "NewExtendUgcItemLimitRequest", Ugc(1));
            var (rid, rbody) = await KbeHandshakeTests.ReadVar(s);
            var w = new KbeWriter(); w.U16(rid); w.U16((ushort)(rbody.End - rbody.Pos)); while (rbody.Pos < rbody.End) w.U8(rbody.U8());
            Assert.Equal("fa01630001000000155a000000" + "080610011a540a4c747970652e676f6f676c65617069732e636f6d2f72696f766f782e70726f746f636f6c2e6b62652e636c69656e742e4e6577457874656e645567634974656d4c696d6974526573706f6e736512040801100a",
                Hex(w.ToArray()));
        }

        // Relogin the same day: every bucket is current (R5-B), and the weapon limit is in AvatarData.
        var (c2, _, now2, datas2, extra2, wire2) = await Login(port);
        using (c2)
        {
            Assert.Equal((ulong)T0, now2);
            Assert.Equal("2a281a04080a1002220c0880b4e2d8061204080b10032a120880eed7d806120408011001120408141001" + TestData.EventsExtra(T0), Hex(extra2));
            Assert.Equal(Wire(Hex(extra2)), wire2);
            Assert.Contains("420608011202080a", Hex(datas2));
        }

        // A week later: the daily and weekly buckets are stale and are not sent (R5-S).
        clock.Now = clock.Now.AddDays(7);
        var (c3, _, now3, _, _, wire3) = await Login(port);
        using (c3)
        {
            Assert.Equal((ulong)(T0 + 7 * 86400), now3);
            Assert.Equal(Wire("2a061a04080a1002" + TestData.EventsExtra((ulong)(T0 + 7 * 86400), epoch: (ulong)((T0 + 259_200) / 604_800 * 604_800 - 259_200), loginDays: 2)), wire3);
        }
    }

    /// <summary>A KBE BLOB argument (uint32 little-endian length + bytes) of a hex payload.</summary>
    private static string Wire(string hex) => ((uint)(hex.Length / 2)).ToString("x8") is var be
        ? be[6..8] + be[4..6] + be[2..4] + be[0..2] + hex : hex;
}

