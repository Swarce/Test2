namespace Cnr.Official.Kbe;

/// <summary>A server-to-client frame the tool cannot frame or that breaks a rule (unknown id, over the cap,
/// malformed body). The run ends with KBE_PROTOCOL.</summary>
public sealed class KbeProtocolError(string message) : Exception(message);

/// <summary>One server-to-client message: id and body (the body excludes the id and the length field).</summary>
public sealed record KbeFrame(ushort Id, byte[] Body)
{
    public string Name => KbeFrames.Name(Id);
}

/// <summary>
/// The server-to-client message table of this client build (V, the live <c>KBEngine.Messages.clientMessages</c>
/// dump, guest_kbe §1.3: 63 entries; ids and lengths only, protocol metadata of the same kind as the server's
/// <c>KbeProtocol.cs</c>, not game content). <c>-1</c> = variable (u16 length; 0xFFFF then a u32 extended length),
/// <c>0</c> = the bare 2-byte id, <c>n</c> = a fixed n-byte body. An id that is not in the table cannot be framed:
/// the reader stops with <see cref="KbeProtocolError"/>, as the client's own reader throws.
/// </summary>
public static class KbeFrames
{
    // the ids the guest client reads by name (server -> client; V)
    public const ushort OnAppActiveTickCB = 47, OnRemoteMethodCallOptimized = 9, OnLoginSuccessfully = 502,
        OnLoginFailed = 503, OnCreatedProxies = 504, OnLoginBaseappFailed = 505, OnRemoteMethodCall = 506,
        OnKicked = 517, OnHelloCB = 521, OnScriptVersionNotMatch = 522, OnVersionNotMatch = 523;

    public static readonly IReadOnlyDictionary<ushort, short> Length = BuildTable();

    private static Dictionary<ushort, short> BuildTable()
    {
        var t = new Dictionary<ushort, short>
        {
            [7] = 2, [8] = -1, [9] = -1, [10] = -1, [11] = -1, [12] = 12, [13] = -1, [14] = 8,
            [39] = -1, [40] = -1, [41] = -1, [42] = -1, [43] = 2, [44] = 2, [45] = 2, [46] = -1, [47] = 0,
            [501] = -1, [502] = -1, [503] = -1, [504] = -1, [505] = 2, [506] = -1, [507] = -1, [508] = 4,
            [509] = -1, [510] = 4, [511] = -1, [512] = 4, [514] = -1, [515] = -1, [516] = 2, [517] = 2,
            [518] = -1, [519] = -1, [521] = -1, [522] = -1, [523] = -1, [524] = 5,
        };
        for (ushort id = 15; id <= 38; id++) t[id] = -1; // onUpdateData, onUpdateData_ypr ... _xyz_r (24 ids)
        return t;
    }

    private static readonly Dictionary<ushort, string> Names = new()
    {
        [7] = "onReloginBaseappFailed", [8] = "onEntityLeaveWorldOptimized", [9] = "onRemoteMethodCallOptimized",
        [10] = "onUpdatePropertysOptimized", [11] = "onSetEntityPosAndDir", [12] = "onUpdateBasePos", [13] = "onUpdateBaseDir",
        [14] = "onUpdateBasePosXZ", [39] = "onImportServerErrorsDescr", [40] = "initSpaceData", [41] = "setSpaceData",
        [42] = "delSpaceData", [46] = "onReloginBaseappSuccessfully", [47] = "onAppActiveTickCB",
        [501] = "onCreateAccountResult", [502] = "onLoginSuccessfully", [503] = "onLoginFailed", [504] = "onCreatedProxies",
        [505] = "onLoginBaseappFailed", [506] = "onRemoteMethodCall", [507] = "onEntityEnterWorld", [508] = "onEntityLeaveWorld",
        [509] = "onEntityEnterSpace", [510] = "onEntityLeaveSpace", [511] = "onUpdatePropertys", [512] = "onEntityDestroyed",
        [514] = "onStreamDataStarted", [515] = "onStreamDataRecv", [516] = "onStreamDataCompleted", [517] = "onKicked",
        [518] = "onImportClientMessages", [519] = "onImportClientEntityDef", [521] = "onHelloCB",
        [522] = "onScriptVersionNotMatch", [523] = "onVersionNotMatch", [524] = "onControlEntity",
    };

    /// <summary>The message name for logs (43-45, account-maintenance callbacks the guest never triggers, are logged
    /// by number only).</summary>
    public static string Name(ushort id) => Names.TryGetValue(id, out var n) ? n
        : id is >= 15 and <= 38 ? "onUpdateData*" : Length.ContainsKey(id) ? "callback" : "unknown";
}

