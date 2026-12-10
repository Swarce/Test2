using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Cnr.Embedded;
using Cnr.Embedded.Live;
using Cnr.Official;
using Cnr.Tests.Workshop.Fakes;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §L.2.4-§L.2.6 / §L.5(b), checker C1/C11/C12: the managed side of libcnrboot's HTTPS bridge. The native table
/// is a FAKE made of [UnmanagedCallersOnly] functions in this assembly (called through the same
/// <c>delegate* unmanaged[Cdecl]</c> pointers as on the phone): it records what it receives, answers from a script
/// with malloc'd bodies (NativeMemory) and counts frees. No libcnrboot, no Java, no network anywhere. The layouts are
/// pinned against the comment in https_bridge.h, which the C side pins with _Static_assert.
/// </summary>
public sealed class NativeHttpsSenderTests : IDisposable
{
    // ------------------------------------------------------------------ the fake native transport (static: the
    // tests of this assembly run one class at a time, see Parallelization.cs)
    private static readonly object Mu = new();
    private static readonly List<Seen> Calls = [];
    private static int _frees, _liveBodies;
    private static Func<Seen, Answer> _script = _ => new Answer(0, 200, [1, 2, 3], "application/octet-stream", "", "");
    private static ManualResetEventSlim? _block;

    private sealed record Seen(uint Abi, uint Size, string Method, string Url, (string, string)[] Headers, byte[]? Body,
        uint ConnectMs, uint ReadMs, uint MaxResp);

