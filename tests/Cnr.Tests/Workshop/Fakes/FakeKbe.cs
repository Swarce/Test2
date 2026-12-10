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
    /// <summary>Answer ticks with 47 (false: a server that stops acking).</summary>
    public bool AnswerTicks { get; set; } = true;
    /// <summary>Called inside the client's write for every complete client frame (after it is recorded, before the
    /// answer is queued).</summary>
    public Action<KbeRole, ushort>? OnClientFrame { get; set; }
    /// <summary>The clock that stamps <see cref="TickTimes"/> (the test's virtual monotonic clock).</summary>
    public Func<TimeSpan>? Mono { get; set; }
    /// <summary>Complete a waiting client read inline, inside the server-side write or push that queues its bytes (the
    /// read has finished before that write returns: a deterministic interleaving). Default: on the thread pool.</summary>
    public bool InlineReads { get; set; }
    /// <summary>When each client tick (10 / 206) arrived, on <see cref="Mono"/>.</summary>
    public List<TimeSpan> TickTimes { get; } = new();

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
            case 10 or 206:
                if (Mono != null) lock (TickTimes) TickTimes.Add(Mono());
                return AnswerTicks ? [Bare(KbeMsg.Client_onAppActiveTickCB)] : [];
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
    private bool _serverClosed, _broken, _reset;
    private long _delivered;

    public KbeRole Role { get; } = role;
    public bool Disposed { get; private set; }
    /// <summary>Bytes queued for the client that it has not read yet.</summary>
    public int Pending { get { lock (_lock) return _toClient.Count; } }
    /// <summary>All bytes the client has read so far.</summary>
    public long Delivered { get { lock (_lock) return _delivered; } }

    /// <summary>Server-side push (outside any client request).</summary>
    public void Push(byte[] bytes) { lock (_lock) { _toClient.AddRange(bytes); Wake(); } }

    /// <summary>The server closes its side: the client reads 0 after the buffered bytes.</summary>
    public void CloseFromServer() { lock (_lock) { _serverClosed = true; Wake(); } }

    /// <summary>A connection reset: the client's next read fails with an IOException.</summary>
    public void Reset() { lock (_lock) { _reset = true; Wake(); } }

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
                server.OnClientFrame?.Invoke(Role, id);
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
                if (_reset) throw new IOException("synthetic connection reset");
                if (_toClient.Count > 0)
                {
                    int n = Math.Min(buffer.Length, server.Chunk > 0 ? server.Chunk : _toClient.Count);
                    n = Math.Min(n, _toClient.Count);
                    for (int i = 0; i < n; i++) buffer.Span[i] = _toClient[i];
                    _toClient.RemoveRange(0, n);
                    _delivered += n;
                    return n;
                }
                if (_serverClosed) return 0;
                _waiter ??= new TaskCompletionSource(server.InlineReads ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously);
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

/// <summary>
/// A fake clock: a wall clock (<see cref="Now"/>) and a monotonic clock (<see cref="Mono"/>). <see cref="Delay"/>
/// advances both instantly (the rate limiter and the login's waits: no real sleeping); <see cref="Sleep"/> is a
/// VIRTUAL timer that completes only when the test moves the clock past it (the held game session's pump);
/// <see cref="JumpWall"/> moves the wall clock alone (an NTP or user change).
/// </summary>
internal sealed class FakeTime(DateTimeOffset start)
{
    private readonly object _lock = new();
    private readonly List<(TimeSpan Due, TaskCompletionSource Tcs)> _timers = new();
    private DateTimeOffset _now = start;
    private TimeSpan _mono = TimeSpan.FromHours(1);
    private int _sleeps;

    public DateTimeOffset Now { get { lock (_lock) return _now; } }
    public TimeSpan Mono { get { lock (_lock) return _mono; } }
    public DateTimeOffset Clock() => Now;
    public TimeSpan Monotonic() => Mono;
    /// <summary>How many virtual timers were started.</summary>
    public int Sleeps => Volatile.Read(ref _sleeps);
    /// <summary>Called after every explicit <see cref="Advance"/> / <see cref="JumpWall"/> (LiveEnv: settle the pump).</summary>
    public Action? AfterAdvance { get; set; }

    public Task Delay(TimeSpan d, CancellationToken ct) { if (d > TimeSpan.Zero) Move(d, d); return Task.CompletedTask; }

    public void Advance(TimeSpan d) { Move(d, d); AfterAdvance?.Invoke(); }

    public void JumpWall(TimeSpan d) { lock (_lock) _now += d; AfterAdvance?.Invoke(); }

    private void Move(TimeSpan wall, TimeSpan mono)
    {
        List<TaskCompletionSource> due;
        lock (_lock)
        {
            _now += wall; _mono += mono;
            due = _timers.Where(t => t.Due <= _mono).Select(t => t.Tcs).ToList();
            _timers.RemoveAll(t => t.Due <= _mono);
        }
        foreach (var t in due) t.TrySetResult();
    }

    public Task Sleep(TimeSpan d, CancellationToken ct)
    {
        Interlocked.Increment(ref _sleeps);
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            if (d <= TimeSpan.Zero) return Task.CompletedTask;
            _timers.Add((_mono + d, tcs));
        }
        if (ct.CanBeCanceled)
            ct.Register(() =>
            {
                lock (_lock) _timers.RemoveAll(t => t.Tcs == tcs);
                tcs.TrySetCanceled();
            });
        return tcs.Task;
    }

    public int PendingTimers { get { lock (_lock) return _timers.Count; } }
    public TimeSpan? NextDue { get { lock (_lock) return _timers.Count == 0 ? null : _timers.Min(t => t.Due); } }

    /// <summary>Advance by <paramref name="total"/> in steps of at most <paramref name="maxStep"/> (1 s), landing exactly
    /// on every virtual timer due on the way, so a pump wakes exactly when it planned to.</summary>
    public void Run(TimeSpan total, TimeSpan? maxStep = null)
    {
        var end = Mono + total;
        var step = maxStep ?? TimeSpan.FromSeconds(1);
        while (Mono < end)
        {
            var now = Mono;
            var next = now + step;
            if (NextDue is { } d && d > now && d < next) next = d;
            if (next > end) next = end;
            Advance(next - now);
        }
    }
}
