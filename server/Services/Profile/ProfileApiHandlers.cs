using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Guild;
using Cnr.Services.Online.Social;

namespace Cnr.Services.Profile;

/// <summary>
/// Typed /api handlers for the profile, record, leaderboard and avatar-icon screens (design "avatar track", Waves 4
/// and 5). Every answer is built from the local account (<see cref="AccountStore.ForApi"/>) and its match history by
/// <see cref="ProfileApiCodec"/>; only the player's own avatar id is ever answered, other ids get no entry (the
/// client then shows nothing, which is safe). A malformed request body is logged and answered as if it named no
/// id. Every handled call logs one line "&lt;- Name(args) -&gt; result". The online wave adds the roster bots (friends,
/// guild members) to GetAvatarsShareData / GetAvatarsAllData and the guild fields to the player's entry. Expected client
/// behaviour is from its disassembly; to be confirmed on a device.
/// </summary>
public sealed class ProfileApiHandlers
{
    /// <summary>How long SetUserIcon waits for its KBE property push before answering the HTTP call anyway.</summary>
    internal static TimeSpan PushTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Most rows a list answer carries (the client asks for 50 competition records and 10 battle results).</summary>
    public const int MaxListCount = 50;

    private readonly AccountStore _store;
    private readonly IKbeSessions? _sessions;
    private readonly IClock _clock;
    private readonly OnlineServices _online;

    /// <summary>rank BasicResponse.generatedTime: constant for this server run (the server start, unix seconds).</summary>
    public long GeneratedTime { get; }

    /// <param name="online">The server's online services: the own AvatarData is built with the same login context
    /// (runtime config, settings) as the login blob. Null (tests) uses an empty config.</param>
    public ProfileApiHandlers(AccountStore store, IKbeSessions? sessions, IClock clock, OnlineServices? online = null)
    {
        _store = store;
        _sessions = sessions;
        _clock = clock;
        _online = online ?? OnlineServices.Create();
        GeneratedTime = clock.Now.ToUnixTimeSeconds();
    }

    public static ProfileApiHandlers Register(FrontendService api, AccountStore store, IKbeSessions? sessions, IClock clock,
                                              OnlineServices? online = null)
    {
        var h = new ProfileApiHandlers(store, sessions, clock, online);
        api.Register(new ApiHandler("ugc", "SetUserIcon", h.SetUserIcon));
        api.Register(new ApiHandler("ugc", "SetGuildIcon", h.SetGuildIcon));
        api.Register(new ApiHandler("rank", "GetRankList", h.GetRankList));
        api.Register(new ApiHandler("rank", "GetSpecificContents", h.GetSpecificContents));
        api.Register(new ApiHandler("rank", "GetRankByIds", h.GetRankByIds));
        api.Register(new ApiHandler("rank", "GetAvailableRank", h.GetAvailableRank));
        api.Register(new ApiHandler("rank", "GetRankRewards", h.GetRankRewards));
        api.Register(new ApiHandler("rank", "GetBattleSeasonSoloRank", h.GetBattleSeasonSoloRank));
        api.Register(new ApiHandler("rank", "GetBannedBattleSeasonWeapons", h.GetBannedBattleSeasonWeapons));
        api.Register(new ApiHandler("social", "GetAvatarsAllData", h.GetAvatarsAllData));
        api.Register(new ApiHandler("social", "GetAvatarsShareData", h.GetAvatarsShareData));
        api.Register(new ApiHandler("battle-statistic", "GetAvatarsBattleLevel", h.GetAvatarsBattleLevel));
        api.Register(new ApiHandler("battle-statistic", "GetAvatarsBattleSoloLevel", h.GetAvatarsBattleSoloLevel));
        api.Register(new ApiHandler("battle-statistic", "GetAvatarLastCompetitionList", h.GetAvatarLastCompetitionList));
        api.Register(new ApiHandler("battle-statistic", "GetAvatarLastBattleResultList", h.GetAvatarLastBattleResultList));
        api.Register(new ApiHandler("battle-statistic", "GetSurvivalInfo", h.GetSurvivalInfo));
        return h;
    }

    // ---- ugc ------------------------------------------------------------------------------------------------

