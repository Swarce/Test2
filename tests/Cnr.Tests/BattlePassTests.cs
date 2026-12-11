using System.Net.Sockets;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.BattlePass;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Tasks;
using Xunit;

namespace Cnr.Tests;

/// <summary>
/// Step 4, online-full.md §3.4: the battle pass (battle-pass/* /api), the task collection and its CommonRequests, post-match
/// exp, the game battle counter, level speed-up, growth fund, handbook, the achievement tasks (task.client) and the
/// match hooks, including the four vectors (a)-(d) of the design. Synthetic config rows only; the client behaviour is
/// expected, to be confirmed on a device.
/// </summary>
public sealed class BattlePassTests
{
    private static string Hex(byte[] b) => OnlineKit.Hex(b);
    private const long T0 = OnlineKit.T0;                                // Tuesday 2026-12-08 10:00 UTC
    private const ulong Day0 = (ulong)T0 / 86400 * 86400;

    /// <summary>Synthetic AllBattlePassTaskConfigs rows: targets [C, B, A, S] and the refresh condition.</summary>
    private static Dictionary<uint, BattlePassTaskRow> TaskRows() => new()
    {
        [77] = new(77, 1, [1, 0, 0, 0]), [26] = new(26, 1, [0, 0, 0, 30]), [25] = new(25, 1, [0, 0, 0, 20]),
        [27] = new(27, 1, [0, 0, 0, 2]), [28] = new(28, 1, [0, 0, 0, 1]),
        [9] = new(9, 1, [0, 10, 0, 0]), [12] = new(12, 1, [0, 8, 0, 0]), [17] = new(17, 1, [0, 0, 1, 0]),
        [3] = new(3, 1, [1, 0, 0, 0]),                                   // reforge armor: never picked (no match moves it)
        [23] = new(23, 1, [0, 0, 1, 0], 1),                              // survival-season task: never picked
        [71] = new(71, 2, [0, 0, 0, 100]), [72] = new(72, 2, [0, 0, 0, 150]), [73] = new(73, 2, [0, 0, 0, 10]),
        [74] = new(74, 2, [0, 0, 0, 5]), [75] = new(75, 2, [0, 0, 0, 5000]), [76] = new(76, 2, [0, 0, 0, 50]),
        [29] = new(29, 2, [5, 10, 15, 0]), [30] = new(30, 2, [3, 6, 9, 0]), [32] = new(32, 2, [5, 10, 15, 0]),
        [33] = new(33, 2, [2, 4, 6, 0]), [35] = new(35, 2, [5, 10, 15, 0]), [36] = new(36, 2, [3, 6, 9, 0]),
        [40] = new(40, 2, [5, 10, 15, 0]), [37] = new(37, 2, [3, 6, 9, 0]),
        [78] = new(78, 0, [2, 3, 4, 5]), [79] = new(79, 0, [400, 600, 800, 1000]),
    };

    private static Dictionary<uint, TaskRow> AchievementRows() => new()
    {
        [4001] = new(4001, 4, 5, [new Reward(RewardEngine.WeaponGradeStone, 50)], "procKillInClassicMode",
                     [[new Reward(RewardEngine.WeaponGradeStone, 50)]]),
        [6101] = new(6101, 0, 1, [new Reward(RewardEngine.Coin, 500)], "procWinInClassicMode", RefreshType: 4),
        [7001] = new(7001, 7, 100, [new Reward(RewardEngine.Gem, 10)], "procLvChanged"),
    };

    private static OnlineKit Kit(OnlineSettings? settings = null)
    {
        var k = new OnlineKit();
        if (settings != null) k.Settings = settings;
        k.Config.Preload<IReadOnlyDictionary<uint, BattlePassTaskRow>>("AllBattlePassTaskConfigs", TaskRows());
        k.Config.Preload<IReadOnlyDictionary<uint, TaskRow>>("task", AchievementRows());
        return k;
    }

    private static OnlineServices Services(OnlineKit k)
        => new(k.Config, k.Settings, CommonRegistry.Default(), new KbeMethodRegistry(OnlineHandlers.KbeMethods), OnlineHandlers.MatchHooks);

    private static BattlePassApi Api(OnlineKit k) => new(k.Store, null, Services(k));

    private static ApiCall Call(string method, Action<ProtoWriter>? body = null)
    {
        var w = new ProtoWriter();
        body?.Invoke(w);
        return new ApiCall("battle-pass", method, "", BattlePassApi.Pkg + method + "Request", w.ToArray());
    }

    /// <summary>The (case, CommonNotify name, payload) of every ServerNotify in the alias 79 pushes; case 7 (tasks) has no name.</summary>
    private static List<(int Case, string Name, byte[] Value)> Notifies(IEnumerable<KbePush> pushes)
    {
        var list = new List<(int, string, byte[])>();
        foreach (var p in pushes.Where(p => p.Alias == AvatarDef.Method_onServerNotifyList))
        {
            var kr = new KbeReader(p.Args, 0, p.Args.Length);
            var outer = new ProtoReader(kr.Blob());
            while (outer.ReadTag(out _, out _))
            {
                var n = new ProtoReader(outer.Bytes());
                n.ReadTag(out int cs, out _);
                var body = n.Bytes();
                if (cs != 9) { list.Add((cs, "", body)); continue; }
                string name = ""; byte[] value = [];
                var c = new ProtoReader(body);
                while (c.ReadTag(out int f, out _))
                {
                    if (f == 1) name = System.Text.Encoding.UTF8.GetString(c.Bytes());
                    else
                    {
                        var any = new ProtoReader(c.Bytes());
                        while (any.ReadTag(out int af, out _)) { var b = any.Bytes(); if (af == 2) value = b; }
                    }
                }
                list.Add((cs, name, value));
            }
        }
        return list;
    }

