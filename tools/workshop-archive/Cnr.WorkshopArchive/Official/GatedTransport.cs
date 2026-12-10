using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Cnr.WorkshopArchive.Official;

/// <summary>An HTTP answer as received: status, body bytes (capped), and the few headers the tool logs.</summary>
public sealed record RawHttpResponse(int Status, byte[] Body, string? Location = null, string? ContentType = null,
    TimeSpan? RetryAfter = null);

/// <summary>Why a request got no HTTP answer at all.</summary>
public enum FailureKind { Dns, Connect, Tls, Timeout, TooLarge, Refused, Other }

/// <summary>A request that got no HTTP answer (DNS, TCP, TLS, timeout, an oversized body).</summary>
public sealed class TransportFailure(FailureKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public FailureKind Kind { get; } = kind;
}

/// <summary>
/// The seam BELOW the gate: the real <see cref="HttpClientSender"/>, or a fake in tests. Only
/// <see cref="GatedTransport"/> calls it, after <see cref="SendGate.Check"/> allowed the request.
/// </summary>
public interface IHttpSender
{
    Task<RawHttpResponse> SendAsync(OutboundRequest request, TimeSpan timeout, int maxBodyBytes, CancellationToken ct);
}

/// <summary>An answer to a request the gate allowed. Only <see cref="GatedTransport"/> creates these, so
/// <see cref="ResponseParsers"/> (the only writer of <see cref="OfficialEvidence"/>) reads official answers only.</summary>
public sealed class OfficialResponse
{
    public OutboundRequest Request { get; }
    public QueryShape? Shape { get; }
    public RawHttpResponse Http { get; }
    internal OfficialResponse(OutboundRequest request, QueryShape? shape, RawHttpResponse http)
    {
        Request = request; Shape = shape; Http = http;
    }
}

/// <summary>
/// The only path to the network (design §5.1 layer 2): every request goes through <see cref="SendGate.Check"/> on
/// its final bytes, then through the global rate limits, then to the sender. A refusal throws
/// <see cref="GateRefused"/> and nothing goes out.
/// </summary>
public sealed class GatedTransport(SendGate gate, IHttpSender inner, RateLimiter limiter)
{
    public SendGate Gate { get; } = gate;
    public int Sent { get; private set; }

    public async Task<OfficialResponse> SendAsync(OutboundRequest request, CancellationToken ct)
    {
        var shape = Gate.Check(request);
        await limiter.WaitAsync(request.IsBlob, ct).ConfigureAwait(false);
        Sent++;
        var timeout = request.IsBlob ? Endpoints.BlobTimeout : Endpoints.ApiTimeout;
        int cap = request.IsBlob ? Endpoints.MaxBlobBytes
            : request.Url.EndsWith(Endpoints.RouterPath, StringComparison.Ordinal) ? Endpoints.MaxRouterReplyBytes
            : Endpoints.MaxApiReplyBytes;
        var http = await inner.SendAsync(request, timeout, cap, ct).ConfigureAwait(false);
        return new OfficialResponse(request, shape, http);
    }
}

/// <summary>
/// Global token buckets (design §9.5): /api (and the router) 1 request/s with a burst of 2, S3 4/s with a burst of 4.
/// The hard maxima (2/s and 8/s) are fixed here: a caller cannot raise them. Clock and delay are injectable.
/// </summary>
public sealed class RateLimiter
{
    public const double ApiHardMaxPerSecond = 2, BlobHardMaxPerSecond = 8;
    private readonly Bucket _api, _blob;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public RateLimiter(Func<DateTimeOffset> now, Func<TimeSpan, CancellationToken, Task>? delay = null,
        double apiPerSecond = 1, double blobPerSecond = 4)
    {
        _now = now;
        _delay = delay ?? ((d, ct) => Task.Delay(d, ct));
        _api = new Bucket(Math.Clamp(apiPerSecond, 0.01, ApiHardMaxPerSecond), 2, now());
        _blob = new Bucket(Math.Clamp(blobPerSecond, 0.01, BlobHardMaxPerSecond), 4, now());
    }