    /// <summary>
    /// SetUserIconRequest{iconId=1 int32} -&gt; {isSuccess=true, errorCode=Success}. Persists IconId (sent as property
    /// 10 at every login) and, when the player is in the world, pushes 511 {10: iconId} on the KBE connection before
    /// this HTTP answer returns. If there is no live connection (or the push does not finish in
    /// <see cref="PushTimeout"/>), the next login carries the icon. A negative iconId selects the player's custom icon
    /// (UGC file type 5, index -iconId; the client's CheckAndUnloadInvalidCustomItems does the same lookup): it must
    /// exist, else {isSuccess=false, errorCode=FileNotExists(2)} and nothing changes. Its image is then served at
    /// <c>Show/UserFileUserIcon/&lt;avatarId&gt;</c> and AvatarInfo.iconMD5 carries the MD5 of those bytes (design §2.9;
    /// expected, to be confirmed on a device).
    /// </summary>
    public ApiResult SetUserIcon(ApiCall c)
    {
        var req = Fields.Parse(c, out bool ok);
        int iconId = (int)req.Varint(1);
        var a = _store.ForApi(c.Token);
        string push = "no account";
        bool missing = false;
        if (ok && a != null)
        {
            _store.MutateIf(a.AccountId, x =>
            {
                if (iconId < 0)
                {
                    var file = Online.Ugc.UgcRules.Find(x.Online.Ugc, Online.Ugc.UgcRules.UserIcon, (uint)-(long)iconId);
                    if (file == null) { missing = true; return false; }
                    x.Online.Ugc.UserIconMd5 = file.RawMd5;
                }
                else x.Online.Ugc.UserIconMd5 = "";
                x.IconId = iconId;
                return true;
            });
            push = missing ? "custom icon file absent; not stored" : Push(a.AccountId, iconId);
        }
        else if (!ok) push = "malformed request; not stored";
        if (missing)
        {
            Log.Info("api", $"<- SetUserIcon(iconId={iconId}) -> isSuccess=false, FileNotExists ({push})");
            return ApiResult.Ok(ProfileApiCodec.UgcPkg + "SetUserIconResponse", ProfileApiCodec.SetIconRefused(ProfileApiCodec.SetIconFileNotExists));
        }
        Log.Info("api", $"<- SetUserIcon(iconId={iconId}) -> isSuccess=true, {push}");
        return ApiResult.Ok(ProfileApiCodec.UgcPkg + "SetUserIconResponse", ProfileApiCodec.SetIconResponse());
    }

    private string Push(ulong accountId, int iconId)
    {
        if (_sessions == null) return "stored (next login carries it)";
        var payload = KbeMsg.UpdatePropertys(KbeListener.AvatarEid, AvatarDef.UsePropertyAlias,
            [(AvatarDef.Prop_iconId, AvatarProfileCodec.Int32Prop(iconId))]);
        var t = _sessions.TrySend(accountId, KbeMsg.Client_onUpdatePropertys, payload);
        bool sent;
        try { sent = t.Wait(PushTimeout) && t.Result; }
        catch (AggregateException) { sent = false; }
        return sent ? "stored + 511{10} pushed" : "stored (not in the world; next login carries it)";
    }

    /// <summary>
    /// SetGuildIconRequest{guildId=1, iconId=2} -&gt; success. When it names the player's guild (sent right after a
    /// guild is created, or from the guild settings) the icon id is stored (GUILD_INFOS.iconId at the next login) and
    /// alias 79 guildIconChanged{iconId, iconMD5} is pushed (the client changes its GuildData only through notifies).
    /// </summary>
    public ApiResult SetGuildIcon(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        ulong guildId = req.Varint(1);
        int iconId = (int)req.Varint(2);
        var a = _store.ForApi(c.Token);
        string result = "isSuccess=true (not the player's guild; nothing stored)";
        byte[]? notify = null;
        bool missing = false;
        if (a != null)
            _store.MutateIf(a.AccountId, x =>
            {
                var g = x.Online.Guild;
                if (g == null || g.GuildId != guildId || !GuildRules.CanManage(x)) return false;
                if (iconId < 0)
                {
                    // A custom guild icon (UGC file type 6, index -iconId): its stored bytes are served at
                    // Show/UserFileGuildIcon/<guildId>, and GuildData.iconMd5 is their MD5.
                    var file = Online.Ugc.UgcRules.Find(x.Online.Ugc, Online.Ugc.UgcRules.GuildIcon, (uint)-(long)iconId);
                    if (file == null) { missing = true; return false; }
                    g.Icon = file.RawMd5;
                }
                g.IconId = iconId;
                notify = GuildCodec.IconChanged(g);
                return true;
            });
        if (missing)
        {
            Log.Info("api", $"<- SetGuildIcon(guildId={guildId}, iconId={iconId}) -> isSuccess=false, FileNotExists");
            return ApiResult.Ok(ProfileApiCodec.UgcPkg + "SetGuildIconResponse", ProfileApiCodec.SetIconRefused(ProfileApiCodec.SetIconFileNotExists));
        }
        if (notify != null) result = "isSuccess=true, stored" + PushOnline(a!.AccountId, GuildCodec.Pushes(notify));
        Log.Info("api", $"<- SetGuildIcon(guildId={guildId}, iconId={iconId}) -> {result}");
        return ApiResult.Ok(ProfileApiCodec.UgcPkg + "SetGuildIconResponse", ProfileApiCodec.SetIconResponse());
    }

