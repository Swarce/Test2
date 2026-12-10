using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using Cnr.Official;

namespace Cnr.WorkshopArchive.Net;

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
