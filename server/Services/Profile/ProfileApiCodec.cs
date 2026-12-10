using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Guild;

namespace Cnr.Services.Profile;

/// <summary>
/// Pure encoders for the /api answers behind the profile, record, leaderboard and avatar-icon screens (ugc, rank,
/// social, battle-statistic). Same style as <see cref="EquipCodec"/>: no I/O, every output pinned by a byte-exact test.
/// Field numbers are from the client's descriptors (riovox.protocol.{ugc,rank,social,battle_statistic,photon,common}
/// .client). Fields are written in ascending order and proto3 defaults are omitted (canonical output); a sub-message
/// the client dereferences is always written, even when empty. Expected client behaviour is from its disassembly; to
/// be confirmed on a device.
/// </summary>
public static class ProfileApiCodec
{
    public const string UgcPkg = "riovox.protocol.ugc.client.";
    public const string RankPkg = "riovox.protocol.rank.client.";
    public const string SocialPkg = "riovox.protocol.social.client.";
    public const string StatsPkg = "riovox.protocol.battle_statistic.client.";
    private const string AnyPrefix = "type.googleapis.com/";

    /// <summary>SetIconErrorCode.Success.</summary>
    public const int SetIconSuccess = 1;

    /// <summary>AvatarState.Idle (riovox.protocol.common.enum.AvatarState).</summary>
    public const int StateIdle = 1;

    // ---- shared ---------------------------------------------------------------------------------------------

