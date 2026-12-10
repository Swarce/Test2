using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Kbe;

/// <summary>
/// KBEngine (KBE) TCP endpoint. After HTTP login the client connects here: first as loginapp, then (after
/// onLoginSuccessfully) it reconnects to baseapp on the same port. We tell the two apart by the hello message
/// id (loginapp=4, baseapp=200). This client bakes its message map locally and never imports, so loginapp is
/// just hello -> onHelloCB and login -> onLoginSuccessfully (engine fixed-default ids). On baseapp we answer
/// hello and, for loginBaseapp, drive the full login-complete sequence: onCreatedProxies, onUpdatePropertys
/// (base stats), onEntityEnterWorld, then onConnectInitSuccessNew via onRemoteMethodCall(506) which fires the
/// client's onLoginSuccessfully. The alias ids come from AvatarDef (recovered at runtime). Heartbeat ticks are
/// answered with onAppActiveTickCB(47) so the client does not time out and close itself. Shortly after
/// login-complete we also push onEnterGuildResult(-105) once, which sets the client's guild-init state to
/// Inited and releases the lobby (without it the lobby's ~30 s watchdog shows a "network error" even though the
/// link is up). Once in the world, the client's store "buy" requests arrive as Base::onRemoteMethodCall(301); we
/// answer each with result=200 so the client grants the item locally, letting the player spend the (effectively
/// infinite) currency offline with no server-side inventory.
/// Unknown messages are logged as hex and stop that connection's parse (we cannot frame an id whose length rule
/// we do not know). See docs/research/04-kbengine.md.
/// </summary>
public sealed class KbeListener : IAsyncDisposable, IKbeSessions
{
    /// <summary>The Avatar entity id this server gives the player's proxy (one avatar per connection).</summary>
    public const int AvatarEid = 1;

    private readonly CancellationTokenSource _cts = new();
    private readonly AccountStore _store;
    private readonly AvatarProfileHandlers _profile;
    private readonly AvatarStoreHandlers _storeRows;
    private readonly StoreCommonHandlers _storeCommon;
    private readonly OnlineServices _online;
    private TcpListener? _listener;
    private Task? _loop;

    /// <summary>Live baseapp connections by account (the newest login wins), for <see cref="TrySend"/>.</summary>
    private readonly ConcurrentDictionary<ulong, Session> _live = new();

    private sealed record Session(Conn Conn, NetworkStream Stream);

    /// <inheritdoc/>
    public async Task<bool> TrySend(ulong accountId, ushort msgId, byte[] payload)
    {
        if (!_live.TryGetValue(accountId, out var live)) return false;
        if (payload.Length > MaxPayload) { RefuseOversize(msgId, payload.Length); return false; }
        try { await Send(live.Conn, live.Stream, msgId, payload); return true; }
        catch (Exception e) when (e is IOException or ObjectDisposedException or SocketException or OperationCanceledException) { return false; }
    }

    /// <summary>The account store supplies the player's persisted inventory at login and records purchases.
    /// <paramref name="online"/> carries the online wave's config, settings and registries (default: this build's
    /// registrations over an empty game config).</summary>
    public KbeListener(AccountStore store, OnlineServices? online = null)
    {
        _store = store;
        _online = online ?? OnlineServices.Create(settings: store.OnlineSettings);
        _profile = new AvatarProfileHandlers(store);
        _storeCommon = new StoreCommonHandlers(store);
        _storeRows = new AvatarStoreHandlers(store, config: _online.Config);
    }

    public int Port { get; private set; }

    /// <summary>
    /// How long after the baseapp login-complete burst to push the guild-init release (onEnterGuildResult). It
    /// must land <b>after</b> the client registers its GuildInitStateChanged callback (a few frames later;
    /// RegisterGuildInitStateChangedCallback only hooks future changes, it does not read the current state), and
    /// well before the lobby's own ~30 s "network error" watchdog. The real server sends it ~1 s in; 1.5 s is a
    /// safe middle. Internal so tests can shorten it (and the other in-world tests lengthen it to stay
    /// deterministic). See docs/research/04-kbengine.md.
    /// </summary>
    internal static int GuildInitDelayMs = 1500;

    public int Start(string bindAddress, int port)
    {
        _listener = new TcpListener(IPAddress.Parse(bindAddress), port);
        if (OperatingSystem.IsWindows()) _listener.ExclusiveAddressUse = true;
        else _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(16);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Ports.Kbe = (ushort)Port; // advertised to the client as the baseapp address in onLoginSuccessfully
        Log.Info("kbe", $"listening on tcp://{bindAddress}:{Port} (loginapp handshake)");
        _loop = Task.Run(Accept);
        return Port;
    }

