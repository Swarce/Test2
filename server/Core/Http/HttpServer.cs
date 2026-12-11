using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Cnr.Core.Http;

/// <summary>
/// Minimal HTTP/1.1 server for the game's UnityWebRequest traffic. Binds to loopback only,
/// supports keep-alive, Content-Length and chunked request bodies. No TLS: the patcher switches
/// the client to http:// at the redirect point.
/// </summary>
public sealed class HttpServer : IAsyncDisposable
{
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxBodyBytes = 64 * 1024 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);

    private readonly Func<HttpRequest, Task<HttpResponse>> _handler;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;

    public int Port { get; private set; }

    public HttpServer(Func<HttpRequest, Task<HttpResponse>> handler) => _handler = handler;

    /// <summary>Bind to the first free port of <paramref name="ports"/> and start serving. Returns the port in use.</summary>
    public int Start(string bindAddress, IEnumerable<int> ports)
    {
        var ip = IPAddress.Parse(bindAddress);
        Exception? last = null;
        foreach (var port in ports)
        {
            try
            {
                var l = new TcpListener(ip, port);
                // Windows lets a second process share a port with SO_REUSEADDR; ask for exclusive use there instead.
                if (OperatingSystem.IsWindows()) l.ExclusiveAddressUse = true;
                else l.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                l.Start(64);
                _listener = l;
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
                break;
            }
            catch (SocketException e)
            {
                last = e;
                Log.Warn("http", $"port {port} unavailable: {e.SocketErrorCode}");
            }
        }
        if (_listener == null) throw new InvalidOperationException("no HTTP port available", last);
        Log.Info("http", $"listening on http://{bindAddress}:{Port}");
        _acceptLoop = Task.Run(AcceptLoop);
        return Port;
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener!.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception e)
            {
                // e.g. out of file handles: back off instead of spinning
                Log.Warn("http", $"accept failed: {e.Message}");
                try { await Task.Delay(200, _cts.Token); } catch (OperationCanceledException) { break; }
                continue;
            }
            _ = Task.Run(() => Serve(client));
        }
    }

    private async Task Serve(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        var reader = new BufferedReader(stream);
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                idle.CancelAfter(IdleTimeout);
                HttpRequest? req;
                try { req = await ReadRequest(reader, idle.Token, stream); }
                catch (HttpParseException e)
                {
                    Log.Warn("http", $"bad request: {e.Message}");
                    await WriteResponse(stream, HttpResponse.Text(e.Message, e.Status), keepAlive: false);
                    return;
                }
                if (req == null) return; // peer closed

                var sw = Stopwatch.StartNew();
                HttpResponse resp;
                try { resp = await _handler(req); }
                catch (Exception e)
                {
                    Log.Error("http", $"handler failed for {req.Method} {req.Path}", e);
                    Stats.Inc("http.error");
                    resp = HttpResponse.Text("internal error", 500);
                }
                var connection = req.Header("Connection") ?? "";
                var keepAlive = req.Version == "HTTP/1.0"
                    ? connection.Contains("keep-alive", StringComparison.OrdinalIgnoreCase)
                    : !connection.Contains("close", StringComparison.OrdinalIgnoreCase);
                await WriteResponse(stream, resp, keepAlive, headOnly: req.Method == "HEAD");
                Stats.Inc("http.req");
                Log.Write(resp.Quiet ? LogLevel.Debug : LogLevel.Info, "req",
                    $"{req.Method} {req.Path} in={req.Body.Length} -> {resp.Status} out={resp.Body.Length} {sw.ElapsedMilliseconds}ms"
                    + (resp.LogNote != null ? $" ({resp.LogNote})" : ""));
                if (!keepAlive) return;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (Exception e) { Log.Warn("http", $"connection error: {e.Message}"); }
    }

    internal static async Task<HttpRequest?> ReadRequest(BufferedReader r, CancellationToken ct, Stream? interim = null)
    {
        var requestLine = await r.ReadLine(MaxHeaderBytes, ct);
        if (requestLine == null) return null;
        while (requestLine.Length == 0) // tolerate stray CRLF between requests
        {
            requestLine = await r.ReadLine(MaxHeaderBytes, ct);
            if (requestLine == null) return null;
        }
        var parts = requestLine.Split(' ');
        if (parts.Length != 3 || !parts[2].StartsWith("HTTP/1.", StringComparison.Ordinal))
            throw new HttpParseException(400, "malformed request line");

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var headerBytes = requestLine.Length;
        while (true)
        {
            var line = await r.ReadLine(MaxHeaderBytes, ct) ?? throw new HttpParseException(400, "truncated headers");
            if (line.Length == 0) break;
            headerBytes += line.Length;
            if (headerBytes > MaxHeaderBytes) throw new HttpParseException(400, "headers too large");
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new HttpParseException(400, "malformed header");
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var prev) ? prev + ", " + value : value;
        }

        // Clients such as libcurl send "Expect: 100-continue" and wait for this before sending a body.
        var chunked = headers.TryGetValue("Transfer-Encoding", out var teValue) && teValue.Contains("chunked", StringComparison.OrdinalIgnoreCase);
        if (headers.TryGetValue("Content-Length", out var clValue) && long.TryParse(clValue, out var clLen) && clLen > MaxBodyBytes)
            throw new HttpParseException(413, "body too large");
        if (interim != null && headers.TryGetValue("Expect", out var expect) && expect.Contains("100-continue", StringComparison.OrdinalIgnoreCase)
            && (chunked || (long.TryParse(clValue, out var expected) && expected > 0)))
        {
            await interim.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), ct);
            await interim.FlushAsync(ct);
        }

        byte[] body = [];
        if (chunked)
        {
            body = await ReadChunked(r, ct);
        }
        else if (headers.TryGetValue("Content-Length", out var cl))
        {
            if (!long.TryParse(cl, out var len) || len < 0) throw new HttpParseException(400, "bad Content-Length");
            if (len > MaxBodyBytes) throw new HttpParseException(413, "body too large");
            body = await r.ReadExactly((int)len, ct);
        }

        var target = parts[1];
        var q = target.IndexOf('?');
        return new HttpRequest
        {
            Method = parts[0].ToUpperInvariant(),
            Version = parts[2],
            Path = Uri.UnescapeDataString(q >= 0 ? target[..q] : target),
            Query = q >= 0 ? target[(q + 1)..] : "",
            Headers = headers,
            Body = body,
        };
    }

    private static async Task<byte[]> ReadChunked(BufferedReader r, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        while (true)
        {
            var sizeLine = await r.ReadLine(1024, ct) ?? throw new HttpParseException(400, "truncated chunk");
            var semi = sizeLine.IndexOf(';');
            var hex = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                throw new HttpParseException(400, "bad chunk size");
            if (size == 0)
            {
                // trailers until empty line
                while ((await r.ReadLine(MaxHeaderBytes, ct) ?? "").Length > 0) { }
                return ms.ToArray();
            }
            if (ms.Length + size > MaxBodyBytes) throw new HttpParseException(413, "body too large");
            ms.Write(await r.ReadExactly(size, ct));
            if (await r.ReadLine(2, ct) != "") throw new HttpParseException(400, "missing chunk terminator");
        }
    }

    internal static async Task WriteResponse(Stream s, HttpResponse resp, bool keepAlive, bool headOnly = false)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(resp.Status).Append(' ').Append(HttpResponse.Reason(resp.Status)).Append("\r\n");
        sb.Append("Content-Type: ").Append(resp.ContentType).Append("\r\n");
        sb.Append("Content-Length: ").Append(resp.Body.Length).Append("\r\n");
        sb.Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n");
        foreach (var (k, v) in resp.Headers) sb.Append(k).Append(": ").Append(v).Append("\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
        if (resp.Body.Length > 0 && !headOnly) await s.WriteAsync(resp.Body);
        await s.FlushAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        if (_acceptLoop != null) { try { await _acceptLoop; } catch { } }
        _cts.Dispose();
    }
}

