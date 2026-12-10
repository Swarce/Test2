using System.Net.Sockets;
using System.Text;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;
using Cnr.Services;
using Cnr.Services.Router;

namespace Cnr.Tests;

public sealed class ServerFixture : IAsyncDisposable
{
    public string Dir { get; } = TestData.TempDir();
    public GameServer Server { get; }
    public ServerFixture()
    {
        Log.Console = false;
        Server = new GameServer(new ServerSettings { DataDir = Dir });
    }
    public HttpResponse Post(string path, byte[] body) =>
        Server.Handle(new HttpRequest { Method = "POST", Path = path, Headers = new(StringComparer.OrdinalIgnoreCase), Body = body }).Result;
    public HttpResponse Get(string path) =>
        Server.Handle(new HttpRequest { Method = "GET", Path = path, Headers = new(StringComparer.OrdinalIgnoreCase) }).Result;
    public ValueTask DisposeAsync() => Server.DisposeAsync();

    /// <summary>Builds APIRequest{token=1, content=2 Any}.</summary>
    public static byte[] ApiRequest(string token, string type, byte[] content) =>
        new WireWriter().String(1, token).Bytes(2, AnyWire.Pack(type, content), always: true).ToArray();
}

public class WireTests
{
    [Fact]
    public void Writer_skips_proto3_defaults_and_parser_reads_back()
    {
        var bytes = new WireWriter().Varint(1, 0).String(2, "").Enum(3, 2).String(4, "hi").Bool(5, true)
            .Message(6, m => m.Varint(1, 300)).MapEntry(7, "k", v => v.String(2, "v")).ToArray();
        var m = WireMessage.Parse(bytes);
        Assert.Null(m.First(1));
        Assert.Null(m.First(2));
        Assert.Equal(2UL, m.Varint(3));
        Assert.Equal("hi", m.String(4));
        Assert.Equal(1UL, m.Varint(5));
        Assert.Equal(300UL, WireMessage.Parse(m.Bytes(6)).Varint(1));
        var entry = WireMessage.Parse(m.Bytes(7));
        Assert.Equal("k", entry.String(1));
        Assert.Equal("v", WireMessage.Parse(entry.Bytes(2)).String(2));
    }

    [Fact]
    public void Empty_nested_message_is_still_written() => Assert.Equal(new byte[] { 0x0A, 0x00 }, new WireWriter().Message(1, _ => { }).ToArray());

    [Fact]
    public void Any_round_trips_with_the_google_prefix()
    {
        var any = AnyWire.Pack("a.b.C", [1, 2]);
        Assert.Equal("type.googleapis.com/a.b.C", WireMessage.Parse(any).String(1));
        var (name, value) = AnyWire.Unpack(any);
        Assert.Equal("a.b.C", name);
        Assert.Equal(new byte[] { 1, 2 }, value);
    }

    [Fact]
    public void Garbage_does_not_throw_from_TryParse() => Assert.False(WireMessage.TryParse([0xFF, 0xFF, 0xFF], out _));
}

public class HttpServerTests
{
    private static async Task<string> RoundTrip(int port, string raw)
    {
        using var c = new TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes(raw));
        var buf = new byte[8192];
        var sb = new StringBuilder();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var n = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (n == 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            var text = sb.ToString();
            var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd > 0)
            {
                var cl = text.Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
                if (cl != null && text.Length >= headerEnd + 4 + int.Parse(cl.Split(':')[1].Trim())) break;
            }
        }
        return sb.ToString();
    }

    [Fact]
    public async Task Serves_content_length_and_chunked_bodies()
    {
        Log.Console = false;
        await using var http = new HttpServer(req => Task.FromResult(HttpResponse.Text($"{req.Method} {req.Path} q={req.Query} body={Encoding.ASCII.GetString(req.Body)}")));
        var port = http.Start("127.0.0.1", [0]);
        var a = await RoundTrip(port, "POST /p?x=1 HTTP/1.1\r\nHost: h\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");
        Assert.StartsWith("HTTP/1.1 200", a);
        Assert.EndsWith("POST /p q=x=1 body=hello", a);
        var b = await RoundTrip(port, "POST /c HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n3\r\nabc\r\n2\r\nde\r\n0\r\n\r\n");
        Assert.EndsWith("body=abcde", b);
    }

    [Fact]
    public async Task Handler_exceptions_become_500_and_the_server_keeps_running()
    {
        Log.Console = false;
        await using var http = new HttpServer(req => req.Path == "/boom" ? throw new InvalidOperationException("x") : Task.FromResult(HttpResponse.Text("ok")));
        var port = http.Start("127.0.0.1", [0]);
        Assert.StartsWith("HTTP/1.1 500", await RoundTrip(port, "GET /boom HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n"));
        Assert.EndsWith("ok", await RoundTrip(port, "GET /fine HTTP/1.1\r\nHost: h\r\nConnection: close\r\n\r\n"));
    }
}

