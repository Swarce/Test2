using System.Net.Sockets;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Notify;
using Cnr.Services.Online.Rewards;
using Cnr.Services.Online.Ugc;
using Xunit;

namespace Cnr.Tests;

/// <summary>
/// Review fixes LOGIN-1 / F2 / RT-1 (login fault isolation), LOGIN-2 (login frame budget) and PERSIST-1 (non-finite
/// floats in the save). Synthetic data only.
/// </summary>
public sealed class LoginIsolationTests
{
    private const long T0 = 1_796_724_000;

    private sealed class TestClock(long unix) : IClock
    {
        public DateTimeOffset Now => DateTimeOffset.FromUnixTimeSeconds(unix);
    }

    private sealed class Boom : Exception { public Boom() : base("synthetic feature failure") { } }

    private sealed class ThrowingSource(LoginPushSlot slot, bool writeFirst = false) : ILoginPushSource
    {
        public LoginPushSlot Slot => slot;
        public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
        {
            if (writeFirst) notify.RemoveConfig("HalfWritten");   // a half-built batch must be discarded
            throw new Boom();
        }
    }

    private sealed class NotifySource : ILoginPushSource
    {
        public LoginPushSlot Slot => LoginPushSlot.CommonNotifyState;
        public List<KbePush> Pushes(LocalAccount a, LoginContext ctx, ServerNotifyBuilder notify)
        {
            notify.RemoveConfig("Kept");
            return [];
        }
    }

    private sealed class ThrowingContributor : IAvatarDataContributor
    {
        public void Contribute(LocalAccount a, AvatarDataParts parts)
        {
            parts.Top.Varint(99, 1);          // partial output of a failing contributor must not reach the frame
            parts.Props.Varint(98, 1);
            throw new Boom();
        }
    }

    private sealed class BigTopContributor(int bytes) : IAvatarDataContributor
    {
        public void Contribute(LocalAccount a, AvatarDataParts parts) => parts.Top.Len(90, new byte[bytes]);
    }

    private sealed class ThrowingExtra : ILoginExtraContributor
    {
        public void Contribute(LocalAccount a, LoginContext ctx, FieldChunks fields)
        {
            fields.Varint(77, 1);
            throw new Boom();
        }
    }

    private sealed class ThrowingSeeder : IOnlineSeeder
    {
        public bool Seed(LocalAccount a, DateTimeOffset now, OnlineSettings settings) => throw new Boom();
    }

    private static LoginContext Ctx => LoginContext.Default((ulong)T0);

    // ---- LoginPushPlan ------------------------------------------------------------------------------------------------

    [Fact]
    public void A_throwing_guild_source_still_gives_the_minus_105_release_first()
    {
        var a = new LocalAccount { SystemWeapons = [5, 6] };
        var plan = LoginPushPlan.Build(a, Ctx, [new ThrowingSource(LoginPushSlot.Guild)]);
        Assert.Equal(AvatarDef.Method_onEnterGuildResult, plan[0].Alias);
        Assert.Equal(KbeMsg.EnterGuildResultArgs(AvatarDef.GuildNotInAnyResult, 0), plan[0].Args);
        Assert.Equal(AvatarDef.Res.BuySystemWeaponResult, plan[1].Alias);
        Assert.Equal(AvatarDef.Res.BuySystemWeaponResult, plan[2].Alias);
        Assert.Equal(LoginPushPlan.Build(a, Ctx, []).Select(p => Hex(p.Args)), plan.Select(p => Hex(p.Args)));
    }

