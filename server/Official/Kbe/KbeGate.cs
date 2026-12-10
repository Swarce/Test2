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
/// One game-session connection opened by <see cref="KbeGate"/>. Anyone may read from it; only the gate writes to it
/// (the stream is private and the write path is the gate's). It tracks what the server said that the gate's order
/// rules depend on (521 seen, the 502 account name), from the frames it hands out itself.
/// </summary>
public sealed class KbeChannel : IDisposable
{
    private readonly Stream _stream;
    private readonly KbeFrameReader _reader = new();
    private readonly byte[] _rbuf = new byte[KbeFrameReader.ReadChunk];

    public KbeRole Role { get; }
    public KbeEndpoint Target { get; }
    internal KbeGate Owner { get; }
    internal bool HelloSent, LoginSent, HelloCbSeen, Closed;
    internal DateTimeOffset LastTick;
    /// <summary>The account name from this loginapp connection's 502 (memory only).</summary>
    internal KbeAccountName? LoginSuccessName;
    internal bool LoginSuccessSeen;

    internal KbeChannel(KbeGate owner, KbeRole role, KbeEndpoint target, Stream stream, DateTimeOffset connected)
    {
        Owner = owner; Role = role; Target = target; _stream = stream; LastTick = connected;
    }

    /// <summary>A complete buffered frame, or false. The channel notes 521 and parses the 502 account name.</summary>
    public bool TryTakeFrame(out KbeFrame? frame)
    {
        if (!_reader.TryRead(out frame)) return false;
        if (frame!.Id == KbeFrames.OnHelloCB) HelloCbSeen = true;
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

    /// <summary>Read more bytes into the frame reader; 0 means the server closed the connection.</summary>
    public async Task<int> FillAsync(CancellationToken ct)
    {
        int n = await _stream.ReadAsync(_rbuf, ct).ConfigureAwait(false);
        if (n > 0) _reader.Append(_rbuf.AsSpan(0, n));
        return n;
    }

    internal Task WriteFromGateAsync(byte[] frame, CancellationToken ct) => _stream.WriteAsync(frame, ct).AsTask();

    public void Dispose()
    {
        Closed = true;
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
/// the connect or the last tick;</item>
/// <item>typed sends only: the gate builds every frame itself and re-checks the final bytes against the canonical
/// frame (the login datas carry exactly this run's account token, the stored guest's id and device strings and this
/// run's createTime; loginBaseapp carries exactly this run's 502 account name and the fixed password);</item>
/// <item>after <see cref="Seal"/> (the token arrived, or any outcome) nothing more can be sent on any connection.</item>
/// </list>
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
    private readonly Func<DateTimeOffset> _clock;
    private AccountToken? _accountToken;
    private ulong _createTime;
    private KbeChannel? _loginapp, _baseapp;

    public bool Sealed { get; private set; }
    /// <summary>Frames that left, in order (ids only; for the decision file and tests).</summary>
    public IReadOnlyList<ushort> SentIds => _sent;
    private readonly List<ushort> _sent = new();

    public KbeGate(KbeTargets targets, RunBudget budget, GuestIdentity guest, IKbeConnector connector, Func<DateTimeOffset> clock)
    {
        _targets = targets; _budget = budget; _guest = guest; _connector = connector; _clock = clock;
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
        if (Sealed) throw new GateRefused("the game-session gate is sealed");
        if (_loginapp != null) throw new GateRefused("the loginapp may be connected once per run");
        if (_accountToken == null) throw new GateRefused("no account login of this run is bound");
        _budget.ConsumeKbe();
        var ep = _targets.Loginapp;
        var stream = await _connector.ConnectAsync(ep, GuestConstants.KbeConnectTimeout, ct).ConfigureAwait(false);
        _loginapp = new KbeChannel(this, KbeRole.Loginapp, ep, stream, _clock());
        return _loginapp;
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
        if (Sealed) throw new GateRefused("the game-session gate is sealed");
        if (_baseapp != null) throw new GateRefused("the baseapp may be connected once per run");
        if (_loginapp is not { LoginSuccessSeen: true }) throw new GateRefused("the baseapp comes only after the loginapp's onLoginSuccessfully");
        var stream = await _connector.ConnectAsync(ep, GuestConstants.KbeConnectTimeout, ct).ConfigureAwait(false);
        _baseapp = new KbeChannel(this, KbeRole.Baseapp, ep, stream, _clock());
        return _baseapp;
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

    private async Task SendAsync(KbeChannel ch, byte[] frame, CancellationToken ct)
    {
        Check(ch, frame);
        ushort id = (ushort)(frame[0] | frame[1] << 8);
        // state first: a failed write still used the slot (nothing is ever re-sent)
        switch (id)
        {
            case LoginappHello or BaseappHello: ch.HelloSent = true; break;
            case LoginappLogin or BaseappLogin: ch.LoginSent = true; break;
            case LoginappTick or BaseappTick: ch.LastTick = _clock(); break;
        }
        _sent.Add(id);
        await ch.WriteFromGateAsync(frame, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The final-bytes check. Throws <see cref="GateRefused"/> unless <paramref name="frame"/> is exactly the one
    /// frame the run may send next on <paramref name="ch"/>. Public so tests can offer any bytes.
    /// </summary>
    public void Check(KbeChannel ch, byte[] frame)
    {
        if (Sealed) throw new GateRefused("the game-session gate is sealed: nothing more may be sent");
        if (ch is null || frame is null || frame.Length < 2) throw new GateRefused("no frame");
        if (!ReferenceEquals(ch.Owner, this) || ch.Closed || (ch != _loginapp && ch != _baseapp)) throw new GateRefused("not an open connection of this gate");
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
                if (_clock() - ch.LastTick <= GuestConstants.KbeTickInterval) throw new GateRefused("at most one bare tick per 15 s");
                Same(frame, TickFrame(ch.Role), "tick");
                break;
        }
    }

    /// <summary>Close the gate for good and both connections (after the token, or on any outcome).</summary>
    public void Seal()
    {
        Sealed = true;
        _loginapp?.Dispose();
        _baseapp?.Dispose();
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