    private sealed record Answer(int Rc, int Status, byte[]? Body, string ContentType, string ContentEncoding, string Location);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FakeRequest(CnrHttpsReq* req, CnrHttpsResp* resp)
    {
        *resp = default;
        var hs = new (string, string)[req->HdrCount];
        for (int i = 0; i < hs.Length; i++)
            hs[i] = (Str(((nint*)req->HdrNames)[i]), Str(((nint*)req->HdrValues)[i]));
        byte[]? body = req->Body == 0 ? null : new ReadOnlySpan<byte>((void*)req->Body, (int)req->BodyLen).ToArray();
        var seen = new Seen(req->Abi, req->Size, Str(req->Method), Str(req->Url), hs, body, req->ConnectMs, req->ReadMs, req->MaxResp);
        Func<Seen, Answer> script;
        lock (Mu) { Calls.Add(seen); script = _script; }
        _block?.Wait(TimeSpan.FromSeconds(10));
        var a = script(seen);
        resp->Status = a.Status;
        resp->Error = a.Rc;
        if (a.Rc == 0 && a.Body is { Length: > 0 })
        {
            var p = (byte*)NativeMemory.Alloc((nuint)a.Body.Length);
            a.Body.CopyTo(new Span<byte>(p, a.Body.Length));
            resp->Body = (nint)p;
            resp->BodyLen = (uint)a.Body.Length;
            Interlocked.Increment(ref _liveBodies);
        }
        Put(resp->ContentType, 96, a.ContentType);
        Put(resp->ContentEncoding, 32, a.ContentEncoding);
        Put(resp->Location, 256, a.Location);
        return a.Rc;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void FakeFree(CnrHttpsResp* resp)
    {
        Interlocked.Increment(ref _frees);
        if (resp->Body != 0)
        {
            NativeMemory.Free((void*)resp->Body);
            Interlocked.Decrement(ref _liveBodies);
        }
        resp->Body = 0;
        resp->BodyLen = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int FakeState() => 1;

    private static string Str(nint p) => p == 0 ? "<null>" : Marshal.PtrToStringUTF8(p)!;

    private static unsafe void Put(byte* dst, int cap, string s)
    {
        var b = Encoding.ASCII.GetBytes(s);
        int n = Math.Min(b.Length, cap - 1);
        b.AsSpan(0, n).CopyTo(new Span<byte>(dst, n));
        dst[n] = 0;
    }

    private static unsafe NativeTransportFns Fns() =>
        new((nint)(delegate* unmanaged[Cdecl]<CnrHttpsReq*, CnrHttpsResp*, int>)&FakeRequest,
            (nint)(delegate* unmanaged[Cdecl]<CnrHttpsResp*, void>)&FakeFree,
            (nint)(delegate* unmanaged[Cdecl]<int>)&FakeState);

    private readonly LiveIo _io = new(threads: 2, queue: 8, name: "test-live-io");

    public NativeHttpsSenderTests()
    {
        lock (Mu) { Calls.Clear(); _script = _ => new Answer(0, 200, [1, 2, 3], "application/octet-stream", "", ""); }
        _frees = 0;
        _liveBodies = 0;
        _block = null;
        NativeTransport.ResetForTest();
    }

    public void Dispose()
    {
        _block?.Set();
        _io.Dispose();
        NativeTransport.ResetForTest();
    }

    private NativeHttpsSender Sender() => new(Fns(), _io);

    private static Seen[] Snapshot() { lock (Mu) return [.. Calls]; }

    private static async Task WaitFor(Func<bool> cond)
    {
        for (int i = 0; i < 500 && !cond(); i++) await Task.Delay(10);
        Assert.True(cond());
    }

    private static OutboundRequest SyntheticGet(string url = "https://synthetic-bucket.example/ugcnew/ugc/Share/Preview/Weapon/7") =>
        new("GET", url, OfficialRequests.FixedHeaders(post: false), null, "synthetic G1");

    // ------------------------------------------------------------------ layout (checker C12)

    [Fact]
    public unsafe void Struct_layouts_match_the_frozen_C_layout_in_https_bridge_h()
    {
        Assert.Equal(72, sizeof(CnrHttpsReq));
        Assert.Equal(408, sizeof(CnrHttpsResp));
        Assert.Equal(32, sizeof(CnrNativeTransportV1));
        string h = File.ReadAllText(Path.Combine(NoWriteBuildableTests.RepoRoot(), "hosts", "embedded", "native", "https_bridge.h"));
        Check<CnrHttpsReq>(h, "cnr_https_req", 72);
        Check<CnrHttpsResp>(h, "cnr_https_resp", 408);
        Check<CnrNativeTransportV1>(h, "cnr_native_transport_v1", 32,
            new() { ["https_request"] = "Request", ["https_free"] = "Free", ["https_state"] = "State" });

        static void Check<T>(string header, string cName, int size, Dictionary<string, string>? rename = null)
        {
            // e.g. "//   cnr_https_req : abi@0 size@4 ... max_resp@68," + continuation line + "sizeof 72"
            var m = Regex.Match(header, @"//\s+" + cName + @"\s*:(?<body>(?:[^\n]*\n//\s{10,})*[^\n]*)");
            Assert.True(m.Success, cName);
            var pairs = Regex.Matches(m.Groups["body"].Value, @"(?<f>[a-z_]+)@(?<o>\d+)");
            Assert.NotEmpty(pairs);
            foreach (Match p in pairs)
            {
                string f = p.Groups["f"].Value;
                string managed = rename != null && rename.TryGetValue(f, out var r) ? r
                    : string.Concat(f.Split('_').Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
                Assert.Equal(int.Parse(p.Groups["o"].Value), (int)Marshal.OffsetOf<T>(managed));
            }
            Assert.Contains($"sizeof {size}", m.Groups["body"].Value);
        }
    }

    // ------------------------------------------------------------------ what the native side receives

    [Fact]
    public async Task A_POST_through_the_gate_hands_the_bridge_exactly_the_built_request()
    {
        var gate = new SendGate(GatePolicy.Probe(null), SyntheticUgc.Front);
        var transport = NativeHttpsSender.CreateGated(Fns(), gate, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask), _io);
        var a0 = OfficialRequests.ServerCheck(SyntheticUgc.Front, null);
        lock (Mu) _script = _ => new Answer(0, 200, [9, 8, 7], "application/x-protobuf; charset=binary", "", "");

        var resp = await transport.SendAsync(a0, CancellationToken.None);

        var s = Assert.Single(Snapshot());
        Assert.Equal(1u, s.Abi);
        Assert.Equal(72u, s.Size);
        Assert.Equal("POST", s.Method);
        Assert.Equal(a0.Url, s.Url);
        Assert.Equal(a0.Headers.Select(kv => (kv.Key, kv.Value)).ToArray(), s.Headers);
        Assert.Equal(a0.Body, s.Body);
        Assert.Equal(15000u, s.ConnectMs);                         // Endpoints.ConnectTimeout
        Assert.Equal(20000u, s.ReadMs);                            // 30 s API timeout, clamped to the bridge maximum
        Assert.Equal((uint)Endpoints.MaxRouterReplyBytes, s.MaxResp);
        Assert.Equal(200, resp.Http.Status);
        Assert.Equal(new byte[] { 9, 8, 7 }, resp.Http.Body);
        Assert.Equal("application/x-protobuf", resp.Http.ContentType);
        Assert.Null(resp.Http.Location);
        Assert.Equal(1, _frees);
        Assert.Equal(0, _liveBodies);
    }

    [Fact]
    public async Task A_GET_carries_no_body_and_UTF8_strings_arrive_intact()
    {
        var get = SyntheticGet("https://synthetic-bucket.example/ugcnew/ugc/Share/Preview/Weapon/7");
        await Sender().SendAsync(get, TimeSpan.FromSeconds(3), 4096, CancellationToken.None);
        var s = Assert.Single(Snapshot());
        Assert.Equal("GET", s.Method);
        Assert.Null(s.Body);
        Assert.Equal(get.Url, s.Url);
        Assert.Equal([("User-Agent", Endpoints.UserAgent), ("X-Unity-Version", Endpoints.UnityVersion)], s.Headers);
        Assert.Equal(3000u, s.ConnectMs);
        Assert.Equal(3000u, s.ReadMs);
        Assert.Equal(4096u, s.MaxResp);

        // timeouts below the bridge minimum and caps above its maximum are clamped before the call
        await Sender().SendAsync(get, TimeSpan.FromMilliseconds(100), int.MaxValue, CancellationToken.None);
        var t = Snapshot()[1];
        Assert.Equal(500u, t.ConnectMs);
        Assert.Equal(500u, t.ReadMs);
        Assert.Equal((uint)NativeHttpsSender.MaxResponseBytes, t.MaxResp);
        Assert.Equal(2, _frees);
    }

    [Fact]
    public async Task A_redirect_comes_back_as_a_status_with_its_location_and_is_not_followed()
    {
        lock (Mu) _script = _ => new Answer(0, 302, null, "", "", "https://elsewhere.example/x");
        var r = await Sender().SendAsync(SyntheticGet(), TimeSpan.FromSeconds(2), 1024, CancellationToken.None);
        Assert.Equal(302, r.Status);
        Assert.Empty(r.Body);
        Assert.Equal("https://elsewhere.example/x", r.Location);
        Assert.Single(Snapshot());
        Assert.Equal(1, _frees);
    }

    // ------------------------------------------------------------------ errors (design §L.2.5)

    [Theory]
    [InlineData(-1, FailureKind.Unavailable)]
    [InlineData(-2, FailureKind.Other)]
    [InlineData(-3, FailureKind.Busy)]
    [InlineData(-4, FailureKind.Connect)]
    [InlineData(-5, FailureKind.Tls)]
    [InlineData(-6, FailureKind.Timeout)]
    [InlineData(-7, FailureKind.Connect)]
    [InlineData(-8, FailureKind.TooLarge)]
    [InlineData(-9, FailureKind.Other)]
    [InlineData(-10, FailureKind.Unavailable)]
    [InlineData(-77, FailureKind.Other)]
    public async Task Bridge_errors_map_to_transport_failures_and_the_answer_is_still_freed_once(int rc, FailureKind kind)
    {
        lock (Mu) _script = _ => new Answer(rc, rc == -8 ? 200 : 0, [1], "", "", "");
        var e = await Assert.ThrowsAsync<TransportFailure>(() => Sender().SendAsync(SyntheticGet(), TimeSpan.FromSeconds(2), 1024, CancellationToken.None));
        Assert.Equal(kind, e.Kind);
        Assert.DoesNotContain("synthetic-bucket", e.Message);   // no host or path in the failure text
        Assert.Equal(1, _frees);
        Assert.Equal(0, _liveBodies);
    }

    [Fact]
    public async Task A_body_over_the_cap_or_a_missing_status_is_refused()
    {
        lock (Mu) _script = _ => new Answer(0, 200, new byte[2000], "", "", "");
        var e = await Assert.ThrowsAsync<TransportFailure>(() => Sender().SendAsync(SyntheticGet(), TimeSpan.FromSeconds(2), 1000, CancellationToken.None));
        Assert.Equal(FailureKind.TooLarge, e.Kind);
        lock (Mu) _script = _ => new Answer(0, 0, null, "", "", "");
        e = await Assert.ThrowsAsync<TransportFailure>(() => Sender().SendAsync(SyntheticGet(), TimeSpan.FromSeconds(2), 1000, CancellationToken.None));
        Assert.Equal(FailureKind.Other, e.Kind);
        Assert.Equal(2, _frees);
        Assert.Equal(0, _liveBodies);
    }

    // ------------------------------------------------------------------ threads, deadlines, abandonment (§L.2.6)

    [Fact]
    public async Task An_abandoned_call_completes_on_its_worker_and_is_freed_exactly_once()
    {
        _block = new ManualResetEventSlim(false);
        lock (Mu) _script = _ => new Answer(0, 200, new byte[100], "", "", "");
        var e = await Assert.ThrowsAsync<TransportFailure>(() => Sender().SendAsync(SyntheticGet(), TimeSpan.FromMilliseconds(150), 1024, CancellationToken.None));
        Assert.Equal(FailureKind.Timeout, e.Kind);
        Assert.Single(Snapshot());
        Assert.Equal(0, _frees);            // still inside the native call
        _block.Set();
        await WaitFor(() => _frees == 1);
        await Task.Delay(50);
        Assert.Equal(1, _frees);
        Assert.Equal(0, _liveBodies);
    }

    [Fact]
    public async Task A_request_still_queued_when_its_caller_gave_up_is_never_sent()
    {
        using var io = new LiveIo(threads: 1, queue: 4, name: "test-live-io-1");
        var sender = new NativeHttpsSender(Fns(), io);
        _block = new ManualResetEventSlim(false);
        var first = sender.SendAsync(SyntheticGet("https://synthetic-bucket.example/ugcnew/ugc/Share/Preview/Weapon/1"), TimeSpan.FromSeconds(5), 1024, CancellationToken.None);
        await WaitFor(() => Snapshot().Length == 1);
        var e = await Assert.ThrowsAsync<TransportFailure>(() => sender.SendAsync(
            SyntheticGet("https://synthetic-bucket.example/ugcnew/ugc/Share/Preview/Weapon/2"), TimeSpan.FromMilliseconds(100), 1024, CancellationToken.None));
        Assert.Equal(FailureKind.Timeout, e.Kind);
        _block.Set();
        await first;
        await Task.Delay(100);
        var seen = Snapshot();
        Assert.Single(seen);
        Assert.EndsWith("/1", seen[0].Url);
        Assert.Equal(1, _frees);
    }

    [Fact]
    public async Task A_full_queue_is_refused_at_once_as_busy()
    {
        using var io = new LiveIo(threads: 1, queue: 1, name: "test-live-io-q");
        var sender = new NativeHttpsSender(Fns(), io);
        _block = new ManualResetEventSlim(false);
        var running = sender.SendAsync(SyntheticGet(), TimeSpan.FromSeconds(5), 1024, CancellationToken.None);
        await WaitFor(() => Snapshot().Length == 1);
        var queued = sender.SendAsync(SyntheticGet(), TimeSpan.FromSeconds(5), 1024, CancellationToken.None);
        var e = await Assert.ThrowsAsync<TransportFailure>(() => sender.SendAsync(SyntheticGet(), TimeSpan.FromSeconds(5), 1024, CancellationToken.None));
        Assert.Equal(FailureKind.Busy, e.Kind);
        _block.Set();
        await running;
        await queued;
        Assert.Equal(2, Snapshot().Length);
        Assert.Equal(2, _frees);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_and_nothing_is_sent_when_already_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Sender().SendAsync(SyntheticGet(), TimeSpan.FromSeconds(2), 1024, cts.Token));
        Assert.Empty(Snapshot());
    }

