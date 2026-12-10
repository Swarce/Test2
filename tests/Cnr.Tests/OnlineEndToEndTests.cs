using System.Net.Sockets;
using System.Text;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.BattlePass;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Mail;
using Cnr.Services.Online.Single;
using Cnr.Services.Online.Social;
using Cnr.Services.Online.Ugc;
using System.IO.Compression;

namespace Cnr.Tests;

/// <summary>
/// Step 7 of the online wave (online-full.md §4): end-to-end over the real entry points. A fresh account logs in through the
/// KbeListener, every feature group runs one happy path (CommonRequests and KBE base methods on the game connection,
/// /api calls through FrontendService), the player logs in again and the login blobs carry the state. A second test
/// sends every CommonRequest kind the registry answers (feature handlers and the refusal table), with an empty and with
/// a malformed body, and checks each gets exactly one onCommonResponse with its own CallId. Synthetic data only; the
/// client behaviour is expected, to be confirmed on a device.
/// </summary>
public sealed class OnlineEndToEndTests
{
    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();

    /// <summary>Tuesday 2026-12-08 10:00:00 UTC.</summary>
    private const long T0 = OnlineKit.T0;

    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(10);

    // ---- a game connection ------------------------------------------------------------------------------------

    /// <summary>One baseapp connection: login, then requests and the frames they produce.</summary>
    private sealed class Game : IAsyncDisposable
    {
        private readonly TcpClient _c = new();
        private NetworkStream _s = null!;
        public byte[] AvatarData = [];
        public byte[] LoginExtra = [];

        public static async Task<Game> Login(int port)
        {
            var g = new Game();
            await g._c.ConnectAsync("127.0.0.1", port);
            g._s = g._c.GetStream();
            await KbeHandshakeTests.SendVar(g._s, KbeMsg.Baseapp_hello, b => { b.Str("1.1.10"); b.Str("0.1.0"); b.Blob([]); });
            await g.Read();
            await KbeHandshakeTests.SendVar(g._s, KbeMsg.Baseapp_loginBaseapp, b => { b.Str("tester"); b.Str(""); });
            for (int i = 0; i < 3; i++) await g.Read();                    // proxies, properties, enter world
            var (id, r) = await g.Read();                                    // onConnectInitSuccessNew(avatarId, now, datas, extra)
            Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
            r.I32();
            Assert.Equal(AvatarDef.Method_onConnectInitSuccessNew, r.U8());
            r.U64(); r.U64();
            g.AvatarData = r.Blob();
            g.LoginExtra = r.Blob();
            return g;
        }

        public Task<(ushort Id, KbeReader Body)> Read() => KbeHandshakeTests.ReadVar(_s).WaitAsync(ReadLimit);

        /// <summary>The next Avatar method push: its alias and the reader positioned on its arguments.</summary>
        public async Task<(byte Alias, KbeReader Args)> Next()
        {
            var (id, r) = await Read();
            Assert.Equal(KbeMsg.Client_onRemoteMethodCall, id);
            r.I32();
            return (r.U8(), r);
        }

        public Task SendCommon(ulong callId, string kind, byte[] value)
            => KbeHandshakeTests.SendVar(_s, KbeMsg.Base_onRemoteMethodCall, b =>
            {
                b.I32(1); b.U16(AvatarDef.Req.ReqCommonRequest);
                b.Blob(AvatarProfileTests.CommonRequest(callId, kind, kind, value));
            });

        public Task SendMethod(ushort utype, Action<KbeWriter>? args = null)
            => KbeHandshakeTests.SendVar(_s, KbeMsg.Base_onRemoteMethodCall, b => { b.I32(1); b.U16(utype); args?.Invoke(b); });

        /// <summary>Send one CommonRequest and read up to its onCommonResponse: (the pushes before it, the response
        /// envelope, the inner value). The pushes after it are read by the next call or by <see cref="Drain"/>.</summary>
        public async Task<Reply> Common(ulong callId, string kind, Action<ProtoWriter>? body = null)
        {
            var w = new ProtoWriter();
            body?.Invoke(w);
            await SendCommon(callId, kind, w.ToArray());
            var before = new List<byte>();
            while (true)
            {
                var (alias, r) = await Next();
                if (alias != AvatarDef.Method_onCommonResponse) { before.Add(alias); continue; }
                var env = r.Blob();
                Assert.Equal(callId, V(env, 1));
                var any = One(env, 3);
                return new Reply(before, (int)V(env, 2), Encoding.UTF8.GetString(One(any, 1)), Has(any, 2) ? One(any, 2) : []);
            }
        }