    public async Task WaitAsync(bool blob, CancellationToken ct)
    {
        var b = blob ? _blob : _api;
        while (true)
        {
            var wait = b.TryTake(_now());
            if (wait <= TimeSpan.Zero) return;
            await _delay(wait, ct).ConfigureAwait(false);
        }
    }

    private sealed class Bucket(double ratePerSecond, double burst, DateTimeOffset start)
    {
        private readonly double _burst = burst;
        private double _tokens = burst;
        private DateTimeOffset _last = start;

        public TimeSpan TryTake(DateTimeOffset now)
        {
            if (now > _last) { _tokens = Math.Min(_burst, _tokens + (now - _last).TotalSeconds * ratePerSecond); _last = now; }
            if (_tokens >= 1) { _tokens -= 1; return TimeSpan.Zero; }
            return TimeSpan.FromSeconds((1 - _tokens) / ratePerSecond);
        }
    }
}

/// <summary>
/// The real sender (design §7): HttpClient over SocketsHttpHandler, HTTP/1.1, no redirects, no cookies, no automatic
/// decompression (Data must stay byte-exact gzip), 15 s connect timeout, 2 connections per server, the OS's default
/// certificate validation (no custom callback, and there is no --insecure option), the system proxy respected.
/// The target's addresses must all be public after the tool's own DNS resolution (design §5.2): on a direct
/// connection the connect step checks the addresses it connects to; whenever a proxy may be used, the target name
/// is resolved and checked before the request is handed to HttpClient (behind a proxy the connect step only sees the
/// proxy). The only <see cref="HttpClient"/> user in the repository.
/// </summary>
public sealed class HttpClientSender : IHttpSender, IDisposable
{
    private readonly HttpClient _client;
    private readonly bool _useProxy;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    /// <param name="connect">Tests inject an in-memory connection here (never a socket).</param>
    /// <param name="useProxy">The system proxy is respected; tests turn it off so the in-memory peer sees origin-form.</param>
    /// <param name="proxy">Tests set an explicit proxy; null means the system proxy.</param>
    /// <param name="resolve">Tests inject a synthetic resolver for the target check; null means the OS resolver.</param>
    public HttpClientSender(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null, bool useProxy = true,
        IWebProxy? proxy = null, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _useProxy = useProxy;
        _resolve = resolve ?? ((h, ct) => Dns.GetHostAddressesAsync(h, ct));
        var handler = CreateHandler(connect, useProxy);
        if (proxy != null) handler.Proxy = proxy;
        _client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        _client.DefaultRequestHeaders.Clear();
    }

