using Cnr.Core;
using Cnr.Core.Wire;
using Cnr.Patcher.Steps;
using Cnr.Services;
using Cnr.Services.Account;

namespace Cnr.Tests;

/// <summary>Behaviour added after the b01 reviews.</summary>
public class ReviewFixTests
{
    [Fact]
    public void Outline_shows_shape_but_no_values()
    {
        var body = new WireWriter().String(3, "hunter2-password").String(4, "secret-token").Varint(6, 7).ToArray();
        var outline = WireMessage.Outline(body);
        Assert.DoesNotContain("hunter2", outline);
        Assert.DoesNotContain("secret", outline);
        Assert.Contains("3:len16", outline);
        Assert.Contains("6:varint", outline);
    }

    [Fact]
    public void Query_values_are_redacted() =>
        Assert.Equal("?token=…&v=…&flag", GameServer.RedactQuery("token=abc123&v=18.6.0&flag"));

    [Fact]
    public void Visitor_without_name_or_device_keeps_the_same_account()
    {
        Log.Console = false;
        var store = new AccountStore(TestData.TempDir(), new SystemClock());
        var a = store.LoginOrCreate("", "", 0, 1);
        var b = store.LoginOrCreate("", "", 0, 1);
        Assert.Equal(a.AccountId, b.AccountId);
    }

    [Fact]
    public void Sensitive_services_are_listed() =>
        Assert.Contains("account", Cnr.Services.Frontend.FrontendService.SensitiveServices);

    [Fact]
    public void A_new_patch_removes_this_builds_stale_outputs_and_leaves_no_staging_folder()
    {
        var dir = TestData.TempDir();
        TestData.FakeGame(dir, ["b1"]);
        var pack = Path.Combine(dir, "pack");
        Directory.CreateDirectory(pack);
        File.WriteAllBytes(Path.Combine(pack, "b1.bundle"), TestData.Bundle("b1"));
        var outDir = Path.Combine(dir, "deliver");
        Directory.CreateDirectory(outDir);
        var stale = Path.Combine(outDir, "cnr-b01-config.xxhdpi-unsigned.apk");
        File.WriteAllText(stale, "old");
        var other = Path.Combine(outDir, "cnr-b00-base.apk");
        File.WriteAllText(other, "older build, kept");

        var o = new PatchOptions { FastFollowSource = pack, OutDir = outDir, Sign = false, NavAssets = false };
        o.Inputs.Add(dir);
        new ApkPatcher(o, _ => { }).Run();
        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(other));
        Assert.Empty(Directory.GetDirectories(outDir));
    }

    [Fact]
    public void A_pack_config_without_bundles_passes_verification_even_with_a_pack_given()
    {
        var dir = TestData.TempDir();
        TestData.FakeGame(dir, []);
        var pack = Path.Combine(dir, "pack");
        Directory.CreateDirectory(pack);
        var o = new PatchOptions { FastFollowSource = pack, OutDir = Path.Combine(dir, "deliver"), Sign = false, NavAssets = false };
        o.Inputs.Add(dir);
        Assert.Equal(2, new ApkPatcher(o, _ => { }).Run().Count);
    }

    [Fact]
    public void A_failed_patch_writes_nothing_to_the_output_folder()
    {
        var dir = TestData.TempDir();
        TestData.FakeGame(dir, ["b1"]);
        var outDir = Path.Combine(dir, "deliver");
        var o = new PatchOptions { FastFollowSource = Path.Combine(dir, "missing-pack"), OutDir = outDir, Sign = false, NavAssets = false };
        o.Inputs.Add(dir);
        Assert.ThrowsAny<Exception>(() => new ApkPatcher(o, _ => { }).Run());
        Assert.False(Directory.Exists(outDir) && Directory.EnumerateFileSystemEntries(outDir).Any());
    }
}

public class ZipEdgeCaseTests
{
    private sealed class NonSeekable(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }

    private static string? Tool(string name) => Tools.Find(name);

    [Fact]
    public void Copies_a_source_written_with_data_descriptors_and_external_tools_accept_the_result()
    {
        var dir = TestData.TempDir();
        var src = Path.Combine(dir, "streamed.zip");
        using (var fs = File.Create(src))
        using (var z = new System.IO.Compression.ZipArchive(new NonSeekable(fs), System.IO.Compression.ZipArchiveMode.Create))
        {
            z.CreateEntry("dir/");
            using (var s = z.CreateEntry("dir/a.txt", System.IO.Compression.CompressionLevel.Optimal).Open()) s.Write(new byte[3000]);
            using (var s = z.CreateEntry("b.bin", System.IO.Compression.CompressionLevel.NoCompression).Open()) s.Write([1, 2, 3, 4, 5]);
        }
        var dst = Path.Combine(dir, "copy.zip");
        using (var r = Cnr.Patcher.Zip.ZipReader.Open(src))
        {
            Assert.Contains(r.Entries, e => (e.Flags & 8) != 0); // the source really uses data descriptors
            using var w = new Cnr.Patcher.Zip.ZipWriter(File.Create(dst));
            w.Add("odd", [1], Cnr.Patcher.Zip.ZipMethod.Stored);
            foreach (var e in r.Entries) w.CopyFrom(r, e);
            w.Finish();
        }
        using (var r = Cnr.Patcher.Zip.ZipReader.Open(dst))
        {
            foreach (var e in r.Entries) { r.Verify(e); Assert.Equal(0, e.Flags & 8); if (e.Method == 0) Assert.Equal(0, e.DataOffset % 4); }
        }
        using (var z = System.IO.Compression.ZipFile.OpenRead(dst)) Assert.Equal(4, z.Entries.Count);
        if (Tool("zipalign") is { } za) Assert.Contains("successful", Tools.Run(za, ["-c", "-v", "-p", "4", dst]));
        if (Tool("unzip") is { } uz) Assert.Contains("No errors", Tools.Run(uz, ["-t", dst]));
    }