        /// <summary>Read pushes until <paramref name="alias"/> arrives (returns its arguments).</summary>
        public async Task<KbeReader> Until(byte alias)
        {
            while (true)
            {
                var (a, r) = await Next();
                if (a == alias) return r;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _c.Dispose();
            await Task.CompletedTask;
        }
    }

    private sealed record Reply(List<byte> Before, int ErrorCode, string TypeUrl, byte[] Value);

    // ---- protobuf helpers ----------------------------------------------------------------------------------------

    private static List<(int Field, ulong Varint, byte[] Bytes)> Fields(byte[] msg)
    {
        var list = new List<(int, ulong, byte[])>();
        var r = new ProtoReader(msg);
        while (r.ReadTag(out int f, out int wt))
        {
            if (wt == 0) list.Add((f, r.Varint(), []));
            else if (wt == 2) list.Add((f, 0, r.Bytes()));
            else r.Skip(wt);
        }
        return list;
    }

    private static bool Has(byte[] msg, int field) => Fields(msg).Any(x => x.Field == field);
    private static ulong V(byte[] msg, int field) => Fields(msg).Where(x => x.Field == field).Select(x => x.Varint).FirstOrDefault();
    private static byte[] One(byte[] msg, int field) => Fields(msg).First(x => x.Field == field).Bytes;
    private static List<ulong> Packed(byte[] packed)
    {
        var list = new List<ulong>();
        var r = new ProtoReader(packed);
        while (!r.End) list.Add(r.Varint());
        return list;
    }

    private static IEnumerable<byte[]> All(byte[] msg, int field) => Fields(msg).Where(x => x.Field == field).Select(x => x.Bytes);

    // ---- every kind answers exactly once ------------------------------------------------------------------------

    /// <summary>
    /// Every kind the default registry answers (feature handlers, then the refusal table) gets exactly one
    /// onCommonResponse carrying its own CallId, whatever the body: empty, and malformed (a truncated length field).
    /// Requests are sent one after another on one connection, so a missing or a doubled reply shows up as a CallId out
    /// of sequence; a final sentinel closes the run.
    /// </summary>
    [Fact]
    public async Task Every_registered_kind_gets_exactly_one_response_with_its_call_id()
    {
        var saved = KbeListener.GuildInitDelayMs;
        KbeListener.GuildInitDelayMs = 600_000;                                   // keep the delayed login task out
        try
        {
            var clock = new OnlineKit.Clock(T0);
            var store = new AccountStore(TestData.TempDir(), clock);
            var online = OnlineServices.Create(new GameConfig(null), new OnlineSettings());
            await using var kbe = new KbeListener(store, online);
            int port = kbe.Start("127.0.0.1", 0);
            await using var g = await Game.Login(port);

            var kinds = online.Common.Kinds.Where(k => k != "CompetitionResultRequest").OrderBy(k => k, StringComparer.Ordinal).ToList();
            Assert.Contains("MondayGiftRequest", kinds);                          // a refusal-table kind
            Assert.Contains("SkipAdsRequest", kinds);                             // a feature kind
            byte[][] bodies = [[], [0x0a, 0x7f]];                                // empty; field 1 LEN 127 with no bytes
            var sent = new List<(ulong Call, string Kind)>();
            ulong call = 1000;
            foreach (var body in bodies)
                foreach (var kind in kinds)
                {
                    await g.SendCommon(++call, kind, body);
                    sent.Add((call, kind));
                }
            const ulong sentinel = 999_999;
            await g.SendCommon(sentinel, "MondayGiftRequest", []);

            var got = new List<ulong>();
            while (true)
            {
                var (alias, r) = await g.Next();
                if (alias != AvatarDef.Method_onCommonResponse) continue;
                var env = r.Blob();
                ulong id = V(env, 1);
                if (id == sentinel) break;
                got.Add(id);
                var kind = sent.First(x => x.Call == id).Kind;
                // A valid Any whose type_url names a response class (the client downgrades a missing Any to failure).
                Assert.EndsWith("Response", Encoding.UTF8.GetString(One(One(env, 3), 1)));
                Assert.True(V(env, 2) is 1 or 2, $"{kind}: ErrorCode {V(env, 2)}");
            }
            var missing = sent.Where(x => !got.Contains(x.Call)).Select(x => x.Kind).Distinct().ToList();
            Assert.True(missing.Count == 0, "no reply for: " + string.Join(", ", missing));
            Assert.Equal(sent.Select(x => x.Call), got);                        // once each, in order
        }
        finally { KbeListener.GuildInitDelayMs = saved; }
    }