    [Fact]
    public async Task Work_runs_on_the_dedicated_threads_not_the_thread_pool()
    {
        string? thread = null;
        bool pool = true;
        lock (Mu) _script = _ => { thread = Thread.CurrentThread.Name; pool = Thread.CurrentThread.IsThreadPoolThread; return new Answer(0, 204, null, "", "", ""); };
        await Sender().SendAsync(SyntheticGet(), TimeSpan.FromSeconds(2), 1024, CancellationToken.None);
        Assert.StartsWith("test-live-io-", thread);
        Assert.False(pool);
    }

    // ------------------------------------------------------------------ gate first, and the bridge's header set (C11)

    [Fact]
    public async Task The_gate_runs_before_the_bridge_a_refused_request_never_reaches_native_code()
    {
        var gate = new SendGate(GatePolicy.Probe(null), SyntheticUgc.Front);
        var transport = NativeHttpsSender.CreateGated(Fns(), gate, new RateLimiter(() => DateTimeOffset.UnixEpoch, (_, _) => Task.CompletedTask), _io);
        var a0 = OfficialRequests.ServerCheck(SyntheticUgc.Front, null);
        var extraHeader = a0 with { Headers = [.. a0.Headers, new("Cookie", "a=b")] };
        await Assert.ThrowsAsync<GateRefused>(() => transport.SendAsync(extraHeader, CancellationToken.None));
        var otherHost = a0 with { Url = "https://synthetic-elsewhere.example:15030/router/ServerCheck" };
        await Assert.ThrowsAsync<GateRefused>(() => transport.SendAsync(otherHost, CancellationToken.None));
        Assert.Empty(Snapshot());
        Assert.Equal(0, _frees);
    }

