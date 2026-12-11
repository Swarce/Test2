using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Cnr.Official;
using Cnr.Official.Guest;
using Cnr.Official.Kbe;
using Cnr.Services.Kbe;
using Cnr.Services.Online.Common;

namespace Cnr.Tests.Workshop.Fakes;

/// <summary>
/// A synthetic official workshop BELOW the gate for the live-gallery tests (design §L.5(c)): it implements
/// <see cref="IHttpSender"/>, so every request reaching it already passed <see cref="SendGate.Check"/>. It answers the
/// router check, the guest's account login and the reads A1-A9 from an invented catalogue in the recorded SHAPE (field
/// numbers from the descriptor set; ids, names and bytes made up), plus the S3 GETs G1-G3. Paging is cursor-encoded
/// (1000 + offset, with nextMagicNumbers [offset, 99]) so a test sees whether the proxy echoes exactly what it was
/// handed. Tokens: only those in <see cref="Accepted"/> pass (else 401). No socket, no real data. Thread-safe.
/// </summary>
internal sealed class FakeCatalogue : IHttpSender
{
    private readonly object _lock = new();
    private readonly List<OutboundRequest> _requests = new();

    /// <summary>Items per share type (ids type*10000 + 1..n).</summary>
    public Dictionary<int, int> SharesPerType { get; } = new() { [1] = 40, [2] = 6, [3] = 5, [7] = 4, [9] = 3, [8] = 2 };
    public int Shadows { get; set; } = 15;
    /// <summary>Simulate a board that shifts while paging: every page after the first starts one item early.</summary>
    public bool Shifting { get; set; }
    /// <summary>Tokens the fake /api accepts (null: any non-empty token).</summary>
    public HashSet<string>? Accepted { get; set; }
    /// <summary>Overrides (null: the catalogue answers).</summary>
    public Func<OutboundRequest, RawHttpResponse?>? Override { get; set; }
    /// <summary>Hold every request until the caller's token is cancelled (timeouts / budgets).</summary>
    public bool Hang { get; set; }
    /// <summary>Data bytes that do not gunzip (copy validation).</summary>
    public bool BadData { get; set; }
    /// <summary>embLIVE2 (live_nre): vary ShareFileData.extraData by item index i % 4: 0 = {systemTags [5], couponPrice
    /// 300} (the default for every item when off), 1 = {couponPrice 300} only, 2 = no field 28 at all, 3 = an empty
    /// field 28. All synthetic.</summary>
    public bool MixedExtra { get; set; }
    /// <summary>A preview md5 suffix (bump to make the served previewMd5 change).</summary>
    public int PreviewVersion { get; set; }

    public List<OutboundRequest> Requests { get { lock (_lock) return _requests.ToList(); } }
    public int Count(string pathPart) => Requests.Count(r => r.Url.Contains(pathPart, StringComparison.Ordinal));
    public string[] Paths => Requests.Select(r => r.Verb + " " + new Uri(r.Url).AbsolutePath).ToArray();
    public void Clear() { lock (_lock) _requests.Clear(); }

    public async Task<RawHttpResponse> SendAsync(OutboundRequest request, TimeSpan timeout, int maxBodyBytes, CancellationToken ct)
    {
        lock (_lock) _requests.Add(request);
        if (Hang) { await Task.Delay(Timeout.Infinite, ct); }
        if (Override?.Invoke(request) is { } o) return o;
        RawHttpResponse r;
        if (request.Url.EndsWith(Endpoints.RouterPath, StringComparison.Ordinal)) r = new(200, SyntheticUgc.DefaultRouterReply());
        else if (request.Url.EndsWith(GuestConstants.ReqLoginPath, StringComparison.Ordinal)) r = new(200, SyntheticGuest.LoginAnswerFor(request));
        else if (request.Verb == "POST") r = Api(request);
        else r = Blob(request);
        Assert.True(r.Body.Length <= maxBodyBytes);
        return r;
    }

