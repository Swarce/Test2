using Cnr.Services.Kbe;
using Cnr.Official.Kbe;

namespace Cnr.Tests.Workshop.Fakes;

/// <summary>
/// A fake official game-session server (loginapp + baseapp) BELOW <see cref="KbeGate"/> (design §17.13). It
/// implements <see cref="IKbeConnector"/> with an in-memory duplex stream: no socket is ever opened. Its server frames
/// are built with OUR OWN server's KBE code (<see cref="KbeMsg"/>, <see cref="KbeWriter"/> and
/// <see cref="KbeListener.InitSuccessPayload"/>), in the recorded SHAPE of guest_kbe §1.3 / §3 with synthetic values.
/// The server answers synchronously inside the client's write, so a test with a fake clock is deterministic.
/// </summary>
internal sealed class FakeKbe : IKbeConnector
{
    public const string BaseappHost = "baseapp.example";
    public const ushort BaseappPort = 20014;
    public const int Eid = 7;

    /// <summary>"host:port" of every connect, in order (the first is the loginapp).</summary>
    public List<string> Connects { get; } = new();
    /// <summary>Every complete client frame, in order, with the connection's role.</summary>
    public List<(KbeRole Role, ushort Id, byte[] Frame)> Received { get; } = new();
    /// <summary>Client ids that are not one of the six handshake ids (must stay empty).</summary>
    public List<ushort> Unexpected { get; } = new();
    public List<FakeKbeStream> Streams { get; } = new();

    /// <summary>Bytes per read handed to the client (0 = everything buffered).</summary>
    public int Chunk { get; set; }
    /// <summary>Throw this from the connect of the given role (null: connect fine).</summary>
    public Func<KbeRole, Exception?>? ConnectFails { get; set; }

    /// <summary>The loginapp's answer to login(3). Default: 502 with <see cref="SyntheticGuest.KbeAccountName"/> and
    /// the baseapp at <see cref="BaseappHost"/>:<see cref="BaseappPort"/>.</summary>
    public List<byte[]> LoginReply { get; set; } =
        [Var(KbeMsg.Client_onLoginSuccessfully, KbeMsg.LoginSuccess(SyntheticGuest.KbeAccountName, BaseappHost, BaseappPort))];

    /// <summary>The loginapp's / baseapp's answer to hello. Default: 521.</summary>
    public List<byte[]> HelloReply { get; set; } = [Var(KbeMsg.Client_onHelloCB, KbeMsg.HelloCb("1.1.10", "0.1.0", 3))];

    /// <summary>The baseapp's burst after loginBaseapp(202). Default: <see cref="DefaultBurst"/>.</summary>
    public List<byte[]> BaseappBurst { get; set; } = DefaultBurst(SyntheticGuest.ApiToken);

    public Task<Stream> ConnectAsync(KbeEndpoint target, TimeSpan timeout, CancellationToken ct)
    {
        var role = Connects.Count == 0 ? KbeRole.Loginapp : KbeRole.Baseapp;
        Connects.Add(target.ToString());
        if (ConnectFails?.Invoke(role) is { } e) throw e;
        var s = new FakeKbeStream(this, role);
        Streams.Add(s);
        return Task.FromResult<Stream>(s);
    }

    /// <summary>What the server sends for one client frame.</summary>
    internal IEnumerable<byte[]> Answer(KbeRole role, ushort id)
    {
        switch (id)
        {
            case 4 or 200: return HelloReply;
            case 3: return LoginReply;
            case 202: return BaseappBurst;
            case 10 or 206: return [Bare(KbeMsg.Client_onAppActiveTickCB)];
            default: return [];
        }
    }

    // ------------------------------------------------------------------ server frames (our server's encoders)

    /// <summary>A variable-length server frame: u16 id, u16 length (or 0xFFFF + u32 when <paramref name="extended"/>).</summary>
    public static byte[] Var(ushort id, byte[] body, bool extended = false)
    {
        var w = new KbeWriter();
        w.U16(id);
        if (extended) { w.U16(0xFFFF); w.U32((uint)body.Length); }
        else w.U16((ushort)body.Length);
        w.Raw(body);
        return w.ToArray();
    }

    public static byte[] Fixed(ushort id, byte[] body)
    {
        var w = new KbeWriter(); w.U16(id); w.Raw(body); return w.ToArray();
    }

    public static byte[] Bare(ushort id) => Fixed(id, []);

    public static byte[] U16Body(ushort v) { var w = new KbeWriter(); w.U16(v); return w.ToArray(); }

