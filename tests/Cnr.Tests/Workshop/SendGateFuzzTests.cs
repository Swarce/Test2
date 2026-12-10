using System.Text;
using Cnr.Services.Kbe;
using Cnr.Tests.Workshop.Fakes;
using Cnr.WorkshopArchive.Official;

namespace Cnr.Tests.Workshop;

/// <summary>
/// Design §17.2: seeded fuzzing of the send gate, at least 100 000 cases. Every mutation below takes a valid request
/// outside §5.2 and must be refused; unmutated requests must pass. Nothing is sent anywhere.
/// </summary>
public sealed class SendGateFuzzTests
{
    private const int Cases = 120_000;

    private sealed record Mutation(string Name, Func<Random, OutboundRequest, OutboundRequest?> Apply);

    [Fact]
    public void Mutated_requests_are_always_refused_and_unmutated_ones_pass()
    {
        var f = new GateFixture().Seeded();
        var bases = SendGateTableTests.ValidRequests(f).Values.ToArray();
        foreach (var b in bases) Assert.True(f.Gate.Allows(b, out var why), b.Label + ": " + why);

        var mutations = Mutations();
        var rnd = new Random(20261210);
        int refused = 0, identity = 0, skipped = 0;
        var perMutation = new Dictionary<string, int>();
        for (int i = 0; i < Cases; i++)
        {
            var b = bases[rnd.Next(bases.Length)];
            if (rnd.Next(20) == 0)
            {
                Assert.True(f.Gate.Allows(b, out var why), "identity " + b.Label + ": " + why);
                identity++;
                continue;
            }
            var m = mutations[rnd.Next(mutations.Length)];
            var r = m.Apply(rnd, b);
            if (r == null) { skipped++; i--; if (skipped > Cases * 4) break; continue; }
            bool allowed = f.Gate.Allows(r, out _); // must never throw anything but GateRefused (Allows catches only that)
            Assert.False(allowed, $"case {i}: mutation {m.Name} of {b.Label} passed: {r.Verb} {r.Url} body={(r.Body == null ? "-" : Convert.ToHexString(r.Body))}");
            refused++;
            perMutation[m.Name] = perMutation.GetValueOrDefault(m.Name) + 1;
        }
        Assert.True(refused + identity >= 100_000, $"only {refused + identity} cases");
        Assert.True(identity > 1000);
        Assert.Equal(mutations.Length, perMutation.Count); // every mutation was exercised
    }

    private static readonly string[] OtherHosts =
    [
        "127.0.0.1", "10.0.0.5", "192.168.1.10", "172.16.4.2", "169.254.1.1", "100.64.0.1", "0.0.0.0", "224.0.0.1",
        "evil.example", "localhost", "frontend.example.evil.example", "s3.example.evil.example", "fr0ntend.example",
        "frontend.exampl", "xn--frntend-v1a.example", "cnrfps-ga.jdgames.us.evil.example",
    ];