    // ---- /api through FrontendService.Handle -----------------------------------------------------------------------

    /// <summary>The /api services GameServer registers, over one store, one listener (for pushes) and one config.</summary>
    private static FrontendService Api(AccountStore store, KbeListener kbe, OnlineServices online, string saveDir)
    {
        var fe = new FrontendService();
        BenefitApi.Register(fe, store, kbe, online);
        RecallApi.Register(fe);
        BattlePassApi.Register(fe, store, kbe, online);
        SocialApi.Register(fe, store, kbe, online);
        MessageApi.Register(fe, store, kbe, online);
        var blobs = new UgcStore(saveDir);
        UgcApi.Register(fe, store, online, blobs);
        BytesStorageApi.Register(fe, store, online, blobs);
        return fe;
    }

    /// <summary>POST /api/{service}/{method} with an APIRequest{1 token "", 2 Any}: (APIResponse.errorCode, the inner
    /// response type name, its value).</summary>
    private static (int Code, string Type, byte[] Value) Post(FrontendService fe, string service, string method, Action<ProtoWriter>? body = null)
    {
        var w = new ProtoWriter();
        body?.Invoke(w);
        var env = new WireWriter().String(1, "").Bytes(2, AnyWire.Pack($"riovox.protocol.{service.Replace('-', '_')}.client.{method}Request", w.ToArray()), always: true).ToArray();
        var resp = fe.Handle(new HttpRequest { Method = "POST", Path = $"/api/{service}/{method}", Headers = new(), Body = env });
        int code = (int)V(resp.Body, 1);
        if (!Has(resp.Body, 2)) return (code, "", []);
        var (type, value) = AnyWire.Unpack(One(resp.Body, 2));
        return (code, type, value);
    }

    private static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        return ms.ToArray();
    }

    /// <summary>AvatarData records map entries (field 4) as a dictionary.</summary>
    private static Dictionary<ulong, ulong> Records(byte[] avatarData)
        => All(avatarData, 4).ToDictionary(e => V(e, 1), e => V(e, 2));

    // ---- login -> one happy path per group -> relogin -> state in the login blobs ----------------------------------

