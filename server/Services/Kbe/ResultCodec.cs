// Encodes the end-of-match answer the client waits for on the result screen.
//
// MutiplayResultWindow sends CommonRequest{Method="CompetitionResultRequest"} when a match ends and keeps
// its spinner up (resending every 5 s, 12 times) until onCommonResponse brings back a CompetitionResultResponse
// whose Rewards field is present: the client reads resp.Rewards without a null check, so an absent field 3
// keeps the screen loading forever. Every request therefore gets a Success answer with Rewards always written.
//
// The rewards are display-only on this client: AddRewardsToUserData skips Coin(1) and Exp(12), so nothing is
// added to the inventory here. We never answer with item types.
namespace Cnr.Services.Kbe;

public static class ResultCodec
{
    public const string ResultResponseType = EquipCodec.TypeUrlPrefix + "CompetitionResultResponse";
    public const string WeaponRelationResponseType = EquipCodec.TypeUrlPrefix + "TryAddWeaponRelationResponse";
    public const string BattlePassExpResponseType = EquipCodec.TypeUrlPrefix + "TryReceiveBattlePassExtraRewardsResponse";

    public const uint RatingS = 1;   // GameRatingTag.S
    public const uint RatingC = 4;   // GameRatingTag.C
    public const uint PropsCoin = 1; // PropsType.Coin
    public const uint PropsExp = 12; // PropsType.Exp
    public const uint RewardCap = 2000;

    /// <summary>
    /// What the client reported about its match; zeros when the request could not be read. The three positional
    /// fields drive the reward; the rest feed the local match history (profile and leaderboard answers).
    /// </summary>
    public readonly record struct MatchResult(bool IsWin, uint Kills, uint Assists)
    {
        public uint Mode { get; init; }
        public string MapName { get; init; } = "";
        public uint HeadShots { get; init; }
        public uint MaxKill { get; init; }
        public uint Deaths { get; init; }
        public uint Damage { get; init; }
        public uint Hurt { get; init; }
        public ulong CreateTime { get; init; }
        public uint LastTime { get; init; }
        public uint Rating { get; init; }
        public bool IsAIBattle { get; init; }
        public bool IsMvp { get; init; }
        /// <summary>CompetitionResult.weaponKillNum (13): WeaponType -> kills (battle-pass weapon-class tasks).</summary>
        public IReadOnlyDictionary<uint, uint>? WeaponKills { get; init; }
        /// <summary>CompetitionResult.isMatching (29): a "match-started" game (inferred meaning).</summary>
        public bool IsMatching { get; init; }
        /// <summary>CompetitionResult.completedPlayerRank (31): the placement (Battle Royale top-N tasks).</summary>
        public uint CompletedPlayerRank { get; init; }
        /// <summary>CompetitionResult.isCustomMap (2).</summary>
        public bool IsCustomMap { get; init; }

        /// <summary>Kills with weapons of <paramref name="weaponType"/> (0 when not reported).</summary>
        public uint KillsWith(uint weaponType) => WeaponKills != null && WeaponKills.TryGetValue(weaponType, out var n) ? n : 0;
    }

    /// <summary>Map names longer than this (UTF-8 bytes) are cut, so a hostile body cannot bloat the save.</summary>
    public const int MapNameMaxBytes = 64;