public sealed class HttpParseException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>Buffered reads of CRLF lines and exact byte counts from a stream.</summary>
internal sealed class BufferedReader(Stream s)
{
    private readonly byte[] _buf = new byte[16 * 1024];
    private int _pos, _len;

    private async Task<bool> Fill(CancellationToken ct)
    {
        if (_pos < _len) return true;
        _pos = 0;
        _len = await s.ReadAsync(_buf, ct);
        return _len > 0;
    }

    /// <summary>Read one line without its CRLF (bare LF accepted). Null at clean end of stream.</summary>
    public async Task<string?> ReadLine(int max, CancellationToken ct)
    {
        var line = new List<byte>(128);
        while (true)
        {
            if (!await Fill(ct)) return line.Count == 0 ? null : throw new HttpParseException(400, "unexpected end of stream");
            var b = _buf[_pos++];
            if (b == (byte)'\n')
            {
                if (line.Count > 0 && line[^1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                return Encoding.Latin1.GetString(line.ToArray());
            }
            line.Add(b);
            if (line.Count > max) throw new HttpParseException(400, "line too long");
        }
    }

    public async Task<byte[]> ReadExactly(int count, CancellationToken ct)
    {
        var result = new byte[count];
        var off = 0;
        while (off < count)
        {
            if (!await Fill(ct)) throw new HttpParseException(400, "unexpected end of body");
            var n = Math.Min(count - off, _len - _pos);
            Buffer.BlockCopy(_buf, _pos, result, off, n);
            _pos += n; off += n;
        }
        return result;
    }
}
