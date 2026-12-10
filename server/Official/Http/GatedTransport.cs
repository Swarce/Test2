namespace Cnr.Official;

/// <summary>An HTTP answer as received: status, body bytes (capped), and the few headers the tool logs.</summary>
public sealed record RawHttpResponse(int Status, byte[] Body, string? Location = null, string? ContentType = null,
    TimeSpan? RetryAfter = null);

/// <summary>Why a request got no HTTP answer at all. <see cref="Busy"/> and <see cref="Unavailable"/> come only from
/// the phone's native HTTPS bridge (design §L.2.5): Busy = the bridge already has its maximum of requests in flight
/// (answer local-only at once, no retry); Unavailable = no platform transport in this process, or the kill-switch
/// marker is present (live off for this process).</summary>
public enum FailureKind { Dns, Connect, Tls, Timeout, TooLarge, Refused, Other, Busy, Unavailable }

/// <summary>A request that got no HTTP answer (DNS, TCP, TLS, timeout, an oversized body).</summary>
public sealed class TransportFailure(FailureKind kind, string message, Exception? inner = null) : Exception(message, inner)
{
    public FailureKind Kind { get; } = kind;
}

/// <summary>
/// The seam BELOW the gate: the PC tool's HttpClientSender (the .NET HttpClient transport for desktop and tests), the
/// phone's native HTTPS bridge (hosts/embedded/Live/NativeHttpsSender over libcnrboot), or a fake in tests. Only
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
    private int _sent;
    public int Sent => Volatile.Read(ref _sent);

    public Task<OfficialResponse> SendAsync(OutboundRequest request, CancellationToken ct) => SendAsync(request, null, ct);

    /// <param name="timeout">A shorter per-request timeout (the phone's live budgets, design §L.3.7); never longer than
    /// the defaults (<see cref="Endpoints.ApiTimeout"/>, <see cref="Endpoints.BlobTimeout"/>).</param>
    public async Task<OfficialResponse> SendAsync(OutboundRequest request, TimeSpan? timeout, CancellationToken ct)
    {
        var shape = Gate.Check(request);
        await limiter.WaitAsync(request.IsBlob, ct).ConfigureAwait(false);
        Interlocked.Increment(ref _sent);
        var max = request.IsBlob ? Endpoints.BlobTimeout : Endpoints.ApiTimeout;
        var t = timeout is { } x && x > TimeSpan.Zero && x < max ? x : max;
        int cap = request.IsBlob ? Endpoints.MaxBlobBytes
            : request.Url.EndsWith(Endpoints.RouterPath, StringComparison.Ordinal) ? Endpoints.MaxRouterReplyBytes
            : Endpoints.MaxApiReplyBytes;
        var http = await inner.SendAsync(request, t, cap, ct).ConfigureAwait(false);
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
            TimeSpan wait;
            lock (b) wait = b.TryTake(_now()); // thread-safe: the phone sends previews concurrently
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

/// <summary>Plain words for a <see cref="FailureKind"/>, for logs and the probe's decision file (no host, path or value).</summary>
public static class TransportText
{
    /// <summary>The kind of a transport failure with a fixed text. The exception message is NOT part of it: it can name
    /// the player's proxy (a DNS or CONNECT failure of the proxy hop), which can identify their employer or network.</summary>
    public static string PublicError(TransportFailure tf) => tf.Kind + ": " + FailureText(tf.Kind);

    public static string FailureText(FailureKind k) => k switch
    {
        FailureKind.Dns => "a server name could not be resolved",
        FailureKind.Connect => "no connection could be made, or it was lost",
        FailureKind.Tls => "the secure (TLS) connection failed",
        FailureKind.Timeout => "no complete answer in time",
        FailureKind.TooLarge => "the answer was over the size cap",
        FailureKind.Refused => "refused locally: a server name resolved to a non-public address",
        FailureKind.Busy => "the phone's HTTPS bridge was busy",
        FailureKind.Unavailable => "the phone's HTTPS bridge is unavailable or switched off",
        _ => "the request failed",
    };
}
