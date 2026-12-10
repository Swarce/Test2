using System.Runtime.InteropServices;
using System.Text;
using Cnr.Official;

namespace Cnr.Embedded.Live;

/// <summary>
/// The phone's HTTPS transport (design §L.2.4-§L.2.6): an <see cref="IHttpSender"/> over libcnrboot's JNI bridge
/// (Java HttpsURLConnection, platform TLS). It is a dumb pipe BELOW the gate: the only way to get one in production
/// is <see cref="CreateGated"/> (called by LiveWiring.Create), which wraps it in a <see cref="GatedTransport"/> at once, so the managed
/// <see cref="SendGate"/> stays the authority on every byte that leaves the phone (design §L.4.4). The PC tool's
/// HttpClientSender is the .NET HttpClient transport for desktop and tests; it is never linked into libcnrsrv.
///
/// <para>Each call runs on a dedicated <see cref="LiveIo"/> thread (a JNI call blocks and cannot be cancelled). The
/// worker owns everything native: it allocates the UTF-8 strings, header arrays and body copy, makes the call, copies
/// the answer into managed memory and calls the table's free exactly once, all before it finishes. A caller that gives
/// up (deadline, cancellation) simply stops waiting; the worker still completes and frees, so an abandoned call never
/// leaks and never frees twice. An item still queued when its caller gave up is dropped unsent.</para>
///
/// <para>What the bridge sends besides <see cref="OutboundRequest.Headers"/>: always <see cref="BridgeAddedHeader"/>
/// (checker C11: it is part of the sent set) and what the platform itself adds (Host, Connection, Content-Length;
/// expected; to be confirmed on a device). The bridge refuses any other header name, plain http (except its loopback
/// self-check), CR/LF and oversized values (https_pure.h), so a request the gate let through but the bridge does not
/// like comes back as a <see cref="TransportFailure"/>, never as a different request.</para>
/// </summary>
internal sealed class NativeHttpsSender : IHttpSender
{
    /// <summary>Added by the bridge to every request, after the caller's headers (Data must arrive as stored).</summary>
    public static readonly KeyValuePair<string, string> BridgeAddedHeader = new("Accept-Encoding", "identity");

    /// <summary>The bridge's own response cap (CNR_HTTPS_MAX_RESP).</summary>
    public const int MaxResponseBytes = 32 << 20;

    private readonly NativeTransportFns _fns;
    private readonly LiveIo _io;

    internal NativeHttpsSender(NativeTransportFns fns, LiveIo io)
    {
        _fns = fns;
        _io = io;
    }

    /// <summary>A gated transport over the native bridge, or null when libcnrboot handed over no table (an older
    /// loader, the desktop host, tests): then there is no live workshop at all.</summary>
    public static GatedTransport? TryCreateGated(SendGate gate, RateLimiter limiter, LiveIo? io = null)
    {
        var fns = NativeTransport.Current;
        return fns is null ? null : CreateGated(fns, gate, limiter, io ?? LiveIo.Shared);
    }

    internal static GatedTransport CreateGated(NativeTransportFns fns, SendGate gate, RateLimiter limiter, LiveIo io) =>
        new(gate, new NativeHttpsSender(fns, io), limiter);