    /// <summary>Online-wave pushes (alias 79) on the live connection, waiting up to <see cref="PushTimeout"/>.</summary>
    private string PushOnline(ulong accountId, List<KbePush> pushes)
    {
        if (_sessions == null) return " (next login carries it)";
        var t = OnlinePush.TrySend(_sessions, accountId, pushes);
        bool sent;
        try { sent = t.Wait(PushTimeout) && t.Result; }
        catch (AggregateException) { sent = false; }
        return sent ? $" + {pushes.Count} push(es)" : " (not in the world; next login carries it)";
    }

    // ---- rank -----------------------------------------------------------------------------------------------

    /// <summary>The player's one row on a board, or null when the board has no local data for them.</summary>
    internal byte[]? Row(LocalAccount? a, string board)
    {
        if (a == null) return null;
        var type = ProfileApiCodec.BoardContentType(board);
        byte[]? content = null;
        switch (type)
        {
            case "AvatarLevel":
                content = ProfileApiCodec.AvatarLevelContent(a, AvatarDef.Int32Default("exp"));
                break;
            case "AvatarBattleSeasonLevel":
            {
                var t = MatchTotals.Of(a.MatchHistory);
                if (t.Total > 0) content = ProfileApiCodec.BattleSeasonLevelContent(a, t);
                break;
            }
            case "AvatarSurvivalSeasonInfo":
            {
                var t = MatchTotals.Of(a.MatchHistory.Where(m => m.Mode == MatchHistory.ModeSurvival));
                if (t.Total > 0) content = ProfileApiCodec.SurvivalSeasonContent(a, t);
                break;
            }
            case "BattleMonthlyKills":
            case "BattleMonthlyWins":
            {
                var t = MatchTotals.Of(MatchHistory.InMonth(a.MatchHistory, _clock.Now));
                if (t.Total > 0)
                    content = ProfileApiCodec.MonthlyContent(a, type == "BattleMonthlyKills" ? t.Kills : t.Wins, t.LastShownTime);
                break;
            }
        }
        return content == null ? null : ProfileApiCodec.RankContent(1, a.AvatarId, type!, content);
    }

    private static string BoardName(Fields req) => Fields.ParseBytes(req.Bytes(1)).String(1);

    /// <summary>GetRankListRequest{basic=1 BasicRequest{name=1}, start=2, count=3}: the player's row on page 0.</summary>
    public ApiResult GetRankList(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        var board = BoardName(req);
        int start = (int)req.Varint(2), count = (int)req.Varint(3);
        var row = start <= 0 ? Row(_store.ForApi(c.Token), board) : null;
        Log.Info("api", $"<- GetRankList(\"{board}\", start={start}, count={count}) -> Success, rows={(row != null ? 1 : 0)}");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetRankListResponse", ProfileApiCodec.RankListResponse(GeneratedTime, row));
    }

    /// <summary>GetSpecificContentsRequest{basic=1, ids=2}: the player's row when ids holds their avatar id.</summary>
    public ApiResult GetSpecificContents(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        var board = BoardName(req);
        var ids = req.Ids(2);
        var a = _store.ForApi(c.Token);
        var row = a != null && ids.Contains(a.AvatarId) ? Row(a, board) : null;
        Log.Info("api", $"<- GetSpecificContents(\"{board}\", ids={ids.Count}) -> Success, rows={(row != null ? 1 : 0)}");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetSpecificContentsResponse", ProfileApiCodec.SpecificContentsResponse(GeneratedTime, row));
    }