    /// <summary>The fields of a message: field -> list of (varint or bytes) occurrences.</summary>
    private static List<(int Field, ulong V, byte[] B)> Fields(byte[] msg)
    {
        var r = new List<(int, ulong, byte[])>();
        var pr = new ProtoReader(msg);
        while (pr.ReadTag(out int f, out int wire))
        {
            if (wire == 0) r.Add((f, pr.Varint(), []));
            else if (wire == 2) r.Add((f, 0, pr.Bytes()));
            else pr.Skip(wire);
        }
        return r;
    }

    private static byte[] One(byte[] msg, int field) => Fields(msg).First(x => x.Field == field).B;
    private static ulong V(byte[] msg, int field) => Fields(msg).FirstOrDefault(x => x.Field == field).V;

    /// <summary>The daily (index 0) task ids of a BattlePassTaskCollection.</summary>
    private static List<uint> TaskIds(byte[] tasks) => Fields(tasks).Where(f => f.Field == 1).Select(f => (uint)V(f.B, 1)).ToList();

    private static ResultCodec.MatchResult Match(uint mode, bool win, uint kills, uint rating = 0, Dictionary<uint, uint>? weapons = null)
        => new(win, kills, 0) { Mode = mode, Rating = rating, WeaponKills = weapons };

    // ---- (a) / (b): GetCurrentSeason and ReceiveRewards ------------------------------------------------------------

    [Fact]
    public void Vector_a_fresh_account_season_has_exp_8900_and_90_claimable_golden_levels()
    {
        var k = Kit();
        var r = Api(k).GetCurrentSeason(Call("GetCurrentSeason"));
        Assert.Equal((ApiErrorCode.Success, BattlePassApi.Pkg + "GetCurrentSeasonResponse"), (r.Code, r.ResponseType));
        Assert.Equal(32ul, V(r.Response, 2));
        var d = One(r.Response, 3);
        Assert.Equal(8900ul, V(d, 1));
        Assert.Equal(1ul, V(d, 2));                                                  // golden track unlocked (premium on)
        Assert.Equal(90ul, V(d, 4));
        Assert.Equal(90u, Progression.Level(8900));                                   // every tier reached
        var tracks = Fields(d).Where(f => f.Field == 3).Select(f => (V(f.B, 1), One(One(f.B, 2), 1))).ToList();
        Assert.Equal([1ul, 2ul], tracks.Select(t => t.Item1));
        Assert.All(tracks, t => { Assert.Equal(90, t.Item2.Length); Assert.All(t.Item2, b => Assert.Equal(0, b)); });
    }