    [Fact]
    public void Names_that_are_not_utf8_are_refused_instead_of_renamed()
    {
        var path = Path.Combine(TestData.TempDir(), "n.zip");
        TestData.WriteZip(path, [("cafX.txt", [1], Cnr.Patcher.Zip.ZipMethod.Stored)]);
        var bytes = File.ReadAllBytes(path);
        for (var i = 0; i + 8 <= bytes.Length; i++)
            if (bytes.AsSpan(i, 8).SequenceEqual("cafX.txt"u8)) bytes[i + 3] = 0x82;
        File.WriteAllBytes(path, bytes);
        Assert.Throws<Cnr.Patcher.Zip.ZipFormatException>(() => Cnr.Patcher.Zip.ZipReader.Open(path));
    }

    [Fact]
    public void Pack_config_problems_are_reported_cleanly()
    {
        Assert.Throws<AssetPackException>(() => FastFollowMerger.ReadConfig("{\"Entries\":[{\"x\":1}]}"u8.ToArray()));
        Assert.Throws<AssetPackException>(() => FastFollowMerger.ReadConfig("not json"u8.ToArray()));
    }
}

public class HttpEdgeCaseTests
{
    private static async Task<string> ReadAvailable(System.Net.Sockets.NetworkStream s, string until)
    {
        var sb = new System.Text.StringBuilder();
        var buf = new byte[4096];
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!sb.ToString().Contains(until) && DateTime.UtcNow < deadline)
        {
            var n = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (n == 0) break;
            sb.Append(System.Text.Encoding.ASCII.GetString(buf, 0, n));
        }
        return sb.ToString();
    }

    private static async Task<(Cnr.Core.Http.HttpServer Server, int Port)> Start()
    {
        Log.Console = false;
        var http = new Cnr.Core.Http.HttpServer(req => Task.FromResult(req.Method == "HEAD"
            ? Cnr.Core.Http.HttpResponse.NotFound()
            : Cnr.Core.Http.HttpResponse.Text($"[{req.Method} {req.Path} {System.Text.Encoding.ASCII.GetString(req.Body)}]")));
        var port = http.Start("127.0.0.1", [0]);
        await Task.Yield();
        return (http, port);
    }

    [Fact]
    public async Task Keep_alive_requests_split_across_writes_on_one_connection()
    {
        var (http, port) = await Start();
        await using var _ = http;
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await s.WriteAsync("POST /one HTTP/1.1\r\nHost: h\r\nContent-Le"u8.ToArray());
        await Task.Delay(50);
        await s.WriteAsync("ngth: 3\r\n\r\nab"u8.ToArray());
        await Task.Delay(50);
        await s.WriteAsync("c"u8.ToArray());
        Assert.Contains("[POST /one abc]", await ReadAvailable(s, "abc]"));
        await s.WriteAsync("GET /two HTTP/1.1\r\nHost: h\r\n\r\n"u8.ToArray());
        Assert.Contains("[GET /two ]", await ReadAvailable(s, "/two ]"));
    }

    [Fact]
    public async Task Expect_100_continue_gets_an_interim_response_before_the_body()
    {
        var (http, port) = await Start();
        await using var _ = http;
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await s.WriteAsync("POST /e HTTP/1.1\r\nHost: h\r\nExpect: 100-continue\r\nContent-Length: 2\r\n\r\n"u8.ToArray());
        Assert.StartsWith("HTTP/1.1 100 Continue", await ReadAvailable(s, "\r\n\r\n"));
        await s.WriteAsync("hi"u8.ToArray());
        Assert.Contains("[POST /e hi]", await ReadAvailable(s, "hi]"));
    }

    [Fact]
    public async Task Head_gets_headers_without_a_body_and_http10_closes()
    {
        var (http, port) = await Start();
        await using var _ = http;
        using var c = new System.Net.Sockets.TcpClient();
        await c.ConnectAsync("127.0.0.1", port);
        var s = c.GetStream();
        await s.WriteAsync("HEAD /x HTTP/1.0\r\n\r\n"u8.ToArray());
        var text = await ReadAvailable(s, "never-appears");
        Assert.StartsWith("HTTP/1.1 404", text);
        Assert.Contains("Connection: close", text);
        Assert.EndsWith("\r\n\r\n", text); // no body
    }

    [Fact]
    public async Task Game_server_answers_head_like_get_for_missing_files()
    {
        await using var f = new ServerFixture();
        var resp = await f.Server.Handle(new Cnr.Core.Http.HttpRequest { Method = "HEAD", Path = "/storage-proxy/x", Headers = new() });
        Assert.Equal(404, resp.Status);
    }
}