    /// <summary>
    /// A fresh account logs in (migration: coupons, homeland, welcome mail), then one happy path per feature group goes
    /// through the real entry points (online-full.md §3.1-3.10): equip, weapons, badges, benefit, events, battle pass, homeland,
    /// single mode and skin equip (KBE methods), guild (KBE 10), friends, mail and UGC (/api). After a relogin the
    /// AvatarData / LoginExtraData blobs, the delayed login pushes and the polled /api answers show every change.
    /// </summary>
    [Fact]
    public async Task Fresh_login_every_group_happy_path_then_relogin_shows_the_state()
    {
        var saved = KbeListener.GuildInitDelayMs;
        KbeListener.GuildInitDelayMs = 600_000;                                   // the first session's login task stays out
        try
        {
            var dir = TestData.TempDir();
            var clock = new OnlineKit.Clock(T0);
            var store = new AccountStore(dir, clock);
            var online = OnlineServices.Create(new GameConfig(null), new OnlineSettings());
            await using var kbe = new KbeListener(store, online);
            int port = kbe.Start("127.0.0.1", 0);
            var fe = Api(store, kbe, online, dir);

            // ---- first login: the migration seeds coupons (props 34 = 1,000,000) ----
            var g = await Game.Login(port);
            Assert.Contains("9002c0843d", Hex(One(g.AvatarData, 3)));
            ulong id = store.ForApi("")!.AccountId;
            Assert.Equal(1, store.Get(id)!.Online.SchemaVersion);
            ulong call = 0;

            // §2.1 equip: a spray.
            var r = await g.Common(++call, "EquipSprayRequest", w => w.VarintField(1, 5));
            Assert.Equal((1, CommonCodec.ResponseFor("EquipSprayRequest"), "0801"), (r.ErrorCode, r.TypeUrl, Hex(r.Value)));
            // §2.2 weapons: monster factors bought.
            r = await g.Common(++call, "BuyMonsterFactorRequest", w => { w.VarintField(1, 100); w.VarintField(2, 10); });
            Assert.Equal("0801", Hex(r.Value));
            // §2.3 badges: slot priority (records 14/15).
            r = await g.Common(++call, "SetBadgeSlotPriorityRequest", w => w.VarintField(1, 8));
            Assert.Equal("08" + TestData.Varint((ulong)T0), Hex(r.Value));
            // §2.5 benefit: an ad skipped with one coupon, then 30 days of Social VIP.
            r = await g.Common(++call, "SkipAdsRequest", w => w.VarintField(1, 1));
            Assert.EndsWith("18bf843d", Hex(r.Value));                            // coupons 999,999
            r = await g.Common(++call, "FreeVipRequest", w => w.VarintField(1, 2));
            Assert.StartsWith("0801", Hex(r.Value));
            // §2.6 events: the UGC menu entry reward (record 21).
            r = await g.Common(++call, "GetCustomSkinEntryRewardRequest");
            Assert.StartsWith("0801", Hex(r.Value));
            // §2.4 battle pass: post-match extra exp (props(41) pushed after), an online-minute tick.
            r = await g.Common(++call, "TryReceiveBattlePassExtraRewardsRequest", w => w.VarintField(1, 20));
            Assert.StartsWith("0801", Hex(r.Value));
            Assert.Equal(AvatarDef.Method_onServerNotifyList, (await g.Next()).Alias);   // props(41) After
            r = await g.Common(++call, "BattlePassTaskForTimerRequest");
            Assert.Equal((1, 0), (r.ErrorCode, r.Value.Length));
            // §2.7 homeland: the guide reward (coins +1000, record 17).
            r = await g.Common(++call, "CompleteHomelandGuideRequest");
            Assert.StartsWith("0801", Hex(r.Value));

            // §2.10 single mode and skin equip (KBE base methods, replied by alias).
            await g.SendMethod(AvatarDef.Req.ReqLoadSingleGame, w => { w.U8(0); w.I32(2); });
            Assert.Equal(AvatarDef.SuccessCode, (await g.Until(AvatarDef.Method_onLoadSingleGameResult)).I32());
            await g.SendMethod(AvatarDef.Req.NotifySingleModeAction, w => { w.I32(SingleModeRules.KillEnemy); w.I32(4); });
            Assert.Equal(AvatarDef.SuccessCode, (await g.Until(AvatarDef.Method_onSingleModeActionResult)).I32());
            await g.SendMethod(AvatarDef.Req.EquippedSkin, w => { w.U32(7); w.U8(1); });   // system skin: the wire byte is isSystem (F1)
            Assert.Equal(5, (await g.Until(AvatarDef.Method_onEquippedListChanged)).I32());

            // §2.8 guild: create one (alias 29 then 35 then 24).
            await g.SendMethod(GuildUtypes.CreateGuild, w => { w.Unicode("Night Owls"); w.Unicode("hello"); });
            Assert.Equal(200, (await g.Until(AvatarDef.Method_onEnterGuildResult)).I32());
            Assert.Equal(200, (await g.Until(AvatarDef.Method_onCreateGuildResult)).I32());

            // §2.4 over /api: claim every golden tier.
            var bp = Post(fe, "battle-pass", "ReceiveRewards", w => { w.VarintField(1, 2); w.VarintField(2, 0); });
            Assert.Equal((1, "riovox.protocol.battle_pass.client.ReceiveRewardsResponse"), (bp.Code, bp.Type));
            Assert.Equal(Enumerable.Range(1, 90).Select(i => (ulong)i), Packed(One(bp.Value, 3)));   // levels 1..90
            // §2.8 friends: a bot accepted at once (friendAdded pushed on the game connection).
            var bot = BotRoster.All[3];
            Assert.Equal("0801", Hex(Post(fe, "social", "AddFriendReq", w => w.VarintField(1, bot.Id)).Value));
            await g.Until(AvatarDef.Method_onServerNotifyList);
            // §2.8 mail: the welcome mail claimed (alias 1 on the game connection).
            ulong unread = V(Post(fe, "message", "GetUnReadMessageCount").Value, 1);
            Assert.Equal(2ul, unread);                                             // welcome mail + the guild-created server mail
            var mail = Post(fe, "message", "ReadMessage", w => w.VarintField(1, 1));
            Assert.Equal("riovox.protocol.message.client.ReadMessageResponse", mail.Type);
            Assert.True(Has(mail.Value, 2));                                       // attachments
            await g.Until(AvatarDef.Method_notifyReceiveReward);
            // §2.9 UGC: a custom user icon file.
            var ugc = Post(fe, "ugc", "AddUserFile", w => { w.VarintField(1, 5); w.LenField(2, Gzip("icon"u8.ToArray())); });
            Assert.Equal((1, "riovox.protocol.ugc.client.AddUserFileResponse"), (ugc.Code, ugc.Type));
            await g.DisposeAsync();

            // ---- relogin: everything is in the login blobs and the login pushes ----
            clock.Now = clock.Now.AddMinutes(5);
            KbeListener.GuildInitDelayMs = 50;
            await using var g2 = await Game.Login(port);
            var ad = g2.AvatarData;
            var props = Hex(One(ad, 3));
            Assert.Contains("9002bf843d", props);                                   // coupons 999,999 (props 34)
            Assert.Contains("a0010a", props);                                       // monster factors 10 (props 20)
            var rec = Records(ad);
            Assert.Equal(8ul, rec[14]);                                             // badge slot priority
            Assert.Equal(1ul, rec[21]);                                             // custom-skin entry reward taken
            Assert.Equal(1ul, rec[17]);                                             // homeland guide done
            var equipped = Hex(One(ad, 6));
            Assert.Contains("800105", equipped);                                    // spray 5 (EquippedData 16)
            Assert.StartsWith("080812001a060a0408071001", equipped);                // skin 7, isSystem (EquippedData 3)
            Assert.Contains("0802" + "10" + TestData.Varint((ulong)T0 + 30 * 86400), Hex(One(ad, 17)));   // vips {2: +30 d}
            Assert.True(Has(One(ad, 12), 4));                                       // single-mode record kept
            var icons = All(ad, 8).Single(e => V(e, 1) == 5);                        // ugcItems entry of type 5 (custom user icons)
            Assert.Equal(2ul, V(One(icons, 2), 2));                                  // nextId 2: one file stored
            Assert.True(Has(g2.LoginExtra, 24));                                    // recharge record (events on)
            Assert.False(Has(g2.LoginExtra, 22));                                   // no light-event record (Halloween removed)

            // The delayed login task: the guild first (alias 29, 200), the homeland space in alias 79, BattleSeason removed last.
            var (a29, guild) = await g2.Next();
            Assert.Equal((AvatarDef.Method_onEnterGuildResult, 200), (a29, guild.I32()));
            var notifies = new List<byte[]>();
            while (true)
            {
                var (alias, args) = await g2.Next();
                if (alias != AvatarDef.Method_onServerNotifyList) continue;
                var blob = args.Blob();
                notifies.Add(blob);
                if (Hex(blob) == Hex(ServerNotifyCodec.RemoveConfigList("BattleSeason"))) break;
            }
            Assert.Contains(notifies, b => Encoding.UTF8.GetString(b).Contains(HomelandCodecName));
            Assert.Equal(3000u, store.Get(id)!.Online.Homeland.Coins);             // 2000 seeded + 1000 guide

            // Polled /api answers after the relogin.
            var season = Post(fe, "battle-pass", "GetCurrentSeason");
            var details = One(season.Value, 3);
            Assert.Equal(8920ul, V(details, 1));                                    // 8900 + the 20 post-match exp
            var golden = All(details, 3).Single(t => V(t, 1) == 2);
            Assert.All(One(One(golden, 2), 1), b => Assert.Equal(1, b));            // every golden tier received
            Assert.Equal(Hex(SocialCodec.BotShare(bot, (ulong)clock.Now.ToUnixTimeSeconds())), Hex(One(Post(fe, "social", "GetFriendList").Value, 1)));
            Assert.Equal(unread - 1, V(Post(fe, "message", "GetUnReadMessageCount").Value, 1));   // the welcome mail stays read
            Assert.Equal(GuildRules.OwnBase + store.Get(id)!.AvatarId, store.Get(id)!.Online.Guild!.GuildId);
        }
        finally { KbeListener.GuildInitDelayMs = saved; }
    }