    private async Task Accept()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener!.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception e) { Log.Warn("kbe", $"accept failed: {e.Message}"); await Task.Delay(200); continue; }
            _ = Task.Run(() => Serve(c));
        }
    }

    private async Task Serve(TcpClient c)
    {
        using var _ = c;
        Stats.Inc("kbe.conn");
        var peer = c.Client.RemoteEndPoint?.ToString() ?? "?";
        Log.Info("kbe", $"client connected from {peer}");
        var conn = new Conn();
        var acc = new List<byte>(8192);
        var rbuf = new byte[8192];
        try
        {
            var s = c.GetStream();
            int n;
            while ((n = await s.ReadAsync(rbuf, _cts.Token)) > 0)
            {
                for (int i = 0; i < n; i++) acc.Add(rbuf[i]);
                while (TryFrame(acc, out var id, out var body, out var consumed))
                {
                    acc.RemoveRange(0, consumed);
                    if (!await Dispatch(s, conn, id, body)) { acc.Clear(); return; }
                }
                if (acc.Count > 64 * 1024) { Log.Warn("kbe", "buffer overflow; closing"); break; }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) { }
        catch (Exception e) { Log.Warn("kbe", $"serve error: {e.Message}"); }
        if (conn.Live is { } live) _live.TryRemove(new KeyValuePair<ulong, Session>(conn.AccountId, live));
        Log.Info("kbe", $"client disconnected ({conn.App})");
    }

    private sealed class Conn
    {
        public string App = "?";

        /// <summary>The account this baseapp connection is playing, set at loginBaseapp. Purchases on this
        /// connection are recorded against it so they persist. 0 until the world login resolves it.</summary>
        public ulong AccountId;

        /// <summary>This connection's entry in the live-session registry, once the world login registered it.</summary>
        public Session? Live;

        /// <summary>The UTC day (DayStart) whose daily limits the client last received (alias 26 at login). A request in a
        /// later day pushes a fresh onDailyContent before its reply (online-full.md §1.2).</summary>
        public ulong DailyStamp;

        /// <summary>
        /// Serialises every write to this connection's stream. The read loop sends inline during dispatch, but
        /// the guild-init release is pushed from a delayed background task, so two writers can target the same
        /// NetworkStream; KBEngine frames must not interleave, so all sends take this lock.
        /// </summary>
        public readonly SemaphoreSlim SendLock = new(1, 1);
    }

    /// <summary>The <see cref="IKbeOut"/> view of one connection, for handlers that live outside this class.</summary>
    private sealed class ConnOut(Conn conn, NetworkStream s) : IKbeOut
    {
        public Task Send(ushort msgId, byte[] payload) => KbeListener.Send(conn, s, msgId, payload);
    }

    /// <summary>Try to pull one whole message out of the buffer using the per-id length rule.</summary>
    private static bool TryFrame(List<byte> acc, out ushort id, out byte[] body, out int consumed)
    {
        id = 0; body = Array.Empty<byte>(); consumed = 0;
        if (acc.Count < 2) return false;
        id = (ushort)(acc[0] | acc[1] << 8);
        if (!KbeMsg.IncomingLen.TryGetValue(id, out var rule))
        {
            // Unknown id: we cannot know its framing. Signal a frame so Dispatch can log+close.
            body = acc.ToArray();
            consumed = acc.Count;
            return true;
        }
        if (rule == 0) { consumed = 2; return true; }         // no body
        // variable: uint16 length follows the id
        if (acc.Count < 4) return false;
        int len = acc[2] | acc[3] << 8;
        if (acc.Count < 4 + len) return false;
        body = new byte[len];
        for (int i = 0; i < len; i++) body[i] = acc[4 + i];
        consumed = 4 + len;
        return true;
    }

    /// <summary>Write whole, pre-framed bytes under the connection's send lock so two writers never interleave.</summary>
    private static async Task WriteRaw(Conn conn, NetworkStream s, byte[] bytes)
    {
        await conn.SendLock.WaitAsync();
        try { await s.WriteAsync(bytes, 0, bytes.Length); }
        finally { conn.SendLock.Release(); }
    }

    /// <summary>The largest payload a variable-length KBE frame can carry (its length field is a uint16).</summary>
    internal const int MaxPayload = ushort.MaxValue;

    /// <summary>The onConnectInitSuccessNew(avatarId, now, datas, extra) remote-call payload (alias 23).</summary>
    internal static byte[] InitSuccessPayload(int eid, ulong avatarId, ulong now, byte[] datas, byte[] extra)
    {
        var a = new KbeWriter();
        a.U64(avatarId);                 // avatarId -> MineAvatarId
        a.U64(now);                      // now (server time, unix seconds) -> TimeFixer
        a.Blob(datas);                   // datas:  AvatarData protobuf (persisted inventory)
        a.Blob(extra);                   // extra:  LoginExtraData{clientRecord} (empty = defaults)
        return KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, AvatarDef.Method_onConnectInitSuccessNew, a.ToArray());
    }

    private static void RefuseOversize(ushort id, int length)
        => Log.Warn("kbe", $"-> msg {id}: payload {length} B exceeds the {MaxPayload}-byte frame limit; not sent (the stream stays in sync)");

    private static Task Send(Conn conn, NetworkStream s, ushort id, byte[] payload)
    {
        // A longer payload would wrap the uint16 length and the client would parse the rest of it as new messages.
        if (payload.Length > MaxPayload) { RefuseOversize(id, payload.Length); return Task.CompletedTask; }
        var w = new KbeWriter();
        w.U16(id);
        w.U16((ushort)payload.Length); // our variable-length Client_* replies (msglen -1)
        w.Raw(payload);
        return WriteRaw(conn, s, w.ToArray());
    }

    /// <summary>
    /// Send a fixed-length-0 server-&gt;client message: the 2-byte id ALONE, with no length field and no body.
    /// Used for Client_onAppActiveTickCB (msglen 0). The client's MessageReader dispatches a msglen==0 message
    /// the instant it reads the id, so appending anything (even a zero length) would be parsed as the next id.
    /// </summary>
    private static Task SendBare(Conn conn, NetworkStream s, ushort id)
        => WriteRaw(conn, s, new[] { (byte)(id & 0xff), (byte)(id >> 8) });

    /// <summary>Send a server-&gt;client Avatar method (onRemoteMethodCall 506) carrying a buy result, by alias id.</summary>
    private static Task SendResult(Conn conn, NetworkStream s, int eid, byte aliasId, KbeWriter args)
        => Send(conn, s, KbeMsg.Client_onRemoteMethodCall,
                KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, aliasId, args.ToArray()));

    /// <summary>The BLOB_LIST of onBuySystemItemGroupResult (alias 15): one SystemArmorExtraData per armor id, the armor's
    /// attributes (Online/Equip/ArmorReforge; empty without an account).</summary>
    internal static byte[][] GroupArmorBlobs(LocalAccount? account, uint[] armorIds)
        => armorIds.Select(id => ArmorBlob(account, id)).ToArray();

    /// <summary>The SystemArmorExtraData a buy reply carries for <paramref name="armorId"/>: the armor's attributes, which
    /// the client writes into its cache (UpdateSystemArmorCache); empty without an account.</summary>
    internal static byte[] ArmorBlob(LocalAccount? account, uint armorId)
        => account == null ? Array.Empty<byte>() : Online.Equip.ArmorReforge.ExtraDataFor(account, armorId);

    /// <summary>onBuySystemWeaponResult(INT32 result, UINT32 weaponId, INT32 level) arguments (alias 17).</summary>
    internal static KbeWriter BuySystemWeaponArgs(int result, uint weaponId, uint level)
    {
        var w = new KbeWriter(); w.I32(result); w.U32(weaponId); w.I32((int)Math.Min(level, int.MaxValue)); return w;
    }

    /// <summary>The CommonRequest kinds answered by the explicit cases of <see cref="HandleCommonRequest"/> (not by the
    /// online registry): equip/unequip weapon, the match result, the user flags (persisted, deliberately no reply: the
    /// client applied the flag first and a reply would apply it again), the UGC slot extension and the store kinds of
    /// <see cref="StoreCommonHandlers"/>. The coverage audit (OnlineEndToEndTests) checks every constructed kind is here,
    /// in the registry or in the refusal table.</summary>
    internal static readonly IReadOnlySet<string> ExplicitCommonKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "EquipWeaponRequest", "UnEquipWeaponRequest", "CompetitionResultRequest", "OperateUserFlagsRequest",
        "NewExtendUgcItemLimitRequest", "BuyCharacterItemRequest", "ModifyEquippedCharacterItemRequest", "ActiveFlyEffectRequest",
        "EquipFlyEffectRequest", "BuyMutationMonsterRequest", "ModifyEquippedMutationMonsterRequest",
        "UnlockOrUpgradeSurvivalPropsRequest", "UpdateCollectItemRequest",
    };

    /// <summary>
    /// Parse and route one <c>CommonRequest{CallId, Method, Content:Any}</c> from the generic reqCommonRequest
    /// channel. Equip/unequip mutate the account's loadout, then we reply onCommonResponse (so the client's
    /// per-CallId callback resolves with success) and push onEquippedListChanged (so the loadout updates
    /// in-session). The parse is synchronous (no ProtoReader held across an await); only the sends are async.
    /// A malformed body is logged and ignored, like a short KBE frame.
    /// </summary>
    private async Task HandleCommonRequest(Conn conn, NetworkStream s, int eid, byte[] reqBlob)
    {
        ulong callId = 0;
        string method = "";
        byte[] anyValue = Array.Empty<byte>();
        try
        {
            var pr = new ProtoReader(reqBlob);
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 0) callId = pr.Varint();        // CommonRequest.CallId
                else if (f == 2 && wire == 2) method = pr.Str();      // CommonRequest.Method
                else if (f == 3 && wire == 2)                         // CommonRequest.Content (Any{type_url=1, value=2})
                {
                    var any = new ProtoReader(pr.Bytes());
                    while (any.ReadTag(out int af, out int aw))
                    {
                        if (af == 2 && aw == 2) anyValue = any.Bytes();
                        else any.Skip(aw);
                    }
                }
                else pr.Skip(wire);
            }
        }
        catch (FormatException) { Log.Warn("kbe", "<- reqCommonRequest malformed; ignored"); return; }

        // The online wave first (CommonRegistry: feature handlers, then the refusal table for dead kinds), so a feature
        // step can take over a kind answered below by registering it (TryAddWeaponRelationRequest is answered by
        // Online/Weapons, TryReceiveBattlePassExtraRewardsRequest by Online/BattlePass). CompetitionResultRequest stays here (its
        // match hooks are the extension point).
        if (method != "CompetitionResultRequest" && _online.Common.Handles(method))
        {
            await HandleOnlineCommon(conn, s, eid, callId, method, anyValue);
            return;
        }

        switch (method)
        {
            case "EquipWeaponRequest":
            {
                // EquipWeaponRequest{ Index=1 int32 (slot), WeaponId=2 uint32, IsSystem=3 bool }
                int slot = 0; uint weaponId = 0; bool isSystem = false;
                try
                {
                    var pr = new ProtoReader(anyValue);
                    while (pr.ReadTag(out int f, out int wire))
                    {
                        if (f == 1 && wire == 0) slot = (int)(long)pr.Varint();
                        else if (f == 2 && wire == 0) weaponId = (uint)pr.Varint();
                        else if (f == 3 && wire == 0) isSystem = pr.Varint() != 0;
                        else pr.Skip(wire);
                    }
                }
                catch (FormatException) { Log.Warn("kbe", "<- EquipWeaponRequest malformed; ignored"); return; }

                _store.SetEquippedWeapon(conn.AccountId, slot, weaponId, isSystem);
                await SendCommonResponse(conn, s, eid, callId, EquipCodec.EquipResponseType);
                await PushEquippedList(conn, s, eid);
                Log.Info("kbe", $"<- EquipWeaponRequest(slot={slot}, weapon={weaponId}, sys={isSystem}) -> Success");
                break;
            }
            case "UnEquipWeaponRequest":
            {
                // UnEquipWeaponRequest{ Index=1 int32 (slot) }
                int slot = 0;
                try
                {
                    var pr = new ProtoReader(anyValue);
                    while (pr.ReadTag(out int f, out int wire))
                    {
                        if (f == 1 && wire == 0) slot = (int)(long)pr.Varint();
                        else pr.Skip(wire);
                    }
                }
                catch (FormatException) { Log.Warn("kbe", "<- UnEquipWeaponRequest malformed; ignored"); return; }

                _store.ClearEquippedWeapon(conn.AccountId, slot);
                await SendCommonResponse(conn, s, eid, callId, EquipCodec.UnEquipResponseType);
                await PushEquippedList(conn, s, eid);
                Log.Info("kbe", $"<- UnEquipWeaponRequest(slot={slot}) -> Success");
                break;
            }
            case "CompetitionResultRequest":
            {
                // The result screen spins until this arrives; the client resends every 5 s, and each resend gets
                // its own answer (same body), so a retry is harmless. Unreadable bodies still answer Success.
                // The match goes into the local history once (resends are recognised; see MatchHistory).
                var result = ResultCodec.ParseRequest(anyValue);
                bool recorded = result is { } rec && MatchHistory.Record(_store, conn.AccountId, rec);
                await SendCommonResponse(conn, s, eid, callId, ResultCodec.ResultResponseType, ResultCodec.ResultResponse(result));
                Log.Info("kbe", result is { } r
                    ? $"<- CompetitionResultRequest(mode={r.Mode}, win={r.IsWin}, kills={r.Kills}, deaths={r.Deaths}, assists={r.Assists}, mvp={r.IsMvp}) -> Success coins={ResultCodec.Coins(r)} exp={ResultCodec.Exp(r)} {(recorded ? "history+1" : "resend (already recorded)")}"
                    : "<- CompetitionResultRequest malformed -> Success (rating C, empty rewards)");
                // Only for a newly recorded match (a resend changes nothing), and only after the response: the mode's
                // cumulative totals (alias 42, R-2), the online match hooks, then the BattleSeason removal again (alias 79, R-6) so it is set
                // before the return home that runs CheckBattleScore.
                if (recorded && result is { } rr) await PushAfterRecordedMatch(conn, s, eid, rr);
                break;
            }
            case "OperateUserFlagsRequest":
                // Applied locally by the client first; persist only, no reply (a stock reply would only make the client
                // re-apply the same flag, see AvatarProfileHandlers.OperateUserFlags).
                _profile.OperateUserFlags(conn.AccountId, callId, anyValue);
                break;
            case "NewExtendUgcItemLimitRequest":
                // Always ErrorCode=1 + a valid Any: code=1 with the new limit for a seeded type (persisted first),
                // else code=2 NotPermitted; see AvatarProfileHandlers.ExtendUgcItemLimit.
                await SendCommonResponse(conn, s, eid, callId, AvatarProfileCodec.ExtendUgcItemLimitResponseType,
                    _profile.ExtendUgcItemLimit(conn.AccountId, callId, anyValue));
                break;
            case var m when StoreCommonHandlers.Handles(m):
            {
                // Store buys/equips for character items, fly effects, monster items and survival props (and the collect
                // toggle): persisted first, then code=1 Success. A malformed body gets no reply (logged by the handler).
                var typeUrl = _storeCommon.Handle(conn.AccountId, m, anyValue);
                if (typeUrl != null) await SendCommonResponse(conn, s, eid, callId, typeUrl);
                break;
            }
            default:
                // Another generic request we do not model. Logging keeps the connection up; the client's callback will
                // time out, which is benign for an unmodelled op.
                Log.Info("kbe", $"<- reqCommonRequest method=\"{method}\" callId={callId} (unhandled)");
                break;
        }
    }

    /// <summary>
    /// An online-wave CommonRequest (CommonRegistry): the handler mutates the store and builds the reply; we send its
    /// Before pushes, the onCommonResponse, then its After pushes. A day rollover since the last alias 26 adds a fresh
    /// onDailyContent first (sent before the handler runs). A handler that throws (any exception: a bug in one feature
    /// must not drop the game connection) or declines still gets an answer: <see cref="FallbackReply"/>, so the
    /// client's per-CallId callback resolves as a failure and its spinner closes ("never block the game").
    /// </summary>
    private async Task HandleOnlineCommon(Conn conn, NetworkStream s, int eid, ulong callId, string method, byte[] body)
    {
        // The rollover push goes first, before the handler counts anything for the new day, so the reply's own
        // AddDailyLimitNum on the client lands on top of the fresh counters (not counted twice).
        await SendDailyRolloverIfNeeded(conn, s, eid);
        CommonReply? reply;
        try { reply = _online.Common.Handle(new CommonCtx(conn.AccountId, _store, _store.Clock, _online.Config, _online.Settings), method, body); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log.Warn("kbe", $"<- {method} callId={callId} handler failed ({e.GetType().Name}: {e.Message}); answered with the empty fallback");
            reply = null;
        }
        reply ??= FallbackReply(method);
        await SendPushes(conn, s, eid, reply.Before);
        await SendCommonBlob(conn, s, eid, reply.Envelope(callId));
        await SendPushes(conn, s, eid, reply.After);
        Log.Info("kbe", $"<- {method} callId={callId} -> {reply.Log}{(reply.Before.Count + reply.After.Count > 0 ? $" (+{reply.Before.Count} before, +{reply.After.Count} after)" : "")}");
    }

    /// <summary>The answer to a CommonRequest whose handler threw or declined: ErrorCode=1 + the kind's response class with
    /// an empty value (every success field reads its default: isSuccess=false / code=0, a clean failure).</summary>
    internal static CommonReply FallbackReply(string method)
        => new(CommonCodec.ResponseFor(method), [], "empty fallback answer (handler failed or declined)");

    /// <summary>An online-wave base method (KbeMethodRegistry): its pushes in order (reply alias first). A handler that
    /// throws is logged and the call dropped (as an unmodelled utype), never the connection; short bodies (KbeShort) and
    /// malformed ones are logged by the caller.</summary>
    private async Task HandleOnlineMethod(Conn conn, NetworkStream s, int eid, ushort utype, KbeReader args)
    {
        await SendDailyRolloverIfNeeded(conn, s, eid);
        KbeMethodResult? result;
        try { result = _online.Methods.Handle(new KbeMethodCtx(conn.AccountId, eid, _store, _store.Clock, _online.Config, _online.Settings), utype, args); }
        catch (Exception e) when (e is not (KbeShort or FormatException or OperationCanceledException))
        {
            Log.Warn("kbe", $"<- base utype={utype} handler failed ({e.GetType().Name}: {e.Message}); ignored");
            return;
        }
        if (result == null) return;
        await SendPushes(conn, s, eid, result.Pushes);
        Log.Info("kbe", $"<- base utype={utype} -> {result.Log} ({result.Pushes.Count} push(es))");
    }

    /// <summary>Send online pushes (Avatar client methods by alias) in order.</summary>
    private static async Task SendPushes(Conn conn, NetworkStream s, int eid, IReadOnlyList<KbePush> pushes)
    {
        foreach (var p in pushes) await SendMethod(conn, s, eid, p.Alias, p.Args);
    }

    /// <summary>When the UTC day changed since the client last got its daily limits: reset the stored counters and push
    /// alias 26 onDailyContent (so AddDailyLimitNum works again on the client), before the reply that noticed it.</summary>
    private async Task SendDailyRolloverIfNeeded(Conn conn, NetworkStream s, int eid)
    {
        ulong now = _store.Clock.UnixSeconds();
        ulong day = Periods.DayStart(now);
        if (conn.DailyStamp == 0 || conn.DailyStamp == day) return;
        conn.DailyStamp = day;
        KbePush? push = null;
        _store.MutateIf(conn.AccountId, a =>
        {
            bool rolled = a.Online.Daily.Roll(now);
            push = LoginPushPlan.DailyContentPush(a.Online, now);
            return rolled;
        });
        if (push != null)
        {
            await SendMethod(conn, s, eid, push.Alias, push.Args);
            Log.Info("kbe", $"-> onDailyContent(day={day}) eid={eid} (day rolled over in session)");
        }
    }

    /// <summary>Send a server-&gt;client Avatar method (onRemoteMethodCall 506) by alias id with prebuilt arguments.</summary>
    private static Task SendMethod(Conn conn, NetworkStream s, int eid, byte aliasId, byte[] args)
        => Send(conn, s, KbeMsg.Client_onRemoteMethodCall, KbeMsg.RemoteMethodCall(eid, AvatarDef.UseMethodAlias, aliasId, args));

    /// <summary>
    /// After a newly recorded CompetitionResult: onModeAchievementUpdate(mode, cumulative ModeAchievementData) when the
    /// mode is a real one with history (AllMode 0 never is), then onServerNotifyList(RemoveConfig "BattleSeason"). The
    /// totals are the running per-mode counters (LocalAccount.ModeCounters, not bounded by MatchHistory.Max, so they never
    /// go down) from a snapshot taken after the record, so they include this match; the blob is the same bytes the
    /// login AvatarData field 5 entry carries. A connection that never logged in has no account: nothing is pushed.
    /// </summary>
    private async Task PushAfterRecordedMatch(Conn conn, NetworkStream s, int eid, ResultCodec.MatchResult match)
    {
        uint mode = match.Mode;
        var acc = _store.Get(conn.AccountId);
        if (acc == null) return;
        if (mode != 0 && MatchHistory.ModeTotalsOf(acc).TryGetValue(mode, out var t))
        {
            await SendMethod(conn, s, eid, AvatarDef.Method_onModeAchievementUpdate, AvatarProfileCodec.ModeAchievementUpdateArgs(mode, t));
            Log.Info("kbe", $"-> onModeAchievementUpdate(mode={mode}, total={t.Total}, wins={t.Wins}, kills={t.Kills}, " +
                            $"deaths={t.Deaths}, time={t.Time}, mvp={t.Mvp}) eid={eid}");
        }
        // Online match hooks (battle-pass tasks, game battle counter, achievements, ...): after alias 42, before 79.
        var mctx = new MatchCtx(conn.AccountId, _store, _store.Clock, _online.Config, _online.Settings);
        foreach (var hook in _online.MatchHooks)
        {
            List<KbePush> pushes;
            try { pushes = hook.OnMatchRecorded(mctx, match); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log.Warn("kbe", $"match hook {hook.GetType().Name} failed ({e.Message}); skipped");
                continue;
            }
            await SendPushes(conn, s, eid, pushes);
        }
        await SendBattleSeasonRemoved(conn, s, eid, "after match");
    }

    /// <summary>onServerNotifyList(ServerNotifyList{config{removeConfig{"BattleSeason"}}}) (alias 79, R-6).</summary>
    private static async Task SendBattleSeasonRemoved(Conn conn, NetworkStream s, int eid, string when)
    {
        await SendMethod(conn, s, eid, AvatarDef.Method_onServerNotifyList, ServerNotifyCodec.BattleSeasonRemovedArgs());
        Log.Info("kbe", $"-> onServerNotifyList(BattleSeason removed) eid={eid} ({when})");
    }

    private static Task SendCommonResponse(Conn conn, NetworkStream s, int eid, ulong callId, string responseTypeUrl)
        => SendCommonBlob(conn, s, eid, EquipCodec.CommonResponseSuccess(callId, responseTypeUrl));

    private static Task SendCommonResponse(Conn conn, NetworkStream s, int eid, ulong callId, string responseTypeUrl, byte[] value)
        => SendCommonBlob(conn, s, eid, EquipCodec.CommonResponse(callId, responseTypeUrl, value));

    private static Task SendCommonBlob(Conn conn, NetworkStream s, int eid, byte[] blob)
    {
        var a = new KbeWriter();
        a.Blob(blob); // onCommonResponse(blob)
        return SendResult(conn, s, eid, AvatarDef.Method_onCommonResponse, a);
    }

    private Task PushEquippedList(Conn conn, NetworkStream s, int eid)
    {
        var player = _store.Get(conn.AccountId);
        if (player == null) return Task.CompletedTask;
        var a = new KbeWriter();
        a.I32(EquipCodec.PropsTypeWeapon);                            // onEquippedListChanged(int32 itemType, ...)
        a.Blob(EquipCodec.EquippedList(player.EquippedWeapons));      // ... blob data = the full new EquippedList
        return SendResult(conn, s, eid, AvatarDef.Method_onEquippedListChanged, a);
    }

    /// <summary>Handle one framed message. Returns false to close the connection.</summary>
    private async Task<bool> Dispatch(NetworkStream s, Conn conn, ushort id, byte[] body)
    {
        switch (id)
        {
            case KbeMsg.Loginapp_hello:
            case KbeMsg.Baseapp_hello:
            {
                conn.App = id == KbeMsg.Loginapp_hello ? "loginapp" : "baseapp";
                var r = new KbeReader(body, 0, body.Length);
                string ver = r.Str(), script = r.Str();
                Log.Info("kbe", $"<- {conn.App} hello ver={ver} script={script}");
                await Send(conn, s, KbeMsg.Client_onHelloCB, KbeMsg.HelloCb(ver, script, conn.App == "loginapp" ? 3 : 5));
                return true;
            }
            case KbeMsg.Loginapp_login:
            {
                var r = new KbeReader(body, 0, body.Length);
                sbyte ctype = r.I8();
                r.Blob();                       // clientdatas (unused)
                string user = r.Str();
                r.Str();                        // password (unused offline)
                var account = string.IsNullOrEmpty(user) ? "10000001" : user;
                Log.Info("kbe", $"<- loginapp login ctype={ctype} user={account} -> onLoginSuccessfully baseapp=127.0.0.1:{Ports.Kbe}");
                await Send(conn, s, KbeMsg.Client_onLoginSuccessfully, KbeMsg.LoginSuccess(account, "127.0.0.1", Ports.Kbe));
                return true;
            }
            case KbeMsg.Baseapp_loginBaseapp:
            {
                // Fresh baseapp connection: the client logs in with (account, password). We now drive the full
                // login-complete sequence, using the Avatar entitydef ids recovered at runtime (AvatarDef) and
                // the login-complete method body recovered by disassembling the decrypted libil2cpp.so:
                //   1. onCreatedProxies    — create the Avatar proxy (eid).
                //   2. onUpdatePropertys   — base INT32 stat properties (coins/level/...) and the four UNICODE
                //                            string properties (name/icon/introduction/secret), uint8 alias ids.
                //   3. onEntityEnterWorld  — module id 1.
                //   4. onConnectInitSuccessNew(avatarId, now, datas, extra) via onRemoteMethodCall(506), alias 23.
                //      Its handler parses datas/extra as AvatarData/LoginExtraData protobufs (empty = valid
                //      defaults, no exception), stores them, inits the friend/guild controllers, and fires
                //      KBEngine onLoginSuccessfully — the event that leaves the login screen. See
                //      docs/research/04-kbengine.md. (Expected to pass login; to be confirmed on a device.)
                var r = new KbeReader(body, 0, body.Length);
                string account = r.Str();
                // Resolve the player and load their persisted inventory; record it on the connection so buys
                // on this session are credited to it.
                var player = _store.ForWorld(account);
                conn.AccountId = player.AccountId;
                conn.Live = new Session(conn, s);
                _live[player.AccountId] = conn.Live;
                const ulong uuid = 0x1000_0001UL; const int eid = AvatarEid;
                ulong avatarId = player.AvatarId != 0 ? player.AvatarId : 10_000_001UL;
                // The store's clock: the same "now" the OperateUserFlags handler stamps the daily/weekly flag buckets
                // with, so the client (which derives its period stamps from this value) agrees with LoginExtraData.
                var now = _store.Clock.UnixSeconds();

                await Send(conn, s, KbeMsg.Client_onCreatedProxies, KbeMsg.CreatedProxies(uuid, eid, "Avatar"));

                // INT32 stats (iconFrameId/iconId from the account), then the UNICODE strings name, icon,
                // introduction, secret (aliases 13, 8, 11, 14). The name is the persisted nickname or the synthetic
                // default "Player" + (AvatarId % 100000).
                var props = AvatarProfileCodec.LoginProps(player);
                await Send(conn, s, KbeMsg.Client_onUpdatePropertys, KbeMsg.UpdatePropertys(eid, AvatarDef.UsePropertyAlias, props));

                await Send(conn, s, KbeMsg.Client_onEntityEnterWorld, KbeMsg.EntityEnterWorld(eid, AvatarDef.ModuleId));

                // Every online feature hook below is isolated (FeatureGuard; review LOGIN-1): a throwing contributor is
                // logged and skipped, so onConnectInitSuccessNew always goes out with at least the base inventory bytes.
                var loginCtx = FeatureGuard.Run("login context", () => _online.LoginContext(now), LoginContext.Default(now));
                var extra = LoginExtraDataBuilder.Build(player, loginCtx); // user flags + online features -> LoginExtraData
                // The whole reply is one KBE frame (65535-byte payload; a bigger one is dropped and the login hangs), so the
                // AvatarData gets the room the frame has left and drops optional contributions to fit (review LOGIN-2).
                int maxDatas = MaxPayload - InitSuccessPayload(eid, avatarId, now, [], extra).Length;
                var datas = AvatarDataBuilder.Build(player, loginCtx, maxDatas); // owned inventory + online features -> AvatarData
                if (datas.Length > maxDatas)
                {
                    // Last resort: the LoginExtraData contributions give way too (the clientRecord alone stays).
                    extra = LoginExtraDataBuilder.BuildClientRecord(player, now);
                    maxDatas = MaxPayload - InitSuccessPayload(eid, avatarId, now, [], extra).Length;
                    datas = AvatarDataBuilder.Build(player, loginCtx, maxDatas);
                    Log.Warn("kbe", $"login frame over the {MaxPayload}-byte limit: LoginExtraData contributions left out");
                }
                conn.DailyStamp = Periods.DayStart(now);         // the alias 26 of the login task carries today's limits
                await Send(conn, s, KbeMsg.Client_onRemoteMethodCall, InitSuccessPayload(eid, avatarId, now, datas, extra));

                Log.Info("kbe", $"<- baseapp loginBaseapp account={account} -> Avatar eid={eid} props={props.Count} " +
                                $"onConnectInitSuccessNew(avatarId={avatarId},now={now}) inventory[w={player.SystemWeapons.Count} " +
                                $"s={player.SystemSkins.Count} a={player.SystemArmors.Count} ws={player.SystemWeaponSkins.Count} " +
                                $"tp={player.TexturePkgs.Count} we={player.WeaponEffects.Count}] datas={datas.Length}B extra={extra.Length}B");

                // Guild-init release. After login-complete the lobby registers a GuildInitStateChanged callback
                // and WAITS on it (a device trace shows it never resolves offline, then a ~30 s watchdog raises
                // the "network error" popup even though the KBE link stays up). The real server pushes
                // onEnterGuildResult(-105, {}, 0) ~1 s in; the client's handler sets CurGuildInitState=Inited and
                // releases the lobby. We push the same, from a short-delayed background task so it lands after
                // the client has registered its callback (which only hooks future changes). Writes go through
                // the connection's send lock, so this never interleaves with a buy reply or tick callback. If the
                // connection has closed by then, the write throws and is swallowed. See docs/research/04-kbengine.md.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(GuildInitDelayMs);

                        // The task in the order of LoginPushPlan (online-full.md §1.5), in three separately built parts so the
                        // device-confirmed pushes never wait on (or die with) a feature (review LOGIN-1 / F2 / RT-1):
                        // 1. guild-init release FIRST, before any feature state push is computed, as before the online wave:
                        //    onEnterGuildResult (alias 29; -105 "no guild" unless the guild feature supplies the player's
                        //    guild, and -105 whenever that source fails). The client's handler sets CurGuildInitState=Inited.
                        var ctx = FeatureGuard.Run("login context", () => _online.LoginContext(_store.Clock.UnixSeconds()),
                            LoginContext.Default(_store.Clock.UnixSeconds()));
                        List<KbePush> guild;
                        try { guild = LoginPushPlan.GuildPushes(player, ctx, LoginPushPlan.Sources); }
                        catch (Exception e)
                        {
                            Log.Warn("kbe", $"guild login push failed ({e.Message}); sending the default -105 release");
                            guild = [LoginPushPlan.DefaultGuildPush(player)];
                        }
                        foreach (var push in guild) await SendMethod(conn, s, eid, push.Alias, push.Args);

                        // 2. inventory refresh: onBuySystemWeaponResult(200, id, storedLevel) per owned weapon. The warehouse
                        //    reads owned weapons live from AvatarData.systemWeapons, but loading that map through
                        //    onConnectInitSuccessNew(datas) does not surface them (the list refreshes on the buy EVENT,
                        //    SetAvatarData fires none; workflow wfkg39iag). Additive and idempotent client-side. The client
                        //    stores Math.Max(minLv, lv) (Avatar::onBuySystemWeaponResult 0x3D65EA8) and auto-equips when that
                        //    equals GetSystemWeaponMinLv (CommonCtrl 0x3F2E11C / bl AutoEquipWeapon 0x3F2E14C); sending the
                        //    stored level is never worse than 0, and the patched game NOPs that bl (boot.c WORD_PATCHES).
                        var replay = LoginPushPlan.WeaponReplay(player);
                        foreach (var push in replay) await SendMethod(conn, s, eid, push.Alias, push.Args);

                        // Daily login state (R-4): normalized to the current UTC month first (a new month resets it, as
                        // the client's own LocallyRefreshPlayerLogins does; persisted), so alias 87 carries the real four
                        // values, never zeros for year/month.
                        var loginsNow = _store.Clock.Now;
                        FeatureGuard.Run("login player-logins normalize", () => { _store.MutateIf(player.AccountId, a => PlayerLogins.Normalize(a, loginsNow)); });
                        var current = FeatureGuard.Run("login account snapshot", () => _store.Get(player.AccountId), null) ?? player;

                        // 3. onSyncPlayerLogins (alias 87). 4. onDailyContent (alias 26). 5. onSyncNewbieGiftPacks (alias 86).
                        // 6. onServerNotifyList (alias 79): ServerSwitches + feature state, then RemoveConfig "BattleSeason"
                        //    last (R-6, verifier corr. 5): it turns the client's null battleSeason into an empty one, which
                        //    opens the profile battle-statistic requests and stops CheckBattleScore's caught NRE.
                        //    Every step and source is isolated inside StatePushes.
                        var state = LoginPushPlan.StatePushes(current, ctx, LoginPushPlan.Sources);
                        foreach (var push in state) await SendMethod(conn, s, eid, push.Alias, push.Args);
                        Log.Info("kbe", $"-> login task eid={eid}: {guild.Count + replay.Count + state.Count} push(es) " +
                                        $"[{string.Join(",", guild.Concat(replay).Concat(state).Select(p => p.Alias))}] " +
                                        $"(guild-init released, {replay.Count} weapon(s) replayed, logins " +
                                        $"{current.LoginsYear}-{current.LoginsMonth} count={current.LoginsCount}, BattleSeason removed)");
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or SocketException) { }
                    catch (Exception e) { Log.Warn("kbe", $"guild-init/inventory/login-state push failed: {e.Message}"); }
                });
                return true;
            }
            case KbeMsg.Loginapp_onClientActiveTick:
            case KbeMsg.Baseapp_onClientActiveTick:
                // Heartbeat. The client (KBEngineApp.sendTick) closes its own connection if no onAppActiveTickCB
                // refreshes _lastTickCBTime within the interval, so we must answer. The callback id (47) was read
                // from the live baked message map on a device; it is a bare 2-byte message (msglen 0, no body).
                // The same Client_ callback answers both the loginapp and baseapp tick. See docs/research/04.
                await SendBare(conn, s, KbeMsg.Client_onAppActiveTickCB);
                return true;
            case KbeMsg.Base_onRemoteMethodCall:
            case KbeMsg.Base_onRemoteMethodCallOptimized:
            {
                // A base entity method call from the client: int32 entityID, uint16 methodUtype, then the args.
                // We answer the store "buy" requests so the player can spend the (effectively infinite) currency
                // offline. Every onBuy*Result in the client treats result==200 as success and then adds the id
                // to its own owned-collection, so we reply 200 and echo the id(s); there is no server-side
                // inventory to keep. Arg layouts and result method aliases are in AvatarDef (recovered from the
                // live entitydef; success code confirmed by disassembly). A call we do not model, or a short/
                // malformed body, is logged and ignored — the connection stays up. See docs/research/04-kbengine.md.
                try
                {
                    var r = new KbeReader(body, 0, body.Length);
                    int eid = r.I32();
                    ushort utype = r.U16();
                    const int ok = AvatarDef.SuccessCode;
                    // The online wave first (KbeMethodRegistry: guild, single mode, equip, upgrades), so a feature step
                    // can take over a utype answered below by registering it.
                    if (utype != AvatarDef.Req.ReqCommonRequest && _online.Methods.Handles(utype))
                    {
                        await HandleOnlineMethod(conn, s, eid, utype, r);
                        return true;
                    }
                    switch (utype)
                    {
                        case AvatarDef.Req.BuySystemWeapon:
                        {
                            // reqBuySystemWeapon(uint32 id, int32 lv, uint8 useCutCard, uint8 isPromotion). A fresh buy
                            // sends lv 1 and ReqUpgradeSystemWeapon sends the target level through this same method;
                            // the client stores Max(minLv, reply lv) in WeaponExtraData.level, so the reply must carry
                            // the level or an upgrade never sticks. A body without the lv (older senders) reads lv 0.
                            uint itemId = r.U32();
                            int lv = r.End - r.Pos >= 4 ? r.I32() : 0;
                            uint level = 0;
                            _store.Mutate(conn.AccountId, acc =>
                            {
                                level = Math.Max(acc.WeaponLevels.GetValueOrDefault(itemId), lv > 0 ? (uint)lv : 0u);
                                if (level > 0) acc.WeaponLevels[itemId] = level;
                            });
                            // Persist before replying: a client that relogs as soon as it reads the reply must see the grant.
                            bool added = _store.AddOwned(conn.AccountId, OwnedKind.SystemWeapon, itemId);
                            await SendResult(conn, s, eid, AvatarDef.Res.BuySystemWeaponResult, BuySystemWeaponArgs(ok, itemId, level));
                            Log.Info("kbe", $"<- reqBuySystemWeapon(weaponId={itemId}, lv={lv}) -> result=200 lv={level} granted{(added ? " +owned" : "")}");
                            break;
                        }
                        case AvatarDef.Req.BuySystemSkin:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId);
                            bool added = _store.AddOwned(conn.AccountId, OwnedKind.SystemSkin, itemId); // persist, then reply
                            await SendResult(conn, s, eid, AvatarDef.Res.BuySystemSkinResult, a);
                            Log.Info("kbe", $"<- reqBuySystemSkin(skinId={itemId}) -> result=200 granted{(added ? " +owned" : "")}");
                            break;
                        }
                        case AvatarDef.Req.BuySystemArmor:
                        {
                            uint itemId = r.U32();
                            bool added = _store.AddOwned(conn.AccountId, OwnedKind.SystemArmor, itemId); // persist, then reply
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.Blob(ArmorBlob(_store.Get(conn.AccountId), itemId));
                            await SendResult(conn, s, eid, AvatarDef.Res.BuySystemArmorResult, a);
                            Log.Info("kbe", $"<- reqBuySystemArmor(armorId={itemId}) -> result=200 granted{(added ? " +owned" : "")}");
                            break;
                        }
                        case AvatarDef.Req.BuySystemItemGroup:
                        {
                            uint[] l1 = r.U32List(), l2 = r.U32List(), l3 = r.U32List(), l4 = r.U32List();
                            var a = new KbeWriter();
                            a.I32(ok); a.U32List(l1); a.U32List(l2); a.U32List(l3); a.U32List(l4);
                            // One SystemArmorExtraData blob per armor id, in l3 order: the client handler indexes
                            // blobs[i] for each armor (0x3D66B98), so an empty BLOB_LIST threw for any bundle with an
                            // armor. Each blob carries the armor's attributes, as reqBuySystemArmor (alias 14) does.
                            a.BlobList(GroupArmorBlobs(_store.Get(conn.AccountId), l3));
                            // Persist before replying (as StoreCommonHandlers does): a relogin right after the reply
                            // must already see the grant. The four lists are the item ids granted, by category. The client handler
                            // (onBuySystemItemGroupResult) builds a WeaponExtraData from the first list and runs
                            // UpdateSystemArmorCache for an armor list; the four AvatarData id-collections are
                            // weapons/skins/armors/weaponSkins, so we persist L1..L4 in that order. The order is verified:
                            // the client wrapper passes (weaponIds, skinIds, armorIds, systemWeaponSkinIds) unchanged
                            // as arg1..arg4 (wrapper 0x3D6658C -> EBC 0x2DCDFD4).
                            foreach (var gid in l1) _store.AddOwned(conn.AccountId, OwnedKind.SystemWeapon, gid);
                            foreach (var gid in l2) _store.AddOwned(conn.AccountId, OwnedKind.SystemSkin, gid);
                            foreach (var gid in l3) _store.AddOwned(conn.AccountId, OwnedKind.SystemArmor, gid);
                            foreach (var gid in l4) _store.AddOwned(conn.AccountId, OwnedKind.SystemWeaponSkin, gid);
                            await SendResult(conn, s, eid, AvatarDef.Res.BuySystemItemGroupResult, a);
                            Log.Info("kbe", $"<- reqBuySystemItemGroup({l1.Length},{l2.Length},{l3.Length},{l4.Length}) -> result=200 granted +owned");
                            break;
                        }
                        case AvatarDef.Req.BuySpecialStoreItem:
                        {
                            uint itemId = r.U32();              // itemId (trailing uint8 flag unused)
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.U8(1); // flag must be non-zero
                            await SendResult(conn, s, eid, AvatarDef.Res.BuySpecialStoreItemResult, a);
                            Log.Info("kbe", $"<- reqBuySpecialStoreItem(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuyWeaponEffect:
                        {
                            // reqBuyWeaponEffect(uint32 id, int32 num). On 200 the client builds Reward{type 21, num=arg3,
                            // itemId=id} and adds it (onBuyWeaponEffectResult 0x3D68ED0), so the reply carries the requested
                            // num; 0 would add nothing in-session. A body without num (older senders) reads 0. The count is
                            // summed into WeaponEffectCounts so the login AvatarData (props.weaponEffects value) matches.
                            uint itemId = r.U32();
                            int num = Math.Max(r.End - r.Pos >= 4 ? r.I32() : 0, 0);
                            bool added = false; uint count = 0;
                            _store.Mutate(conn.AccountId, acc =>
                            {
                                added = !acc.WeaponEffects.Contains(itemId);
                                if (added) acc.WeaponEffects.Add(itemId);
                                count = AvatarDataBuilder.AddWeaponEffectCount(acc, itemId, added, num);
                            });
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.I32(num);
                            await SendResult(conn, s, eid, AvatarDef.Res.BuyWeaponEffectResult, a);
                            Log.Info("kbe", $"<- reqBuyWeaponEffect(id={itemId}, num={num}) -> result=200 granted{(added ? " +owned" : "")} count={count}");
                            break;
                        }
                        case AvatarDef.Req.BuyTexturePkg:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId);
                            await SendResult(conn, s, eid, AvatarDef.Res.BuyTexturePkgResult, a);
                            bool added = _store.AddOwned(conn.AccountId, OwnedKind.TexturePkg, itemId);
                            Log.Info("kbe", $"<- reqBuyTexturePkg(id={itemId}) -> result=200 granted{(added ? " +owned" : "")}");
                            break;
                        }
                        case AvatarDef.Req.BuyGuildItem:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.Blob(Array.Empty<byte>());
                            await SendResult(conn, s, eid, AvatarDef.Res.BuyGuildItemResult, a);
                            Log.Info("kbe", $"<- reqBuyGuildItem(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.BuyLimitedPurchase:
                        {
                            uint itemId = r.U32();
                            var a = new KbeWriter(); a.I32(ok); a.U32(itemId); a.Blob(Array.Empty<byte>());
                            await SendResult(conn, s, eid, AvatarDef.Res.BuyLimitedPurchase, a);
                            Log.Info("kbe", $"<- reqBuyLimitedPurchase(id={itemId}) -> result=200 granted");
                            break;
                        }
                        case AvatarDef.Req.ReqLoadSingleGame:
                        {
                            // Single/story mode (offline-matches P1b). SingleplayModeWindow's difficulty buttons call
                            // reqLoadSingleGame(useRecord, level); the client then WAITS on onLoadSingleGameResult and,
                            // on success==200, sets the jump map and fires eGameEvent_IntoSingleplay -> loads the fully
                            // LOCAL PvE scene (GS_Singleplay, no Photon, no server). Device logs showed this request
                            // (utype 80) arriving and being dropped as unhandled, so single mode silently never started.
                            // One echoing success reply is the whole handshake. Ids from the runtime EntityDef extraction.
                            byte useRecord = r.U8();
                            int level = r.I32();
                            var rw = new KbeWriter(); rw.I32(AvatarDef.SuccessCode); rw.U8(useRecord); rw.I32(level);
                            await SendResult(conn, s, eid, AvatarDef.Method_onLoadSingleGameResult, rw);
                            Log.Info("kbe", $"<- reqLoadSingleGame(useRecord={useRecord}, level={level}) -> onLoadSingleGameResult(200) [single/story mode -> local scene]");
                            break;
                        }
                        case AvatarDef.Req.ReqCommonRequest:
                        {
                            // Generic request channel (reqCommonRequest): a CommonRequest{CallId, Method, Content}
                            // wrapped in a KBE blob. Used for equip/unequip. Parse + route + reply in a helper.
                            byte[] reqBlob = r.Blob();
                            await HandleCommonRequest(conn, s, eid, reqBlob);
                            break;
                        }
                        case var p when AvatarProfileHandlers.Handles(p):
                            // Avatar profile methods (rename, signature, records, icon frame, ...) and quiet drops.
                            await _profile.Handle(new ConnOut(conn, s), conn.AccountId, eid, utype, r);
                            break;
                        case var p when AvatarStoreHandlers.Handles(p):
                            // Wave 6 rest-of-table rows (store/armor/custom weapon/inlay echoes, fail-closed event rows,
                            // createGuild): table-driven, one reply each.
                            await _storeRows.Handle(new ConnOut(conn, s), conn.AccountId, eid, utype, r);
                            break;
                        default:
                            // Anything else we have not modelled: log (with the body) and ignore.
                            Log.Info("kbe", $"<- Base::onRemoteMethodCall eid={eid} utype={utype} (unhandled) " +
                                            $"len={body.Length} hex={Convert.ToHexString(body, 0, Math.Min(body.Length, 48))}");
                            break;
                    }
                }
                catch (KbeShort) { Log.Warn("kbe", $"<- Base::onRemoteMethodCall short body len={body.Length}; ignored"); }
                catch (FormatException e) { Log.Warn("kbe", $"<- Base::onRemoteMethodCall malformed body len={body.Length} ({e.Message}); ignored"); }
                return true;
            }
            case KbeMsg.Loginapp_importClientMessages:
            case KbeMsg.Baseapp_importClientMessages:
            case KbeMsg.Baseapp_importClientEntityDef:
                // This client bakes its message/entity map locally and does not import; if a build ever does,
                // record it so the next step can serve it. Keeping the connection open is safe (0-length body).
                Log.Info("kbe", $"<- import request id={id} (client uses local messages; ignored)");
                return true;
            default:
                Log.Warn("kbe", $"<- unknown id={id} len={body.Length} hex={Convert.ToHexString(body, 0, Math.Min(body.Length, 64))}; closing");
                return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        if (_loop != null) { try { await _loop; } catch { } }
        _cts.Dispose();
    }
}

/// <summary>Where the KBE listener advertises baseapp. Set by the host when the listener binds.</summary>
public static class Ports { public static ushort Kbe = 20013; }