    [Fact]
    public void Vector_b_receive_golden_level_0_grants_levels_1_to_90_then_has_received()
    {
        var k = Kit();
        var api = Api(k);
        var r = api.ReceiveRewards(Call("ReceiveRewards", w => { w.VarintField(1, 2); w.VarintField(2, 0); }));
        Assert.Equal(0ul, V(r.Response, 1));                                          // Success = 0 (field 1 left out)
        Assert.DoesNotContain(Fields(r.Response), f => f.Field == 1);
        var levels = new List<uint>();
        var pr = new ProtoReader(One(r.Response, 3));
        while (!pr.End) levels.Add((uint)pr.Varint());
        Assert.Equal(Enumerable.Range(1, 90).Select(i => (uint)i), levels);
        Assert.True(Fields(One(r.Response, 2)).Count(f => f.Field == 1) >= 90);        // at least one reward per tier (generated table or fallback)
        Assert.Equal(90, k.Acc.Online.BattlePass.Received[2].Count);
        var again = api.ReceiveRewards(Call("ReceiveRewards", w => { w.VarintField(1, 2); w.VarintField(2, 0); }));
        Assert.Equal("0801", Hex(again.Response));                                    // HasReceived
        // The flags come back set for the golden track only.
        var d = One(api.GetCurrentSeason(Call("GetCurrentSeason")).Response, 3);
        var flags = Fields(d).Where(f => f.Field == 3).ToDictionary(f => V(f.B, 1), f => One(One(f.B, 2), 1));
        Assert.All(flags[2], b => Assert.Equal(1, b));
        Assert.All(flags[1], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Receive_one_tier_refuses_an_unreached_tier_and_a_locked_track()
    {
        var k = Kit();
        k.Edit(a => { a.Online.BattlePass.GoldenUnlocked = false; a.Online.BattlePass.Exp = 250; });   // level 3, golden locked
        var api = Api(k);
        Assert.Equal("0803", Hex(api.ReceiveRewards(Call("ReceiveRewards", w => { w.VarintField(1, 2); w.VarintField(2, 1); })).Response));
        Assert.Equal("0803", Hex(api.ReceiveRewards(Call("ReceiveRewards", w => { w.VarintField(1, 1); w.VarintField(2, 4); })).Response));
        var ok = api.ReceiveRewards(Call("ReceiveRewards", w => { w.VarintField(1, 1); w.VarintField(2, 3); }));
        Assert.EndsWith("1a0103", Hex(ok.Response));                                    // levels = [3]
        Assert.Equal("0801", Hex(api.ReceiveRewards(Call("ReceiveRewards", w => { w.VarintField(1, 1); w.VarintField(2, 3); })).Response));
        // Unlock golden (normal pass): errorCode 0, exp = the full exp, empty rewards; a second unlock -> 2.
        var u = api.UnlockGoldenRewards(Call("UnlockGoldenRewards", w => w.VarintField(1, 1)));
        Assert.Equal("10fa01" + "2200", Hex(u.Response));
        Assert.True(k.Acc.Online.BattlePass.UnlockedByNormalPass);
        Assert.Equal("080210fa012200", Hex(api.UnlockGoldenRewards(Call("UnlockGoldenRewards", w => w.VarintField(1, 2))).Response));
    }

    [Fact]
    public void Upgrade_level_and_extra_gifts_past_the_last_tier()
    {
        var k = Kit();
        var api = Api(k);
        var up = api.UpgradeLevel(Call("UpgradeLevel", w => w.VarintField(1, 2)));
        Assert.Equal("0801" + "108c47", Hex(up.Response));                            // Success 1, exp 9100 (level 92)
        Assert.Equal("080410" + "8c47", Hex(api.UpgradeLevel(Call("UpgradeLevel", w => w.VarintField(1, 0))).Response));
        var g = api.ReceiveNextExtraGifts(Call("ReceiveNextExtraGifts", w => w.VarintField(1, 10)));
        Assert.StartsWith("0801" + "105c" + "1a", Hex(g.Response));                    // isSuccess, receivedLevels 92
        Assert.Equal(92u, k.Acc.Online.BattlePass.MaxExtraGift);
        Assert.Empty(api.ReceiveNextExtraGifts(Call("ReceiveNextExtraGifts", w => w.VarintField(1, 10))).Response);
        Assert.Empty(api.SlotBox(Call("SlotBox")).Response);
    }

    // ---- (c) / (d): the task collection ----------------------------------------------------------------------------

    [Fact]
    public void Vector_c_timer_x30_completes_task_26_and_the_30th_push_carries_30()
    {
        var k = Kit();
        CommonReply? last = null;
        for (int i = 0; i < 30; i++)
        {
            last = k.Common("BattlePassTaskForTimerRequest");
            Assert.Empty(last.Value);
        }
        var n = Notifies(last!.After);
        Assert.Equal(BattlePassTasks.ValueChangedName, n[0].Name);
        Assert.Equal("0820" + "181a" + "201e", Hex(n[0].Value));                         // {season 32, index 0, task 26, count 30}
        Assert.Equal("0820" + "1001" + "1848" + "201e", Hex(n[1].Value));                // week 1 task 72 at 30/150
        var daily = k.Acc.Online.BattlePass.Collection.Daily.Single(t => t.TaskId == 26);
        Assert.True(daily.Complete);
        // The 31st tick moves only the weekly task.
        var n31 = Notifies(k.Common("BattlePassTaskForTimerRequest").After);
        Assert.Equal("0820" + "1001" + "1848" + "201f", Hex(Assert.Single(n31).Value));
    }

    [Fact]
    public async Task Vector_d_past_midnight_try_refresh_returns_a_new_daily_set_after_alias_26()
    {
        KbeListener.GuildInitDelayMs = 60_000;                                       // keep the delayed login task out
        var k = Kit();
        await using var kbe = new KbeListener(k.Store, Services(k));
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 4; i++) await KbeHandshakeTests.ReadVar(s);

        async Task<(byte Alias, byte[] Blob)> Next()
        {
            var (id, r) = await KbeHandshakeTests.ReadVar(s);
            Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
            r.I32();
            byte alias = r.U8();
            return (alias, alias is AvatarDef.Method_onCommonResponse or AvatarDef.Method_onDailyContent ? r.Blob() : []);
        }
        async Task<byte[]> TryRefresh(ulong call)
        {
            await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
                b.Blob(AvatarProfileTests.CommonRequest(call, BattlePassHandlers.TryRefresh, BattlePassHandlers.TryRefresh, []));
            });
            var (alias, blob) = await Next();
            Assert.Equal(AvatarDef.Method_onCommonResponse, alias);
            var any = One(blob, 3);
            Assert.EndsWith("TryRefreshBattlePassTasksResponse", System.Text.Encoding.UTF8.GetString(One(any, 1)));
            return One(One(any, 2), 1);                                              // the collection
        }

        var day1 = await TryRefresh(1);
        Assert.Equal(Day0, V(day1, 2));
        var ids1 = TaskIds(One(day1, 3));
        Assert.Equal(7, ids1.Count);                                                  // 5 core + 2 random
        Assert.Single(Fields(day1), f => f.Field == 4);                         // week 1
        Assert.Equal(8, Fields(day1).Count(f => f.Field == 5));                       // 78 and 79, four grades each

