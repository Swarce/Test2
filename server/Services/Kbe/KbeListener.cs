using System.Net;
using System.Net.Sockets;
using Cnr.Core;

namespace Cnr.Services.Kbe;

/// <summary>
/// KBEngine (KBE) TCP endpoint. After HTTP login the client connects here (loginapp, then baseapp).
/// Build 01 only records what the client sends (first bytes as hex) so Build 02 can implement the
/// handshake against real traffic. See docs/protocol/kbe.md and docs/research/04-kbengine.md.
/// </summary>
public sealed class KbeListener : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _loop;

    public int Port { get; private set; }

    public int Start(string bindAddress, int port)
    {
        _listener = new TcpListener(IPAddress.Parse(bindAddress), port);
        if (OperatingSystem.IsWindows()) _listener.ExclusiveAddressUse = true;
        else _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(16);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Log.Info("kbe", $"listening on tcp://{bindAddress}:{Port} (record-only in this build)");
        _loop = Task.Run(Accept);
        return Port;
    }

    private async Task Accept()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener!.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception e) { Log.Warn("kbe", $"accept failed: {e.Message}"); await Task.Delay(200); continue; }
            _ = Task.Run(() => Record(c));
        }
    }

    private async Task Record(TcpClient c)
    {
        using var _ = c;
        Stats.Inc("kbe.conn");
        Log.Info("kbe", $"client connected from {c.Client.RemoteEndPoint}");
        var buf = new byte[4096];
        var total = 0;
        try
        {
            var s = c.GetStream();
            int n;
            while ((n = await s.ReadAsync(buf, _cts.Token)) > 0)
            {
                total += n;
                Log.Info("kbe", $"recv {n} bytes: {Convert.ToHexString(buf, 0, Math.Min(n, 256))}");
                if (total > 64 * 1024) { Log.Warn("kbe", "recorded 64 KiB; closing"); break; }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException) { }
        Log.Info("kbe", $"client disconnected after {total} bytes");
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Stop();
        if (_loop != null) { try { await _loop; } catch { } }
        _cts.Dispose();
    }
}
