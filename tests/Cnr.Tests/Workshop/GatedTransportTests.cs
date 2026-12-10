using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Channels;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopArchive.Official;
using static Cnr.Tests.Workshop.Fakes.SyntheticUgc;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §7 / §5.1: the transport. The gate runs before the sender; the HttpClient handler has no redirects, no
/// cookies, no decompression and the OS's own certificate validation; the bytes on the wire carry exactly the fixed
/// headers. The real HttpClient path is exercised over an IN-MEMORY connection (injected ConnectCallback): no socket
/// is opened by any test.
/// </summary>
public sealed class GatedTransportTests
{
    [Fact]
    public void Handler_configuration_matches_the_design()
    {
        using var h = HttpClientSender.CreateHandler();
        Assert.False(h.AllowAutoRedirect);
        Assert.False(h.UseCookies);
        Assert.Equal(DecompressionMethods.None, h.AutomaticDecompression);
        Assert.Equal(TimeSpan.FromSeconds(15), h.ConnectTimeout);
        Assert.Equal(2, h.MaxConnectionsPerServer);
        Assert.Null(h.SslOptions.RemoteCertificateValidationCallback);
        Assert.True(h.UseProxy);
        Assert.NotNull(h.ConnectCallback);
    }

    [Fact]
    public async Task A_refused_request_never_reaches_the_sender()
    {
        var f = new GateFixture().Seeded();
        int before = f.Fake.Requests.Count;
        var bad = OfficialRequests.ShareBlob(f.Targets.S3, BlobKind.Data, UserFileType.Weapon, 424242);
        await Assert.ThrowsAsync<GateRefused>(() => f.Transport.SendAsync(bad, CancellationToken.None));
        var write = SendGateTableTests.Req("POST", f.Targets.Frontend.Origin + "/api/ugc/CopyShareFile",
            SendGateTableTests.ApiBody(SendGateTableTests.UgcTypeUrl("CopyShareFile")));
        await Assert.ThrowsAsync<GateRefused>(() => f.Transport.SendAsync(write, CancellationToken.None));
        Assert.Equal(before, f.Fake.Requests.Count);
    }

    [Fact]
    public async Task Rate_limits_hold_inside_the_transport()
    {
        var now = DateTimeOffset.UnixEpoch;
        var waits = new List<TimeSpan>();
        var limiter = new RateLimiter(() => now, (d, _) => { waits.Add(d); now += d; return Task.CompletedTask; }, apiPerSecond: 50, blobPerSecond: 50);
        // api: burst 2, then capped at the hard maximum of 2/s even though 50/s was asked for
        for (int i = 0; i < 6; i++) await limiter.WaitAsync(blob: false, CancellationToken.None);
        Assert.Equal(4, waits.Count);
        Assert.All(waits, w => Assert.InRange(w.TotalSeconds, 0.49, 0.51));
        Assert.InRange((now - DateTimeOffset.UnixEpoch).TotalSeconds, 1.99, 2.01);
        // blobs: burst 4, hard max 8/s
        waits.Clear(); var t0 = now;
        for (int i = 0; i < 12; i++) await limiter.WaitAsync(blob: true, CancellationToken.None);
        Assert.InRange((now - t0).TotalSeconds, 0.99, 1.01);
    }