/// <summary>
/// Incremental server-to-client frame reader (V, MessageReader::process): partial reads and several frames in one
/// read are both fine. u16 id; then by the table: 0 -> done; n -> n bytes; -1 -> u16 length, where 0xFFFF means a u32
/// extended length follows. A frame over <paramref name="cap"/> bytes or an unknown id throws
/// <see cref="KbeProtocolError"/>. Only a single frame is capped: one read that completes a legal frame of up to
/// <paramref name="cap"/> bytes may also carry the first bytes of the next frames (the caller drains
/// <see cref="TryRead"/> after every <see cref="Append"/> of at most <see cref="ReadChunk"/> bytes).
/// </summary>
public sealed class KbeFrameReader(int cap = Guest.GuestConstants.KbeFrameCap)
{
    /// <summary>The most bytes one <see cref="Append"/> may add (the connection's read buffer size).</summary>
    public const int ReadChunk = 16384;

    /// <summary>The longest frame header: u16 id, u16 0xFFFF, u32 extended length.</summary>
    private const int MaxHeader = 8;

    private byte[] _buf = new byte[4096];
    private int _len;
    private long _skip;

    public int Buffered => _len;
    /// <summary>Body bytes of a discarded frame that are still to come (they are dropped as they arrive).</summary>
    public long Skipping => _skip;

    /// <summary>The most bytes ever buffered: one unfinished frame at the cap (header included) plus one read.</summary>
    private long Limit => (long)cap + MaxHeader + ReadChunk;

    public void Append(ReadOnlySpan<byte> data)
    {
        if (data.Length > ReadChunk) throw new ArgumentOutOfRangeException(nameof(data), $"at most {ReadChunk} bytes per append");
        if (_skip > 0)
        {
            int k = (int)Math.Min(_skip, data.Length);
            _skip -= k;
            data = data[k..];
            if (data.IsEmpty) return;
        }
        if (_len + data.Length > _buf.Length)
        {
            long need = (long)_len + data.Length;
            if (need > Limit) throw new KbeProtocolError($"more than {cap} bytes buffered without a complete frame");
            Array.Resize(ref _buf, (int)Math.Max(need, Math.Min((long)_buf.Length * 2, Limit)));
        }
        data.CopyTo(_buf.AsSpan(_len));
        _len += data.Length;
    }

    /// <summary>The header of the next frame: id, header length and body length; false when more bytes are needed.
    /// Throws <see cref="KbeProtocolError"/> for an id outside the table or a body over the cap.</summary>
    private bool TryHeader(out ushort id, out int header, out long bodyLen)
    {
        id = 0; header = 2; bodyLen = 0;
        if (_skip > 0 || _len < 2) return false;
        id = (ushort)(_buf[0] | _buf[1] << 8);
        if (!KbeFrames.Length.TryGetValue(id, out short rule)) throw new KbeProtocolError($"message id {id} is not in this client's table; it cannot be framed");
        if (rule >= 0) bodyLen = rule;
        else
        {
            if (_len < 4) return false;
            ushort l = (ushort)(_buf[2] | _buf[3] << 8);
            header = 4;
            if (l == 0xFFFF)
            {
                if (_len < 8) return false;
                bodyLen = (uint)(_buf[4] | _buf[5] << 8 | _buf[6] << 16 | _buf[7] << 24);
                header = 8;
            }
            else bodyLen = l;
        }
        if (bodyLen > cap) throw new KbeProtocolError($"message {id} ({KbeFrames.Name(id)}) of {bodyLen} bytes is over the {cap} byte cap");
        return true;
    }

    private void Consume(int n)
    {
        Buffer.BlockCopy(_buf, n, _buf, 0, _len - n);
        _len -= n;
    }

    /// <summary>The next complete frame, or false when more bytes are needed.</summary>
    public bool TryRead(out KbeFrame? frame)
    {
        frame = null;
        if (!TryHeader(out var id, out int header, out long bodyLen)) return false;
        if (_len < header + bodyLen) return false;
        var body = _buf.AsSpan(header, (int)bodyLen).ToArray();
        Consume(header + (int)bodyLen);
        frame = new KbeFrame(id, body);
        return true;
    }

    /// <summary>
    /// The held-connection drain (design §K.4.1, checker C11): a frame whose id <paramref name="keep"/> accepts comes
    /// back whole in <paramref name="frame"/> once complete; any other frame is DISCARDED as soon as its header is
    /// here - its body is never copied out and the bytes still to come are dropped by <see cref="Append"/> as they
    /// arrive, so a large legal push costs no allocation of its size. True when a frame was returned or discarded
    /// (<paramref name="id"/> and <paramref name="bodyLen"/> name it either way).
    /// </summary>
    public bool TryReadOrSkip(Func<ushort, bool> keep, out KbeFrame? frame, out ushort id, out long bodyLen)
    {
        frame = null;
        if (!TryHeader(out id, out int header, out bodyLen)) return false;
        if (keep(id))
        {
            if (_len < header + bodyLen) return false;
            var body = _buf.AsSpan(header, (int)bodyLen).ToArray();
            Consume(header + (int)bodyLen);
            frame = new KbeFrame(id, body);
            return true;
        }
        long here = Math.Min(_len - header, bodyLen);
        Consume(header + (int)here);
        _skip = bodyLen - here;
        return true;
    }
}
