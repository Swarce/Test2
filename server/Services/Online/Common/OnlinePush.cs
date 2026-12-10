using Cnr.Core;
using Cnr.Services.Kbe;

namespace Cnr.Services.Online.Common;

/// <summary>
/// Pushes from outside the KBE read loop (an /api handler, a timer): each <see cref="KbePush"/> goes out as
/// Client_onRemoteMethodCall(506) on the account's live connection through <see cref="IKbeSessions"/> (the
/// ProfileApiHandlers.Push pattern). When the player is not in the world nothing is sent: the state is emitted at the
/// next login instead.
/// </summary>
public static class OnlinePush
{
    /// <summary>Send <paramref name="pushes"/> in order; false (stopping there) when the account has no live connection
    /// or a write fails.</summary>
    public static async Task<bool> TrySend(IKbeSessions sessions, ulong accountId, IEnumerable<KbePush> pushes)
    {
        foreach (var p in pushes)
        {
            var frame = KbeMsg.RemoteMethodCall(Kbe.KbeListener.AvatarEid, AvatarDef.UseMethodAlias, p.Alias, p.Args);
            if (!await sessions.TrySend(accountId, KbeMsg.Client_onRemoteMethodCall, frame)) return false;
        }
        return true;
    }
}