public class GameServerTests
{
    [Fact]
    public async Task Router_points_every_service_at_the_local_server()
    {
        await using var f = new ServerFixture();
        var req = new WireWriter().Enum(1, 1).String(2, "GooglePlay").String(3, "v18.6.0").String(4, "v1.2.3").String(5, "GooglePlay").ToArray();
        var resp = f.Post("/router/ServerCheck", req);
        Assert.Equal(200, resp.Status);
        var m = WireMessage.Parse(resp.Body);
        Assert.Equal(1UL, m.Varint(1)); // StateCode.Success
        var group = WireMessage.Parse(m.Bytes(2));
        Assert.StartsWith("p", group.String(3)); // ServerType.Product
        var servers = group.All(4).Select(e => WireMessage.Parse(e.Bytes!)).ToDictionary(e => e.String(1), e => WireMessage.Parse(e.Bytes(2)));
        foreach (var key in new[] { "FRONTEND", "GATEWAY", "UGC", "PAY", "MSG", "PUSH", "RESOURCE", "S3", "STORAGE" })
        {
            Assert.Equal(1UL, servers[key].Varint(1)); // Http
            // S3 / STORAGE consumers read only the address, so it carries the port; the others append the port field.
            Assert.Equal(key is "S3" or "STORAGE" ? "127.0.0.1:15030" : "127.0.0.1", servers[key].String(2));
            Assert.Equal(15030UL, servers[key].Varint(3));
        }
        Assert.Equal(3UL, servers["KBE"].Varint(1)); // Tcp
        Assert.Equal(20013UL, servers["KBE"].Varint(3));
        Assert.Equal("v1.2.3", WireMessage.Parse(m.Bytes(4)).String(5));
    }

    /// <summary>The base URL each client consumer builds from a ServerUrl (the formats of the traced call sites).</summary>
    private static string ClientBase(string key, WireMessage url)
    {
        var scheme = url.Varint(1) == 1 ? "http" : "https";
        return key switch
        {
            "S3" => $"{scheme}://{url.String(2)}/",                       // UgcService::Init "{0}://{1}/"
            "STORAGE" => $"{scheme}://{url.String(2)}",                   // BytesStorageService.Initialize: protocol + "://" + address
            _ => $"{scheme}://{url.String(2)}:{url.Varint(3)}",           // ServiceKit / NetworkV2 "{0}://{1}:{2}"
        };
    }

    [Theory]
    [InlineData(15030)]
    [InlineData(15031)]
    public void Every_http_service_url_the_client_builds_carries_the_servers_port(int port)
    {
        var router = new RouterService(new ServerSettings()) { HttpPort = port };
        var group = WireMessage.Parse(WireMessage.Parse(router.BuildResponse("v0.0.0")).Bytes(2));
        var servers = group.All(4).Select(e => WireMessage.Parse(e.Bytes!)).ToDictionary(e => e.String(1), e => WireMessage.Parse(e.Bytes(2)));
        foreach (var key in new[] { "FRONTEND", "GATEWAY", "S3", "STORAGE" })
            Assert.StartsWith($"http://127.0.0.1:{port}", ClientBase(key, servers[key]));
        Assert.Equal($"http://127.0.0.1:{port}/palette/summary/10000001",
            string.Format("{0}/{{0}}/summary/{1}", ClientBase("STORAGE", servers["STORAGE"]), 10000001UL).Replace("{0}", "palette"));
        Assert.Equal($"http://127.0.0.1:{port}/User//1/UserFile_Weapon/3", ClientBase("S3", servers["S3"]) + "User//1/UserFile_Weapon/3");
        // Port-appending consumers must not see host:port (that would give "127.0.0.1:15030:15030").
        foreach (var key in new[] { "FRONTEND", "GATEWAY", "UGC", "PAY", "MSG", "PUSH", "RESOURCE" })
            Assert.DoesNotContain(":", servers[key].String(2));
        Assert.Equal("127.0.0.1", servers["KBE"].String(2));
        Assert.Equal("127.0.0.1", servers["KBE_PROXY"].String(2));
    }