    public async Task<RawHttpResponse> SendAsync(OutboundRequest request, TimeSpan timeout, int maxBodyBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero) throw new TransportFailure(FailureKind.Timeout, "no time left for the request");
        uint cap = (uint)Math.Clamp(maxBodyBytes, 1, MaxResponseBytes);
        uint readMs = ClampMs(timeout);
        uint connectMs = ClampMs(timeout < Endpoints.ConnectTimeout ? timeout : Endpoints.ConnectTimeout);

        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_io.TryRun(() => Call(request.Verb, request.Url, request.Headers, request.Body, connectMs, readMs, cap), abandon.Token, out var task))
            throw new TransportFailure(FailureKind.Busy, "the live I/O queue is full");
        NativeResult res;
        try
        {
            res = await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException e)
        {
            abandon.Cancel(); // a still-queued item is dropped unsent; a running one completes and frees by itself
            throw new TransportFailure(FailureKind.Timeout, $"no complete answer within {timeout.TotalSeconds:0} s", e);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            abandon.Cancel();
            throw;
        }
        catch (OperationCanceledException e)
        {
            throw new TransportFailure(FailureKind.Busy, "the live I/O pool is shut down", e);
        }
        catch (Exception e) when (e is not TransportFailure)
        {
            throw new TransportFailure(FailureKind.Other, "the native request could not be prepared", e);
        }
        return ToResponse(res, (int)cap);
    }

    /// <summary>The status-page self-check (checker C2): a GET to the bridge's one allowed plain-http URL,
    /// <c>http://127.0.0.1:&lt;port&gt;/cnr/bridge-echo</c>. On the device the platform is expected to refuse cleartext
    /// (targetSdk 36, no network-security config), so the expected answer is <see cref="NativeHttpsError.Io"/> with
    /// <c>java.net.UnknownServiceException</c> in logcat: that proves JavaVM discovery, attach/detach, the JNI sequence
    /// and the exception mapping without any network. Never contacts an official host; not an official request, so it
    /// does not pass the gate (the bridge itself accepts no other plain-http URL), and no OutboundRequest is built for
    /// it (only the library's typed builders make those).</summary>
    public async Task<NativeHttpsError> BridgeEchoCheckAsync(int httpPort, CancellationToken ct)
    {
        if (httpPort is < 1 or > 65535) return NativeHttpsError.Args;
        string url = $"http://127.0.0.1:{httpPort}/cnr/bridge-echo";
        KeyValuePair<string, string>[] headers = [new("User-Agent", Endpoints.UserAgent), new("X-Unity-Version", Endpoints.UnityVersion)];
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!_io.TryRun(() => Call("GET", url, headers, null, 2000, 2000, 4096), abandon.Token, out var task)) return NativeHttpsError.Busy;
        try
        {
            return (NativeHttpsError)(await task.WaitAsync(TimeSpan.FromSeconds(10), ct).ConfigureAwait(false)).Rc;
        }
        catch (TimeoutException) { abandon.Cancel(); return NativeHttpsError.Timeout; }
    }

    /// <summary>The status page's self-check over the handed-over table (the sender is made here, so no other type
    /// ever constructs one outside a gated transport).</summary>
    internal static Task<NativeHttpsError> SelfCheckAsync(NativeTransportFns fns, int httpPort, CancellationToken ct) =>
        new NativeHttpsSender(fns, LiveIo.Shared).BridgeEchoCheckAsync(httpPort, ct);

    private static uint ClampMs(TimeSpan t) => (uint)Math.Clamp(t.TotalMilliseconds, 500, 20000);

    /// <summary>What a worker copied out of one native answer (all managed; nothing native survives the call).</summary>
    internal readonly record struct NativeResult(int Rc, int Status, byte[]? Body, string ContentType, string ContentEncoding, string Location);

    // Runs on a LiveIo thread. Allocates, calls, copies and frees; never lets a native pointer escape.
    private unsafe NativeResult Call(string verb, string url, IReadOnlyList<KeyValuePair<string, string>> headers, byte[]? reqBody,
        uint connectMs, uint readMs, uint cap)
    {
        var allocs = new List<nint>(12);
        try
        {
            int n = headers.Count;
            var names = (nint*)Alloc(allocs, (nuint)(Math.Max(1, n) * sizeof(nint)));
            var values = (nint*)Alloc(allocs, (nuint)(Math.Max(1, n) * sizeof(nint)));
            for (int i = 0; i < n; i++)
            {
                names[i] = Utf8(allocs, headers[i].Key);
                values[i] = Utf8(allocs, headers[i].Value);
            }
            nint body = 0;
            int bodyLen = reqBody?.Length ?? 0;
            if (bodyLen > 0)
            {
                body = Alloc(allocs, (nuint)bodyLen);
                reqBody.AsSpan().CopyTo(new Span<byte>((void*)body, bodyLen));
            }
            var req = new CnrHttpsReq
            {
                Abi = NativeTransport.Abi,
                Size = (uint)sizeof(CnrHttpsReq),
                Method = Utf8(allocs, verb),
                Url = Utf8(allocs, url),
                HdrNames = (nint)names,
                HdrValues = (nint)values,
                HdrCount = (uint)n,
                Body = body,
                BodyLen = (uint)bodyLen,
                ConnectMs = connectMs,
                ReadMs = readMs,
                MaxResp = cap,
            };
            CnrHttpsResp resp = default;
            int rc = ((delegate* unmanaged[Cdecl]<CnrHttpsReq*, CnrHttpsResp*, int>)_fns.Request)(&req, &resp);
            try
            {
                if (rc == 0 && resp.Error != 0) rc = resp.Error;
                byte[]? bytes = null;
                if (rc == 0 && resp.Body != 0 && resp.BodyLen > 0)
                {
                    if (resp.BodyLen > cap) rc = (int)NativeHttpsError.TooLarge; // defence: the bridge already caps
                    else bytes = new ReadOnlySpan<byte>((void*)resp.Body, (int)resp.BodyLen).ToArray();
                }
                return new NativeResult(rc, resp.Status, bytes, Ascii(resp.ContentType, 96), Ascii(resp.ContentEncoding, 32),
                    Ascii(resp.Location, 256));
            }
            finally
            {
                // exactly once per completed native call, whatever the outcome (the bridge's free is NULL-safe)
                ((delegate* unmanaged[Cdecl]<CnrHttpsResp*, void>)_fns.Free)(&resp);
            }
        }
        finally
        {
            foreach (var p in allocs) NativeMemory.Free((void*)p);
        }
    }

    private static unsafe nint Alloc(List<nint> allocs, nuint size)
    {
        var p = (nint)NativeMemory.Alloc(size);
        allocs.Add(p);
        return p;
    }

    private static unsafe nint Utf8(List<nint> allocs, string s)
    {
        int len = Encoding.UTF8.GetByteCount(s);
        var p = (byte*)Alloc(allocs, (nuint)len + 1);
        Encoding.UTF8.GetBytes(s, new Span<byte>(p, len));
        p[len] = 0;
        return (nint)p;
    }

    private static unsafe string Ascii(byte* p, int cap)
    {
        int n = 0;
        while (n < cap && p[n] != 0) n++;
        return Encoding.ASCII.GetString(p, n);
    }

    internal static RawHttpResponse ToResponse(NativeResult res, int cap)
    {
        if (res.Rc != 0) throw Failure((NativeHttpsError)res.Rc);
        if (res.Status is < 100 or > 999) throw new TransportFailure(FailureKind.Other, "the bridge returned no HTTP status");
        var body = res.Body ?? [];
        if (body.Length > cap) throw new TransportFailure(FailureKind.TooLarge, $"answer is over the {cap} byte cap");
        string? mediaType = res.ContentType.Length == 0 ? null : res.ContentType.Split(';')[0].Trim();
        // Retry-After is not carried by ABI 1: a 429 then uses the caller's default pause (design §L.3.7).
        return new RawHttpResponse(res.Status, body, res.Location.Length == 0 ? null : res.Location,
            string.IsNullOrEmpty(mediaType) ? null : mediaType);
    }

    /// <summary>Design §L.2.5, managed side. No host, path or Java message is in the text.</summary>
    internal static TransportFailure Failure(NativeHttpsError e) => e switch
    {
        NativeHttpsError.Connect => new(FailureKind.Connect, "bridge: no connection (unknown host, refused or no route)"),
        NativeHttpsError.Tls => new(FailureKind.Tls, "bridge: the TLS handshake or session failed"),
        NativeHttpsError.Timeout => new(FailureKind.Timeout, "bridge: the platform timed out"),
        NativeHttpsError.Io => new(FailureKind.Connect, "bridge: the connection failed or was lost"),
        NativeHttpsError.TooLarge => new(FailureKind.TooLarge, "bridge: the answer was over the size cap"),
        NativeHttpsError.Busy => new(FailureKind.Busy, "bridge: too many requests in flight"),
        NativeHttpsError.Unavailable => new(FailureKind.Unavailable, "bridge: no platform HTTPS in this process"),
        NativeHttpsError.Disabled => new(FailureKind.Unavailable, "bridge: switched off by the kill-switch marker"),
        NativeHttpsError.Args => new(FailureKind.Other, "bridge: the request broke a bridge rule; nothing was sent"),
        NativeHttpsError.Java => new(FailureKind.Other, "bridge: unexpected Java failure"),
        _ => new(FailureKind.Other, $"bridge: unknown error {(int)e}"),
    };
}