    public static SocketsHttpHandler CreateHandler(
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null, bool useProxy = true) => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = Endpoints.ConnectTimeout,
        MaxConnectionsPerServer = 2,
        UseProxy = useProxy,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = connect ?? PublicOnlyConnectAsync,
        SslOptions = new SslClientAuthenticationOptions(), // RemoteCertificateValidationCallback stays null: OS default
    };

    /// <summary>Resolve and connect; a direct connection to the target (not a proxy hop) is refused unless every
    /// resolved address is public (design §5.2 "after the tool's own DNS resolution"). A proxy hop is not checked
    /// here: <see cref="SendAsync"/> has already checked the target itself before any proxied request.</summary>
    public static async ValueTask<Stream> PublicOnlyConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        string host = ctx.DnsEndPoint.Host;
        bool proxyHop = !string.Equals(host, ctx.InitialRequestMessage.RequestUri?.Host, StringComparison.OrdinalIgnoreCase);
        IPAddress[] addrs;
        if (IPAddress.TryParse(host, out var lit)) addrs = [lit];
        else
        {
            try { addrs = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false); }
            catch (SocketException e) { throw new TransportFailure(FailureKind.Dns, $"DNS lookup of {host} failed: {e.SocketErrorCode}", e); }
        }
        if (addrs.Length == 0) throw new TransportFailure(FailureKind.Dns, $"DNS lookup of {host} returned nothing");
        if (!proxyHop && addrs.Any(a => !HostPolicy.IsPublic(a)))
            throw new TransportFailure(FailureKind.Refused, $"{host} resolves to a non-public address; refused");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addrs, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<RawHttpResponse> SendAsync(OutboundRequest r, TimeSpan timeout, int maxBodyBytes, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var msg = new HttpRequestMessage(new HttpMethod(r.Verb), new Uri(r.Url, UriKind.Absolute))
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (_useProxy) await CheckTargetIsPublicAsync(msg.RequestUri!.IdnHost, cts.Token, ct, timeout).ConfigureAwait(false);
        if (r.Body != null) msg.Content = new ByteArrayContent(r.Body);
        foreach (var (k, v) in r.Headers)
        {
            if (k == "Content-Type") { if (msg.Content != null) msg.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(v); }
            else msg.Headers.TryAddWithoutValidation(k, v);
        }
        try
        {
            using var resp = await _client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            var body = await ReadCappedAsync(resp, maxBodyBytes, cts.Token).ConfigureAwait(false);
            TimeSpan? retry = resp.Headers.RetryAfter?.Delta;
            return new RawHttpResponse((int)resp.StatusCode, body, resp.Headers.Location?.ToString(),
                resp.Content.Headers.ContentType?.MediaType, retry);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TransportFailure(FailureKind.Timeout, $"no complete answer within {timeout.TotalSeconds:0} s", e);
        }
        catch (HttpRequestException e)
        {
            for (Exception? x = e; x != null; x = x.InnerException)
            {
                if (x is TransportFailure tf) throw tf;
                if (x is AuthenticationException) throw new TransportFailure(FailureKind.Tls, "TLS failed: " + x.Message, e);
                if (x is SocketException se)
                    throw new TransportFailure(se.SocketErrorCode == SocketError.HostNotFound ? FailureKind.Dns : FailureKind.Connect,
                        $"connection failed: {se.SocketErrorCode}", e);
            }
            throw new TransportFailure(FailureKind.Other, "request failed: " + e.Message, e);
        }
        catch (IOException e)
        {
            // the connection dropped while the body was read (HttpIOException is an IOException, not an
            // HttpRequestException)
            throw new TransportFailure(FailureKind.Connect, "connection lost while reading the answer: " + e.Message, e);
        }
        catch (Exception e) when (e is not (TransportFailure or OperationCanceledException))
        {
            throw new TransportFailure(FailureKind.Other, "request failed: " + e.Message, e);
        }
    }

    /// <summary>Design §5.2: the target must resolve to public addresses only, also when a proxy carries the request
    /// (the proxy would otherwise resolve a router-supplied name to the player's LAN without any local check).</summary>
    private async Task CheckTargetIsPublicAsync(string host, CancellationToken linked, CancellationToken outer, TimeSpan timeout)
    {
        IPAddress[] addrs;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var lit)) addrs = [lit];
        else
        {
            try { addrs = await _resolve(host, linked).ConfigureAwait(false); }
            catch (SocketException e) { throw new TransportFailure(FailureKind.Dns, $"DNS lookup of {host} failed: {e.SocketErrorCode}", e); }
            catch (OperationCanceledException e) when (!outer.IsCancellationRequested)
            {
                throw new TransportFailure(FailureKind.Timeout, $"no DNS answer within {timeout.TotalSeconds:0} s", e);
            }
        }
        if (addrs.Length == 0) throw new TransportFailure(FailureKind.Dns, $"DNS lookup of {host} returned nothing");
        if (addrs.Any(a => !HostPolicy.IsPublic(a)))
            throw new TransportFailure(FailureKind.Refused, $"{host} resolves to a non-public address; refused");
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage resp, int max, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength is long len && len > max)
            throw new TransportFailure(FailureKind.TooLarge, $"answer of {len} bytes is over the {max} byte cap");
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > max) throw new TransportFailure(FailureKind.TooLarge, $"answer is over the {max} byte cap");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    public void Dispose() => _client.Dispose();
}