    [Fact]
    public async Task Router_advertises_the_fallback_port_when_the_primary_port_is_taken()
    {
        using var blocker = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        blocker.Start();
        var taken = ((System.Net.IPEndPoint)blocker.LocalEndpoint).Port;
        Log.Console = false;
        await using var g = new GameServer(new ServerSettings { DataDir = TestData.TempDir(), HttpPort = taken, HttpFallbackPorts = [0], KbePort = 0 });
        g.Start();
        Assert.NotEqual(taken, g.Router.HttpPort);
        Assert.Equal($"127.0.0.1:{g.Router.HttpPort}", g.Router.HttpAddress("STORAGE"));
        Assert.Equal($"127.0.0.1:{g.Router.HttpPort}", g.Router.HttpAddress("S3"));
        Assert.Equal("127.0.0.1", g.Router.HttpAddress("FRONTEND"));
    }

    [Fact]
    public async Task Palette_summary_GET_is_404_when_empty_and_never_500()
    {
        await using var f = new ServerFixture();
        var acc = f.Server.Accounts.ForWorld("tester");
        // The exact path shape of the device log (the query is stripped by the HTTP layer).
        Assert.Equal(404, f.Get($"/palette/summary/{acc.AvatarId}").Status);
        Assert.Equal(404, f.Get("/palette/summary/10000001").Status);      // no such avatar
        Assert.Equal(404, f.Get("/palette/summary/not-a-number").Status);
        Assert.Equal(404, f.Get("/palette/summary/").Status);
        Assert.Equal(404, f.Get($"/palette/content/palette_{new string('0', 40)}").Status);
        Assert.Equal(404, f.Get($"/summary/{acc.AvatarId}").Status);
    }

    [Fact]
    public async Task Visitor_login_creates_one_account_and_keeps_it()
    {
        await using var f = new ServerFixture();
        var login = new WireWriter().String(2, "visitor-x").Varint(6, 1).String(7, "device-1").Enum(8, 2).String(10, "GooglePlay").ToArray();
        var body = ServerFixture.ApiRequest("", "riovox.protocol.account.client.LoginReq", login);
        LoginResult Do()
        {
            var resp = WireMessage.Parse(f.Post("/api/account/ReqLogin", body).Body);
            Assert.Equal(1UL, resp.Varint(1));
            var (type, value) = AnyWire.Unpack(resp.Bytes(2));
            Assert.Equal("riovox.protocol.account.client.LoginRes", type);
            var res = WireMessage.Parse(value);
            var acc = WireMessage.Parse(res.Bytes(2));
            return new(res.Varint(1), res.String(3), acc.Varint(1), acc.Varint(20));
        }
        var first = Do();
        var second = Do();
        Assert.Equal(1UL, first.Code);
        Assert.NotEmpty(first.Token);
        Assert.Equal(first.AccountId, second.AccountId);
        Assert.Equal(first.AccountId, first.AvatarId);
        Assert.NotEqual(first.Token, second.Token);
        Assert.True(File.Exists(Path.Combine(f.Dir, "saves", "accounts.json")));

        // A server restart reads the save back.
        await using var g = new GameServer(new ServerSettings { DataDir = f.Dir });
        Assert.NotNull(g.Accounts.ByToken(second.Token));
    }

    private sealed record LoginResult(ulong Code, string Token, ulong AccountId, ulong AvatarId);

    [Fact]
    public async Task Unhandled_api_calls_get_an_empty_response_of_the_paired_type()
    {
        await using var f = new ServerFixture();
        var resp = WireMessage.Parse(f.Post("/api/task/GetTasks", ServerFixture.ApiRequest("t", "riovox.protocol.task.client.GetTasksRequest", [])).Body);
        Assert.Equal(1UL, resp.Varint(1));
        Assert.Equal("riovox.protocol.task.client.GetTasksResponse", AnyWire.Unpack(resp.Bytes(2)).FullName);

        var acc = WireMessage.Parse(f.Post("/api/account/Foo", ServerFixture.ApiRequest("t", "riovox.protocol.account.client.FooReq", [])).Body);
        Assert.Equal("riovox.protocol.account.client.FooRes", AnyWire.Unpack(acc.Bytes(2)).FullName);

        var unknown = WireMessage.Parse(f.Post("/api/x/Y", ServerFixture.ApiRequest("t", "a.b.Weird", [])).Body);
        Assert.Equal(3UL, unknown.Varint(1)); // MethodNotFound
    }

    [Fact]
    public async Task Other_paths_never_block_the_game()
    {
        await using var f = new ServerFixture();
        var post = f.Post("/v2/whatever", [8, 1]);
        Assert.Equal(200, post.Status);
        Assert.Empty(post.Body);
        Assert.Equal(404, f.Get("/storage-proxy/patches/prod/x.bytes").Status);
        Assert.Contains("CNR offline server", Encoding.UTF8.GetString(f.Get("/cnr/status").Body));
        Assert.NotEqual(500, f.Post("/api/garbage", [0xFF, 0xFF]).Status);
    }
}