    // ---- coverage audit ------------------------------------------------------------------------------------------

    /// <summary>
    /// The CommonRequest kinds that have at least one constructor site in the client (design header: 165 of the 240
    /// request classes; the other 75 are never sent). Request class names only, the same names the handlers register.
    /// </summary>
    private static readonly string[] ConstructedKinds =
    [
        "ActiveAndEquipCustomSkinRequest", "ActiveFlyEffectRequest", "ActiveSystemMouldRequest",
        "AddAntiAddictionRechargedAmountRequest", "AddEventVipTaskCounterRequest", "AdsRewardsRequest",
        "ApplyWeaponModifierRequest", "BadgeSlotRequest", "BanBattleSeasonWeaponRequest", "BattlePassTaskForTimerRequest",
        "BuyCharacterItemRequest", "BuyEventVipCollectionRequest", "BuyHomelandPropsRequest", "BuyItemWithCouponRequest",
        "BuyMonsterFactorRequest", "BuyMutationMonsterRequest", "BuyNewbieItemsRequest", "BuyPromotionWeaponRequest",
        "BuyTimeLimitedPromotionRequest", "ColeeShopAutoFishRequest", "ColeeShopHireFishingRequest",
        "ColeeShopReceiveFreeGiftRequest", "ColeeShopReceiveWelcomeGiftRequest", "ColeeShopSlotRequest",
        "CommonSlotsRequest", "CompetitionExtraRewardRequest", "CompetitionResultRequest", "CompleteHomelandGuideRequest",
        "CompleteTimeLimitedGameRequest", "ComposeBadgeRequest", "ConsumeBadgeDurabilityRequest",
        "CustomEventInGuildBattleTeamRequest", "DestroyWeaponInlayCardsForDebrisRequest", "EnterGuildBattleLobbyRequest",
        "EquipArmorInlayCardRequest", "EquipBackgroundFrameRequest", "EquipDefenseModuleRequest",
        "EquipEntranceEffectRequest", "EquipFlyEffectRequest", "EquipHunterItemRequest", "EquipKillIconRequest",
        "EquipMonsterSkinRequest", "EquipPlannedArmorRequest", "EquipSprayRequest", "EquipSurvivalPropsRequest",
        "EquipSystemWeaponPlateRequest", "EquipWeaponRequest", "ExchangeHomelandCoinsRequest", "ExchangeItemRequest",
        "ExchangeLightChaserPointRequest", "ExitGuildBattleLobbyRequest", "FreeVipRequest", "GetAvatarAddressRequest",
        "GetCustomSkinEntryRewardRequest", "GetEventItemByEnergyRequest", "GetEventWeaponDiscountRequest",
        "GetGemBoostRewardsRequest", "GetGrowthFundRewardsRequest", "GetHomelandFreeGiftRequest", "GuildDonateRequest",
        "GuildRenameRequest", "HandbookPurchaseRequest", "HandbookReceiveRewardsRequest", "HandbookReceiveTaskRequest",
        "HomelandBuyFishingBaitRequest", "HomelandBuyFishingRodRequest", "HomelandCommitFishRequest",
        "HomelandExchangeItemRequest", "HomelandSellFishRequest", "HomelandTryFishRequest",
        "HomelandUseFishingBaitRequest", "HomelandUseFishingRodRequest", "JoinOrCreateGuildBattleTeamRequest",
        "KickGuildBattleTeamRequest", "LevelSpeedUpReceiveRewardsRequest", "LightEventDailyExchangeRequest",
        "LightEventExchangeRequest", "LightEventReceiveLightedRewardsRequest", "LightEventReceiveTaskRewardsRequest",
        "LightEventSlotRequest", "LuckySlotsRequest", "ModifyEquippedCharacterItemRequest",
        "ModifyEquippedMonsterBadgeRequest", "ModifyEquippedMutationMonsterRequest", "ModifyEquippedPlayerBadgeRequest",
        "ModifyMonsterRetrofitRequest", "MoonLightEventGetGlobalLightsRequest", "MoonLightEventReceiveRewardsRequest",
        "NewExtendUgcItemLimitRequest", "OperateUserFlagsRequest", "PaybackReceiveRewardsRequest", "PrayHomelandRequest",
        "PurchaseMoonGiftRequest", "PurchaseWithCouponRequest", "QuickJoinOrCreateGuildBattleTeamRequest",
        "QuitGuildBattleTeamRequest", "ReadXsollaPurchaseRequest", "ReceiveAdsRewardsRequest",
        "ReceiveBattlePassTaskRewardsRequest", "ReceiveBattleSeasonProgressRewardsRequest",
        "ReceiveBattleSeasonRankRewardsRequest", "ReceiveCheckinGiftRequest", "ReceiveDailyFreeGiftPackageRequest",
        "ReceiveElectionRewardsRequest", "ReceiveEventGiftRecordsRequest", "ReceiveEventVipSlotCountGiftRequest",
        "ReceiveEventVipTaskRewardsRequest", "ReceiveFreeGiftsRequest", "ReceiveGameBattleCounterRewardsRequest",
        "ReceiveHeroBackGiftRequest", "ReceiveHomelandRewardsRequest", "ReceiveIapPurchaseGiftRequest",
        "ReceiveNewbieRewardsRequest", "ReceiveRechargeBenefitsRequest", "ReceiveTimeLimitedGamesCompletionRewardsRequest",
        "ReceiveTimeLimitedGamesDailyRewardRequest", "ReceiveWeaponRelationRewardsRequest", "RechargeEventEnergyRequest",
        "RechargeEventReceiveRewardsRequest", "RecoverBadgeDurabilityRequest", "ReforgeArmorRequest",
        "RefreshBattlePassTaskRequest", "RefreshExchangeItemsRequest", "RefreshSpecialOfferCollectionRequest",
        "RefreshTimeFixerRequest", "ResetMonsterRetrofitRequest", "ResetWeaponModifyRecordRequest",
        "RunLightChaserRequest", "SetBadgeSlotPriorityRequest", "SetGuildBattleTeamLockRequest",
        "SetGuildBattleTeamMatchRequest", "SetHiddenArmorTypesRequest", "SetReadyInGuildBattleTeamRequest",
        "SignInEventVipRequest", "SkipAdsRequest", "SlotCandyTreasureBoxRequest", "SlotEventEnergyRequest",
        "SlotEventVipRequest", "SlotLuckyMoneyRequest", "SlotSpecialBossRequest", "SlotSystemWeaponSkinOrDebrisRequest",
        "SpecialBossReceiveDailyRewardsRequest", "SpecialBossWatchAdsRequest", "TakeWeekendFreeRewardsRequest",
        "TakeWeekendGiftRequest", "TryAddWeaponRelationRequest", "TryEventWeaponRequest", "TryMarketSpecialWeaponRequest",
        "TryReceiveBattlePassExtraRewardsRequest", "TryRefreshBattlePassTasksRequest", "UnEquipSurvivalPropsRequest",
        "UnEquipWeaponRequest", "UnlockNewEmotesRequest", "UnlockOrUpgradeSurvivalPropsRequest",
        "UnlockPaybackEventRequest", "UpdateCollectItemRequest", "UpdateEquippedHonorMedalsRequest",
        "UpdateEquippedWeapons_2_Request", "UpdateHomelandWeaponRackItemsRequest", "UpgradeDefenseModuleRequest",
        "UploadAvatarAddressRequest", "UseArmorPlanRequest", "UseWeaponModifierRequest", "WatchAdsOfGiftpackEventRequest",
        "WatchAdsOfLightChaserRequest",
    ];

