using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Common;

/// <summary>
/// One CommonRequest kind family (reqCommonRequest, utype 126). <see cref="Kinds"/> are the CommonRequest.Method strings
/// (the request class names, e.g. "SkipAdsRequest"). <see cref="Handle"/> is synchronous and pure over the store: parse,
/// mutate under the lock (<see cref="CommonCtx.Mutate"/>), build the reply and its pushes. Returning null means "not
/// answered" (the listener logs and drops it, as before); handlers return a refusal reply instead whenever the kind
/// has a spinner and a refusal shape exists ("never block the game").
/// </summary>
public interface ICommonHandler
{
    IEnumerable<string> Kinds { get; }
    CommonReply? Handle(CommonCtx ctx, string kind, byte[] body);
}

/// <summary>What a CommonRequest handler gets: the account, the store, the clock, the game config and the settings.</summary>
public sealed record CommonCtx(ulong AccountId, AccountStore Store, IClock Clock, GameConfig Config, OnlineSettings Settings)
{
    public DateTimeOffset Now => Clock.Now;
    public ulong UnixNow => Periods.Unix(Clock.Now);

    /// <summary>Run <paramref name="change"/> on the live account under the store lock, after bringing its online state to
    /// the current schema; persisted when it returns true. Returns false only for an unknown account.</summary>
    public bool Mutate(Func<LocalAccount, bool> change)
    {
        var now = Clock.Now;
        var settings = Settings;
        return Store.MutateIf(AccountId, a => OnlineMigration.Run(a, now, settings) | change(a));
    }

    /// <summary>A snapshot of the account (null when unknown).</summary>
    public LocalAccount? Account => Store.Get(AccountId);
}

/// <summary>
/// The answer to one CommonRequest: <c>CommonResponse{1 CallId, 2 ErrorCode, 3 Any{1 TypeUrl, 2 Value}}</c>, plus the
/// pushes the listener sends Before the response (e.g. AddFishingRodsNotice, alias 1 for emote packs, alias 26 on a
/// day rollover) and After it (props / onPropsChanged / task and guild notifies), in list order.
/// </summary>
public sealed class CommonReply
{
    /// <summary>Full type_url of the response message (package kbe.client unless the kind says otherwise).</summary>
    public string TypeUrl { get; set; } = "";
    /// <summary>Serialized response message.</summary>
    public byte[] Value { get; set; } = [];
    /// <summary>CommonResponse.ErrorCode: 1 = Success (the transport accepted the request). Only a few kinds answer
    /// another value (e.g. SetGuildBattleTeamMatch refused with 2).</summary>
    public int ErrorCode { get; set; } = 1;
    public List<KbePush> Before { get; set; } = [];
    public List<KbePush> After { get; set; } = [];
    /// <summary>One info line for the log (the listener prefixes the kind and call id).</summary>
    public string Log { get; set; } = "";

    public CommonReply() { }
    public CommonReply(string typeUrl, byte[] value, string log = "") { TypeUrl = typeUrl; Value = value; Log = log; }

    /// <summary>The onCommonResponse BLOB (a CommonResponse message) for <paramref name="callId"/>.</summary>
    public byte[] Envelope(ulong callId) => CommonCodec.Envelope(callId, ErrorCode, TypeUrl, Value);
}

/// <summary>One Avatar client method push by alias (avatar_table.txt "## client methods"): the raw KBE arguments.</summary>
public sealed record KbePush(byte Alias, byte[] Args)
{
    public override string ToString() => $"alias {Alias} ({Args.Length} B)";
}

/// <summary>
/// CommonRequest kind -> handler. Built once from <see cref="OnlineHandlers.Common"/>; a kind claimed by two feature
/// handlers is a programming error (the first registration wins and the conflict is logged, so the server still
/// starts). The fallback handlers (the <see cref="RefusalTable"/>) answer only kinds no feature handler claims, so a
/// feature step that implements a refused kind needs no edit to the table.
/// </summary>
public sealed class CommonRegistry
{
    private readonly Dictionary<string, ICommonHandler> _byKind = new(StringComparer.Ordinal);

    public CommonRegistry(IEnumerable<ICommonHandler> handlers, IEnumerable<ICommonHandler>? fallbacks = null)
    {
        foreach (var h in handlers)
            foreach (var k in h.Kinds)
                if (!_byKind.TryAdd(k, h)) Log.Warn("online", $"CommonRequest kind {k} claimed twice; keeping {_byKind[k].GetType().Name}");
        foreach (var h in fallbacks ?? [])
            foreach (var k in h.Kinds)
                _byKind.TryAdd(k, h);
    }

    /// <summary>The registry of this build: every feature handler, then the refusal table as fallback.</summary>
    public static CommonRegistry Default() => new(OnlineHandlers.Common, [new RefusalTable()]);

    public bool Handles(string kind) => _byKind.ContainsKey(kind);
    public IReadOnlyCollection<string> Kinds => _byKind.Keys;

    /// <summary>The handler answering <paramref name="kind"/> (null when none).</summary>
    public ICommonHandler? HandlerOf(string kind) => _byKind.GetValueOrDefault(kind);

    /// <summary>Route <paramref name="kind"/>; null when no handler claims it (or the handler declined).</summary>
    public CommonReply? Handle(CommonCtx ctx, string kind, byte[] body)
        => _byKind.TryGetValue(kind, out var h) ? h.Handle(ctx, kind, body) : null;
}
