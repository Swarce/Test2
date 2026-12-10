using System.Net;
using System.Net.Sockets;
using Cnr.Official;

namespace Cnr.Official.Kbe;

/// <summary>A game-session connection could not be made (DNS, TCP, timeout, a non-public address).</summary>
public sealed class KbeConnectFailed(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The real game-session connector (design §7): plain TCP (the stock channel is unencrypted, V), DNS resolution with
/// the public-address check (every resolved address must be public, design §5.2), a 10 s connect timeout, NoDelay,
/// no proxy (a SOCKS or HTTP proxy for raw TCP is out of scope; on such a network the run ends in KBE_TIMEOUT). The
/// only TCP client of the tool in the library (the PC tool's HTTP sender lives in the tool). Closing the stream shuts the
/// sending side down first, then closes the socket.
/// </summary>
public sealed class TcpKbeConnector : IKbeConnector
{
    public async Task<Stream> ConnectAsync(KbeEndpoint target, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        IPAddress[] addrs;
        try
        {
            addrs = IPAddress.TryParse(target.Host, out var lit) ? [lit] : await Dns.GetHostAddressesAsync(target.Host, cts.Token).ConfigureAwait(false);
        }
        catch (SocketException e) { throw new KbeConnectFailed($"DNS lookup of {target.Host} failed: {e.SocketErrorCode}", e); }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested) { throw new KbeConnectFailed($"no DNS answer within {timeout.TotalSeconds:0} s", e); }
        if (addrs.Length == 0) throw new KbeConnectFailed($"DNS lookup of {target.Host} returned nothing");
        if (addrs.Any(a => !HostPolicy.IsPublic(a))) throw new KbeConnectFailed($"{target.Host} resolves to a non-public address; refused");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addrs, target.Port, cts.Token).ConfigureAwait(false);
            return new ShutdownFirstStream(socket);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new KbeConnectFailed($"no connection within {timeout.TotalSeconds:0} s", e);
        }
        catch (SocketException e)
        {
            socket.Dispose();
            throw new KbeConnectFailed($"connection failed: {e.SocketErrorCode}", e);
        }
        catch
        {
            socket.Dispose();   // the owner cancelled, or anything else: the socket does not wait for its finalizer
            throw;
        }
    }

    /// <summary>A NetworkStream whose Dispose first shuts the sending side down (a clean FIN), as design §6A.3
    /// step 7 asks, then closes the socket.</summary>
    private sealed class ShutdownFirstStream(Socket s) : NetworkStream(s, ownsSocket: true)
    {
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                try { Socket.Shutdown(SocketShutdown.Send); } catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            base.Dispose(disposing);
        }
    }
}
