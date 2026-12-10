using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Mail;
using Cnr.Services.Online.Rewards;

namespace Cnr.Services.Online.Guild;

/// <summary>Guild base-method utypes (avatar_table.txt "## base methods", lines 26-37).</summary>
public static class GuildUtypes
{
    public const ushort CreateGuild = 10;            // reqCreateGuild UNICODE,UNICODE (line 26)
    public const ushort QuitGuild = 15;              // reqQuitGuild (27)
    public const ushort KickGuild = 17;              // reqKickGuild UINT64 (28)
    public const ushort AppointGuildAvatar = 19;     // reqAppointGuildAvatar UINT64,INT32 (29)
    public const ushort DisbandGuild = 21;           // reqDisbandGuild UINT8 (30)
    public const ushort UpdateDeclaration = 23;      // reqUpdateGuildDeclaration UNICODE (31)
    public const ushort UpdateBulletin = 24;         // reqUpdateGuildBulletin UNICODE (32)
    public const ushort UpgradeGuild = 25;           // reqUpgradeGuild (33)
    public const ushort AddGuildFunds = 27;          // reqAddGuildFunds INT32,INT32 (34)
    public const ushort GuildSignIn = 31;            // reqGuildSignIn (36)
    public const ushort BuyGuildItem = 33;           // reqBuyGuildItem UINT32 (37)
}

/// <summary>Base class: the guild method handlers mutate under the store lock and return their pushes in send order.
/// The client never edits its own GuildData from a reply: every state change is followed by the matching alias 79
/// GuildNotify (onl_guild_social §0). Expected; to be confirmed on a device.</summary>
public abstract class GuildMethod : IKbeMethodHandler
{
    public abstract ushort Utype { get; }
    public abstract KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args);

    /// <summary>Run <paramref name="change"/> (returns the pushes and the log line, or null for "no change") under the
    /// lock; a null result yields <paramref name="refusal"/>.</summary>
    protected static KbeMethodResult Run(KbeMethodCtx ctx, Func<LocalAccount, (List<KbePush> Pushes, string Log)?> change, Func<KbeMethodResult> refusal)
    {
        (List<KbePush> Pushes, string Log)? res = null;
        ctx.Mutate(a => { res = change(a); return res != null; });
        return res is { } r ? new KbeMethodResult(r.Log, [.. r.Pushes]) : refusal();
    }
}

/// <summary>reqCreateGuild(name, declaration) -&gt; alias 29 (200, GUILD_INFOS, lastLeft) + alias 35 [self captain], THEN
/// alias 24 (200) (the client uploads the icon only when the guild already exists at alias 24), plus the "guild created"
/// mail notify. -102 blank / over 24 characters, -103 an NPC guild's name, -115 within an hour of a normal quit, -1
/// already in a guild.</summary>
public sealed class CreateGuildMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.CreateGuild;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        string name = args.Unicode(), decl = args.Unicode();
        int code = GuildRules.Failed;
        return Run(ctx, a =>
        {
            ulong now = ctx.UnixNow;
            if (a.Online.Guild != null) { code = GuildRules.Failed; return null; }
            if (GuildRules.BadName(name)) { code = GuildRules.NameLengthLimit; return null; }
            if (GuildRules.IsNpcName(name)) { code = GuildRules.NameExist; return null; }
            if (a.Online.LastLeftGuildTime != 0 && now < a.Online.LastLeftGuildTime + GuildRules.RejoinPunishment) { code = GuildRules.LeftPunishment; return null; }
            var g = GuildOps.Create(a, name, decl, now);
            var pushes = GuildCodec.EnterPushes(a, g);
            pushes.Add(GuildCodec.Ints(AvatarDef.Method_onCreateGuildResult, GuildRules.Ok));
            pushes.AddRange(MailBox.NotifyPushes(1));
            return (pushes, $"reqCreateGuild(\"{g.Name}\") -> created guild {g.GuildId:x}, onCreateGuildResult(200)");
        }, () => new KbeMethodResult($"reqCreateGuild -> onCreateGuildResult({code})", GuildCodec.Ints(AvatarDef.Method_onCreateGuildResult, code)));
    }
}

