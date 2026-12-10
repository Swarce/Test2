using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Services.Online.Single;

/// <summary>
/// The single (story) mode rules the client applies in <c>Avatar::onSingleModeActionResult</c> (onl_kbe_misc §1a),
/// mirrored on the persisted <see cref="SingleModeState"/> so a relogin (AvatarData 12) continues where the player was.
/// Points are capped by the daily limit key 11 (const singlePointDailyLimitNum, 1000 on 18.6.0); the total point balance
/// (the Cash button needs 300) grows by the same capped points (INFERRED: the client never changes it itself).
/// </summary>
public static class SingleModeRules
{
    // SingleModeAction (client enum).
    public const int BuyBloodPak = 0, BuyBulletPak = 1, LevelFinished = 2, KillEnemy = 3, PickCoin = 4, PickBloodPak = 5,
        PickBulletPak = 6, Respawn = 7, UseBloodPak = 8, UseBulletPak = 9, GameOver = 10;

    /// <summary>The record a new game starts with (onLoadSingleGameResult: level 1, the difficulty, 5 respawns).</summary>
    public const int StartLevel = 1, StartRespawns = 5, LastLevel = 4;
    /// <summary>Total points one cash gift box costs (onSingleModeCashGiftboxResult subtracts 300).</summary>
    public const int CashGiftboxCost = 300;

    public static void NewRecord(SingleModeState s, int difficulty)
        => s.Record = new SingleModeRecordState { Level = StartLevel, Difficulty = difficulty, RespawnLimit = StartRespawns };

    /// <summary>Apply one action; <paramref name="takePoints"/> grants up to n points under the daily cap and returns
    /// the points granted. Returns true when a stored field moved (the caller saves only then): false for PickCoin,
    /// unknown actions, any action without a record (GameOver clearing an existing record is a change) and kills
    /// that grant nothing.</summary>
    public static bool Apply(SingleModeState s, int action, int value, Func<int, int> takePoints)
    {
        var r = s.Record;
        if (action == GameOver) { s.Record = null; return r != null; }
        if (r == null) return false;
        var before = Fields(s, r);
        switch (action)
        {
            case BuyBloodPak or PickBloodPak: r.BloodPakNum++; break;
            case BuyBulletPak or PickBulletPak: r.BulletPakNum++; break;
            case UseBloodPak: r.BloodPakNum--; break;
            case UseBulletPak: r.BulletPakNum--; break;
            case Respawn: r.RespawnLimit--; break;
            case LevelFinished:
            {
                int pts = takePoints(Math.Max(0, (5 * r.Level + 10) * r.Difficulty));
                r.Point += pts;
                s.TotalPoint = Sat(s.TotalPoint, pts);
                if (r.Level is >= 1 and < LastLevel) r.Level++;
                else if (r.Level == LastLevel)
                {
                    s.PassDifficulty = Math.Max(s.PassDifficulty, r.Difficulty);
                    s.HighestScore = Math.Max(s.HighestScore, 5 * r.Point);
                    r.Level = 0;
                }
                break;
            }
            case KillEnemy:
            {
                r.Exp = Sat(r.Exp, r.Difficulty * Math.Max(value, 0));
                int pts = takePoints(Math.Max(value, 0));
                r.Point += pts;
                s.TotalPoint = Sat(s.TotalPoint, pts);
                break;
            }
        }
        return Fields(s, r) != before;
    }

    private static (int, int, int, int, int, int, int, int, int, int) Fields(SingleModeState s, SingleModeRecordState r)
        => (r.Level, r.Difficulty, r.Point, r.RespawnLimit, r.BloodPakNum, r.BulletPakNum, r.Exp, s.TotalPoint, s.PassDifficulty, s.HighestScore);

    private static int Sat(int a, int b) => (int)Math.Clamp((long)a + b, int.MinValue, int.MaxValue);
}

/// <summary>reqLoadSingleGame (utype 80, avatar_table.txt:68 <c>UINT8 useRecord, INT32 difficulty</c>) -> alias 39
/// onLoadSingleGameResult(200, useRecord, difficulty), unchanged from before; a new game (useRecord 0) also stores the
/// record the client creates.</summary>
public sealed class LoadSingleGameMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.ReqLoadSingleGame;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        byte useRecord = args.U8();
        int difficulty = args.I32();
        if (useRecord == 0) ctx.Mutate(a => { SingleModeRules.NewRecord(a.Online.Single, difficulty); return true; });
        var w = new KbeWriter(); w.I32(AvatarDef.SuccessCode); w.U8(useRecord); w.I32(difficulty);
        return new KbeMethodResult($"reqLoadSingleGame(useRecord={useRecord}, difficulty={difficulty}) -> onLoadSingleGameResult(200) [local scene]",
            new KbePush(AvatarDef.Method_onLoadSingleGameResult, w.ToArray()));
    }
}

/// <summary>notifySingleModeAction (utype 81, avatar_table.txt:69 <c>INT32 action, INT32 value</c>) -> ALWAYS alias 80
/// onSingleModeActionResult(200, action, value): the client applies medkits, bullets and respawns only on that reply
/// (without it the death screen soft-locks: device-seen). The same transition is mirrored on the stored state.</summary>
public sealed class SingleModeActionMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.NotifySingleModeAction;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int action = args.I32();
        int value = args.I32();
        int cap = ctx.Config.Const.SinglePointDailyLimit;
        ctx.Mutate(a =>
        {
            var o = a.Online;
            // Saved only when a field moved (no-op actions would rewrite and rotate the save file for nothing).
            return SingleModeRules.Apply(o.Single, action, value, want => o.Daily.TakeUpTo(DailyKeys.SinglePoints, want, cap, ctx.UnixNow));
        });
        var w = new KbeWriter(); w.I32(AvatarDef.SuccessCode); w.I32(action); w.I32(value);
        return new KbeMethodResult($"notifySingleModeAction(action={action}, value={value}) -> onSingleModeActionResult(200)",
            new KbePush(AvatarDef.Method_onSingleModeActionResult, w.ToArray()));
    }
}