    [Fact]
    public void A_throwing_state_source_is_skipped_and_its_half_written_notifies_are_dropped()
    {
        var a = new LocalAccount();
        var clean = LoginPushPlan.Build(a, Ctx, [new NotifySource()]);
        var plan = LoginPushPlan.Build(a, Ctx,
        [
            new ThrowingSource(LoginPushSlot.CommonNotifyState, writeFirst: true),
            new NotifySource(),
            new ThrowingSource(LoginPushSlot.Tasks, writeFirst: true),
            new ThrowingSource(LoginPushSlot.RechargeConfig),
        ]);
        Assert.Equal(clean.Select(p => (p.Alias, Hex(p.Args))), plan.Select(p => (p.Alias, Hex(p.Args))));
        Assert.DoesNotContain(plan, p => Hex(p.Args).Contains(Hex("HalfWritten"u8.ToArray())));
        Assert.Contains(plan, p => Hex(p.Args).Contains(Hex("Kept"u8.ToArray())));
        // The BattleSeason removal is still last.
        Assert.Equal(ServerNotifyCodec.BattleSeasonRemovedArgs(), plan[^1].Args);
    }

    // ---- login builders -----------------------------------------------------------------------------------------------

    [Fact]
    public void A_throwing_AvatarData_contributor_is_skipped_and_leaves_no_partial_bytes()
    {
        var a = new LocalAccount { SystemWeapons = [5], SystemSkins = [3] };
        var expected = AvatarDataBuilder.Build(a, WeaponGrades.For, Ctx, OnlineContributors.All, int.MaxValue);
        var got = AvatarDataBuilder.Build(a, WeaponGrades.For, Ctx, [new ThrowingContributor(), .. OnlineContributors.All], int.MaxValue);
        Assert.Equal(Hex(expected), Hex(got));
        Assert.Equal(Hex(AvatarDataBuilder.Build(a, WeaponGrades.For)), Hex(got));
    }

    [Fact]
    public void A_throwing_LoginExtra_contributor_is_skipped()
    {
        var a = new LocalAccount();
        Assert.Equal(Hex(LoginExtraDataBuilder.Build(a, Ctx)),
            Hex(LoginExtraDataBuilder.Build(a, Ctx, [new ThrowingExtra(), .. OnlineContributors.LoginExtra])));
    }

    [Fact]
    public void A_throwing_seeder_is_skipped_and_the_others_still_run()
    {
        var a = new LocalAccount();
        var bad = new ThrowingSeeder();
        OnlineMigration.Seeders.Insert(0, bad);
        try
        {
            Assert.True(OnlineMigration.Run(a, DateTimeOffset.FromUnixTimeSeconds(T0), new OnlineSettings()));
            Assert.Equal(OnlineMigration.Current, a.Online.SchemaVersion);
            Assert.True(a.Online.Homeland.HasGenerated);   // a later seeder in the list still ran
        }
        finally { OnlineMigration.Seeders.Remove(bad); }
    }

    // ---- LOGIN-2: the AvatarData budget -------------------------------------------------------------------------------

    private static LocalAccount UgcHeavy()
    {
        var a = new LocalAccount { SystemWeapons = [.. Enumerable.Range(1, 50).Select(i => (uint)i)] };
        a.UgcLimits[1] = 150;
        for (uint i = 1; i <= 3; i++)
            a.Online.Ugc.Files.Add(new UgcFile { Type = 1, Index = i, Property = new byte[UgcRules.MaxPropertyBytes - 8] });
        return a;
    }

    [Fact]
    public void Over_budget_the_UGC_properties_go_first_then_the_contributions_and_the_base_always_stays()
    {
        var a = UgcHeavy();
        var contributors = new IAvatarDataContributor[] { new BigTopContributor(2_000) };
        var full = AvatarDataBuilder.Build(a, WeaponGrades.For, Ctx, contributors, int.MaxValue);
        var noUgcBase = AvatarDataBuilder.BuildBase(a, WeaponGrades.For, 0);
        Assert.True(full.Length > noUgcBase.Length + 10_000);

        // Room for everything but the UGC properties: they are left out, the contribution stays.
        var trimmed = AvatarDataBuilder.Build(a, WeaponGrades.For, Ctx, contributors, noUgcBase.Length + 2_100);
        Assert.True(trimmed.Length <= noUgcBase.Length + 2_100);
        Assert.Contains(90, FieldChunks.Split(trimmed).Items.Select(c => c.Field));

        // Room for the base only: every contribution goes, the base inventory bytes are returned whole.
        var bare = AvatarDataBuilder.Build(a, WeaponGrades.For, Ctx, contributors, noUgcBase.Length);
        Assert.Equal(Hex(noUgcBase), Hex(bare));
        Assert.Equal(50, FieldChunks.Split(bare).Items.Count(c => c.Field == AvatarDataMerge.FSystemWeapons));
    }