/// <summary>reqQuitGuild() -&gt; alias 47 (200, 0 normal); an own guild is dissolved with it; the 1 h rejoin punishment
/// starts (lastLeftGuildTime = now). Not in a guild: (-1, 0).</summary>
public sealed class QuitGuildMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.QuitGuild;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args) => Run(ctx, a =>
    {
        if (a.Online.Guild == null) return null;
        var name = a.Online.Guild.Name;
        GuildOps.Leave(a, normalQuit: true, ctx.UnixNow);
        return ([GuildCodec.Ints(AvatarDef.Method_onQuitGuildResult, GuildRules.Ok, GuildRules.QuitNormal)], $"reqQuitGuild -> left \"{name}\", onQuitGuildResult(200, 0)");
    }, () => new KbeMethodResult("reqQuitGuild -> not in a guild, onQuitGuildResult(-1)", GuildCodec.Ints(AvatarDef.Method_onQuitGuildResult, GuildRules.Failed, GuildRules.QuitNormal)));
}

/// <summary>reqKickGuild(id) -&gt; alias 38 (200, id) + guildMemberQuitted + guildBaseInfoChanged, for a member the player
/// outranks (captain over vice / member, vice over member); else (-1, id).</summary>
public sealed class KickGuildMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.KickGuild;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        ulong id = args.U64();
        return Run(ctx, a =>
        {
            var g = a.Online.Guild;
            int rank = GuildRules.Rank(a);
            var target = g?.Members.FirstOrDefault(m => m.AvatarId == id);
            if (g == null || target == null || id == a.AvatarId || rank is not (GuildRules.Captain or GuildRules.Vice) || target.Type <= rank) return null;
            g.Members.Remove(target);
            GuildRules.AddLog(g, GuildRules.LogQuit, a.AvatarId, id, ctx.UnixNow);
            var pushes = new List<KbePush> { KickArgs(GuildRules.Ok, id) };
            pushes.AddRange(GuildCodec.Pushes(GuildCodec.MemberQuitted(g.GuildId, id), GuildCodec.BaseInfoChanged(g)));
            return (pushes, $"reqKickGuild({id}) -> kicked, onKickGuildResult(200)");
        }, () => new KbeMethodResult($"reqKickGuild({id}) -> onKickGuildResult(-1)", KickArgs(GuildRules.Failed, id)));
    }

    private static KbePush KickArgs(int result, ulong id)
    {
        var w = new KbeWriter();
        w.I32(result);
        w.U64(id);
        return new KbePush(AvatarDef.Method_onKickGuildResult, w.ToArray());
    }
}

/// <summary>reqAppointGuildAvatar(id, type) (captain only) -&gt; alias 7 (200) + guildPositionChanged; vice captains are
/// capped at ceil(level / 2) (-109); type 0 transfers the captaincy (the player takes the target's old position).</summary>
public sealed class AppointGuildAvatarMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.AppointGuildAvatar;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        ulong id = args.U64();
        int type = args.I32();
        int code = GuildRules.Failed;
        return Run(ctx, a =>
        {
            var g = a.Online.Guild;
            var self = GuildRules.Self(a);
            var target = g?.Members.FirstOrDefault(m => m.AvatarId == id);
            if (g == null || self == null || target == null || self.Type != GuildRules.Captain || id == a.AvatarId
                || type is not (GuildRules.Captain or GuildRules.Vice or GuildRules.Member)) return null;
            if (type == GuildRules.Vice && target.Type != GuildRules.Vice && g.Members.Count(m => m.Type == GuildRules.Vice) >= GuildRules.ViceCap(g.Level))
            {
                code = GuildRules.ViceLimit;
                return null;
            }
            var notifies = new List<byte[]>();
            if (type == GuildRules.Captain)
            {
                self.Type = target.Type;
                notifies.Add(GuildCodec.PositionChanged(g.GuildId, a.AvatarId, self.Type));
            }
            target.Type = type;
            notifies.Insert(0, GuildCodec.PositionChanged(g.GuildId, id, type));
            GuildRules.AddLog(g, GuildRules.LogAppoint, a.AvatarId, id, ctx.UnixNow, type);
            var pushes = new List<KbePush> { GuildCodec.Ints(AvatarDef.Method_onAppointGuildAvatarResult, GuildRules.Ok) };
            pushes.AddRange(GuildCodec.Pushes([.. notifies]));
            return (pushes, $"reqAppointGuildAvatar({id}, {type}) -> onAppointGuildAvatarResult(200)");
        }, () => new KbeMethodResult($"reqAppointGuildAvatar({id}, {type}) -> onAppointGuildAvatarResult({code})", GuildCodec.Ints(AvatarDef.Method_onAppointGuildAvatarResult, code)));
    }
}