    /// <summary>
    /// Read CompetitionResultRequest{ result=1 CompetitionResult, isNew=2 bool } with CompetitionResult (all.fds,
    /// riovox.protocol.common.client): mode=1 GameMode, mapName=3, isWin=4, killedNum=5, headShotNum=6, assistNum=7,
    /// maxKillNum=8, deathNum=10, damageOutput=11, hurt=12, createTime=16 uint64, lastTime=17, rating=18 GameRatingTag,
    /// isAIBattle=23, isMVP=24, and for the battle-pass / achievement match hooks isCustomMap=2, weaponKillNum=13
    /// map&lt;int32 WeaponType, uint32&gt;, isMatching=29, completedPlayerRank=31. Every count is clamped (see Clamp) so sums stay far from overflow. Returns null when
    /// the bytes are malformed; a missing body reads as a loss with no kills.
    /// </summary>
    public static MatchResult? ParseRequest(byte[]? body)
    {
        if (body == null) return new MatchResult(false, 0, 0);
        try
        {
            bool win = false, ai = false, mvp = false, matching = false, custom = false;
            uint kills = 0, assists = 0, mode = 0, head = 0, maxKill = 0, deaths = 0, damage = 0, hurt = 0, last = 0, rating = 0, rank = 0;
            Dictionary<uint, uint>? weaponKills = null;
            ulong created = 0;
            string map = "";
            var pr = new ProtoReader(body);
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 2)
                {
                    var r = new ProtoReader(pr.Bytes());
                    while (r.ReadTag(out int rf, out int rw))
                    {
                        if (rw == 2 && rf == 3) map = KbeMsg.ClampUtf8(System.Text.Encoding.UTF8.GetString(r.Bytes()), MapNameMaxBytes);
                        else if (rw == 2 && rf == 13)
                        {
                            // WeaponKillNumEntry{1 key int32, 2 value uint32}; at most 64 distinct keys are kept.
                            uint key = 0, val = 0;
                            var e = new ProtoReader(r.Bytes());
                            while (e.ReadTag(out int ef, out int ew))
                            {
                                if (ef == 1 && ew == 0) key = (uint)e.Varint();
                                else if (ef == 2 && ew == 0) val = Clamp(e.Varint());
                                else e.Skip(ew);
                            }
                            weaponKills ??= new Dictionary<uint, uint>();
                            if (weaponKills.Count < 64 || weaponKills.ContainsKey(key)) weaponKills[key] = val;
                        }
                        else if (rw != 0) r.Skip(rw);
                        else switch (rf)
                        {
                            case 1: mode = Clamp(r.Varint(), 1_000); break;
                            case 2: custom = r.Varint() != 0; break;
                            case 4: win = r.Varint() != 0; break;
                            case 5: kills = Clamp(r.Varint()); break;
                            case 6: head = Clamp(r.Varint()); break;
                            case 7: assists = Clamp(r.Varint()); break;
                            case 8: maxKill = Clamp(r.Varint()); break;
                            case 10: deaths = Clamp(r.Varint()); break;
                            case 11: damage = Clamp(r.Varint(), 10_000_000); break;
                            case 12: hurt = Clamp(r.Varint(), 10_000_000); break;
                            case 16: created = r.Varint(); break;
                            case 17: last = Clamp(r.Varint(), 1_000_000); break;
                            case 18: rating = Clamp(r.Varint(), 1_000); break;
                            case 23: ai = r.Varint() != 0; break;
                            case 24: mvp = r.Varint() != 0; break;
                            case 29: matching = r.Varint() != 0; break;
                            case 31: rank = Clamp(r.Varint(), 1_000); break;
                            default: r.Varint(); break;
                        }
                    }
                }
                else pr.Skip(wire);
            }
            return new MatchResult(win, kills, assists)
            {
                Mode = mode, MapName = map, HeadShots = head, MaxKill = maxKill, Deaths = deaths, Damage = damage,
                Hurt = hurt, CreateTime = created, LastTime = last, Rating = rating, IsAIBattle = ai, IsMvp = mvp,
                WeaponKills = weaponKills, IsMatching = matching, CompletedPlayerRank = rank, IsCustomMap = custom,
            };
        }
        catch (FormatException) { return null; }
    }

    private static uint Clamp(ulong v, uint max = 10_000) => v > max ? max : (uint)v; // keeps every sum far from uint overflow

    public static uint Coins(MatchResult m) =>
        Math.Min(RewardCap, 100 + 10 * m.Kills + 5 * m.Assists + (m.IsWin ? 100u : 0u));

    public static uint Exp(MatchResult m) =>
        Math.Min(RewardCap, 50 + 5 * m.Kills + (m.IsWin ? 50u : 0u));

    /// <summary>
    /// CompetitionResultResponse{ errorCode=1 Success, rating=2, rewards=3 RewardList{ rewards=1 Reward{type=1,num=2} } }.
    /// A null result (unreadable request) still answers Success, with rating C and an empty RewardList, so the
    /// client never sees GameRatingTag.Nil.
    /// </summary>
    public static byte[] ResultResponse(MatchResult? m)
    {
        var rewards = new ProtoWriter();
        if (m is { } r)
        {
            rewards.LenField(1, Reward(PropsCoin, Coins(r)));
            rewards.LenField(1, Reward(PropsExp, Exp(r)));
        }
        var w = new ProtoWriter();
        w.VarintField(1, 1);                                        // ErrorCode.Success
        w.VarintField(2, m is { IsWin: true } ? RatingS : RatingC);
        w.LenField(3, rewards.ToArray());                           // always present, even when empty
        return w.ToArray();
    }

    private static byte[] Reward(uint type, uint num)
    {
        var w = new ProtoWriter();
        w.VarintField(1, type);
        w.VarintField(2, num);
        return w.ToArray();
    }
}