    /// <summary>GetRankByIdsRequest{basic=1, ids=2}: {avatarId: 1} when the player is on the board.</summary>
    public ApiResult GetRankByIds(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        var board = BoardName(req);
        var ids = req.Ids(2);
        var a = _store.ForApi(c.Token);
        ulong? id = a != null && ids.Contains(a.AvatarId) && Row(a, board) != null ? a.AvatarId : null;
        Log.Info("api", $"<- GetRankByIds(\"{board}\", ids={ids.Count}) -> Success, ranks={(id != null ? 1 : 0)}");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetRankByIdsResponse", ProfileApiCodec.RankByIdsResponse(GeneratedTime, id, 1));
    }

    /// <summary>GetAvailableRankRequest{basic=1} -&gt; basic only (no remark infos: their per-month values are not known).</summary>
    public ApiResult GetAvailableRank(ApiCall c)
    {
        var board = BoardName(Fields.Parse(c, out _));
        Log.Info("api", $"<- GetAvailableRank(\"{board}\") -> Success, infos=0");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetAvailableRankResponse", ProfileApiCodec.RankBasicOnly(GeneratedTime));
    }

    /// <summary>GetRankRewardsRequest{basic=1, isByAds=2} -&gt; basic only (rank 0, no rewards).</summary>
    public ApiResult GetRankRewards(ApiCall c)
    {
        var board = BoardName(Fields.Parse(c, out _));
        Log.Info("api", $"<- GetRankRewards(\"{board}\") -> Success, rank=0 (no rewards)");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetRankRewardsResponse", ProfileApiCodec.RankBasicOnly(GeneratedTime));
    }

    /// <summary>GetBattleSeasonSoloRankRequest{id=1} -&gt; rank 0 (a non-zero rank can open a reward window).</summary>
    public ApiResult GetBattleSeasonSoloRank(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        Log.Info("api", $"<- GetBattleSeasonSoloRank(id={req.Varint(1)}) -> rank=0");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetBattleSeasonSoloRankResponse", ProfileApiCodec.BattleSeasonSoloRankResponse());
    }

    /// <summary>GetBannedBattleSeasonWeaponsRequest -&gt; an empty answer: no weapon is banned offline. Was the last
    /// request on the FALLBACK path (api.fallback=1 in the embLIVE1/2 logs; polish tier 1, A16).</summary>
    public ApiResult GetBannedBattleSeasonWeapons(ApiCall c)
    {
        Log.Debug("api", "<- GetBannedBattleSeasonWeapons -> none banned");
        return ApiResult.Ok(ProfileApiCodec.RankPkg + "GetBannedBattleSeasonWeaponsResponse", []);
    }

    // ---- social ---------------------------------------------------------------------------------------------

    /// <summary>The account when <paramref name="ids"/> names its avatar id, else null.</summary>
    private LocalAccount? Own(ApiCall c, IReadOnlyCollection<ulong> ids)
    {
        var a = _store.ForApi(c.Token);
        return a != null && ids.Contains(a.AvatarId) ? a : null;
    }

    /// <summary>GetAvatarsAllDataRequest{avatarIds=1}: one full entry (info + the login AvatarData) for the player,
    /// with the guild fields 3..7 while in a guild, and {info, data{6 equippeds}} for each named bot (the online wave's
    /// friends and guild members) with its guild.</summary>
    public ApiResult GetAvatarsAllData(ApiCall c)
    {
        var ids = Fields.Parse(c, out _).Ids(1);
        var a = Own(c, ids);
        var data = a != null ? AvatarDataBuilder.Build(a, _online.LoginContext(Periods.Unix(_clock.Now))) : [];
        var bytes = ProfileApiCodec.AvatarsAllDataResponse(a, data, a != null ? SocialApi.GuildOf(a, a.AvatarId) : null);
        var viewer = a ?? _store.ForApi(c.Token);
        int bots = 0;
        if (viewer != null)
        {
            ulong now = Periods.Unix(_clock.Now);
            var w = new ProtoWriter();
            foreach (var id in ids.Distinct())
                if (BotRoster.Get(id) is { } b) { w.LenField(1, ProfileApiCodec.AllDataEntry(id, SocialCodec.BotInfo(b, now), ProfileApiCodec.BotAvatarData, SocialApi.GuildOf(viewer, id))); bots++; }
            bytes = [.. bytes, .. w.ToArray()];
        }
        Log.Info("api", $"<- GetAvatarsAllData(ids={ids.Count}) -> {(a != null ? "1 entry (own)" : "no own entry")}{(bots > 0 ? $", {bots} bot(s)" : "")}");
        return ApiResult.Ok(ProfileApiCodec.SocialPkg + "GetAvatarsAllDataResponse", bytes);
    }