/// <summary>reqDisbandGuild(flag) (captain only) -&gt; alias 27 (200, flag) then alias 47 (200, 2 disband: no rejoin
/// punishment). Immediate instead of the real WaitForDisband timer (INFERRED). Otherwise alias 27 (-1, flag).</summary>
public sealed class DisbandGuildMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.DisbandGuild;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        byte flag = args.U8();
        return Run(ctx, a =>
        {
            if (GuildRules.Rank(a) != GuildRules.Captain) return null;
            var name = a.Online.Guild!.Name;
            GuildOps.Leave(a, normalQuit: false, ctx.UnixNow);
            return ([Disband(GuildRules.Ok, flag), GuildCodec.Ints(AvatarDef.Method_onQuitGuildResult, GuildRules.Ok, GuildRules.QuitDisband)],
                $"reqDisbandGuild({flag}) -> \"{name}\" disbanded, onDisbandGuildResult(200) + onQuitGuildResult(200, 2)");
        }, () => new KbeMethodResult($"reqDisbandGuild({flag}) -> onDisbandGuildResult(-1)", Disband(GuildRules.Failed, flag)));
    }

    private static KbePush Disband(int result, byte flag)
    {
        var w = new KbeWriter();
        w.I32(result);
        w.U8(flag);
        return new KbePush(AvatarDef.Method_onDisbandGuildResult, w.ToArray());
    }
}

/// <summary>reqUpdateGuildDeclaration / reqUpdateGuildBulletin(text): no reply method exists; the text changes only through
/// guildDeclarationChanged / guildBulletinChanged (captain or vice; 256 bytes kept).</summary>
public sealed class UpdateGuildTextMethod(bool bulletin) : GuildMethod
{
    public override ushort Utype => bulletin ? GuildUtypes.UpdateBulletin : GuildUtypes.UpdateDeclaration;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        string text = GuildRules.Clamp(args.Unicode(), GuildRules.TextMaxBytes);
        string what = bulletin ? "reqUpdateGuildBulletin" : "reqUpdateGuildDeclaration";
        return Run(ctx, a =>
        {
            var g = a.Online.Guild;
            if (g == null || !GuildRules.CanManage(a)) return null;
            if (bulletin) g.Bulletin = text; else g.Declaration = text;
            return (GuildCodec.Pushes(bulletin ? GuildCodec.BulletinChanged(g) : GuildCodec.DeclarationChanged(g)), $"{what}(len={text.Length}) -> stored, notified");
        }, () => new KbeMethodResult($"{what} -> ignored (not a captain / vice captain)"));
    }
}

/// <summary>reqUpgradeGuild() -&gt; alias 96 (200, new level) + guildBaseInfoChanged when the guild activity and funds reach
/// the GuildUtil tables (the funds are spent; INFERRED) and a level-up mail; else (-112, level).</summary>
public sealed class UpgradeGuildMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.UpgradeGuild;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int level = 0;
        return Run(ctx, a =>
        {
            var g = a.Online.Guild;
            level = g?.Level ?? 0;
            if (g == null || !GuildRules.CanManage(a) || g.Level >= GuildRules.MaxLevel) return null;
            int i = g.Level - 1;
            if (g.Atp < GuildRules.UpgradeAtp[i] || g.Funds < GuildRules.UpgradeFunds[i]) return null;
            g.Funds -= GuildRules.UpgradeFunds[i];
            g.Level++;
            level = g.Level;
            ulong now = ctx.UnixNow;
            GuildRules.AddLog(g, GuildRules.LogLevelUp, a.AvatarId, a.AvatarId, now, g.Level);
            MailBox.Add(a.Online.Mail, "Guild level up", $"Your guild \"{g.Name}\" reached level {g.Level}.", null, now);
            var pushes = new List<KbePush> { GuildCodec.Ints(AvatarDef.Method_onUpgradeGuildResult, GuildRules.Ok, g.Level) };
            pushes.AddRange(GuildCodec.Pushes(GuildCodec.BaseInfoChanged(g)));
            pushes.AddRange(MailBox.NotifyPushes(1));
            return (pushes, $"reqUpgradeGuild -> level {g.Level}, onUpgradeGuildResult(200)");
        }, () => new KbeMethodResult($"reqUpgradeGuild -> onUpgradeGuildResult(-112, {level})", GuildCodec.Ints(AvatarDef.Method_onUpgradeGuildResult, GuildRules.UpgradeNotSatisfied, level)));
    }
}

