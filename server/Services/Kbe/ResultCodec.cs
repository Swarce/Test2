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

    /// <summary>What the client reported about its match; zeros when the request could not be read.</summary>
    public readonly record struct MatchResult(bool IsWin, uint Kills, uint Assists);

    /// <summary>
    /// Read CompetitionResultRequest{ result=1 CompetitionResult, isNew=2 bool } with
    /// CompetitionResult{ isWin=4 bool, killedNum=5 uint32, assistNum=7 uint32 }. Returns null when the bytes are
    /// malformed; a missing body reads as a loss with no kills.
    /// </summary>
    public static MatchResult? ParseRequest(byte[]? body)
    {
        if (body == null) return new MatchResult(false, 0, 0);
        try
        {
            bool win = false; uint kills = 0, assists = 0;
            var pr = new ProtoReader(body);
            while (pr.ReadTag(out int f, out int wire))
            {
                if (f == 1 && wire == 2)
                {
                    var r = new ProtoReader(pr.Bytes());
                    while (r.ReadTag(out int rf, out int rw))
                    {
                        if (rf == 4 && rw == 0) win = r.Varint() != 0;
                        else if (rf == 5 && rw == 0) kills = Clamp(r.Varint());
                        else if (rf == 7 && rw == 0) assists = Clamp(r.Varint());
                        else r.Skip(rw);
                    }
                }
                else pr.Skip(wire);
            }
            return new MatchResult(win, kills, assists);
        }
        catch (FormatException) { return null; }
    }

    private static uint Clamp(ulong v) => v > 10_000 ? 10_000u : (uint)v; // keeps the reward sums far from uint overflow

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