    /// <summary>GetAvatarsShareDataRequest{avatarIds=1, needState=2}: {info, state Idle} for the player and for each named
    /// bot (friends, guild members): the player first, then the bots in request order.</summary>
    public ApiResult GetAvatarsShareData(ApiCall c)
    {
        var ids = Fields.Parse(c, out _).Ids(1);
        var a = Own(c, ids);
        var bytes = ProfileApiCodec.AvatarsShareDataResponse(a);
        ulong now = Periods.Unix(_clock.Now);
        var w = new ProtoWriter();
        int bots = 0;
        foreach (var id in ids.Distinct())
            if (BotRoster.Get(id) is { } b) { w.LenField(1, SocialCodec.BotShare(b, now)); bots++; }
        Log.Info("api", $"<- GetAvatarsShareData(ids={ids.Count}) -> {(a != null ? "1 entry (own, Idle)" : "no own entry")}{(bots > 0 ? $", {bots} bot(s)" : "")}");
        return ApiResult.Ok(ProfileApiCodec.SocialPkg + "GetAvatarsShareDataResponse", [.. bytes, .. w.ToArray()]);
    }

    // ---- battle-statistic -----------------------------------------------------------------------------------

    /// <summary>
    /// GetAvatarsBattleLevelRequest{avatarIds=1, seasonIndex=2}: the player's BattleLevel aggregated over every
    /// recorded match (there is no ranked mode offline), keyed by their id; no entry while the history is empty
    /// (the client then renders zeros, as before).
    /// </summary>
    public ApiResult GetAvatarsBattleLevel(ApiCall c) => BattleLevel(c, "GetAvatarsBattleLevel");

    /// <summary>GetAvatarsBattleSoloLevelRequest: same shape and the same aggregate as GetAvatarsBattleLevel.</summary>
    public ApiResult GetAvatarsBattleSoloLevel(ApiCall c) => BattleLevel(c, "GetAvatarsBattleSoloLevel");

    private ApiResult BattleLevel(ApiCall c, string method)
    {
        var req = Fields.Parse(c, out _);
        var ids = req.Ids(1);
        uint season = (uint)req.Varint(2);
        var a = Own(c, ids);
        var t = a != null ? MatchTotals.Of(a.MatchHistory) : default;
        ulong? key = a != null && t.Total > 0 ? a.AvatarId : null;
        Log.Info("api", $"<- {method}(ids={ids.Count}, season={season}) -> " +
                        (key != null ? $"1 entry (matches={t.Total}, winRate={t.WinRate:0.##}, kd={t.Kd:0.##})" : "no entry"));
        return ApiResult.Ok(ProfileApiCodec.StatsPkg + method + "Response", ProfileApiCodec.AvatarsBattleLevelResponse(key, t, season));
    }

    private static int ListCount(ulong requested, int dflt) => requested == 0 ? dflt : (int)Math.Min(requested, MaxListCount);

    /// <summary>GetAvatarLastCompetitionListRequest{avatarId=1, mode=2, count=3}: the newest ≤ count records of that
    /// mode (AllMode 0 = every mode).</summary>
    public ApiResult GetAvatarLastCompetitionList(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        ulong id = req.Varint(1);
        uint mode = (uint)req.Varint(2);
        int count = ListCount(req.Varint(3), MaxListCount);
        var a = Own(c, [id]);
        var list = a == null ? [] : MatchHistory.Newest(a.MatchHistory).Where(m => mode == 0 || m.Mode == mode).Take(count).ToList();
        Log.Info("api", $"<- GetAvatarLastCompetitionList(id={id}, mode={mode}, count={count}) -> records={list.Count}");
        return ApiResult.Ok(ProfileApiCodec.StatsPkg + "GetAvatarLastCompetitionListResponse", ProfileApiCodec.LastCompetitionListResponse(list));
    }