    // ------------------------------------------------------------------ catalogue

    public static ulong ShareId(int type, int i) => (ulong)(type * 10000 + i);
    public static ulong Creator(int i) => 7001 + (ulong)(i % 4);
    public static ulong ShadowId(int i) => 5000 + (ulong)i;

    public byte[] Preview(ulong id)
    {
        var b = SyntheticUgc.PreviewBytes(id);
        b[^1] ^= (byte)PreviewVersion;
        return b;
    }

    public static byte[] DataBytes(ulong id) => Gzip(Msg(w => { w.OptString(1, $"synthetic creation {id}"); w.OptVarint(2, id); }));

    public static byte[] Property(int type) => type switch
    {
        1 => Msg(w => { w.OptVarint(1, 3); w.OptVarint(2, 7); }),       // a synthetic WeaponProperty
        2 => Msg(w => w.OptVarint(5, 9)),                                  // a SkinProperty without a level
        7 => Msg(w => w.OptVarint(1, 4)),
        3 => Msg(w => w.OptVarint(1, 2)),
        _ => [],
    };

    public byte[] Share(int type, int i)
    {
        ulong id = ShareId(type, i);
        var creator = Msg(w => w.LenField(9, Msg(a => { a.OptVarint(1, Creator(i)); a.OptString(2, $"Synthetic Creator {i % 4}"); a.OptString(5, $"iconmd5{i % 4}"); })));
        return Msg(w =>
        {
            w.OptVarint(1, id);
            w.LenField(2, creator);
            w.OptInt32(3, 1_700_000_000 + i);
            w.OptString(5, $"Synthetic {type}-{i}");
            w.OptVarint(6, (ulong)type);
            w.OptVarint(9, 1);
            w.OptString(13, Convert.ToHexStringLower(MD5.HashData(Preview(id))));
            w.OptVarint(15, (ulong)(100 + i));
            w.OptVarint(16, 10);
            CommonCodec.WriteInt32(w, 17, 40);
            w.OptFloat(18, 4f);
            var p = Property(type);
            if (p.Length > 0) w.LenField(22, p);
            // a suit's SuitConfig{1 items rep SuitItem{1 shareId, 2 type, 3 subType}}: raw official ids of weapons 5 and 6
            if (type == 8)
                w.LenField(23, Msg(c =>
                {
                    c.LenField(1, Msg(it => { it.OptVarint(1, ShareId(1, 5)); it.OptVarint(2, 1); it.OptVarint(3, 2); }));
                    c.LenField(1, Msg(it => { it.OptVarint(1, ShareId(1, 6)); it.OptVarint(2, 1); }));
                }));
            switch (MixedExtra ? i % 4 : 0)
            {
                case 0: w.LenField(28, Msg(e => { e.PackedUInt32(1, [5]); e.OptVarint(2, 300); })); break;   // systemTags [5], couponPrice 300
                case 1: w.LenField(28, Msg(e => e.OptVarint(2, 300))); break;                                // couponPrice only
                case 2: break;                                                                                // no extraData
                default: w.LenField(28, []); break;                                                           // empty extraData
            }
            w.OptVarint(29, 2);
        });
    }

    public static byte[] Shadow(int i) => Msg(w =>
    {
        w.OptVarint(1, ShadowId(i)); w.OptVarint(2, 3); w.OptVarint(3, Creator(i)); w.OptVarint(5, Creator(i));
        w.OptString(10, $"Synthetic Room {i}"); w.OptString(14, $"shadowmd5{i}");
    });

    public byte[] UserInfo(ulong avatar) => Msg(w =>
    {
        w.OptVarint(7, 5);
        w.LenField(9, Msg(a => { a.OptVarint(1, avatar); a.OptString(2, "Synthetic Creator"); }));
    });

    // ------------------------------------------------------------------ /api

