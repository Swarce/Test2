using Cnr.Services.Kbe;
using Cnr.Official.Guest;
using Cnr.Official;

namespace Cnr.Official.Kbe;

/// <summary>Which game-session server a connection talks to.</summary>
public enum KbeRole { Loginapp, Baseapp }

/// <summary>
/// The seam below <see cref="KbeGate"/>: the real <see cref="TcpKbeConnector"/> (the only TCP client of the tool) or
/// an in-memory fake in tests. Only the gate calls it, for a destination the gate has checked.
/// </summary>
public interface IKbeConnector
{
    Task<Stream> ConnectAsync(KbeEndpoint target, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// One game-session connection opened by <see cref="KbeGate"/>. Anyone may read from it (one read at a time); only the
/// gate writes to it (the stream is private and the write path is the gate's). It tracks what the server said that the
/// gate's order rules depend on (521 seen, the 502 account name), from the frames it hands out itself, and when the
/// last tick answer (47) came (the stock <c>_lastTickCBTime</c>).
/// </summary>
public sealed class KbeChannel : IDisposable
{
    private readonly Stream _stream;
    private readonly KbeFrameReader _reader = new();
    private readonly byte[] _rbuf = new byte[KbeFrameReader.ReadChunk];

    public KbeRole Role { get; }
    public KbeEndpoint Target { get; }
    internal KbeGate Owner { get; }
    internal bool HelloSent, LoginSent, HelloCbSeen;
    private volatile bool _closed;
    internal bool Closed => _closed;
    /// <summary>Monotonic time of the connect and of the last tick answer (47) taken from this connection.</summary>
    internal TimeSpan ConnectedMono, LastAckMono;
    private long _bytesRead;
    /// <summary>All bytes read from the connection so far (handshake included).</summary>
    public long BytesRead => Interlocked.Read(ref _bytesRead);
    /// <summary>Bytes buffered in the frame reader that no frame has consumed yet.</summary>
    public int Buffered => _reader.Buffered;
    /// <summary>The account name from this loginapp connection's 502 (memory only).</summary>
    internal KbeAccountName? LoginSuccessName;
    internal bool LoginSuccessSeen;

    internal KbeChannel(KbeGate owner, KbeRole role, KbeEndpoint target, Stream stream, TimeSpan connectedMono)
    {
        Owner = owner; Role = role; Target = target; _stream = stream; ConnectedMono = LastAckMono = connectedMono;
    }

    /// <summary>A complete buffered frame, or false. The channel notes 521, 47 and parses the 502 account name.</summary>
    public bool TryTakeFrame(out KbeFrame? frame)
    {
        if (!_reader.TryRead(out frame)) return false;
        if (frame!.Id == KbeFrames.OnHelloCB) HelloCbSeen = true;
        if (frame.Id == KbeFrames.OnAppActiveTickCB) LastAckMono = Owner.Mono();
        if (frame.Id == KbeFrames.OnLoginSuccessfully && Role == KbeRole.Loginapp)
        {
            LoginSuccessSeen = true;
            try
            {
                var r = new KbeReader(frame.Body, 0, frame.Body.Length);
                KbeAccountName.TryCreate(r.Str(), out LoginSuccessName);
            }
            catch (KbeShort) { LoginSuccessName = null; }
        }
        return true;
    }

    /// <summary>The held-connection drain: <see cref="KbeFrameReader.TryReadOrSkip"/> on this connection's reader (frames
    /// that <paramref name="keep"/> refuses are discarded undecoded, without copying their bodies).</summary>
    internal bool TryTakeOrSkip(Func<ushort, bool> keep, out KbeFrame? frame, out ushort id, out long bodyLen) =>
        _reader.TryReadOrSkip(keep, out frame, out id, out bodyLen);

    /// <summary>Read more bytes into the frame reader; 0 means the server closed the connection.</summary>
    public async Task<int> FillAsync(CancellationToken ct)
    {
        int n = await _stream.ReadAsync(_rbuf, ct).ConfigureAwait(false);
        if (n > 0)
        {
            _reader.Append(_rbuf.AsSpan(0, n));
            Interlocked.Add(ref _bytesRead, n);
        }
        return n;
    }

    internal Task WriteFromGateAsync(byte[] frame, CancellationToken ct) => _stream.WriteAsync(frame, ct).AsTask();

    public void Dispose()
    {
        _closed = true;
        _stream.Dispose();
    }
}

/// <summary>
/// The game-session send gate (design §6A.5), the only code above the TCP connector. Rules (all must hold):
/// <list type="bullet">
/// <item>destinations: the loginapp is exactly the router's <c>KBE</c> host:port of this run; the baseapp is the 502
/// address, or <c>KBE_PROXY</c> when the router gave one; both must be public hosts (the connector checks the
/// resolved addresses again); one connection each per run, the baseapp only after the loginapp's 502;</item>
/// <item>client ids per connection: loginapp {4 hello, 3 login, 10 tick}, baseapp {200 hello, 202 loginBaseapp,
/// 206 tick}. 4, 3, 200 and 202 at most once per run, in order: login only after the loginapp's 521,
/// loginBaseapp only after the baseapp's 521; a bare tick only after hello and only when more than 15 s passed since
/// the last tick of the RUN (loginapp ticks included; the stock client keeps one tick time per login) or, with no tick
/// yet, since the loginapp connect (measured on the monotonic clock);</item>
/// <item>typed sends only: the gate builds every frame itself and re-checks the final bytes against the canonical
/// frame (the login datas carry exactly this run's account token, the stored guest's id and device strings and this
/// run's createTime; loginBaseapp carries exactly this run's 502 account name and the fixed password);</item>
/// <item>the keep-alive phase (design §K.4.2, D6): after <see cref="EnterKeepAlive"/> on this run's baseapp (hello and
/// loginBaseapp sent, its 521 seen; the loginapp is closed by then) the table shrinks to ONE frame, exactly the bare
/// stock tick <c>CE 00</c> on that held connection, at most once per 15 s: any other id, length, byte, connection or a
/// faster tick is refused before the socket;</item>
/// <item>after <see cref="Seal"/> (the token arrived without holding, the held session closed, or any outcome) nothing
/// more can be sent on any connection, and a sealed gate never re-opens (a new login builds a new gate).</item>
/// </list>
/// Thread-safe: <see cref="Seal"/> may run on another thread than the sender (the held session is closed from HTTP
/// threads); a write racing it fails with <see cref="ObjectDisposedException"/> / <see cref="IOException"/>.
/// No entity method can be expressed: the six ids below are the tool's own constants and the only ones it knows. It
/// has no builder or constant for an entity call, a cell call, position updates, account maintenance or the import
/// messages, and it does not reference the server's message table.
/// </summary>
public sealed class KbeGate
{
    public const ushort LoginappLogin = 3, LoginappHello = 4, LoginappTick = 10, BaseappHello = 200, BaseappLogin = 202, BaseappTick = 206;

    /// <summary>Exactly the six handshake ids; everything else is refused.</summary>
    public static readonly IReadOnlySet<ushort> AllowedIds = new HashSet<ushort> { LoginappLogin, LoginappHello, LoginappTick, BaseappHello, BaseappLogin, BaseappTick };

    private readonly KbeTargets _targets;
    private readonly RunBudget _budget;
    private readonly GuestIdentity _guest;
    private readonly IKbeConnector _connector;
    private readonly Func<TimeSpan> _mono;
    private readonly object _lock = new();
    private AccountToken? _accountToken;
    private ulong _createTime;
    private KbeChannel? _loginapp, _baseapp, _held;
    private TimeSpan _runLastTick;
    private volatile bool _sealed;
    private int _ticks;

    public bool Sealed => _sealed;
    /// <summary>True after <see cref="EnterKeepAlive"/>: only the stock keep-alive tick can still be sent.</summary>
    public bool KeepAlive { get { lock (_lock) return _held != null; } }
    /// <summary>Bare ticks sent by this gate (handshake and keep-alive).</summary>
    public int TicksSent { get { lock (_lock) return _ticks; } }
    /// <summary>Monotonic time of the run's last tick, or of the loginapp connect before the first tick.</summary>
    public TimeSpan RunLastTickMono { get { lock (_lock) return _runLastTick; } }
    /// <summary>Frames that left, in order (ids only; for the decision file and tests). A snapshot.</summary>
    public IReadOnlyList<ushort> SentIds { get { lock (_lock) return _sent.ToArray(); } }
    private readonly List<ushort> _sent = new();

    /// <param name="clock">Wall clock (kept for the callers' deadlines).</param>
    /// <param name="monotonic">The clock of the tick spacing (the phone: <c>Stopwatch</c>; a wall-clock jump must not
    /// allow or suppress a tick). Null: derived from <paramref name="clock"/>.</param>
    public KbeGate(KbeTargets targets, RunBudget budget, GuestIdentity guest, IKbeConnector connector, Func<DateTimeOffset> clock,
        Func<TimeSpan>? monotonic = null)
    {
        _targets = targets; _budget = budget; _guest = guest; _connector = connector;
        _mono = monotonic ?? (() => clock() - DateTimeOffset.UnixEpoch);
    }

    internal TimeSpan Mono() => _mono();

    /// <summary>How long until the gate allows the next bare tick (negative or zero: allowed now, if the rest holds).
    /// The handshake client uses this so its own tick can never come early.</summary>
    public TimeSpan UntilTickAllowed()
    {
        lock (_lock) return _runLastTick + GuestConstants.KbeTickMinSpacing - _mono() + TimeSpan.FromTicks(1);
    }

    /// <summary>The account token and createTime of THIS run's accepted L1 answer: the only values the login datas
    /// may carry besides the stored guest.</summary>
    public void BindAccountLogin(AccountToken token, ulong createTime)
    {
        if (_accountToken != null) throw new GateRefused("the account login of this run is already bound");
        _accountToken = token; _createTime = createTime;
    }

    // ------------------------------------------------------------------ destinations

    /// <summary>Connect to the router's KBE loginapp (once per run, only after this run's L1).</summary>
    public async Task<KbeChannel> OpenLoginappAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (_sealed) throw new GateRefused("the game-session gate is sealed");
            if (_loginapp != null) throw new GateRefused("the loginapp may be connected once per run");
            if (_accountToken == null) throw new GateRefused("no account login of this run is bound");
            _budget.ConsumeKbe();
        }
        var ep = _targets.Loginapp;
        var stream = await _connector.ConnectAsync(ep, GuestConstants.KbeConnectTimeout, ct).ConfigureAwait(false);
        var ch = new KbeChannel(this, KbeRole.Loginapp, ep, stream, _mono());
        lock (_lock)
        {
            _loginapp = ch;
            _runLastTick = ch.ConnectedMono;        // stock: _lastTickTime is reset at the start of the login
            if (!_sealed) return ch;
        }
        ch.Dispose();                               // sealed while connecting
        throw new GateRefused("the game-session gate is sealed");
    }