    /// <summary>
    /// AvatarInfo{id=1 uint64, name=2, level=3 int32, iconId=4, iconMD5=5 (custom icon only), introduction=6, iconFrameId=10,
    /// chatBubbleId=12}. The level is the login level property (the INT32 prop the lobby shows).
    /// </summary>
    public static byte[] AvatarInfo(LocalAccount a)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, a.AvatarId);
        w.OptString(2, AvatarProfileCodec.DisplayName(a));
        w.OptInt32(3, AvatarDef.Int32Default("level"));
        w.OptInt32(4, a.IconId);
        // iconMD5 (5): only for a custom icon (negative iconId), the MD5-hex of the bytes served at
        // Show/UserFile_UserIcon/<avatarId>; PrepareUserIconCache keeps its cached image while the hashes match.
        if (a.IconId < 0) w.OptString(5, a.Online.Ugc.UserIconMd5);
        w.OptString(6, a.Introduction);
        w.OptInt32(10, a.IconFrameId);
        w.OptInt32(12, a.ChatBubbleId);
        return w.ToArray();
    }

    /// <summary>AvatarGuildInfo{info=1 AvatarInfo} (no guild offline).</summary>
    public static byte[] AvatarGuildInfo(LocalAccount a)
    {
        var w = new ProtoWriter();
        w.LenField(1, AvatarInfo(a));
        return w.ToArray();
    }

    /// <summary>
    /// BattleLevel{level=1, score=2, highestLevel=3, winRate=4 float, kd=5 float, win=6, lose=7, tie=8, kill=9,
    /// death=10, assist=11, time=12, mvp=13}. level/score stay 0: the client draws "Logo_Segment_" + (level + 1), so
    /// 0 is the first segment. winRate is a 0..1 fraction; time is seconds (the client builds TimeSpan(0,0,time)).
    /// </summary>
    public static byte[] BattleLevel(MatchTotals t)
    {
        var w = new ProtoWriter();
        w.OptFloat(4, t.WinRate);
        w.OptFloat(5, t.Kd);
        w.OptVarint(6, t.Wins);
        w.OptVarint(7, t.Losses);
        w.OptVarint(9, t.Kills);
        w.OptVarint(10, t.Deaths);
        w.OptVarint(11, t.Assists);
        w.OptVarint(12, t.Time);
        w.OptVarint(13, t.Mvp);
        return w.ToArray();
    }

    /// <summary>SurvivalInfo{score=1, wins=2, loses=3, kills=4, time=5, top5s=6}; score and top5s are not tracked.</summary>
    public static byte[] SurvivalInfo(MatchTotals t)
    {
        var w = new ProtoWriter();
        w.OptVarint(2, t.Wins);
        w.OptVarint(3, t.Losses);
        w.OptVarint(4, t.Kills);
        w.OptVarint(5, t.Time);
        return w.ToArray();
    }

    // ---- ugc ------------------------------------------------------------------------------------------------

    /// <summary>
    /// SetUserIconResponse / SetGuildIconResponse {isSuccess=1 true, errorCode=2 Success(1)}. An empty answer reads
    /// isSuccess=false and the avatar picker shows its failure dialog.
    /// </summary>
    public static byte[] SetIconResponse()
    {
        var w = new ProtoWriter();
        w.OptBool(1, true);
        w.OptInt32(2, SetIconSuccess);
        return w.ToArray();
    }

    /// <summary>SetIconErrorCode.FileNotExists: a custom icon id (negative) whose UGC file the player does not have.</summary>
    public const int SetIconFileNotExists = 2;

    /// <summary>SetUserIconResponse / SetGuildIconResponse {isSuccess=false, errorCode=<paramref name="code"/>}.</summary>
    public static byte[] SetIconRefused(int code)
    {
        var w = new ProtoWriter();
        w.OptInt32(2, code);
        return w.ToArray();
    }

    // ---- rank -----------------------------------------------------------------------------------------------

    /// <summary>
    /// rank BasicResponse{errorCode=1 Success(0), generatedTime=2 int64, expireTime=3 0}: always written (field 1 of
    /// every rank response). Without it the client's RankCache.PreProcess reports InvalidInvoke and the board stays
    /// blank. expireTime 0 = never expires; generatedTime is constant per server run.
    /// </summary>
    public static byte[] RankBasic(long generatedTime)
    {
        var w = new ProtoWriter();
        w.OptVarint(2, unchecked((ulong)generatedTime));
        return w.ToArray();
    }

    /// <summary>A response whose only field is basic (GetAvailableRank with no infos; GetRankRewards with rank 0).</summary>
    public static byte[] RankBasicOnly(long generatedTime)
    {
        var w = new ProtoWriter();
        w.LenField(1, RankBasic(generatedTime));
        return w.ToArray();
    }

    /// <summary>GetRankListResponse{basic=1, hasNoMoreData=2 true, contents=3 rep RankContent}.</summary>
    public static byte[] RankListResponse(long generatedTime, byte[]? row)
    {
        var w = new ProtoWriter();
        w.LenField(1, RankBasic(generatedTime));
        w.OptBool(2, true);
        if (row != null) w.LenField(3, row);
        return w.ToArray();
    }

    /// <summary>GetSpecificContentsResponse{basic=1, contents=2 rep RankContent} (no rewards).</summary>
    public static byte[] SpecificContentsResponse(long generatedTime, byte[]? row)
    {
        var w = new ProtoWriter();
        w.LenField(1, RankBasic(generatedTime));
        if (row != null) w.LenField(2, row);
        return w.ToArray();
    }

    /// <summary>GetRankByIdsResponse{basic=1, ranks=2 map&lt;uint64,int32&gt;}.</summary>
    public static byte[] RankByIdsResponse(long generatedTime, ulong? id, int rank)
    {
        var w = new ProtoWriter();
        w.LenField(1, RankBasic(generatedTime));
        if (id is { } k)
        {
            var e = new ProtoWriter();
            e.VarintField(1, k);
            e.VarintField(2, unchecked((ulong)(long)rank));
            w.LenField(2, e.ToArray());
        }
        return w.ToArray();
    }

    /// <summary>RankContent{rank=1 int32, id=2 uint64, any=3 Any(type.googleapis.com/riovox.protocol.rank.client.&lt;type&gt;)}.</summary>
    public static byte[] RankContent(int rank, ulong id, string contentType, byte[] content)
    {
        var any = new ProtoWriter();
        any.OptString(1, AnyPrefix + RankPkg + contentType);
        if (content.Length > 0) any.LenField(2, content);
        var w = new ProtoWriter();
        w.OptInt32(1, rank);
        w.OptVarint(2, id);
        w.LenField(3, any.ToArray());
        return w.ToArray();
    }

    /// <summary>
    /// The content type a board carries. The board name is NOT always the type: the solo board
    /// "AvatarBattleSoloSeasonLevel" and the per-season "AvatarBattleSeasonLevel_{n}" boards carry
    /// AvatarBattleSeasonLevel. Null for a board name this server does not know.
    /// </summary>
    public static string? BoardContentType(string board) => board switch
    {
        "AvatarLevel" => "AvatarLevel",
        "AvatarBattleSeasonLevel" or "AvatarBattleSoloSeasonLevel" => "AvatarBattleSeasonLevel",
        _ when board.StartsWith("AvatarBattleSeasonLevel_", StringComparison.Ordinal) => "AvatarBattleSeasonLevel",
        "AvatarSurvivalSeasonInfo" => "AvatarSurvivalSeasonInfo",
        "BattleMonthlyKills" => "BattleMonthlyKills",
        "BattleMonthlyWins" => "BattleMonthlyWins",
        "TaskAchievementPoints" => "TaskAchievementPoints",
        "AbyssRank" => "AbyssRank",
        "BattlePassSeason" => "BattlePassSeason",
        "GuildBattleSeasonInfo" => "GuildBattleSeasonInfo",
        _ => null,
    };

    /// <summary>AvatarLevel{id=1, exp=2 int32, avatarGuildInfo=5}.</summary>
    public static byte[] AvatarLevelContent(LocalAccount a, int exp)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, a.AvatarId);
        w.OptInt32(2, exp);
        w.LenField(5, AvatarGuildInfo(a));
        return w.ToArray();
    }

    /// <summary>AvatarBattleSeasonLevel{id=1, battleLevel=2, avatarGuildInfo=3}.</summary>
    public static byte[] BattleSeasonLevelContent(LocalAccount a, MatchTotals t)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, a.AvatarId);
        w.LenField(2, BattleLevel(t));
        w.LenField(3, AvatarGuildInfo(a));
        return w.ToArray();
    }

    /// <summary>AvatarSurvivalSeasonInfo{id=1, survivalInfo=2, avatarGuildInfo=3}.</summary>
    public static byte[] SurvivalSeasonContent(LocalAccount a, MatchTotals t)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, a.AvatarId);
        w.LenField(2, SurvivalInfo(t));
        w.LenField(3, AvatarGuildInfo(a));
        return w.ToArray();
    }

    /// <summary>BattleMonthlyKills{id=1, kills=2, completeTime=3, avatarGuildInfo=4} and BattleMonthlyWins{id=1,
    /// wins=2, completeTime=3, avatarGuildInfo=4} (same layout).</summary>
    public static byte[] MonthlyContent(LocalAccount a, uint count, ulong completeTime)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, a.AvatarId);
        w.OptVarint(2, count);
        w.OptVarint(3, completeTime);
        w.LenField(4, AvatarGuildInfo(a));
        return w.ToArray();
    }

    /// <summary>GetBattleSeasonSoloRankResponse{rank=1, battleLevel=2}: rank 0 (a non-zero rank can open a reward
    /// window) and no battleLevel (the profile does not read it), i.e. the empty message.</summary>
    public static byte[] BattleSeasonSoloRankResponse() => Array.Empty<byte>();

    // ---- social ---------------------------------------------------------------------------------------------

    /// <summary>
    /// GetAvatarsAllDataResponse{avatars=1 map&lt;uint64, AvatarAllData{info=1, data=2 AvatarData}&gt;} with one entry
    /// for the player, or none. info is mandatory (the profile dereferences it unguarded); data is optional but sent.
    /// </summary>
    public static byte[] AvatarsAllDataResponse(LocalAccount? a, byte[] avatarData, GuildState? guild = null)
    {
        var w = new ProtoWriter();
        if (a == null) return w.ToArray();
        w.LenField(1, AllDataEntry(a.AvatarId, AvatarInfo(a), avatarData, guild));
        return w.ToArray();
    }

    /// <summary>A bot's AvatarData: only an empty EquippedData (field 6), which the profile needs present.</summary>
    public static readonly byte[] BotAvatarData = [0x32, 0x00];

    /// <summary>One avatars map entry {1 id, 2 AvatarAllData{1 info, 2 data, 3 guildId, 4 guildName, 5 guildLevel,
    /// 6 guildIconId, 7 guildIconMd5}} (guild fields only for a guild member).</summary>
    public static byte[] AllDataEntry(ulong id, byte[] info, byte[] avatarData, GuildState? guild)
    {
        var all = new ProtoWriter();
        all.LenField(1, info);
        all.LenField(2, avatarData);
        if (guild != null)
        {
            all.OptVarint(3, guild.GuildId);
            all.OptString(4, guild.Name);
            all.OptInt32(5, guild.Level);
            all.OptInt32(6, guild.IconId);
            all.OptString(7, guild.Icon);
        }
        var e = new ProtoWriter();
        e.VarintField(1, id);
        e.LenField(2, all.ToArray());
        return e.ToArray();
    }

    /// <summary>GetAvatarsShareDataResponse{avatars=1 rep AvatarShareData{info=1, state=2 AvatarState{state=1 Idle}}}.</summary>
    public static byte[] AvatarsShareDataResponse(LocalAccount? a)
    {
        var w = new ProtoWriter();
        if (a == null) return w.ToArray();
        var state = new ProtoWriter();
        state.OptInt32(1, StateIdle);
        var share = new ProtoWriter();
        share.LenField(1, AvatarInfo(a));
        share.LenField(2, state.ToArray());
        w.LenField(1, share.ToArray());
        return w.ToArray();
    }

    // ---- battle-statistic -----------------------------------------------------------------------------------

    /// <summary>
    /// GetAvatarsBattleLevelResponse / GetAvatarsBattleSoloLevelResponse {avatarsBattleLevel=1 map&lt;uint64,
    /// BattleLevel&gt;, seasonIndex=2}. The entry value is always written (the client derefs it), even when empty.
    /// </summary>
    public static byte[] AvatarsBattleLevelResponse(ulong? id, MatchTotals t, uint seasonIndex)
    {
        var w = new ProtoWriter();
        if (id is { } k)
        {
            var e = new ProtoWriter();
            e.VarintField(1, k);
            e.LenField(2, BattleLevel(t));
            w.LenField(1, e.ToArray());
        }
        w.OptVarint(2, seasonIndex);
        return w.ToArray();
    }

    /// <summary>
    /// CompetitionRecord{mode=1, mapName=2, isWin=3, kill=4, assist=5, death=6, headShot=7, damage=8, hurt=9,
    /// comboKill=10 (maxKillNum), extra=11, lastTime=12, createTime=13}.
    /// </summary>
    public static byte[] CompetitionRecord(MatchRecord m)
    {
        var w = new ProtoWriter();
        w.OptVarint(1, m.Mode);
        w.OptString(2, m.MapName);
        w.OptBool(3, m.IsWin);
        w.OptVarint(4, m.Kills);
        w.OptVarint(5, m.Assists);
        w.OptVarint(6, m.Deaths);
        w.OptVarint(7, m.HeadShots);
        w.OptVarint(8, m.Damage);
        w.OptVarint(9, m.Hurt);
        w.OptVarint(10, m.MaxKill);
        w.OptVarint(12, m.LastTime);
        w.OptVarint(13, m.ShownTime);
        return w.ToArray();
    }

    /// <summary>GetAvatarLastCompetitionListResponse{records=1 rep CompetitionRecord}.</summary>
    public static byte[] LastCompetitionListResponse(IEnumerable<MatchRecord> records)
    {
        var w = new ProtoWriter();
        foreach (var m in records) w.LenField(1, CompetitionRecord(m));
        return w.ToArray();
    }

    /// <summary>
    /// PhotonBattleResult{playerStatistics=1 map&lt;uint64, PlayerStatistics{record=1 BattlePlayerRecord{kill=1,
    /// death=2, assist=3, damage=4, hurt=5, headShot=6, comboKill=8, time=10}, reward=2 BattlePlayerReward{rating=1},
    /// info=3 AvatarInfo}&gt;, lastTime=2, scores=4 map&lt;int32 team, int32 score&gt;, seasonIndex=6, mvpId=7, battleId=8,
    /// createTime=9}: the player's own row.
    /// <para>scores is required (research R-6, 4.2): PersonalInfoWindow::InitRankBattleInfo reads
    /// <c>scores[record.team]</c> for every returned record with the shown id through MapField.get_Item, which throws
    /// KeyNotFoundException (rethrown out of the callback: no rows) when the key is missing. record.team (field 7) is
    /// never written, so the player's key is 0; the result the tab shows is sign(scores[0] - the other entry): a win
    /// sends {0:1, 1:0}, a loss {0:0, 1:1} (CompetitionResult carries no draw). Entries ascending, key and value always
    /// written.</para>
    /// </summary>
    public static byte[] PhotonBattleResult(LocalAccount a, MatchRecord m, uint seasonIndex)
    {
        var rec = new ProtoWriter();
        rec.OptVarint(1, m.Kills);
        rec.OptVarint(2, m.Deaths);
        rec.OptVarint(3, m.Assists);
        rec.OptVarint(4, m.Damage);
        rec.OptVarint(5, m.Hurt);
        rec.OptVarint(6, m.HeadShots);
        rec.OptVarint(8, m.MaxKill);
        rec.OptVarint(10, m.LastTime);
        var reward = new ProtoWriter();
        reward.OptVarint(1, m.Rating);
        var stats = new ProtoWriter();
        stats.LenField(1, rec.ToArray());
        stats.LenField(2, reward.ToArray());
        stats.LenField(3, AvatarInfo(a));
        var e = new ProtoWriter();
        e.VarintField(1, a.AvatarId);
        e.LenField(2, stats.ToArray());

        var w = new ProtoWriter();
        w.LenField(1, e.ToArray());
        w.OptVarint(2, m.LastTime);
        foreach (var (team, score) in BattleScores(m.IsWin))
        {
            var se = new ProtoWriter();
            se.VarintField(1, team);
            se.VarintField(2, score);
            w.LenField(4, se.ToArray());
        }
        w.OptVarint(6, seasonIndex);
        if (m.IsMvp) w.OptVarint(7, a.AvatarId);
        w.OptVarint(8, m.Id);
        w.OptVarint(9, m.ShownTime);
        return w.ToArray();
    }

    /// <summary>PhotonBattleResult.scores for one of the player's matches (own team key 0, the other team key 1).</summary>
    public static (uint Team, uint Score)[] BattleScores(bool isWin) => isWin ? [(0, 1), (1, 0)] : [(0, 0), (1, 1)];

    /// <summary>GetAvatarLastBattleResultListResponse{records=1 rep PhotonBattleResult}.</summary>
    public static byte[] LastBattleResultListResponse(LocalAccount? a, IEnumerable<MatchRecord> records, uint seasonIndex)
    {
        var w = new ProtoWriter();
        if (a == null) return w.ToArray();
        foreach (var m in records) w.LenField(1, PhotonBattleResult(a, m, seasonIndex));
        return w.ToArray();
    }

    /// <summary>GetSurvivalInfoResponse{survivalInfo=1}: written (possibly empty) for the player, absent otherwise.</summary>
    public static byte[] SurvivalInfoResponse(MatchTotals? t)
    {
        var w = new ProtoWriter();
        if (t is { } v) w.LenField(1, SurvivalInfo(v));
        return w.ToArray();
    }
}