    [Fact]
    public async Task Wire_bytes_carry_exactly_the_fixed_headers_and_no_redirect_is_followed()
    {
        // http targets so the in-memory peer can read plain HTTP/1.1
        var reply = RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendProto: 1, s3Proto: 1)));
        var peer = new InMemoryHttpPeer();
        using var sender = new HttpClientSender(peer.Connect, useProxy: false);
        var gate = new SendGate(GatePolicy.Crawl(null, false, false), Front);
        gate.AcceptRouter(Cnr.WorkshopArchive.Official.RouterReply.Parse(reply));
        var transport = new GatedTransport(gate, sender, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask));

        peer.Respond = _ => (200, DefaultRankAnswer(), null);
        var req = OfficialRequests.GetShareFileRank(gate.Targets!.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12);
        var resp = await transport.SendAsync(req, CancellationToken.None);
        Assert.Equal(200, resp.Http.Status);
        Assert.Equal(DefaultRankAnswer(), resp.Http.Body);
        var seen = Assert.Single(peer.Requests);
        Assert.Equal("POST /api/ugc/GetShareFileRank HTTP/1.1", seen.RequestLine);
        Assert.Equal(req.Body, seen.Body);
        Assert.Equal(new[] { "content-length", "content-type", "host", "user-agent", "x-unity-version" },
            seen.Headers.Select(h => h.Key.ToLowerInvariant()).Order().ToArray());
        Assert.Equal(Endpoints.UserAgent, seen.Header("User-Agent"));
        Assert.Equal(Endpoints.UnityVersion, seen.Header("X-Unity-Version"));
        Assert.Equal(Endpoints.PostContentType, seen.Header("Content-Type"));
        Assert.Equal("frontend.example:8443", seen.Header("Host"));

        // feed the evidence, then a GET: no body, no Content-Type, and a 302 is returned as is (not followed)
        ResponseParsers.ShareList(gate.Evidence, resp, ResponseParsers.ParseApiResponse(resp.Http.Body));
        peer.Respond = _ => (302, [], "http://elsewhere.example/x");
        var get = OfficialRequests.ShareBlob(gate.Targets.S3, BlobKind.Preview, UserFileType.Weapon, 1001);
        var r2 = await transport.SendAsync(get, CancellationToken.None);
        Assert.Equal(302, r2.Http.Status);
        Assert.Equal("http://elsewhere.example/x", r2.Http.Location);
        Assert.Equal(2, peer.Requests.Count);
        var g = peer.Requests[1];
        Assert.Equal("GET /ugc/Share/Preview/UserFileWeapon/1001 HTTP/1.1", g.RequestLine);
        Assert.Equal(new[] { "host", "user-agent", "x-unity-version" }, g.Headers.Select(h => h.Key.ToLowerInvariant()).Order().ToArray());
        Assert.Empty(g.Body);
        Assert.All(peer.Connections, c => Assert.True(c is "frontend.example:8443" or "s3.example:80", c));
    }

    [Fact]
    public async Task Data_is_kept_byte_exact_and_oversized_answers_are_refused()
    {
        var reply = RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendProto: 1, s3Proto: 1)));
        var peer = new InMemoryHttpPeer();
        using var sender = new HttpClientSender(peer.Connect, useProxy: false);
        var gate = new SendGate(GatePolicy.Crawl(null, false, false), Front);
        gate.AcceptRouter(Cnr.WorkshopArchive.Official.RouterReply.Parse(reply));
        var transport = new GatedTransport(gate, sender, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask));
        peer.Respond = _ => (200, DefaultRankAnswer(), null);
        var resp = await transport.SendAsync(OfficialRequests.GetShareFileRank(gate.Targets!.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12), CancellationToken.None);
        ResponseParsers.ShareList(gate.Evidence, resp, ResponseParsers.ParseApiResponse(resp.Http.Body));

        byte[] gz = [0x1F, 0x8B, 0x08, 0x00, 1, 2, 3, 4, 5];
        peer.Respond = _ => (200, gz, null);
        peer.ExtraHeaders = "Content-Encoding: gzip\r\n";
        var d = await transport.SendAsync(OfficialRequests.ShareBlob(gate.Targets.S3, BlobKind.Data, UserFileType.Weapon, 1002), CancellationToken.None);
        Assert.Equal(gz, d.Http.Body); // not decompressed

        peer.ExtraHeaders = "";
        peer.Respond = _ => (200, new byte[Endpoints.MaxBlobBytes + 1], null);
        var ex = await Assert.ThrowsAsync<TransportFailure>(() => transport.SendAsync(OfficialRequests.ShareBlob(gate.Targets.S3, BlobKind.Data, UserFileType.Weapon, 1003), CancellationToken.None));
        Assert.Equal(FailureKind.TooLarge, ex.Kind);
    }

    [Fact]
    public async Task A_failing_connection_is_a_transport_failure()
    {
        var reply = RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendProto: 1, s3Proto: 1)));
        using var sender = new HttpClientSender((_, _) => throw new TransportFailure(FailureKind.Refused, "synthetic: no sockets in tests"), useProxy: false);
        var gate = new SendGate(GatePolicy.Probe(null), Front);
        gate.AcceptRouter(Cnr.WorkshopArchive.Official.RouterReply.Parse(reply));
        var transport = new GatedTransport(gate, sender, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask));
        var ex = await Assert.ThrowsAsync<TransportFailure>(() => transport.SendAsync(
            OfficialRequests.GetShareFileRank(gate.Targets!.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12), CancellationToken.None));
        Assert.Equal(FailureKind.Refused, ex.Kind);
    }

    [Fact]
    public async Task A_connection_cut_in_the_middle_of_the_body_is_a_transport_failure()
    {
        var reply = RouterReplyBytes(1, Group(0, "1", "product", DefaultServers(frontendProto: 1, s3Proto: 1)));
        var peer = new InMemoryHttpPeer { CutBodyAfter = 10 };
        using var sender = new HttpClientSender(peer.Connect, useProxy: false);
        var gate = new SendGate(GatePolicy.Probe(null), Front);
        gate.AcceptRouter(Cnr.WorkshopArchive.Official.RouterReply.Parse(reply));
        var transport = new GatedTransport(gate, sender, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask));
        peer.Respond = _ => (200, DefaultRankAnswer(), null); // Content-Length says the full size, 10 bytes arrive
        var ex = await Assert.ThrowsAsync<TransportFailure>(() => transport.SendAsync(
            OfficialRequests.GetShareFileRank(gate.Targets!.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12), CancellationToken.None));
        Assert.Equal(FailureKind.Connect, ex.Kind);
        Assert.Single(peer.Requests);
    }

    /// <summary>Design §5.2 behind a proxy: the connect step only sees the proxy, so the sender resolves the target
    /// itself first. Synthetic resolver and an explicit synthetic proxy; the connect callback never opens a socket.</summary>
    [Theory]
    [InlineData("10.0.0.5", false)]
    [InlineData("192.168.1.20", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("8.8.8.8", true)]
    public async Task Behind_a_proxy_the_target_must_still_resolve_to_public_addresses(string targetAddress, bool reachesProxy)
    {
        var connects = new List<string>();
        var resolved = new List<string>();
        using var sender = new HttpClientSender(
            (ctx, _) =>
            {
                lock (connects) connects.Add($"{ctx.DnsEndPoint.Host}:{ctx.DnsEndPoint.Port}");
                throw new TransportFailure(FailureKind.Connect, "synthetic: no sockets in tests");
            },
            useProxy: true, proxy: new WebProxy("http://proxy.synthetic.example:3128"),
            resolve: (host, _) =>
            {
                lock (resolved) resolved.Add(host);
                return Task.FromResult(host == FrontendHost ? new[] { IPAddress.Parse(targetAddress) } : [IPAddress.Parse("8.8.4.4")]);
            });
        var gate = new SendGate(GatePolicy.Probe(null), Front);
        gate.AcceptRouter(DefaultRouter());
        var transport = new GatedTransport(gate, sender, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask));
        var ex = await Assert.ThrowsAsync<TransportFailure>(() => transport.SendAsync(
            OfficialRequests.GetShareFileRank(gate.Targets!.Frontend, UserFileType.Weapon, RankType.Hot, SubRankType.All, 0, 0, 12), CancellationToken.None));
        Assert.Contains(FrontendHost, resolved);
        if (reachesProxy)
        {
            Assert.Equal(FailureKind.Connect, ex.Kind);
            Assert.Equal(["proxy.synthetic.example:3128"], connects.Distinct());
        }
        else
        {
            Assert.Equal(FailureKind.Refused, ex.Kind);
            Assert.Empty(connects); // nothing went to the proxy
        }
    }

    [Fact]
    public async Task Behind_a_proxy_a_failed_target_lookup_is_a_dns_failure()
    {
        int connects = 0;
        using var sender = new HttpClientSender((_, _) => { Interlocked.Increment(ref connects); throw new TransportFailure(FailureKind.Connect, "synthetic"); },
            useProxy: true, proxy: new WebProxy("http://proxy.synthetic.example:3128"),
            resolve: (_, _) => Task.FromException<IPAddress[]>(new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound)));
        var ex = await Assert.ThrowsAsync<TransportFailure>(() => sender.SendAsync(OfficialRequests.ServerCheck(Front, null),
            TimeSpan.FromSeconds(5), 1024, CancellationToken.None));
        Assert.Equal(FailureKind.Dns, ex.Kind);
        Assert.Equal(0, connects);
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("15.197.178.44", true)]
    [InlineData("2600:1f18::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.0.1", false)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("100.128.0.1", true)]
    [InlineData("0.1.2.3", false)]
    [InlineData("224.0.0.251", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("::1", false)]
    [InlineData("::", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("2001:db8::1", false)]
    [InlineData("64:ff9b::a00:1", false)]
    public void Public_address_policy(string ip, bool expected) =>
        Assert.Equal(expected, HostPolicy.IsPublic(IPAddress.Parse(ip)));

    /// <summary>
    /// A tiny HTTP/1.1 peer over in-memory streams: it records each request (request line, headers, body) and answers
    /// with the configured status and body. Used as the injected ConnectCallback, so no socket exists.
    /// </summary>
    private sealed class InMemoryHttpPeer
    {
        public sealed record Seen(string RequestLine, List<KeyValuePair<string, string>> Headers, byte[] Body)
        {
            public string? Header(string name) => Headers.FirstOrDefault(h => string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
        }

        public List<Seen> Requests { get; } = new();
        public List<string> Connections { get; } = new();
        public Func<Seen, (int Status, byte[] Body, string? Location)> Respond { get; set; } = _ => (200, [], null);
        public string ExtraHeaders { get; set; } = "";
        /// <summary>When set, only this many body bytes are sent and then the connection is closed.</summary>
        public int? CutBodyAfter { get; set; }

        public ValueTask<Stream> Connect(SocketsHttpConnectionContext ctx, CancellationToken ct)
        {
            lock (Connections) Connections.Add($"{ctx.DnsEndPoint.Host}:{ctx.DnsEndPoint.Port}");
            var toServer = Channel.CreateUnbounded<byte[]>();
            var toClient = Channel.CreateUnbounded<byte[]>();
            _ = Task.Run(() => Serve(new ChannelStream(toServer.Reader, toClient.Writer)));
            return ValueTask.FromResult<Stream>(new ChannelStream(toClient.Reader, toServer.Writer));
        }

        private async Task Serve(ChannelStream s)
        {
            var buf = new List<byte>();
            var one = new byte[4096];
            try
            {
                while (true)
                {
                    int headEnd;
                    while ((headEnd = IndexOf(buf, "\r\n\r\n"u8.ToArray())) < 0)
                    {
                        int n = await s.ReadAsync(one);
                        if (n == 0) return;
                        buf.AddRange(one.AsSpan(0, n).ToArray());
                    }
                    var head = Encoding.ASCII.GetString(buf.GetRange(0, headEnd).ToArray()).Split("\r\n");
                    buf.RemoveRange(0, headEnd + 4);
                    var headers = head.Skip(1).Select(l => { int c = l.IndexOf(':'); return new KeyValuePair<string, string>(l[..c], l[(c + 1)..].Trim()); }).ToList();
                    int len = int.Parse(headers.FirstOrDefault(h => h.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Value ?? "0");
                    while (buf.Count < len)
                    {
                        int n = await s.ReadAsync(one);
                        if (n == 0) return;
                        buf.AddRange(one.AsSpan(0, n).ToArray());
                    }
                    var body = buf.GetRange(0, len).ToArray();
                    buf.RemoveRange(0, len);
                    var seen = new Seen(head[0], headers, body);
                    lock (Requests) Requests.Add(seen);
                    var (status, rb, loc) = Respond(seen);
                    var sb = new StringBuilder($"HTTP/1.1 {status} X\r\nContent-Length: {rb.Length}\r\n{ExtraHeaders}");
                    if (loc != null) sb.Append($"Location: {loc}\r\n");
                    sb.Append("\r\n");
                    await s.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()));
                    if (CutBodyAfter is int cut && cut < rb.Length)
                    {
                        await s.WriteAsync(rb.AsMemory(0, cut));
                        s.Dispose(); // the peer drops the connection in the middle of the body
                        return;
                    }
                    await s.WriteAsync(rb);
                }
            }
            catch (Exception e) when (e is IOException or ChannelClosedException or OperationCanceledException) { }
        }

        private static int IndexOf(List<byte> b, byte[] pat)
        {
            for (int i = 0; i + pat.Length <= b.Count; i++)
            {
                int k = 0;
                while (k < pat.Length && b[i + k] == pat[k]) k++;
                if (k == pat.Length) return i;
            }
            return -1;
        }
    }

    /// <summary>A duplex stream over two channels of byte chunks.</summary>
    private sealed class ChannelStream(ChannelReader<byte[]> reader, ChannelWriter<byte[]> writer) : Stream
    {
        private byte[] _cur = [];
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override void Write(byte[] buffer, int offset, int count) => writer.TryWrite(buffer.AsSpan(offset, count).ToArray());

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_pos >= _cur.Length)
            {
                if (!await reader.WaitToReadAsync(ct)) return 0;
                if (reader.TryRead(out var next)) { _cur = next; _pos = 0; }
            }
            int n = Math.Min(buffer.Length, _cur.Length - _pos);
            _cur.AsMemory(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            writer.TryWrite(buffer.ToArray());
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            writer.TryWrite(buffer.AsSpan(offset, count).ToArray());
            return Task.CompletedTask;
        }

        protected override void Dispose(bool disposing) { writer.TryComplete(); base.Dispose(disposing); }
    }
}
