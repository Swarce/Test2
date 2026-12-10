using Cnr.Core;
using Cnr.Services.Account;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Config;

namespace Cnr.Services.Online.Common;

/// <summary>
/// One Avatar base method (Base::onRemoteMethodCall 301) the online wave answers: guild 10-31, single mode 81/82,
/// equip 48/50, 51, 53, 95, upgrades 70/99/101/108. The utype comes from avatar_table.txt ("## base methods"), never
/// guessed. The args reader is positioned after the utype.
/// </summary>
public interface IKbeMethodHandler
{
    ushort Utype { get; }
    KbeMethodResult Handle(KbeMethodCtx ctx, KbeReader args);
}

/// <summary>The context of one base-method call (same services as <see cref="CommonCtx"/>).</summary>
public sealed record KbeMethodCtx(ulong AccountId, int EntityId, AccountStore Store, IClock Clock, GameConfig Config, OnlineSettings Settings)
{
    public ulong UnixNow => Periods.Unix(Clock.Now);

    /// <summary>As <see cref="CommonCtx.Mutate"/>.</summary>
    public bool Mutate(Func<LocalAccount, bool> change)
    {
        var now = Clock.Now;
        var settings = Settings;
        return Store.MutateIf(AccountId, a => OnlineMigration.Run(a, now, settings) | change(a));
    }
}

/// <summary>The pushes a base method produces, in send order (the reply alias first, then notifies), and a log line.
/// An empty list is a fire-and-forget method (no reply exists).</summary>
public sealed class KbeMethodResult
{
    public List<KbePush> Pushes { get; set; } = [];
    public string Log { get; set; } = "";

    public KbeMethodResult() { }
    public KbeMethodResult(string log, params KbePush[] pushes) { Log = log; Pushes = [.. pushes]; }
}

/// <summary>utype -> handler, built from <see cref="OnlineHandlers.KbeMethods"/>. The listener's base-method switch
/// falls through to it before its log-and-ignore default.</summary>
public sealed class KbeMethodRegistry
{
    private readonly Dictionary<ushort, IKbeMethodHandler> _byUtype = new();

    public KbeMethodRegistry(IEnumerable<IKbeMethodHandler> handlers)
    {
        foreach (var h in handlers)
            if (!_byUtype.TryAdd(h.Utype, h)) Log.Warn("online", $"base method utype {h.Utype} claimed twice; keeping {_byUtype[h.Utype].GetType().Name}");
    }

    public bool Handles(ushort utype) => _byUtype.ContainsKey(utype);

    public KbeMethodResult? Handle(KbeMethodCtx ctx, ushort utype, KbeReader args)
        => _byUtype.TryGetValue(utype, out var h) ? h.Handle(ctx, args) : null;
}