    /// <summary>Every constructed kind is answered: by the online registry (feature handler or refusal table) or by an
    /// explicit KbeListener case, never both; nothing falls through to the log-and-drop default.</summary>
    [Fact]
    public void Coverage_audit_every_constructed_kind_has_an_owner()
    {
        Assert.Equal(165, ConstructedKinds.Distinct().Count());
        var reg = CommonRegistry.Default();
        var unowned = ConstructedKinds.Where(k => !reg.Handles(k) && !KbeListener.ExplicitCommonKinds.Contains(k)).ToList();
        Assert.True(unowned.Count == 0, "no owner: " + string.Join(", ", unowned));
        Assert.DoesNotContain(KbeListener.ExplicitCommonKinds, reg.Handles);
        Assert.All(KbeListener.ExplicitCommonKinds.Where(StoreCommonHandlers.Handles), k => Assert.Contains(k, ConstructedKinds));
        Assert.Equal(8, KbeListener.ExplicitCommonKinds.Count(StoreCommonHandlers.Handles));
        // Who answers what (the counts the docs quote): feature handlers, refusal table, explicit cases.
        int refused = ConstructedKinds.Count(k => reg.HandlerOf(k) is RefusalTable);
        int explicitCases = ConstructedKinds.Count(KbeListener.ExplicitCommonKinds.Contains);
        int features = ConstructedKinds.Count(k => reg.HandlerOf(k) is { } h && h is not RefusalTable);
        Assert.Equal(165, refused + explicitCases + features);
        Assert.Equal((107, 45, 13), (features, refused, explicitCases));
    }

