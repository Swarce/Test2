using System.Net.Sockets;
using System.Text;
using Cnr.Embedded;

namespace Cnr.Tests;

/// <summary>
/// The in-APK server host (<c>libcnrsrv.so</c>) through its managed start path. This is the same code the
/// native <c>cnr_start</c> export runs; it does not test NativeAOT compilation or the on-device loader.
/// </summary>
public sealed class EmbeddedServerTests
{
    [Fact]
    public async Task Start_binds_loopback_serves_and_is_idempotent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cnr-embed-" + Guid.NewGuid().ToString("N"));
        const int http = 34567, kbe = 34568;
        try
        {
            Assert.Equal(0, NativeEntry.StartForTest(dir, http, kbe));
            Assert.Equal(http, NativeEntry.HttpPortForTest);

            // A second start is a no-op (the loader cannot always guarantee a single call).
            Assert.Equal(0, NativeEntry.StartForTest(dir, http, kbe));
            Assert.Equal(http, NativeEntry.HttpPortForTest);

            // The status page answers over plain HTTP on loopback.
            Assert.Contains("200", await GetStatusLine("127.0.0.1", http));

            // It writes its data (and log) under <dataDir>/cnr-data, where the loader points it.
            Assert.True(Directory.Exists(Path.Combine(dir, "cnr-data", "logs")));
        }
        finally
        {
            NativeEntry.StopForTest();
            Assert.Equal(-1, NativeEntry.HttpPortForTest);
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    private static async Task<string> GetStatusLine(string host, int port)
    {
        using var c = new TcpClient();
        await c.ConnectAsync(host, port);
        var s = c.GetStream();
        await s.WriteAsync(Encoding.ASCII.GetBytes($"GET /cnr/status HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n"));
        using var r = new StreamReader(s, Encoding.ASCII);
        return await r.ReadLineAsync() ?? "";
    }
}