    [Fact]
    public void The_bridge_allow_list_is_the_gates_fixed_header_set_and_identity_is_added_last()
    {
        string pure = File.ReadAllText(Path.Combine(NoWriteBuildableTests.RepoRoot(), "hosts", "embedded", "native", "https_pure.h"));
        var allow = Regex.Match(pure, @"CNR_HTTPS_ALLOWED_HEADERS\[\]\s*=\s*\{(?<l>[^}]*)\}");
        Assert.True(allow.Success);
        var names = Regex.Matches(allow.Groups["l"].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(OfficialRequests.FixedHeaders(post: true).Select(kv => kv.Key).ToArray(), names);
        // the one header the bridge adds itself is part of what is sent (checker C11)
        Assert.Contains($"set_header(ctx, \"{NativeHttpsSender.BridgeAddedHeader.Key}\", \"{NativeHttpsSender.BridgeAddedHeader.Value}\")", pure);
        Assert.DoesNotContain(OfficialRequests.FixedHeaders(post: true), kv => kv.Key == NativeHttpsSender.BridgeAddedHeader.Key);
    }

    [Fact]
    public async Task The_status_page_self_check_sends_only_the_loopback_echo_URL_and_reports_the_bridge_code()
    {
        lock (Mu) _script = _ => new Answer(-7, 0, null, "", "", "");   // expected on the device: E_IO (cleartext refused)
        Assert.Equal(NativeHttpsError.Io, await Sender().BridgeEchoCheckAsync(15030, CancellationToken.None));
        var s = Assert.Single(Snapshot());
        Assert.Equal("GET", s.Method);
        Assert.Equal("http://127.0.0.1:15030/cnr/bridge-echo", s.Url);
        Assert.Equal([("User-Agent", Endpoints.UserAgent), ("X-Unity-Version", Endpoints.UnityVersion)], s.Headers);
        Assert.Equal(1, _frees);
        Assert.Equal(NativeHttpsError.Args, await Sender().BridgeEchoCheckAsync(0, CancellationToken.None));
        Assert.Single(Snapshot());
    }

    // ------------------------------------------------------------------ hand-over (checker C1)

    [Fact]
    public unsafe void The_loader_table_is_validated_and_without_one_there_is_no_transport()
    {
        var gate = new SendGate(GatePolicy.Probe(null), SyntheticUgc.Front);
        var limiter = new RateLimiter(() => DateTimeOffset.UnixEpoch);
        Assert.Null(NativeTransport.Current);
        Assert.Null(NativeHttpsSender.TryCreateGated(gate, limiter, _io));

        var fns = Fns();
        var t = new CnrNativeTransportV1 { Abi = 1, Size = 32, Request = fns.Request, Free = fns.Free, State = fns.State };
        Assert.Equal(-1, NativeEntry.SetNativeTransportCore(0));
        var bad = t; bad.Abi = 2;
        Assert.Equal(-2, NativeEntry.SetNativeTransportCore((nint)(&bad)));
        bad = t; bad.Size = 24;
        Assert.Equal(-3, NativeEntry.SetNativeTransportCore((nint)(&bad)));
        bad = t; bad.Free = 0;
        Assert.Equal(-4, NativeEntry.SetNativeTransportCore((nint)(&bad)));
        Assert.Null(NativeTransport.Current);

        var bigger = stackalloc byte[48];                       // a newer loader's larger table is accepted
        *(CnrNativeTransportV1*)bigger = t with { Size = 48 };
        Assert.Equal(0, NativeEntry.SetNativeTransportCore((nint)bigger));
        Assert.NotNull(NativeTransport.Current);
        Assert.Equal(1, NativeTransport.Current!.BridgeState());
        Assert.NotNull(NativeHttpsSender.TryCreateGated(gate, limiter, _io));
    }
}