    /// <summary>The explicit KbeListener kinds answer once too (empty body), except OperateUserFlags, which by design
    /// only persists (the client applied the flag itself; a reply would apply it again).</summary>
    [Fact]
    public async Task Explicit_listener_kinds_answer_once_except_the_user_flags()
    {
        var saved = KbeListener.GuildInitDelayMs;
        KbeListener.GuildInitDelayMs = 600_000;
        try
        {
            var store = new AccountStore(TestData.TempDir(), new OnlineKit.Clock(T0));
            await using var kbe = new KbeListener(store, OnlineServices.Create(new GameConfig(null), new OnlineSettings()));
            int port = kbe.Start("127.0.0.1", 0);
            await using var g = await Game.Login(port);
            ulong call = 0;
            var kinds = KbeListener.ExplicitCommonKinds.Order(StringComparer.Ordinal).ToList();
            foreach (var kind in kinds) await g.SendCommon(++call, kind, []);
            await g.SendCommon(999, "MondayGiftRequest", []);
            var got = new List<ulong>();
            while (true)
            {
                var (alias, r) = await g.Next();
                if (alias != AvatarDef.Method_onCommonResponse) continue;
                ulong id = V(r.Blob(), 1);
                if (id == 999) break;
                got.Add(id);
            }
            var want = kinds.Select((k, i) => (k, Call: (ulong)i + 1)).Where(x => x.k != "OperateUserFlagsRequest").Select(x => x.Call);
            Assert.Equal(want, got);
        }
        finally { KbeListener.GuildInitDelayMs = saved; }
    }