    private static Mutation[] Mutations() =>
    [
        // ---- scheme, host, port
        new("scheme-http", (_, r) => r.Url.StartsWith("https://") ? r with { Url = "http://" + r.Url[8..] } : null),
        new("scheme-upper", (_, r) => r with { Url = r.Url.Replace("https://", "HTTPS://") }),
        new("scheme-other", (rnd, r) => r with { Url = Pick(rnd, ["ftp", "ws", "wss", "tcp", "file", "gopher"]) + r.Url[r.Url.IndexOf(':')..] }),
        new("host-case", (rnd, r) => { var (h, s, e) = Host(r.Url); int k = rnd.Next(h.Length); if (!char.IsAsciiLetterLower(h[k])) return null;
            return r with { Url = r.Url[..s] + h[..k] + char.ToUpperInvariant(h[k]) + h[(k + 1)..] + r.Url[e..] }; }),
        new("host-trailing-dot", (_, r) => { var (h, s, e) = Host(r.Url); return r with { Url = r.Url[..s] + h + "." + r.Url[e..] }; }),
        new("host-other", (rnd, r) => { var (_, s, e) = Host(r.Url); return r with { Url = r.Url[..s] + Pick(rnd, OtherHosts) + r.Url[e..] }; }),
        new("host-homoglyph", (_, r) => { var (h, s, e) = Host(r.Url); int k = h.IndexOf('e'); if (k < 0) return null;
            return r with { Url = r.Url[..s] + h[..k] + "е" + h[(k + 1)..] + r.Url[e..] }; }),
        new("host-userinfo", (rnd, r) => { var (_, s, _) = Host(r.Url); return r with { Url = r.Url[..s] + Pick(rnd, ["user@", "a:b@", "@"]) + r.Url[s..] }; }),
        new("host-prefix", (_, r) => { var (_, s, _) = Host(r.Url); return r with { Url = r.Url[..s] + "www." + r.Url[s..] }; }),
        new("port-change", (rnd, r) => { var (_, _, e) = Host(r.Url); var (port, pe) = Port(r.Url, e);
            int np = port + 1 + rnd.Next(1000); if (np > 65535) np = 1;
            return r with { Url = r.Url[..e] + ":" + np + r.Url[pe..] }; }),
        new("port-drop-or-default", (_, r) => { var (_, _, e) = Host(r.Url); var (port, pe) = Port(r.Url, e);
            bool explicitPort = pe > e;
            return r with { Url = r.Url[..e] + (explicitPort ? "" : ":443") + r.Url[pe..] }; }),
        new("port-leading-zero", (_, r) => { var (_, _, e) = Host(r.Url); var (port, pe) = Port(r.Url, e);
            return r with { Url = r.Url[..e] + ":0" + port + r.Url[pe..] }; }),
        // ---- path
        new("path-dotdot", (rnd, r) => InsertInPath(rnd, r, Pick(rnd, ["/..", "/.", "/../x", "/%2e%2e", "/%2E"]))),
        new("path-double-slash", (rnd, r) => InsertInPath(rnd, r, "/")),
        new("path-backslash", (rnd, r) => InsertInPath(rnd, r, "\\")),
        new("path-percent", (rnd, r) => InsertInPath(rnd, r, Pick(rnd, ["%20", "%2F", "%00", "%"]))),
        new("path-query", (rnd, r) => r with { Url = r.Url + Pick(rnd, ["?timestamp=1", "?", "?a=b&c=d", "?token="]) }),
        new("path-fragment", (_, r) => r with { Url = r.Url + "#frag" }),
        new("path-trailing-slash", (_, r) => r with { Url = r.Url + "/" }),
        new("path-whitespace", (rnd, r) => InsertInPath(rnd, r, Pick(rnd, [" ", "\t", "\n"]))),
        new("path-case", (rnd, r) => { var (_, _, e) = Host(r.Url); var (_, pe) = Port(r.Url, e); var path = r.Url[pe..];
            int k = path.IndexOfAny("ABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray()); if (k < 0) return null;
            return r with { Url = r.Url[..pe] + path[..k] + char.ToLowerInvariant(path[k]) + path[(k + 1)..] }; }),
        new("path-type-segment", (rnd, r) => r.Url.Contains("/UserFileWeapon/") || r.Url.Contains("/UserFileMap/")
            ? r with { Url = r.Url.Replace("/UserFileWeapon/", "/" + Pick(rnd, ["UserFile_Weapon", "userfileweapon", "UserFileUnknown", "UserFileSkin", "Weapon", "1"]) + "/")
                                .Replace("/UserFileMap/", "/" + Pick(rnd, ["UserFile_Map", "UserFileWeapon", "Map", "3"]) + "/") }
            : null),
        new("path-family", (rnd, r) => r.Verb == "GET"
            ? r with { Url = r.Url.Replace("/Share/", "/" + Pick(rnd, ["User", "Check", "Preview", "share", "Storage"]) + "/")
                                .Replace("/Shadow/", "/" + Pick(rnd, ["User", "Check", "Show"]) + "/")
                                .Replace("/Show/", "/" + Pick(rnd, ["Preview", "User"]) + "/") }
            : r with { Url = r.Url.Replace("/api/ugc/", "/" + Pick(rnd, ["api/account/", "api/bytes-storage/", "api/UGC/", "api/ugc/x/", "router/", "api/ugc2/"])).Replace("/router/ServerCheck", "/" + Pick(rnd, ["router/CheckChannelHash", "router/servercheck", "api/ugc/ServerCheck"])) }),
        new("path-blob-kind", (rnd, r) => r.Verb == "GET" && (r.Url.Contains("/Data/") || r.Url.Contains("/Preview/"))
            ? r with { Url = r.Url.Replace("/Data/", "/" + Pick(rnd, ["data", "Raw", "Content"]) + "/").Replace("/Preview/", "/" + Pick(rnd, ["preview", "Thumb"]) + "/") }
            : null),
        new("path-id", (rnd, r) => r.Verb == "GET"
            ? r with { Url = r.Url[..(r.Url.LastIndexOf('/') + 1)] + Pick(rnd, ["0", "01001", "-1001", "99999999999999999999999", "18446744073709551616", "1001x", "", "1e3", "+1001", rnd.NextInt64(10_000_000, long.MaxValue).ToString()]) }
            : null),
        new("path-method", (rnd, r) => r.Url.Contains("/api/ugc/")
            ? r with { Url = r.Url[..(r.Url.LastIndexOf('/') + 1)] + Pick(rnd, [.. WorkshopNames.Writes, .. WorkshopNames.ReadNo, "SearchShareFile", "CheckIfInBlacklist", "WebRequest", "getsharefilerank", "GetShareFileRank2", "0"]) }
            : null),
        new("path-extra-segment", (rnd, r) => r with { Url = r.Url + "/" + Pick(rnd, ["1", "x", "Data"]) }),
        // ---- verb
        new("verb-other", (rnd, r) => r with { Verb = Pick(rnd, ["PUT", "DELETE", "PATCH", "HEAD", "OPTIONS", "CONNECT", "TRACE", "get", "post", ""]) }),
        new("verb-swap", (_, r) => r.Verb == "GET" ? r with { Verb = "POST" } : r with { Verb = "GET" }),
        new("get-with-body", (rnd, r) => r.Verb == "GET" ? r with { Body = rnd.Next(2) == 0 ? [] : RandomBytes(rnd, 1, 40) } : null),
        new("post-without-body", (_, r) => r.Verb == "POST" ? r with { Body = null } : null),
        // ---- headers
        new("header-extra", (rnd, r) => r with { Headers = [.. r.Headers, new(Pick(rnd, ["Cookie", "Authorization", "Accept-Encoding", "Referer", "X-Device-Id", "token", "X-Unity-Version"]), "x")] }),
        new("header-missing", (rnd, r) => { var l = r.Headers.ToList(); l.RemoveAt(rnd.Next(l.Count)); return r with { Headers = l }; }),
        new("header-changed", (rnd, r) => { var l = r.Headers.ToList(); int k = rnd.Next(l.Count); l[k] = new(l[k].Key, l[k].Value + Pick(rnd, [" ", "x", ";v2"])); return r with { Headers = l }; }),
        new("header-name-case", (rnd, r) => { var l = r.Headers.ToList(); int k = rnd.Next(l.Count); l[k] = new(l[k].Key.ToLowerInvariant(), l[k].Value); return r with { Headers = l }; }),
        new("header-duplicate", (rnd, r) => { var l = r.Headers.ToList(); l.Add(l[rnd.Next(l.Count)]); return r with { Headers = l }; }),
        // ---- body
        new("body-truncate", (rnd, r) => r.Body is { Length: > 0 } b ? r with { Body = b[..rnd.Next(b.Length)] } : null),
        new("body-append", (rnd, r) => r.Body is { } b ? r with { Body = [.. b, .. RandomBytes(rnd, 1, 12)] } : null),
        new("body-random", (rnd, r) => r.Verb == "POST" ? r with { Body = RandomBytes(rnd, 1, 120) } : null),
        new("body-outer-tag", (rnd, r) => IsApi(r) ? r with { Body = Xor(r.Body!, 0, (byte)rnd.Next(1, 256)) } : null),
        new("body-type-url-byte", (rnd, r) => { if (!IsApi(r)) return null; var (t, inner, _) = DecodeApi(r.Body!);
            var tb = Encoding.UTF8.GetBytes(t); int k = rnd.Next(tb.Length); tb[k] ^= (byte)rnd.Next(1, 128);
            return r with { Body = EncodeApi(tb, inner, null) }; }),
        new("body-type-url-other", (rnd, r) => { if (!IsApi(r)) return null; var (_, inner, _) = DecodeApi(r.Body!);
            string t = Pick(rnd, [
                "type.googleapis.com/riovox.protocol.account.client.ReqLoginRequest",
                "type.googleapis.com/riovox.protocol.ugc.client.CopyShareFileRequest",
                "type.googleapis.com/riovox.protocol.ugc.client.ViewShareFileRequest",
                "type.googleapis.com/riovox.protocol.ugc.client.WebRequest",
                "type.googleapis.com/riovox.protocol.ugc.client.SubRequest",
                "type.googleapis.com/riovox.protocol.ugc.GetShareFileRankRequest",
                "type.googleapis.com/riovox.protocol.ugc.client.GetShareFileRank",
                "riovox.protocol.ugc.client.GetShareFileRankRequest",
                "type.googleapis.com/riovox.protocol.ugc.client.GetShareFileRankRequest ",
                "",
            ]);
            if (t == Endpoints.TypeUrl(MethodOf(r))) return null;
            return r with { Body = EncodeApi(Encoding.UTF8.GetBytes(t), inner, null) }; }),
        new("body-token", (rnd, r) => { if (!IsApi(r)) return null; var (t, inner, _) = DecodeApi(r.Body!);
            return r with { Body = EncodeApi(Encoding.UTF8.GetBytes(t), inner, Pick(rnd, ["", "x", "0123456789abcdef", "guest", new string('a', 64)])) }; }),
        new("body-outer-extra", (rnd, r) => { if (!IsApi(r)) return null; var w = new ProtoWriter(); w.VarintField(rnd.Next(3, 20), 1);
            return r with { Body = rnd.Next(2) == 0 ? [.. r.Body!, .. w.ToArray()] : [.. w.ToArray(), .. r.Body!] }; }),
        new("body-any-extra", (rnd, r) => { if (!IsApi(r)) return null; var (t, inner, _) = DecodeApi(r.Body!);
            var any = new ProtoWriter(); any.LenField(1, Encoding.UTF8.GetBytes(t)); any.LenField(2, inner); any.VarintField(rnd.Next(3, 9), 7);
            var w = new ProtoWriter(); w.LenField(2, any.ToArray()); return r with { Body = w.ToArray() }; }),
        new("inner-unknown-field", (rnd, r) => MutateInner(r, fields => fields.Add((rnd.Next(9, 60), 0, 1UL, null)))),
        new("inner-duplicate", (rnd, r) => MutateInner(r, fields => { if (fields.Count == 0) return false; fields.Insert(0, fields[rnd.Next(fields.Count)]); return true; })),
        new("inner-wrong-wire", (rnd, r) => MutateInner(r, fields =>
        {
            if (fields.Count == 0) return false; int k = rnd.Next(fields.Count); var x = fields[k];
            fields[k] = x.Wire == 0 ? (x.Field, 2, 0, [(byte)x.Varint]) : (x.Field, 0, 1, null); return true;
        })),
        new("inner-non-minimal-varint", (rnd, r) => { if (!IsApi(r)) return null; var (t, inner, _) = DecodeApi(r.Body!);
            var fields = DecodeFields(inner); int k = fields.FindIndex(x => x.Wire == 0); if (k < 0) return null;
            // explicit non-minimal encoding: tag, then value with a redundant continuation byte
            var o = new List<byte>();
            for (int i = 0; i < fields.Count; i++)
            {
                var x = fields[i];
                var tw = new ProtoWriter(); tw.Varint((ulong)((x.Field << 3) | x.Wire)); o.AddRange(tw.ToArray());
                if (x.Wire == 0)
                {
                    var vw = new ProtoWriter(); vw.Varint(x.Varint); var vb = vw.ToArray();
                    if (i == k) { vb[^1] |= 0x80; o.AddRange(vb); o.Add(0x00); } else o.AddRange(vb);
                }
                else { var lw = new ProtoWriter(); lw.Varint((ulong)x.Bytes!.Length); o.AddRange(lw.ToArray()); o.AddRange(x.Bytes); }
            }
            return r with { Body = EncodeApi(Encoding.UTF8.GetBytes(t), [.. o], null) }; }),
        new("inner-count", (rnd, r) => SetScalar(r, CountField(MethodOf(r)), (ulong)(long)Pick(rnd, [0, -1, 31, 32, 100, 1000, int.MaxValue, int.MinValue]))),
        new("inner-position", (rnd, r) => SetScalar(r, PositionField(MethodOf(r)), (ulong)(long)Pick(rnd, [37, 35, 1, 12, -1, -36, 999_999, int.MaxValue]))),
        new("inner-enum", (rnd, r) => MethodOf(r) != ApiMethod.GetShareFileRank ? null : rnd.Next(3) switch
        {
            0 => SetScalar(r, 1, Pick(rnd, new ulong[] { 0, 13, 1000 })),
            1 => SetScalar(r, 2, Pick(rnd, new ulong[] { 0, 12, 1000 })),
            _ => SetScalar(r, 3, Pick(rnd, new ulong[] { 3, 1000 })),
        }),
        new("inner-subtype-or-tag", (rnd, r) => MethodOf(r) == ApiMethod.GetShareFileRank && IsApi(r) ? SetScalar(r, 4, (ulong)(long)Pick(rnd, [1, 3, 7, -2, 1000])) : null),
        new("inner-magic", (rnd, r) => MethodOf(r) == ApiMethod.GetShareFileRank && IsApi(r) ? MutateInner(r, fields =>
        {
            var p = new ProtoWriter(); p.Varint((ulong)rnd.NextInt64(1, long.MaxValue)); fields.Add((7, 2, 0, p.ToArray())); return true;
        }) : null),
        new("inner-magic-change", (rnd, r) => MethodOf(r) == ApiMethod.GetShareFileRank && IsApi(r) ? MutateInner(r, fields =>
        {
            // a page that echoes nextMagicNumbers: change, drop, extend, reorder or replace them with a stale value
            int k = fields.FindIndex(x => x.Field == 7);
            if (k < 0) return false;
            var vals = new List<ulong>(); var pr = new ProtoReader(fields[k].Bytes!); while (!pr.End) vals.Add(pr.Varint());
            switch (rnd.Next(5))
            {
                case 0: { int i = rnd.Next(vals.Count); vals[i] ^= (ulong)rnd.NextInt64(1, long.MaxValue); break; }
                case 1: vals.RemoveAt(rnd.Next(vals.Count)); break;
                case 2: vals.Insert(rnd.Next(vals.Count + 1), (ulong)rnd.NextInt64(0, long.MaxValue)); break;
                case 3: if (vals.Count < 2 || vals[0] == vals[^1]) return false; vals.Reverse(); break;
                default: vals = [36]; break; // stale / invented
            }
            if (vals.Count == 0) { fields.RemoveAt(k); return true; }
            var p = new ProtoWriter(); foreach (var v in vals) p.Varint(v);
            fields[k] = (7, 2, 0, p.ToArray());
            return true;
        }) : null),
        new("inner-ids", (rnd, r) => MethodOf(r) is ApiMethod.GetShareFile or ApiMethod.GetUserInfoByIds && IsApi(r) ? MutateInner(r, fields =>
        {
            var ids = Enumerable.Range(0, rnd.Next(0, 3) == 0 ? 0 : rnd.Next(1, 40)).Select(_ => (ulong)rnd.NextInt64(10_000_000, long.MaxValue)).ToArray();
            fields.Clear(); if (ids.Length > 0) { var p = new ProtoWriter(); foreach (var id in ids) p.Varint(id); fields.Add((1, 2, 0, p.ToArray())); }
            return true;
        }) : MethodOf(r) == ApiMethod.GetShareFileVersionInfo && IsApi(r) ? SetScalar(r, 1, (ulong)rnd.NextInt64(10_000_000, long.MaxValue)) : null),
        new("router-field", (rnd, r) => r.Url.EndsWith(Endpoints.RouterPath) ? r with { Body = RouterVariant(rnd) } : null),
    ];

    // ------------------------------------------------------------------ helpers

    private static T Pick<T>(Random rnd, T[] xs) => xs[rnd.Next(xs.Length)];

    private static byte[] RandomBytes(Random rnd, int min, int max) { var b = new byte[rnd.Next(min, max)]; rnd.NextBytes(b); return b; }

    private static byte[] Xor(byte[] b, int at, byte k) { var c = (byte[])b.Clone(); c[at] ^= k; return c; }

    private static (string Host, int Start, int End) Host(string url)
    {
        int s = url.IndexOf("://", StringComparison.Ordinal) + 3;
        int e = s;
        while (e < url.Length && url[e] != ':' && url[e] != '/') e++;
        return (url[s..e], s, e);
    }

    private static (int Port, int End) Port(string url, int hostEnd)
    {
        bool https = url.StartsWith("https");
        if (hostEnd < url.Length && url[hostEnd] == ':')
        {
            int e = hostEnd + 1;
            while (e < url.Length && char.IsAsciiDigit(url[e])) e++;
            return (int.Parse(url[(hostEnd + 1)..e]), e);
        }
        return (https ? 443 : 80, hostEnd);
    }

    private static OutboundRequest InsertInPath(Random rnd, OutboundRequest r, string what)
    {
        var (_, _, e) = Host(r.Url); var (_, pe) = Port(r.Url, e);
        var slashes = Enumerable.Range(pe, r.Url.Length - pe).Where(i => r.Url[i] == '/').ToList();
        int at = Pick(rnd, slashes.ToArray());
        return r with { Url = r.Url[..at] + what + r.Url[at..] };
    }

    private static bool IsApi(OutboundRequest r) => r.Verb == "POST" && r.Url.Contains("/api/ugc/");

    private static ApiMethod MethodOf(OutboundRequest r) =>
        IsApi(r) && Enum.TryParse<ApiMethod>(r.Url[(r.Url.LastIndexOf('/') + 1)..], out var m) ? m : (ApiMethod)(-1);

    private static int CountField(ApiMethod m) => m switch
    {
        ApiMethod.GetShareFileRank or ApiMethod.GetShareFileBySystemTags => 6,
        ApiMethod.GetRecommends => 5, ApiMethod.GetSystemRecommends or ApiMethod.GetShadowRank => 3,
        ApiMethod.GetShareFileVersionInfo => 4, _ => -1,
    };

    private static int PositionField(ApiMethod m) => m switch
    {
        ApiMethod.GetShareFileRank or ApiMethod.GetShareFileBySystemTags => 5,
        ApiMethod.GetRecommends => 4, ApiMethod.GetSystemRecommends or ApiMethod.GetShadowRank => 2,
        ApiMethod.GetShareFileVersionInfo => 3, _ => -1,
    };

    internal static (string TypeUrl, byte[] Inner, string? Token) DecodeApi(byte[] body)
    {
        var r = new ProtoReader(body); string? token = null; byte[] any = [];
        while (r.ReadTag(out int f, out int w)) { if (f == 1) token = r.Str(); else if (f == 2) any = r.Bytes(); else r.Skip(w); }
        var a = new ProtoReader(any); string t = ""; byte[] inner = [];
        while (a.ReadTag(out int f, out int w)) { if (f == 1) t = a.Str(); else if (f == 2) inner = a.Bytes(); else a.Skip(w); }
        return (t, inner, token);
    }

    private static byte[] EncodeApi(byte[] typeUrl, byte[] inner, string? token)
    {
        var any = new ProtoWriter(); any.LenField(1, typeUrl); if (inner.Length > 0) any.LenField(2, inner);
        var w = new ProtoWriter();
        if (token != null) w.LenField(1, Encoding.UTF8.GetBytes(token));
        w.LenField(2, any.ToArray());
        return w.ToArray();
    }

    private static List<(int Field, int Wire, ulong Varint, byte[]? Bytes)> DecodeFields(byte[] b)
    {
        var r = new ProtoReader(b); var l = new List<(int, int, ulong, byte[]?)>();
        while (r.ReadTag(out int f, out int w)) l.Add(w == 0 ? (f, 0, r.Varint(), null) : (f, 2, 0, r.Bytes()));
        return l;
    }

    private static byte[] EncodeFields(List<(int Field, int Wire, ulong Varint, byte[]? Bytes)> fields)
    {
        var w = new ProtoWriter();
        foreach (var x in fields) { if (x.Wire == 0) w.VarintField(x.Field, x.Varint); else w.LenField(x.Field, x.Bytes!); }
        return w.ToArray();
    }

    private static OutboundRequest? MutateInner(OutboundRequest r, Action<List<(int Field, int Wire, ulong Varint, byte[]? Bytes)>> a) =>
        MutateInner(r, l => { a(l); return true; });

    private static OutboundRequest? MutateInner(OutboundRequest r, Func<List<(int Field, int Wire, ulong Varint, byte[]? Bytes)>, bool> a)
    {
        if (!IsApi(r)) return null;
        var (t, inner, _) = DecodeApi(r.Body!);
        var fields = DecodeFields(inner);
        if (!a(fields)) return null;
        return r with { Body = EncodeApi(Encoding.UTF8.GetBytes(t), EncodeFields(fields), null) };
    }

    /// <summary>Set a scalar field (canonical order kept, written even when the value is 0, which is itself non-canonical).</summary>
    private static OutboundRequest? SetScalar(OutboundRequest r, int field, ulong value)
    {
        if (field < 0 || !IsApi(r)) return null;
        return MutateInner(r, fields =>
        {
            int k = fields.FindIndex(x => x.Field == field);
            if (k >= 0) fields[k] = (field, 0, value, null);
            else { fields.Add((field, 0, value, null)); fields.Sort((a, b) => a.Field.CompareTo(b.Field)); }
            return true;
        });
    }

    private static byte[] RouterVariant(Random rnd)
    {
        var w = new ProtoWriter();
        switch (rnd.Next(8))
        {
            case 0: w.OptVarint(1, (ulong)rnd.Next(1, 14)); w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); break; // language not chosen
            case 1: w.OptString(2, Pick(rnd, ["GooglePlay", "googleplay", "APPSTORE", ""])); w.OptString(3, "v18.6.0"); break;
            case 2: w.OptString(2, "GOOGLEPLAY"); w.OptString(3, Pick(rnd, ["v18.6.1", "18.6.0", "v18.6.0 ", ""])); break;
            case 3: w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(rnd.Next(4, 7), "x"); break;
            case 4: w.OptString(3, "v18.6.0"); w.OptString(2, "GOOGLEPLAY"); break;
            case 5: w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.OptString(3, "v18.6.0"); break;
            case 6: w.OptString(2, "GOOGLEPLAY"); break;
            default: w.OptString(2, "GOOGLEPLAY"); w.OptString(3, "v18.6.0"); w.VarintField(rnd.Next(7, 40), 1); break;
        }
        return w.ToArray();
    }
}
