namespace Cnr.Core;

/// <summary>
/// The live game (KBEngine baseapp) connections, by account, so a service other than the KBE listener can push one
/// server-&gt;client message to a player who is in the world (for example a property change after an /api call).
/// The implementation frames the message (uint16 id, uint16 length, payload) and writes it under that connection's
/// send lock, so it never interleaves with the listener's own replies.
/// </summary>
public interface IKbeSessions
{
    /// <summary>
    /// Send one message on the account's live connection. Returns false, having sent nothing, when the account has
    /// no live connection; also false when the write fails (the connection is closing). Never throws for those.
    /// </summary>
    Task<bool> TrySend(ulong accountId, ushort msgId, byte[] payload);
}