    private RawHttpResponse Api(OutboundRequest q)
    {
        var outer = CommonCodec.ReadFields(q.Body!);
        string token = outer.Where(f => f.Field == 1 && f.Wire == 2).Select(f => Encoding.ASCII.GetString(f.Bytes)).LastOrDefault() ?? "";
        if (token.Length == 0 || (Accepted != null && !Accepted.Contains(token))) return new RawHttpResponse(401, []);
        var any = CommonCodec.ReadFields(outer.Last(f => f.Field == 2).Bytes);
        var value = any.Where(f => f.Field == 2).Select(f => f.Bytes).LastOrDefault() ?? [];
        var v = CommonCodec.ReadFields(value);
        ulong U(int n) => v.Where(f => f.Field == n && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
        List<ulong> Packed(int n) { var r = new List<ulong>(); foreach (var f in v.Where(f => f.Field == n && f.Wire == 2)) { var p = new ProtoReader(f.Bytes); while (!p.End) r.Add(p.Varint()); } return r; }
        string method = new Uri(q.Url).AbsolutePath[Endpoints.ApiPathPrefix.Length..];
        var m = Enum.Parse<ApiMethod>(method);
        byte[] answer;
        switch (m)
        {
            case ApiMethod.GetShareFileRank:
            case ApiMethod.GetShareFileBySystemTags:
            {
                int type = (int)U(1), count = (int)U(6);
                int cursor = (int)U(5);
                int offset = cursor == 0 ? 0 : cursor - 1000;
                if (m == ApiMethod.GetShareFileRank)
                {
                    var magic = Packed(7);
                    var expected = cursor == 0 ? new List<ulong>() : [(ulong)offset, 99];
                    Assert.Equal(expected, magic);                          // the proxy echoes exactly what it was handed
                }
                if (Shifting && offset > 0) offset--;
                var (files, next) = Page(type, offset, count);
                answer = Msg(w =>
                {
                    w.OptInt32(1, next == 0 ? 0 : 1000 + next);
                    foreach (var f in files) w.LenField(2, f);
                    if (m == ApiMethod.GetShareFileRank && next != 0)
                        w.LenField(3, Msg(p => { p.Varint((ulong)next); p.Varint(99); }));
                });
                break;
            }
            case ApiMethod.GetRecommends:
            {
                var (files, _) = Page((int)U(2), (int)U(4), (int)U(5));
                answer = Msg(w => { foreach (var f in files) w.LenField(1, f); });
                break;
            }
            case ApiMethod.GetSystemRecommends:
            case ApiMethod.GetShadowRank:
            {
                int start = (int)(m == ApiMethod.GetSystemRecommends ? U(2) : U(2)), count = (int)U(3);
                answer = Msg(w => { for (int i = start + 1; i <= Math.Min(Shadows, start + count); i++) w.LenField(1, Shadow(i)); });
                break;
            }
            case ApiMethod.GetShareFile:
            {
                var ids = Packed(1);
                answer = Msg(w =>
                {
                    foreach (var id in ids)
                    {
                        int type = (int)(id / 10000), i = (int)(id % 10000);
                        if (SharesPerType.TryGetValue(type, out int n) && i >= 1 && i <= n) w.LenField(1, Share(type, i));
                    }
                });
                break;
            }
            case ApiMethod.GetUserInfoByIds:
                answer = Msg(w => { foreach (var id in Packed(1)) w.LenField(1, UserInfo(id)); });
                break;
            case ApiMethod.GetShareFileVersionInfo:
                answer = Msg(w => w.LenField(2, Msg(x => { x.OptVarint(1, 1); x.OptString(2, "synthetic first version"); x.OptInt32(3, 1_700_000_000); })));
                break;
            case ApiMethod.SearchShareFile:
            {
                int type = (int)U(1), count = (int)U(6);
                ulong user = U(4), cursor = U(5);
                int offset = cursor == 0 ? 0 : (int)cursor - 1;
                var mine = Enumerable.Range(1, SharesPerType.GetValueOrDefault(type)).Where(i => user == 0 || Creator(i) == user).ToList();
                var page = mine.Skip(offset).Take(count).ToList();
                int next = offset + page.Count;
                answer = Msg(w =>
                {
                    w.OptVarint(1, next < mine.Count ? (ulong)next + 1 : 0);
                    foreach (var i in page) w.LenField(2, Share(type, i));
                });
                break;
            }
            default:
                throw new InvalidOperationException("unexpected method " + m);
        }
        return new RawHttpResponse(200, SyntheticUgc.ApiResponse(1, Endpoints.ResponseTypeUrl(m), answer));
    }

    private (List<byte[]> Files, int Next) Page(int type, int offset, int count)
    {
        int n = SharesPerType.GetValueOrDefault(type);
        var files = new List<byte[]>();
        for (int i = offset + 1; i <= Math.Min(n, offset + count); i++) files.Add(Share(type, i));
        int end = offset + files.Count;
        return (files, end < n ? end : 0);
    }

    // ------------------------------------------------------------------ S3

    private RawHttpResponse Blob(OutboundRequest q)
    {
        var path = new Uri(q.Url).AbsolutePath;
        var s = path.Split('/');                 // "", "ugc", family, kind|type, ...
        ulong id = ulong.Parse(s[^1]);
        if (s[2] == "Show") return new RawHttpResponse(200, SyntheticUgc.PreviewBytes(id + 1));
        if (s[3] == "Preview") return new RawHttpResponse(200, s[2] == "Share" ? Preview(id) : SyntheticUgc.PreviewBytes(id + 2));
        return new RawHttpResponse(200, BadData ? [1, 2, 3, 4] : DataBytes(id));
    }

    // ------------------------------------------------------------------ helpers

    public static byte[] Msg(Action<ProtoWriter> f) { var w = new ProtoWriter(); f(w); return w.ToArray(); }

    public static byte[] Gzip(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        return ms.ToArray();
    }
}

/// <summary>
/// The game-session side for the live tests: a fresh <see cref="FakeKbe"/> per guest login (the loginapp connect starts
/// one), each handing out its own synthetic token <c>tok-live-N</c>. No socket.
/// </summary>
internal sealed class FakeKbePool : IKbeConnector
{
    private readonly object _lock = new();
    public List<FakeKbe> Logins { get; } = new();
    public Func<KbeRole, Exception?>? ConnectFails { get; set; }
    /// <summary>The token the N-th login (1-based) hands out.</summary>
    public Func<int, string> Token { get; set; } = TokenOf;

    public static string TokenOf(int login) => $"tok-live-{login}";
    /// <summary>Applied to every new login's fake (ack behaviour, frame hooks, the tick clock).</summary>
    public Action<FakeKbe>? Configure { get; set; }
    /// <summary>The baseapp stream of the last login (the held connection), or null.</summary>
    public FakeKbeStream? HeldStream { get { lock (_lock) return Logins.Count == 0 ? null : Logins[^1].Streams.LastOrDefault(st => st.Role == KbeRole.Baseapp); } }

    public Task<Stream> ConnectAsync(KbeEndpoint target, TimeSpan timeout, CancellationToken ct)
    {
        FakeKbe k;
        lock (_lock)
        {
            if (target.Host == "kbe.example" || Logins.Count == 0)
            {
                k = new FakeKbe { BaseappBurst = FakeKbe.DefaultBurst(Token(Logins.Count + 1)), ConnectFails = ConnectFails };
                Configure?.Invoke(k);
                Logins.Add(k);
            }
            else k = Logins[^1];
        }
        return k.ConnectAsync(target, timeout, ct);
    }

    public IEnumerable<ushort> AllIds => Logins.SelectMany(l => l.Received.Select(x => x.Id));
}