    /// <summary>The baseapp destination for a 502 address: KBE_PROXY's non-blank host / non-zero port replace it
    /// (V, the client's FetchBaseappProxy); the result must be a public host (literal check here, the resolved
    /// addresses in the connector).</summary>
    public KbeEndpoint BaseappEndpoint(string ip502, int port502)
    {
        string host = string.IsNullOrWhiteSpace(_targets.ProxyHost) ? ip502.Trim() : _targets.ProxyHost!;
        int port = _targets.ProxyPort != 0 ? _targets.ProxyPort : port502;
        if (port is < 1 or > 65535) throw new GateRefused($"the baseapp port {port} is not valid");
        if (!HostPolicy.TryNormaliseHost(host, out var h, out var why)) throw new GateRefused("the baseapp address is refused: " + why);
        return new KbeEndpoint(h, port);
    }

    /// <summary>Connect to the baseapp (once per run, only after the loginapp's 502).</summary>
    public async Task<KbeChannel> OpenBaseappAsync(KbeEndpoint ep, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_sealed) throw new GateRefused("the game-session gate is sealed");
            if (_baseapp != null) throw new GateRefused("the baseapp may be connected once per run");
            if (_loginapp is not { LoginSuccessSeen: true }) throw new GateRefused("the baseapp comes only after the loginapp's onLoginSuccessfully");
        }
        var stream = await _connector.ConnectAsync(ep, GuestConstants.KbeConnectTimeout, ct).ConfigureAwait(false);
        var ch = new KbeChannel(this, KbeRole.Baseapp, ep, stream, _mono());
        lock (_lock)
        {
            _baseapp = ch;
            if (!_sealed) return ch;
        }
        ch.Dispose();
        throw new GateRefused("the game-session gate is sealed");
    }

    // ------------------------------------------------------------------ typed sends

    public Task SendHelloAsync(KbeChannel ch, CancellationToken ct) => SendAsync(ch, HelloFrame(ch.Role), ct);

    public Task SendLoginAsync(KbeChannel ch, CancellationToken ct)
    {
        if (_accountToken == null) throw new GateRefused("no account login of this run is bound");
        return SendAsync(ch, LoginFrame(_guest, _accountToken, _createTime), ct);
    }

    public Task SendLoginBaseappAsync(KbeChannel ch, CancellationToken ct)
    {
        var name = _loginapp?.LoginSuccessName ?? throw new GateRefused("no account name from this run's onLoginSuccessfully");
        return SendAsync(ch, LoginBaseappFrame(name), ct);
    }

    public Task SendTickAsync(KbeChannel ch, CancellationToken ct) => SendAsync(ch, TickFrame(ch.Role), ct);

    /// <summary>The keep-alive phase's only send: the bare stock tick <c>CE 00</c> on the held baseapp connection.</summary>
    public Task SendKeepAliveTickAsync(KbeChannel held, CancellationToken ct)
    {
        lock (_lock) if (_held == null) throw new GateRefused("the keep-alive tick needs the keep-alive phase");
        return SendAsync(held, TickFrame(KbeRole.Baseapp), ct);
    }

    private async Task SendAsync(KbeChannel ch, byte[] frame, CancellationToken ct)
    {
        lock (_lock)
        {
            Check(ch, frame);
            ushort id = (ushort)(frame[0] | frame[1] << 8);
            // state first: a failed write still used the slot (nothing is ever re-sent)
            switch (id)
            {
                case LoginappHello or BaseappHello: ch.HelloSent = true; break;
                case LoginappLogin or BaseappLogin: ch.LoginSent = true; break;
                case LoginappTick or BaseappTick: _runLastTick = _mono(); _ticks++; break;
            }
            _sent.Add(id);
        }
        await ch.WriteFromGateAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Enter the keep-alive phase on this run's baseapp connection (design §K.4.2): only when the gate is not sealed,
    /// <paramref name="ba"/> is this gate's baseapp, hello and loginBaseapp were sent on it and its 521 was seen, and only
    /// once. The loginapp is closed here if it is still open. From now on only <see cref="SendKeepAliveTickAsync"/> can
    /// send, and only <c>CE 00</c>.
    /// </summary>
    public void EnterKeepAlive(KbeChannel ba)
    {
        KbeChannel? la;
        lock (_lock)
        {
            if (_sealed) throw new GateRefused("the game-session gate is sealed");
            if (_held != null) throw new GateRefused("the keep-alive phase is entered once per run");
            if (ba is null || !ReferenceEquals(ba.Owner, this) || ba != _baseapp || ba.Closed) throw new GateRefused("the keep-alive needs this run's open baseapp connection");
            if (!ba.HelloSent || !ba.HelloCbSeen || !ba.LoginSent) throw new GateRefused("the keep-alive comes only after the baseapp's hello, onHelloCB and loginBaseapp");
            _held = ba;
            la = _loginapp is { Closed: false } open ? open : null;
        }
        la?.Dispose();
    }

    /// <summary>
    /// The final-bytes check. Throws <see cref="GateRefused"/> unless <paramref name="frame"/> is exactly the one
    /// frame the run may send next on <paramref name="ch"/>. Public so tests can offer any bytes.
    /// </summary>
    public void Check(KbeChannel ch, byte[] frame)
    {
        lock (_lock) CheckLocked(ch, frame);
    }

    private void CheckLocked(KbeChannel ch, byte[] frame)
    {
        if (_sealed) throw new GateRefused("the game-session gate is sealed: nothing more may be sent");
        if (ch is null || frame is null || frame.Length < 2) throw new GateRefused("no frame");
        if (!ReferenceEquals(ch.Owner, this) || ch.Closed || (ch != _loginapp && ch != _baseapp)) throw new GateRefused("not an open connection of this gate");
        if (_held != null)
        {
            // the keep-alive phase: one frame only, exactly CE 00 on the held connection, at the stock pace
            if (ch != _held) throw new GateRefused("only the held baseapp connection may be used while the game session is held");
            if (!frame.AsSpan().SequenceEqual(TickFrame(KbeRole.Baseapp)))
                throw new GateRefused("only the stock keep-alive tick (CE 00) may be sent while the game session is held");
            if (_mono() - _runLastTick <= GuestConstants.KbeTickMinSpacing) throw new GateRefused("at most one bare tick per 15 s");
            return;
        }
        ushort id = (ushort)(frame[0] | frame[1] << 8);
        if (!AllowedIds.Contains(id)) throw new GateRefused($"client message id {id} is not one of the six handshake ids");
        bool login = ch.Role == KbeRole.Loginapp;
        if (login ? id is not (LoginappHello or LoginappLogin or LoginappTick) : id is not (BaseappHello or BaseappLogin or BaseappTick))
            throw new GateRefused($"client message id {id} is not allowed on the {ch.Role}");
        switch (id)
        {
            case LoginappHello or BaseappHello:
                if (ch.HelloSent) throw new GateRefused("hello may be sent once per connection");
                Same(frame, HelloFrame(ch.Role), "hello");
                break;
            case LoginappLogin:
                if (!ch.HelloSent || !ch.HelloCbSeen) throw new GateRefused("login only after hello and the loginapp's onHelloCB");
                if (ch.LoginSent) throw new GateRefused("login may be sent once per run");
                if (_accountToken == null) throw new GateRefused("no account login of this run is bound");
                Same(frame, LoginFrame(_guest, _accountToken, _createTime), "login");
                break;
            case BaseappLogin:
                if (!ch.HelloSent || !ch.HelloCbSeen) throw new GateRefused("loginBaseapp only after hello and the baseapp's onHelloCB");
                if (ch.LoginSent) throw new GateRefused("loginBaseapp may be sent once per run");
                var name = _loginapp?.LoginSuccessName ?? throw new GateRefused("no account name from this run's onLoginSuccessfully");
                Same(frame, LoginBaseappFrame(name), "loginBaseapp");
                break;
            case LoginappTick or BaseappTick:
                if (!ch.HelloSent) throw new GateRefused("a tick only after hello");
                if (_mono() - _runLastTick <= GuestConstants.KbeTickMinSpacing) throw new GateRefused("at most one bare tick per 15 s");
                Same(frame, TickFrame(ch.Role), "tick");
                break;
        }
    }

    /// <summary>Close the gate for good and both connections (after the token, when the held session closes, or on any
    /// outcome). Idempotent; any thread.</summary>
    public void Seal()
    {
        KbeChannel? la, ba;
        lock (_lock) { _sealed = true; la = _loginapp; ba = _baseapp; }
        la?.Dispose();
        ba?.Dispose();
    }

    private static void Same(byte[] frame, byte[] canonical, string what)
    {
        if (!frame.AsSpan().SequenceEqual(canonical)) throw new GateRefused($"{what} is not the canonical frame of this run");
    }

    // ------------------------------------------------------------------ the frames (KbeWriter = the server's wire primitives)

    private static byte[] Variable(ushort id, KbeWriter body)
    {
        var b = body.ToArray();
        if (b.Length >= 0xFFFF) throw new GateRefused("a client frame must stay below 65535 bytes (the client never sends an extended length)");
        var w = new KbeWriter();
        w.U16(id); w.U16((ushort)b.Length); w.Raw(b);
        return w.ToArray();
    }

    /// <summary>hello (4 on the loginapp, 200 on the baseapp): "1.1.10", "0.1.0", an empty encryption key (V).</summary>
    internal static byte[] HelloFrame(KbeRole role)
    {
        var b = new KbeWriter();
        b.Str(GuestConstants.KbeClientVersion); b.Str(GuestConstants.KbeScriptVersion); b.Blob([]);
        return Variable(role == KbeRole.Loginapp ? LoginappHello : BaseappHello, b);
    }

    /// <summary>Loginapp login (3): int8 clientType 7, blob LoginReq, "Riovox", "Riovox" (V).</summary>
    internal static byte[] LoginFrame(GuestIdentity guest, AccountToken token, ulong createTime)
    {
        var b = new KbeWriter();
        b.I8(GuestConstants.KbeClientType);
        b.Blob(LoginDatas(guest, token, createTime));
        b.Str(GuestConstants.KbeFixedUser); b.Str(GuestConstants.KbeFixedUser);
        return Variable(LoginappLogin, b);
    }

    /// <summary>common.client.LoginReq as clientapp::Login writes it (V, guest_kbe §2.4 + verifier V.1.1): 1 token, 2
    /// gameVersion, 3 regTime (omitted when 0), 4 platform 2, 7 operatingSystem, 8 deviceModel, 9
    /// deviceUniqueIdentifier = R, 10 graphicsDeviceVendor, 11 processorType, 12 publishChannel. 5, 6, 13, 14 never.</summary>
    internal static byte[] LoginDatas(GuestIdentity guest, AccountToken token, ulong createTime)
    {
        var p = new ProtoWriter();
        token.Write(p, 1);
        p.OptString(2, GuestConstants.GameVersion);
        p.OptVarint(3, createTime);
        p.OptVarint(4, GuestConstants.PlatformGooglePlay);
        p.OptString(7, guest.OperatingSystem);
        p.OptString(8, guest.DeviceModel);
        p.OptString(9, guest.Id);
        p.OptString(10, guest.GraphicsVendor);
        p.OptString(11, guest.ProcessorType);
        p.OptString(12, GuestConstants.PublishChannel);
        return p.ToArray();
    }

    /// <summary>loginBaseapp (202): the 502 account name, "Riovox" (V).</summary>
    internal static byte[] LoginBaseappFrame(KbeAccountName name)
    {
        var b = new KbeWriter();
        b.Str(name.Value); b.Str(GuestConstants.KbeFixedUser);
        return Variable(BaseappLogin, b);
    }

    /// <summary>The bare tick: 10 (0A 00) on the loginapp, 206 (CE 00) on the baseapp (V, msglen 0).</summary>
    internal static byte[] TickFrame(KbeRole role)
    {
        var w = new KbeWriter();
        w.U16(role == KbeRole.Loginapp ? LoginappTick : BaseappTick);
        return w.ToArray();
    }
}