    public static byte[] Alias23(string? token, int eid = Eid, bool extended = false) =>
        Var(KbeMsg.Client_onRemoteMethodCall,
            KbeListener.InitSuccessPayload(eid, 10_000_042UL, 1_765_000_000UL, [0x0a, 0x02, 0x08, 0x01], SyntheticGuest.LoginExtraData(token)), extended);

    /// <summary>504, 511 (a synthetic name and secret, never to be decoded), 12 (fixed 12 bytes), 47, 506 alias 29, then
    /// 506 alias 23 with the synthetic LoginExtraData token: all in one coalesced write.</summary>
    public static List<byte[]> DefaultBurst(string? token, bool extended23 = false) =>
    [
        Var(KbeMsg.Client_onCreatedProxies, KbeMsg.CreatedProxies(0x1000_0042UL, Eid, "Avatar")),
        Var(KbeMsg.Client_onUpdatePropertys, KbeMsg.UpdatePropertys(Eid, true,
            [(13, KbeMsg.StringProp("Synthetic Guest", 64)), (14, KbeMsg.StringProp("synthetic-secret", 64))])),
        Fixed(12, new byte[12]),
        Bare(KbeMsg.Client_onAppActiveTickCB),
        Var(KbeMsg.Client_onRemoteMethodCall, KbeMsg.RemoteMethodCall(Eid, true, 29, KbeMsg.EnterGuildResultArgs(-105, 0))),
        Alias23(token, extended: extended23),
    ];
}

/// <summary>The in-memory duplex stream of one fake connection.</summary>
internal sealed class FakeKbeStream(FakeKbe server, KbeRole role) : Stream
{
    private readonly object _lock = new();
    private readonly List<byte> _toClient = new();
    private readonly List<byte> _fromClient = new();
    private TaskCompletionSource? _waiter;
    private bool _serverClosed, _broken;

    public KbeRole Role { get; } = role;
    public bool Disposed { get; private set; }

    /// <summary>Server-side push (outside any client request).</summary>
    public void Push(byte[] bytes) { lock (_lock) { _toClient.AddRange(bytes); Wake(); } }

    /// <summary>The server closes its side: the client reads 0 after the buffered bytes.</summary>
    public void CloseFromServer() { lock (_lock) { _serverClosed = true; Wake(); } }

    private void Wake() { var w = _waiter; _waiter = null; w?.TrySetResult(); }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (Disposed) throw new ObjectDisposedException(nameof(FakeKbeStream));
        lock (_lock)
        {
            _fromClient.AddRange(buffer.ToArray());
            while (!_broken && _fromClient.Count >= 2)
            {
                ushort id = (ushort)(_fromClient[0] | _fromClient[1] << 8);
                int len;
                if (id is 10 or 206) len = 2;
                else if (id is 3 or 4 or 200 or 202)
                {
                    if (_fromClient.Count < 4) break;
                    len = 4 + (_fromClient[2] | _fromClient[3] << 8);
                }
                else { server.Unexpected.Add(id); _broken = true; break; }
                if (_fromClient.Count < len) break;
                var frame = _fromClient.GetRange(0, len).ToArray();
                _fromClient.RemoveRange(0, len);
                server.Received.Add((Role, id, frame));
                foreach (var answer in server.Answer(Role, id)) _toClient.AddRange(answer);
            }
            Wake();
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        Write(buffer, offset, count);
        return Task.CompletedTask;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        while (true)
        {
            Task wait;
            lock (_lock)
            {
                if (Disposed) throw new ObjectDisposedException(nameof(FakeKbeStream));
                if (_toClient.Count > 0)
                {
                    int n = Math.Min(buffer.Length, server.Chunk > 0 ? server.Chunk : _toClient.Count);
                    n = Math.Min(n, _toClient.Count);
                    for (int i = 0; i < n; i++) buffer.Span[i] = _toClient[i];
                    _toClient.RemoveRange(0, n);
                    return n;
                }
                if (_serverClosed) return 0;
                _waiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _waiter.Task;
            }
            await wait.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        lock (_lock) { Disposed = true; Wake(); }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>A fake clock whose delays advance time instantly (no real sleeping).</summary>
internal sealed class FakeTime(DateTimeOffset start)
{
    public DateTimeOffset Now { get; private set; } = start;
    public DateTimeOffset Clock() => Now;
    public Task Delay(TimeSpan d, CancellationToken ct) { if (d > TimeSpan.Zero) Now += d; return Task.CompletedTask; }
    public void Advance(TimeSpan d) => Now += d;
}