/// <summary>reqSingleModeCashGiftbox (utype 82, avatar_table.txt:70, no arguments) -> alias 81
/// onSingleModeCashGiftboxResult(200) when the stored total points reach 300 (then -300; the gift box itself is a pinned
/// KBE property), else -1 (the client shows its popup).</summary>
public sealed class SingleModeCashGiftboxMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.ReqSingleModeCashGiftbox;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        bool ok = false;
        ctx.Mutate(a =>
        {
            var s = a.Online.Single;
            if (s.TotalPoint < SingleModeRules.CashGiftboxCost) return false;
            s.TotalPoint -= SingleModeRules.CashGiftboxCost;
            return ok = true;
        });
        var w = new KbeWriter(); w.I32(ok ? AvatarDef.SuccessCode : -1);
        return new KbeMethodResult($"reqSingleModeCashGiftbox -> {(ok ? "200" : "-1 (fewer than 300 points)")}",
            new KbePush(AvatarDef.Method_onSingleModeCashGiftboxResult, w.ToArray()));
    }
}

/// <summary>reqCancelMatch (utype 95, avatar_table.txt:75) -> alias 20 onCancelMatchResult(200): closes the spinner.</summary>
public sealed class CancelMatchMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.ReqCancelMatch;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        var w = new KbeWriter(); w.I32(AvatarDef.SuccessCode);
        return new KbeMethodResult("reqCancelMatch -> onCancelMatchResult(200)", new KbePush(AvatarDef.Method_onCancelMatchResult, w.ToArray()));
    }
}

/// <summary>reqMatch (utype 91, avatar_table.txt:74; ranked matchmaking, unreachable without a battle season) -> alias 64
/// onReqMatchResult(-1, 0): the spinner closes, no match starts.</summary>
public sealed class ReqMatchMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.ReqMatch;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        var w = new KbeWriter(); w.I32(-1); w.U64(0);
        return new KbeMethodResult("reqMatch -> onReqMatchResult(-1) (no online matchmaking)", new KbePush(AvatarDef.Method_onReqMatchResult, w.ToArray()));
    }
}

/// <summary>reqCompetitionResult (utype 51, avatar_table.txt:53 <c>BLOB CompetitionResult</c>, custom mode 11 only) ->
/// alias 22 onCompetitionResult(200, rating, coins, exp, flag 0) with the same rating and rewards CompetitionResultRequest
/// gets (ResultCodec); the match joins the local history once.</summary>
public sealed class CustomModeResultMethod : IKbeMethodHandler
{
    public ushort Utype => AvatarDef.Req.CompetitionResult;

    public KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        var blob = args.Blob();
        var wrap = new ProtoWriter();
        wrap.LenField(1, blob);                                   // CompetitionResultRequest{1 result}
        var r = ResultCodec.ParseRequest(wrap.ToArray());
        bool recorded = r is { } rec && MatchHistory.Record(ctx.Store, ctx.AccountId, rec);
        var w = new KbeWriter();
        w.I32(AvatarDef.SuccessCode);
        w.I32((int)(r is { IsWin: true } ? ResultCodec.RatingS : ResultCodec.RatingC));
        w.I32(r is { } m ? (int)ResultCodec.Coins(m) : 0);
        w.I32(r is { } m2 ? (int)ResultCodec.Exp(m2) : 0);
        w.U8(0);                                                  // flag 0: no double-reward card, no daily key 12
        return new KbeMethodResult($"reqCompetitionResult(custom) -> onCompetitionResult(200){(recorded ? " history+1" : "")}",
            new KbePush(AvatarDef.Method_onCompetitionResult, w.ToArray()));
    }
}

/// <summary>AvatarData 12 singleData = SingleModeData{1 highestScore, 2 totalPoint, 3 passDifficulty, 4 record
/// SingleModeRecord{1 level .. 7 exp}}, only when anything is set (int32 fields, negatives sign-extended).</summary>
public sealed class SingleModeContributor : IAvatarDataContributor
{
    public const int FSingleData = 12;

    public void Contribute(LocalAccount a, AvatarDataParts parts)
    {
        var s = a.Online.Single;
        if (s.HighestScore == 0 && s.TotalPoint == 0 && s.PassDifficulty == 0 && s.Record == null) return;
        var w = new ProtoWriter();
        w.OptInt32(1, s.HighestScore);
        w.OptInt32(2, s.TotalPoint);
        w.OptInt32(3, s.PassDifficulty);
        if (s.Record is { } r)
        {
            var m = new ProtoWriter();
            m.OptInt32(1, r.Level);
            m.OptInt32(2, r.Difficulty);
            m.OptInt32(3, r.Point);
            m.OptInt32(4, r.RespawnLimit);
            m.OptInt32(5, r.BloodPakNum);
            m.OptInt32(6, r.BulletPakNum);
            m.OptInt32(7, r.Exp);
            w.LenField(4, m.ToArray());
        }
        parts.Top.Len(FSingleData, w.ToArray());
    }
}