/// <summary>reqAddGuildFunds(coins, gems) -&gt; alias 6 (200, coins, gems) + guildBaseInfoChanged; funds += coins + 100 x
/// gems (the player's currencies are pinned: nothing is deducted). Not in a guild / negative amounts: (-1, coins, gems).</summary>
public sealed class AddGuildFundsMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.AddGuildFunds;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        int coins = args.I32(), gems = args.I32();
        return Run(ctx, a =>
        {
            var g = a.Online.Guild;
            if (g == null || coins < 0 || gems < 0 || (coins == 0 && gems == 0)) return null;
            g.Funds = (int)Math.Min((long)g.Funds + coins + (long)gems * GuildRules.FundsPerGem, int.MaxValue);
            var pushes = new List<KbePush> { GuildCodec.Ints(AvatarDef.Method_onAddGuildFundsResult, GuildRules.Ok, coins, gems) };
            pushes.AddRange(GuildCodec.Pushes(GuildCodec.BaseInfoChanged(g)));
            return (pushes, $"reqAddGuildFunds({coins}, {gems}) -> funds {g.Funds}, onAddGuildFundsResult(200)");
        }, () => new KbeMethodResult($"reqAddGuildFunds({coins}, {gems}) -> onAddGuildFundsResult(-1)", GuildCodec.Ints(AvatarDef.Method_onAddGuildFundsResult, GuildRules.Failed, coins, gems)));
    }
}

/// <summary>reqGuildSignIn() -&gt; alias 37 (200) + guildBaseInfoChanged once per UTC day (daily key 1, cap from the const
/// table): member and guild activity +10, funds +50. Again the same day / not in a guild: -1.</summary>
public sealed class GuildSignInMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.GuildSignIn;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args) => Run(ctx, a =>
    {
        var g = a.Online.Guild;
        var self = GuildRules.Self(a);
        if (g == null || self == null) return null;
        if (a.Online.Daily.TakeUpTo(DailyKeys.GuildSignIn, 1, ctx.Config.Const.GuildDailySignLimit, ctx.UnixNow) == 0) return null;
        self.Atp += GuildRules.SignInAtp;
        g.Atp += GuildRules.SignInAtp;
        g.Funds += GuildRules.SignInFunds;
        var pushes = new List<KbePush> { GuildCodec.Ints(AvatarDef.Method_onGuildSignInResult, GuildRules.Ok) };
        pushes.AddRange(GuildCodec.Pushes(GuildCodec.BaseInfoChanged(g)));
        return (pushes, $"reqGuildSignIn -> signed in (atp {g.Atp}, funds {g.Funds}), onGuildSignInResult(200)");
    }, () => new KbeMethodResult("reqGuildSignIn -> onGuildSignInResult(-1) (already today / no guild)", GuildCodec.Ints(AvatarDef.Method_onGuildSignInResult, GuildRules.Failed)));
}

/// <summary>reqBuyGuildItem(id) -&gt; alias 11 (200, id, RewardList = the client's guild_store row), applied by the reward
/// engine before the reply (the client applies the blob itself: no alias 1). Refused (-1, id, empty) without a guild, for
/// an unknown id, below the row's guild level or the player's member activity, or for item 1 a second time the same day
/// (daily key 10). Guild coins are pinned: nothing is deducted.</summary>
public sealed class BuyGuildItemMethod : GuildMethod
{
    public override ushort Utype => GuildUtypes.BuyGuildItem;

    public override KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args)
    {
        uint id = args.U32();
        string why = "no guild";
        return Run(ctx, a =>
        {
            var g = a.Online.Guild;
            var self = GuildRules.Self(a);
            if (g == null || self == null) return null;
            if (!ctx.Config.GuildStore.TryGetValue(id, out var row) || row.Rewards.Count == 0) { why = "unknown item"; return null; }
            if (g.Level < row.GuildLevel || self.Atp < row.Atp) { why = $"needs guild level {row.GuildLevel} / activity {row.Atp}"; return null; }
            if (id == GuildRules.DailyStoreItem && a.Online.Daily.TakeUpTo(DailyKeys.GuildStoreItem1, 1, 1, ctx.UnixNow) == 0) { why = "once a day"; return null; }
            var res = RewardEngine.Apply(a, row.Rewards, RewardSource.ClientApplies, ctx.Clock.Now, ctx.Config);
            var pushes = new List<KbePush>(res.Before) { Result(GuildRules.Ok, id, res.Granted) };
            pushes.AddRange(res.After);
            return (pushes, $"reqBuyGuildItem({id}) -> onBuyGuildItemResult(200) rewards [{string.Join(" ", res.Granted)}]");
        }, () => new KbeMethodResult($"reqBuyGuildItem({id}) -> onBuyGuildItemResult(-1) ({why})", Result(GuildRules.Failed, id, [])));
    }

    private static KbePush Result(int result, uint id, IEnumerable<Reward> rewards)
    {
        var w = new KbeWriter();
        w.I32(result);
        w.U32(id);
        w.Blob(RewardList.Encode(rewards));
        return new KbePush(AvatarDef.Res.BuyGuildItemResult, w.ToArray());
    }
}