    /// <summary>GetAvatarLastBattleResultListRequest{avatarId=1, seasonIndex=2, cursorId=3, count=4}: the newest
    /// ≤ count matches whose local battle id is below cursorId (0 = from the newest).</summary>
    public ApiResult GetAvatarLastBattleResultList(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        ulong id = req.Varint(1), cursor = req.Varint(3);
        uint season = (uint)req.Varint(2);
        int count = ListCount(req.Varint(4), 10);
        var a = Own(c, [id]);
        var list = a == null ? [] : MatchHistory.Newest(a.MatchHistory).Where(m => cursor == 0 || m.Id < cursor).Take(count).ToList();
        Log.Info("api", $"<- GetAvatarLastBattleResultList(id={id}, season={season}, cursor={cursor}, count={count}) -> records={list.Count}");
        return ApiResult.Ok(ProfileApiCodec.StatsPkg + "GetAvatarLastBattleResultListResponse",
            ProfileApiCodec.LastBattleResultListResponse(a, list, season));
    }

    /// <summary>GetSurvivalInfoRequest{seasonIndex=1, avatarId=2}: the player's Survival (mode 8) totals.</summary>
    public ApiResult GetSurvivalInfo(ApiCall c)
    {
        var req = Fields.Parse(c, out _);
        ulong id = req.Varint(2);
        var a = Own(c, [id]);
        MatchTotals? t = a != null ? MatchTotals.Of(a.MatchHistory.Where(m => m.Mode == MatchHistory.ModeSurvival)) : null;
        Log.Info("api", $"<- GetSurvivalInfo(season={req.Varint(1)}, id={id}) -> " + (t is { } v ? $"survival matches={v.Total}" : "empty (not the player)"));
        return ApiResult.Ok(ProfileApiCodec.StatsPkg + "GetSurvivalInfoResponse", ProfileApiCodec.SurvivalInfoResponse(t));
    }

    // ---- request reading ------------------------------------------------------------------------------------

    /// <summary>A schema-free view of a request message: first varint / bytes per field, and repeated uint64 ids
    /// (packed or not). A malformed body reads as empty.</summary>
    internal sealed class Fields
    {
        private readonly Dictionary<int, ulong> _varints = new();
        private readonly Dictionary<int, byte[]> _bytes = new();
        private readonly Dictionary<int, List<ulong>> _ids = new();

        public ulong Varint(int f) => _varints.GetValueOrDefault(f);
        public byte[] Bytes(int f) => _bytes.GetValueOrDefault(f) ?? [];
        public string String(int f) => System.Text.Encoding.UTF8.GetString(Bytes(f));
        public IReadOnlyCollection<ulong> Ids(int f) => _ids.TryGetValue(f, out var l) ? l : [];

        public static Fields Parse(ApiCall c, out bool ok)
        {
            ok = TryParse(c.Request, out var r);
            if (!ok) Log.Warn("api", $"{c.Service}/{c.Method}: malformed request ({c.Request.Length} B); answered as empty");
            return r;
        }

        public static Fields ParseBytes(byte[] b) { TryParse(b, out var r); return r; }

        private static bool TryParse(byte[] b, out Fields r)
        {
            r = new Fields();
            try
            {
                var pr = new ProtoReader(b);
                while (pr.ReadTag(out int f, out int wire))
                {
                    if (wire == 0)
                    {
                        ulong v = pr.Varint();
                        r._varints.TryAdd(f, v);
                        Ids(r, f).Add(v);
                    }
                    else if (wire == 2)
                    {
                        var bytes = pr.Bytes();
                        r._bytes.TryAdd(f, bytes);
                        if (TryPacked(bytes, out var packed)) Ids(r, f).AddRange(packed);
                    }
                    else pr.Skip(wire);
                }
                return true;
            }
            catch (FormatException) { r = new Fields(); return false; }
        }

        private static List<ulong> Ids(Fields r, int f)
        {
            if (!r._ids.TryGetValue(f, out var l)) r._ids[f] = l = [];
            return l;
        }

        private static bool TryPacked(byte[] b, out List<ulong> xs)
        {
            xs = [];
            try { var pr = new ProtoReader(b); while (!pr.End) xs.Add(pr.Varint()); return true; }
            catch (FormatException) { xs = []; return false; }
        }
    }
}