    [Fact]
    public async Task A_maxed_account_still_gets_onConnectInitSuccessNew_within_the_frame_limit()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new TestClock(T0));
        var acc = store.ForWorld("tester");
        // 4,800 weapons (about 58 KB of systemWeapons) with inlay cards, plus about 12 KB of UGC properties (within their
        // own budget): over 65,535 B untrimmed.
        store.Mutate(acc.AccountId, a =>
        {
            for (uint id = 1; id <= 4_800; id++) a.SystemWeapons.Add(100_000 + id);
            for (uint id = 1; id <= 300; id++)
                a.WeaponInlayCards.Add(new WeaponInlayCard { IsSystem = true, WeaponId = 100_000 + id, Index = 0, CardId = 7 });
            a.UgcLimits[1] = 150;
            for (uint i = 1; i <= 3; i++)
                a.Online.Ugc.Files.Add(new UgcFile { Type = 1, Index = i, Property = new byte[UgcRules.MaxPropertyBytes - 8] });
        });
        var untrimmed = AvatarDataBuilder.Build(store.Get(acc.AccountId)!, LoginContext.Default((ulong)T0));
        Assert.True(untrimmed.Length > KbeListener.MaxPayload, $"setup: {untrimmed.Length} B");

        await using var kbe = new KbeListener(store);
        int port = kbe.Start("127.0.0.1", 0);
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
        await KbeHandshakeTests.ReadVar(s);
        await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
        for (int i = 0; i < 3; i++) await KbeHandshakeTests.ReadVar(s);   // proxies, propertys, enterWorld
        var (id, r) = await KbeHandshakeTests.ReadVar(s).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
        Assert.True(r.End - r.Pos <= KbeListener.MaxPayload);
        r.I32();
        Assert.Equal(AvatarDef.Method_onConnectInitSuccessNew, r.U8());
        r.U64(); r.U64();
        var datas = r.Blob();
        Assert.Equal(4_800, FieldChunks.Split(datas).Items.Count(x => x.Field == AvatarDataMerge.FSystemWeapons));
    }

    // ---- LOGIN-1 end to end: alias 23 and alias 29 survive throwing features --------------------------------------------

    [Fact]
    public async Task Throwing_features_never_stop_onConnectInitSuccessNew_or_the_guild_init_release()
    {
        var src = new ILoginPushSource[]
        {
            new ThrowingSource(LoginPushSlot.Guild),
            new ThrowingSource(LoginPushSlot.CommonNotifyState, writeFirst: true),
        };
        var contributor = new ThrowingContributor();
        var extra = new ThrowingExtra();
        var seeder = new ThrowingSeeder();
        LoginPushPlan.Sources.InsertRange(0, src);
        OnlineContributors.All.Insert(0, contributor);
        OnlineContributors.LoginExtra.Insert(0, extra);
        OnlineMigration.Seeders.Insert(0, seeder);
        KbeListener.GuildInitDelayMs = 50;
        try
        {
            var dir = TestData.TempDir();
            var store = new AccountStore(dir, new TestClock(T0));
            var acc = store.ForWorld("tester");
            store.Mutate(acc.AccountId, a => { a.SystemWeapons.Add(5); a.SystemWeapons.Add(6); });
            await using var kbe = new KbeListener(store);
            int port = kbe.Start("127.0.0.1", 0);
            using var c = new TcpClient();
            await c.ConnectAsync("127.0.0.1", port);
            var s = c.GetStream();
            await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
            await KbeHandshakeTests.ReadVar(s);
            await KbeHandshakeTests.SendVar(s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
            for (int i = 0; i < 3; i++) await KbeHandshakeTests.ReadVar(s);

            async Task<(byte alias, KbeReader r)> NextCall()
            {
                var (id, r) = await KbeHandshakeTests.ReadVar(s).WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
                r.I32();
                return (r.U8(), r);
            }

            var (alias, init) = await NextCall();
            Assert.Equal(AvatarDef.Method_onConnectInitSuccessNew, alias);
            init.U64(); init.U64();
            var datas = init.Blob();
            Assert.DoesNotContain(99, FieldChunks.Split(datas).Items.Select(x => x.Field));
            Assert.DoesNotContain(77, FieldChunks.Split(init.Blob()).Items.Select(x => x.Field));

            var (guild, g) = await NextCall();
            Assert.Equal(AvatarDef.Method_onEnterGuildResult, guild);
            Assert.Equal(AvatarDef.GuildNotInAnyResult, g.I32());
            Assert.Equal(AvatarDef.Res.BuySystemWeaponResult, (await NextCall()).alias);
            Assert.Equal(AvatarDef.Res.BuySystemWeaponResult, (await NextCall()).alias);
            Assert.Equal(AvatarDef.Method_onSyncPlayerLogins, (await NextCall()).alias);
            Assert.Equal(AvatarDef.Method_onDailyContent, (await NextCall()).alias);
            Assert.Equal(AvatarDef.Method_onSyncNewbieGiftPacks, (await NextCall()).alias);
            // alias 79: the state batch, then the BattleSeason removal last.
            var battleSeason = Hex(ServerNotifyCodec.BattleSeasonRemovedArgs());
            for (int n = 0; ; n++)
            {
                Assert.True(n < 5, "no BattleSeason removal");
                var (a79, r79) = await NextCall();
                Assert.Equal(AvatarDef.Method_onServerNotifyList, a79);
                var rest = new List<byte>();
                while (r79.Pos < r79.End) rest.Add(r79.U8());
                if (Hex([.. rest]) == battleSeason) break;
            }
        }
        finally
        {
            KbeListener.GuildInitDelayMs = 60_000;
            foreach (var x in src) LoginPushPlan.Sources.Remove(x);
            OnlineContributors.All.Remove(contributor);
            OnlineContributors.LoginExtra.Remove(extra);
            OnlineMigration.Seeders.Remove(seeder);
        }
    }

    // ---- PERSIST-1 ----------------------------------------------------------------------------------------------------

    [Fact]
    public void A_non_finite_cut_never_stops_saves_or_logins()
    {
        var dir = TestData.TempDir();
        var store = new AccountStore(dir, new TestClock(T0));
        var acc = store.ForWorld("tester");
        store.Mutate(acc.AccountId, a => a.Online.Props.CutCards[1] = new CutCard { Cut = float.NaN });
        Assert.NotNull(store.Get(acc.AccountId));
        Assert.True(store.AddOwned(acc.AccountId, OwnedKind.SystemWeapon, 5));
        var again = store.ForWorld("tester");
        Assert.Contains(5u, again.SystemWeapons);
        // The file still round-trips (NaN written as a named literal).
        var reloaded = new AccountStore(dir, new TestClock(T0)).Get(acc.AccountId)!;
        Assert.True(float.IsNaN(reloaded.Online.Props.CutCards[1].Cut));
        Assert.Contains(5u, reloaded.SystemWeapons);
    }

    [Fact]
    public void Decoded_and_granted_cuts_are_finite()
    {
        var w = new ProtoWriter();
        w.VarintField(1, 5);
        w.OptFloat(6, float.PositiveInfinity);
        Assert.Equal(0f, Reward.Decode(w.ToArray()).Cut);
        Assert.Equal(0f, Reward.FiniteOrZero(float.NaN));
        Assert.Equal(0.5f, Reward.FiniteOrZero(0.5f));
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
}