    // ---- a failing handler never blocks the game -------------------------------------------------------------------

    private sealed class ThrowingHandler : ICommonHandler
    {
        public IEnumerable<string> Kinds => ["BoomRequest", "DeclineRequest"];
        public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
            => kind == "BoomRequest" ? throw new NullReferenceException("synthetic") : null;
    }

    private sealed class ThrowingMethod : IKbeMethodHandler
    {
        public ushort Utype => AvatarDef.Req.ReqCancelMatch;
        public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args) => throw new NullReferenceException("synthetic");
    }

    /// <summary>A handler that throws (any exception type) or declines still answers ErrorCode=1 + its response class with
    /// an empty value, and a throwing base method or match hook never drops the connection.</summary>
    [Fact]
    public async Task A_throwing_or_declining_handler_still_answers_and_the_connection_stays_up()
    {
        var saved = KbeListener.GuildInitDelayMs;
        KbeListener.GuildInitDelayMs = 600_000;
        try
        {
            var store = new AccountStore(TestData.TempDir(), new OnlineKit.Clock(T0));
            var online = new OnlineServices(new GameConfig(null), new OnlineSettings(),
                new CommonRegistry([new ThrowingHandler()], [new RefusalTable()]), new KbeMethodRegistry([new ThrowingMethod()]), []);
            await using var kbe = new KbeListener(store, online);
            int port = kbe.Start("127.0.0.1", 0);
            await using var g = await Game.Login(port);
            var boom = await g.Common(1, "BoomRequest");
            Assert.Equal((1, CommonCodec.ResponseFor("BoomRequest"), 0), (boom.ErrorCode, boom.TypeUrl, boom.Value.Length));
            var decline = await g.Common(2, "DeclineRequest");
            Assert.Equal((1, CommonCodec.ResponseFor("DeclineRequest")), (decline.ErrorCode, decline.TypeUrl));
            await g.SendMethod(AvatarDef.Req.ReqCancelMatch);                        // throws: logged, ignored
            var after = await g.Common(3, "MondayGiftRequest");                       // the connection is still served
            Assert.Equal(CommonCodec.ResponseFor("MondayGiftRequest"), after.TypeUrl);
            Assert.Empty(after.Before);
        }
        finally { KbeListener.GuildInitDelayMs = saved; }
    }

    private const string HomelandCodecName = Cnr.Services.Online.Homeland.HomelandCodec.SpaceName;
}