        k.Time.Now = DateTimeOffset.FromUnixTimeSeconds((long)(Day0 + 86400 + 60));
        await KbeHandshakeTests.SendVar(s, KbeMsg.Base_onRemoteMethodCall, b =>
        {
            b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
            b.Blob(AvatarProfileTests.CommonRequest(2, BattlePassHandlers.TryRefresh, BattlePassHandlers.TryRefresh, []));
        });
        var (a26, dc) = await Next();
        Assert.Equal(AvatarDef.Method_onDailyContent, a26);                           // alias 26 first
        Assert.Equal(Day0 + 86400, V(dc, 1));
        var (aReply, blob2) = await Next();
        Assert.Equal(AvatarDef.Method_onCommonResponse, aReply);
        var day2 = One(One(One(blob2, 3), 2), 1);
        Assert.Equal(Day0 + 86400, V(day2, 2));                                        // a new daily set
        Assert.Contains(26u, TaskIds(One(day2, 3)));
        Assert.Equal(Day0 + 86400, k.Acc.Online.BattlePass.Collection.DailyTaskRefreshDay);
    }

    [Fact]
    public void Login_pushes_the_same_collection_a_later_request_persists()
    {
        var k = Kit();
        var plan = LoginPushPlan.Build(k.Acc, new LoginContext((ulong)T0, k.Config, k.Settings));
        var n = Notifies(plan);
        var coll = n.Single(x => x.Name == BattlePassTasks.CollectionName).Value;
        Assert.True(n.FindIndex(x => x.Name == BattlePassTasks.CollectionName) < n.FindIndex(x => x.Case == 7));   // TaskNotify after
        var reply = k.Common("TryRefreshBattlePassTasksRequest");
        Assert.Equal(Hex(coll), Hex(One(reply.Value, 1)));
        var c = k.Acc.Online.BattlePass.Collection;
        Assert.Equal(Day0, c.DailyTaskRefreshDay);
        Assert.DoesNotContain(c.Daily, t => t.TaskId is 3 or 23);                       // never picked
        Assert.True(c.Daily.Single(t => t.TaskId == BattlePassTasks.DailyLogin).Complete);   // login auto-completes
        Assert.True(c.Weekly[1].Single(t => t.TaskId == 75).Complete);                   // spend coins auto-completes
        Assert.Equal(12, c.Weekly[1].Count);                                             // 6 core + 6 random
        Assert.DoesNotContain(c.Weekly[1], t => t.TaskId == 37);                        // unmappable: never picked
        // A relogin the same day shows the same set (generation is deterministic).
        var again = Notifies(LoginPushPlan.Build(k.Acc, new LoginContext((ulong)T0 + 3600, k.Config, k.Settings)));
        Assert.Equal(Hex(coll), Hex(again.Single(x => x.Name == BattlePassTasks.CollectionName).Value));
    }

    [Fact]
    public void Task_claim_grants_exp_once_and_pushes_props_41()
    {
        var k = Kit();
        var r = k.Common("ReceiveBattlePassTaskRewardsRequest", w => { w.VarintField(1, 0); w.VarintField(2, 77); w.VarintField(3, 1); });
        Assert.Equal("0801" + "1206" + "0a04" + "0829100a", Hex(r.Value));             // isSuccess, {BattlePassExp 41, 10}
        Assert.Equal(8910u, k.Acc.Online.BattlePass.Exp);
        Assert.Contains(Notifies(r.After), x => x.Case == 6 && Hex(x.Value) == "0829"); // props(41): re-read the season
        Assert.Empty(k.Common("ReceiveBattlePassTaskRewardsRequest", w => { w.VarintField(2, 77); w.VarintField(3, 1); }).Value);
        // Unfinished (task 25 at 0/20) and unknown tasks are refused.
        Assert.Empty(k.Common("ReceiveBattlePassTaskRewardsRequest", w => w.VarintField(2, 25)).Value);
        Assert.Empty(k.Common("ReceiveBattlePassTaskRewardsRequest", w => { w.VarintField(1, 7); w.VarintField(2, 71); }).Value);
        // Weekly S (task 75, auto-complete) = 300; exp per grade from the client's table.
        Assert.EndsWith("0829" + "10ac02", Hex(k.Common("ReceiveBattlePassTaskRewardsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 75); w.VarintField(3, 4); }).Value));
        Assert.Equal((10u, 100u, 300u, 400u, 30u), (BattlePassTasks.ExpFor(true, false, 1), BattlePassTasks.ExpFor(false, false, 1),
            BattlePassTasks.ExpFor(false, false, 4), BattlePassTasks.ExpFor(false, true, 4), BattlePassTasks.ExpFor(true, false, 4)));
    }

    [Fact]
    public void Refresh_task_finishes_a_daily_task_and_rerolls_a_weekly_one()
    {
        var k = Kit();
        var fin = k.Common("RefreshBattlePassTaskRequest", w => { w.VarintField(1, 0); w.VarintField(2, 25); });
        Assert.StartsWith("0801" + "12", Hex(fin.Value));
        Assert.True(k.Acc.Online.BattlePass.Collection.Daily.Single(t => t.TaskId == 25).Complete);
        var week = k.Acc.Online.BattlePass.Collection.Weekly[1];
        uint rolled = week.First(t => t.TaskId is >= 29 and <= 67).TaskId;
        var rr = k.Common("RefreshBattlePassTaskRequest", w => { w.VarintField(1, 1); w.VarintField(2, rolled); });
        Assert.StartsWith("0801", Hex(rr.Value));
        var after = k.Acc.Online.BattlePass.Collection;
        Assert.DoesNotContain(after.Weekly[1], t => t.TaskId == rolled);
        Assert.Equal(12, after.Weekly[1].Count);
        Assert.Equal((Day0, 1u), (after.WeeklyRefreshDay, after.WeeklyRefreshCount));
        Assert.Empty(k.Common("RefreshBattlePassTaskRequest", w => { w.VarintField(1, 1); w.VarintField(2, 999); }).Value);
    }

    // ---- post-match exp, match hooks ---------------------------------------------------------------------------------

    [Fact]
    public void Post_match_exp_is_capped_at_50_a_day()
    {
        var k = Kit();
        var r = k.Common("TryReceiveBattlePassExtraRewardsRequest", w => w.VarintField(1, 30));
        Assert.Equal("0801" + "1206" + "0a04" + "0829101e", Hex(r.Value));
        Assert.EndsWith("08291014", Hex(k.Common("TryReceiveBattlePassExtraRewardsRequest", w => w.VarintField(1, 30)).Value));
        Assert.Empty(k.Common("TryReceiveBattlePassExtraRewardsRequest", w => w.VarintField(1, 10)).Value);   // isSuccess=false
        Assert.Equal(8950u, k.Acc.Online.BattlePass.Exp);
        Assert.Equal(50, k.Acc.Online.Daily.Values[DailyKeys.BattlePassPostMatchExp]);
        // The next day the cap is fresh.
        k.Time.Now = k.Time.Now.AddDays(1);
        Assert.EndsWith("0829100a", Hex(k.Common("TryReceiveBattlePassExtraRewardsRequest", w => w.VarintField(1, 10)).Value));
    }

    [Fact]
    public void A_recorded_match_moves_tasks_counter_level_speed_up_and_achievements()
    {
        var k = Kit();
        var mctx = new MatchCtx(k.Id, k.Store, k.Time, k.Config, k.Settings);
        var m = Match(2, true, 6, rating: 2, weapons: new() { [7] = 3, [2] = 1 });
        var bp = new BattlePassMatchHook().OnMatchRecorded(mctx, m);
        var n = Notifies(bp);
        var changed = n.Where(x => x.Name == BattlePassTasks.ValueChangedName).Select(x => (V(x.Value, 2), V(x.Value, 3), V(x.Value, 4))).ToList();
        Assert.Contains((0ul, 25ul, 6ul), changed);                                    // defeat players +6
        Assert.Contains((0ul, 27ul, 1ul), changed);                                    // win Classic
        Assert.Contains((0ul, 28ul, 1ul), changed);                                    // rating A = B or higher
        Assert.Contains((1ul, 71ul, 6ul), changed);
        Assert.Contains(n, x => x.Name == Progression.CounterChangedName && V(x.Value, 2) == 2 && V(x.Value, 3) == 1);
        Assert.Contains(n, x => x.Name == Progression.EliteChangedName && V(x.Value, 1) == 4 && V(x.Value, 3) == 1);
        var o = k.Acc.Online;
        Assert.Equal(1u, o.BattlePass.CounterValues[2]);
        Assert.Equal(1u, o.BattlePass.LevelSpeedUp[Progression.EliteMatches].Counter);
        Assert.Equal(6u, o.BattlePass.Collection.Daily.Single(t => t.TaskId == 25).CurrentCount);

        var tasks = new TaskMatchHook().OnMatchRecorded(mctx, m);
        var tn = Notifies(tasks);
        Assert.All(tn, x => Assert.Equal(7, x.Case));
        Assert.Equal(2, tn.Count);                                                      // 4001 kills, 6101 classic win
        Assert.Equal(6u, k.Acc.Online.Tasks.Progress[4001]);
        Assert.Equal(1u, k.Acc.Online.Tasks.DailyProgress[6101]);
        // A loss in AllMode moves nothing and pushes nothing.
        Assert.Empty(new BattlePassMatchHook().OnMatchRecorded(mctx, Match(0, false, 0)));
        // Switches off: no task push (the client has no collection), the counter still counts.
        k.Settings = new OnlineSettings { PushServerSwitches = false };
        var off = Notifies(new BattlePassMatchHook().OnMatchRecorded(new MatchCtx(k.Id, k.Store, k.Time, k.Config, k.Settings), m));
        Assert.DoesNotContain(off, x => x.Name == BattlePassTasks.ValueChangedName);
        Assert.Equal(2u, k.Acc.Online.BattlePass.CounterValues[2]);
    }

    [Fact]
    public void Progress_mapping_reads_mode_rating_and_weapon_class()
    {
        Assert.Equal(3u, BattlePassTasks.Progress(9, Match(2, false, 5, weapons: new() { [7] = 3 })));
        Assert.Equal(0u, BattlePassTasks.Progress(9, Match(5, false, 5, weapons: new() { [7] = 3 })));   // Ghost is not Classic
        Assert.Equal(0u, BattlePassTasks.Progress(28, Match(1, true, 1, rating: 4)));                     // C is not B or higher
        Assert.Equal(1u, BattlePassTasks.Progress(28, Match(1, true, 1, rating: 3)));
        Assert.Equal(0u, BattlePassTasks.Progress(28, Match(1, true, 1, rating: 0)));                     // Nil
        Assert.Null(BattlePassTasks.Progress(37, Match(1, true, 1)));
        Assert.Equal(1u, BattlePassTasks.Progress(21, Match(7, true, 0)));
    }

    // ---- counter, level speed-up, growth fund, extra match reward, season vote ----------------------------------------

    [Fact]
    public void Game_battle_counter_tier_once_when_reached()
    {
        var k = Kit();
        k.Edit(a => a.Online.BattlePass.CounterValues[2] = 5);
        var r = k.Common("ReceiveGameBattleCounterRewardsRequest", w => { w.VarintField(1, 2); w.VarintField(2, 5); });
        Assert.Equal("0801" + "1207" + "0a05" + "0801108827", Hex(r.Value));           // Coin 5000
        Assert.Empty(k.Common("ReceiveGameBattleCounterRewardsRequest", w => { w.VarintField(1, 2); w.VarintField(2, 5); }).Value);
        Assert.Empty(k.Common("ReceiveGameBattleCounterRewardsRequest", w => { w.VarintField(1, 2); w.VarintField(2, 10); }).Value);
        Assert.Empty(k.Common("ReceiveGameBattleCounterRewardsRequest", w => { w.VarintField(1, 2); w.VarintField(2, 7); }).Value);
        Assert.Equal([5u], k.Acc.Online.BattlePass.CounterReceived[2]);
    }

    [Fact]
    public void Level_speed_up_login_key_counts_once_a_day_and_is_claimed()
    {
        var k = Kit();
        Assert.Equal(1u, k.Acc.Online.BattlePass.LevelSpeedUp[Progression.EliteLogin].Counter);   // counted at migration
        var r = k.Common("LevelSpeedUpReceiveRewardsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); });
        Assert.Equal("0801" + "1206" + "0a04" + "080c1064", Hex(r.Value));             // Exp 100
        Assert.Empty(k.Common("LevelSpeedUpReceiveRewardsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); }).Value);
        k.Common("LevelSpeedUpReceiveRewardsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); });
        k.Time.Now = k.Time.Now.AddDays(1);                                            // the next day's first request counts it
        Assert.Equal("0801" + "1206" + "0a04" + "080c1064", Hex(k.Common("LevelSpeedUpReceiveRewardsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); }).Value));
        Assert.Equal((2u, 2u), (k.Acc.Online.BattlePass.LevelSpeedUp[1].Counter, k.Acc.Online.BattlePass.LevelSpeedUp[1].Received));
    }

    [Fact]
    public void Growth_fund_is_owned_with_premium_and_each_level_claims_once()
    {
        var k = Kit();
        Assert.Contains(TestData.GrowthFundRecord, Hex(k.Login()));
        var r = k.Common("GetGrowthFundRewardsRequest", w => w.VarintField(1, 3));
        Assert.Equal("0801" + "1206" + "0a04" + "08021064", Hex(r.Value));             // Gem 100
        Assert.Empty(k.Common("GetGrowthFundRewardsRequest", w => w.VarintField(1, 3)).Value);
        Assert.Contains("f201" + "04" + "08031064", Hex(k.Login()));                    // AvatarData 30 {3: 100}
        Assert.Empty(k.Acc.Records);                                                      // records[32] is not persisted
        k.Settings = new OnlineSettings { BattlePassPremium = false };
        Assert.Empty(k.Common("GetGrowthFundRewardsRequest", w => w.VarintField(1, 4)).Value);
        Assert.DoesNotContain(TestData.GrowthFundRecord, Hex(k.Login()));
    }

    [Fact]
    public void Competition_extra_reward_needs_a_recorded_match_and_is_taken_once_per_type()
    {
        var k = Kit();
        Assert.Equal("0802", Hex(k.Common("CompetitionExtraRewardRequest", w => w.VarintField(2, 2)).Value));   // Invalid
        Assert.True(MatchHistory.Record(k.Store, k.Id, Match(2, true, 3) with { CreateTime = 1_796_720_000 }));
        var r = k.Common("CompetitionExtraRewardRequest", w => w.VarintField(2, 2));
        Assert.Equal("0801" + "1207" + "0a05" + "080110e601", Hex(r.Value));      // Coin 100 + 30 + 100 = 230
        Assert.Equal("0802", Hex(k.Common("CompetitionExtraRewardRequest", w => w.VarintField(2, 2)).Value));
        Assert.StartsWith("0801", Hex(k.Common("CompetitionExtraRewardRequest", w => { w.VarintField(1, 1); w.VarintField(2, 2); }).Value));
    }

    [Fact]
    public void Season_weapon_vote_echoes_success_and_is_stored()
    {
        var k = Kit();
        Assert.Equal("0801", Hex(k.Common("BanBattleSeasonWeaponRequest", w => w.PackedUInt32(1, [45, 380])).Value));
        Assert.Equal([45u, 380u], k.Acc.Online.BattlePass.BannedWeaponVotes);
        // The ranked-season reward kinds stay refused.
        Assert.Empty(k.Common("ReceiveBattleSeasonRankRewardsRequest").Value);
    }

    // ---- handbook ---------------------------------------------------------------------------------------------------

    [Fact]
    public void Handbook_is_refused_off_and_works_on()
    {
        var k = Kit();
        Assert.Empty(k.Common("HandbookPurchaseRequest", w => w.VarintField(1, 1)).Value);
        Assert.DoesNotContain(Notifies(LoginPushPlan.Build(k.Acc, new LoginContext((ulong)T0, k.Config, k.Settings))), x => x.Name == "Handbook");
        k.Settings = new OnlineSettings { Handbook = true };
        var unlock = k.Common("HandbookPurchaseRequest", w => w.VarintField(1, 1));
        Assert.Equal("0801" + "10" + TestData.Varint(1_000_000 - 300), Hex(unlock.Value));
        Assert.Empty(k.Common("HandbookPurchaseRequest", w => w.VarintField(1, 1)).Value);   // already unlocked
        var up = k.Common("HandbookPurchaseRequest", w => { w.VarintField(1, 2); w.VarintField(2, 25); });
        Assert.Equal("0801" + "10" + TestData.Varint(1_000_000 - 320) + "1814", Hex(up.Value));   // 20 coupons -> +20 exp
        var task = k.Common("HandbookReceiveTaskRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); w.VarintField(3, 1); });
        Assert.Equal("0801100a", Hex(task.Value));                                     // sign-in +10
        Assert.Empty(k.Common("HandbookReceiveTaskRequest", w => { w.VarintField(1, 1); w.VarintField(2, 1); w.VarintField(3, 1); }).Value);
        Assert.Empty(k.Common("HandbookReceiveRewardsRequest", w => w.VarintField(2, 1)).Value);     // 30 exp: level 1 not reached
        k.Edit(a => a.Online.BattlePass.Handbook.Exp = 250);
        Assert.StartsWith("0801", Hex(k.Common("HandbookReceiveRewardsRequest", w => w.VarintField(2, 2)).Value));
        Assert.StartsWith("0801", Hex(k.Common("HandbookReceiveRewardsRequest", w => { w.VarintField(1, 1); w.VarintField(2, 2); }).Value));
        var hb = Notifies(LoginPushPlan.Build(k.Acc, new LoginContext((ulong)T0, k.Config, k.Settings))).Single(x => x.Name == "Handbook").Value;
        Assert.Equal(250ul, V(hb, 2));
        Assert.Equal(1ul, V(hb, 5));
    }

    // ---- achievement tasks (task.client) ----------------------------------------------------------------------------

    private static CommonReply Task(OnlineKit k, uint id, int multiple = 0)
    {
        var w = new ProtoWriter();
        w.VarintField(1, id);
        if (multiple != 0) w.VarintField(3, (ulong)multiple);
        var r = CommonRegistry.Default().Handle(new CommonCtx(k.Id, k.Store, k.Time, k.Config, k.Settings), TaskHandlers.Kind, w.ToArray())!;
        Assert.Equal("type.googleapis.com/riovox.protocol.task.client.ReceiveTaskRewardsResponse", r.TypeUrl);
        return r;
    }

    [Fact]
    public void Task_rewards_answer_task_client_codes_and_grant_once()
    {
        var k = Kit();
        Assert.Equal("08a11f" + "1003", Hex(Task(k, 4001).Value));                    // TaskNotFinish
        Assert.Equal("08e807" + "1002", Hex(Task(k, 1000).Value));                    // TaskNotFound
        new TaskMatchHook().OnMatchRecorded(new MatchCtx(k.Id, k.Store, k.Time, k.Config, k.Settings), Match(1, true, 6));
        var r = Task(k, 4001, multiple: 2);
        Assert.Equal("08a11f" + "1001" + "1a06" + "0a04" + "081c1064", Hex(r.Value));   // grade stones 50 x2
        var one = Notifies(r.After).Single(x => x.Case == 7).Value;
        Assert.Equal(4001ul, V(one, 1));
        Assert.Equal("0806" + "1001", Hex(One(one, 2)));                               // {curNum 6, isReceived}
        Assert.Equal("08a11f" + "1004", Hex(Task(k, 4001).Value));                    // RewardReceived
        // Derived progress: level-based achievements are complete (the level is pinned at 100).
        Assert.StartsWith("08d936" + "1001", Hex(Task(k, 7001).Value));
        Assert.Contains(4001u, k.Acc.Online.Tasks.Received);
    }

    [Fact]
    public void Crafting_vip_daily_reward_task_7001_is_done_while_the_crafting_vip_is_active()
    {
        // task 7001 (polish tier 1, A3): type VIP (2), targetNum 1, ResetFinishDaily, no processName; synthetic rewards
        var k = new OnlineKit();
        k.Config.Preload<IReadOnlyDictionary<uint, TaskRow>>("task", new Dictionary<uint, TaskRow>
        {
            [7001] = new(7001, TaskRules.TypeVip, 1, [new Reward(RewardEngine.WeaponDebris, 50), new Reward(RewardEngine.ArmorDebris, 30)], "", RefreshType: 5),
            [7002] = new(7002, TaskRules.TypeVip, 3, [new Reward(RewardEngine.Gem, 1)], "", RefreshType: 5),
        });
        Assert.Equal("08d936" + "1003", Hex(Task(k, 7001).Value));                     // no VIP: TaskNotFinish
        ulong now = (ulong)T0;
        k.Edit(a => a.Online.Benefit.Vips[2] = (uint)(now + 86400));                   // a social VIP does not count
        Assert.Equal("08d936" + "1003", Hex(Task(k, 7001).Value));
        k.Edit(a => { a.Online.Benefit.Vips[1] = (uint)(now + 30 * 86400); a.Online.Props.WeaponDebris = 0; a.Online.Props.ArmorDebris = 0; });
        var r = Task(k, 7001);
        Assert.StartsWith("08d936" + "1001", Hex(r.Value));                             // Success
        Assert.Equal(50u, k.Acc.Online.Props.WeaponDebris);
        Assert.Equal(30u, k.Acc.Online.Props.ArmorDebris);
        Assert.Equal("08d936" + "1004", Hex(Task(k, 7001).Value));                     // claimed today: RewardReceived
        Assert.Equal("08da36" + "1003", Hex(Task(k, 7002).Value));                     // 7002: no derivation (UI unknown)
        k.Time.Now = k.Time.Now.AddDays(1);                                            // the next day: claimable again
        Assert.StartsWith("08d936" + "1001", Hex(Task(k, 7001).Value));
        Assert.Equal(100u, k.Acc.Online.Props.WeaponDebris);
        k.Time.Now = k.Time.Now.AddDays(40);                                           // the VIP expired
        Assert.Equal("08d936" + "1003", Hex(Task(k, 7001).Value));
    }

    [Fact]
    public void Login_task_notify_lists_daily_and_permanent_tasks()
    {
        var k = Kit();
        var n = Notifies(LoginPushPlan.Build(k.Acc, new LoginContext((ulong)T0, k.Config, k.Settings))).Single(x => x.Case == 7).Value;
        var all = One(n, 3);
        Assert.Equal(Day0, V(all, 1));
        Assert.Equal([6101ul], Fields(all).Where(f => f.Field == 2).Select(f => V(f.B, 1)));
        Assert.Equal([4001ul, 7001ul], Fields(all).Where(f => f.Field == 3).Select(f => V(f.B, 1)));
        // Without the task table and with no point earned there is no TaskNotify.
        Assert.Null(TaskRules.FullNotify(k.Acc, GameConfig.Empty, (ulong)T0));
        // Daily progress resets at midnight.
        new TaskMatchHook().OnMatchRecorded(new MatchCtx(k.Id, k.Store, k.Time, k.Config, k.Settings), Match(1, true, 1));
        Assert.Equal(1, TaskRules.CurNum(k.Acc, AchievementRows()[6101], (ulong)T0));
        Assert.Equal(0, TaskRules.CurNum(k.Acc, AchievementRows()[6101], (ulong)T0 + 86400));
    }

    // ---- login fields, season roll, result codec ----------------------------------------------------------------------

    [Fact]
    public void Login_extra_carries_the_counter_and_level_speed_up_records()
    {
        var k = Kit();
        k.Edit(a => { a.Online.BattlePass.CounterValues[2] = 3; a.Online.BattlePass.CounterReceived[2] = [5]; });
        var fields = new FieldChunks();
        new BattlePassLoginContributor().Contribute(k.Acc, new LoginContext((ulong)T0, k.Config, k.Settings), fields);
        string monday = TestData.Varint((ulong)((T0 + 259_200) / 604_800 * 604_800 - 259_200));
        // GameBattleCounter{1 id = the window start, 2 counters {2: 3}, 3 receivedRecords {2: {1 [5]}}}
        string inner = "08" + monday + "1204" + "08021003" + "1a07" + "0802" + "1203" + "0a0105";
        Assert.Equal("8201" + TestData.Varint((ulong)inner.Length / 2) + inner, Hex(fields.Items[0].Raw));
        Assert.Equal(4, FieldChunks.Split(fields.Items.Single(i => i.Field == 26).Raw).Count);   // keys 1..4
        k.Settings = new OnlineSettings { EventsAlwaysOn = false };
        var off = new FieldChunks();
        new BattlePassLoginContributor().Contribute(k.Acc, new LoginContext((ulong)T0, k.Config, k.Settings), off);
        Assert.Equal(0, off.Count);
    }

    [Fact]
    public void Season_state_resets_when_the_window_rolls_forward()
    {
        var k = Kit();
        k.Edit(a => { a.Online.BattlePass.Received[2] = [1, 2]; a.Online.BattlePass.Exp = 12_000; a.Online.BattlePass.EnergyPoints = 7; });
        var a = k.Acc;
        var seeder = new BattlePassSeeder();
        var later = k.Time.Now.AddDays(400);
        Assert.True(seeder.Seed(a, later, new OnlineSettings { EventsAlwaysOn = false }));
        Assert.Empty(a.Online.BattlePass.Received);
        Assert.Equal((8900u, 7u), (a.Online.BattlePass.Exp, a.Online.BattlePass.EnergyPoints));
        Assert.False(seeder.Seed(a, later, new OnlineSettings { EventsAlwaysOn = false }));
    }

    [Fact]
    public void Result_codec_keeps_weapon_kills_matching_rank_and_custom_map()
    {
        var w = new ProtoWriter();
        var r = new ProtoWriter();
        r.VarintField(1, 8); r.VarintField(2, 1); r.VarintField(5, 4);
        var e = new ProtoWriter(); e.VarintField(1, 5); e.VarintField(2, 3); r.LenField(13, e.ToArray());
        r.VarintField(29, 1); r.VarintField(31, 2);
        w.LenField(1, r.ToArray());
        var m = ResultCodec.ParseRequest(w.ToArray())!.Value;
        Assert.Equal((8u, true, 3u, true, 2u, 4u), (m.Mode, m.IsCustomMap, m.KillsWith(5), m.IsMatching, m.CompletedPlayerRank, m.Kills));
        Assert.Equal(0u, m.KillsWith(7));
    }
}
