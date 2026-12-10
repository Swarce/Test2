using System.Globalization;

namespace Cnr.Official.Kbe;

/// <summary>
/// A game-session (KBEngine) TCP destination: a normalised public host and a port. Only <see cref="KbeTargets"/>
/// (from an accepted official router answer) and <see cref="KbeGate"/> (the 502 address, after the public-address
/// check) create these. <see cref="ToString"/> is for the console only; the decision file never holds a baseapp
/// address (it is not router-published).
/// </summary>
public sealed class KbeEndpoint
{
    public string Host { get; }
    public int Port { get; }
    internal KbeEndpoint(string host, int port) { Host = host; Port = port; }
    public override string ToString() => Host + ":" + Port.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The router's game-session entries (design §8, D4): <c>KBE</c> (it must be protocol Tcp = 3, a public IPv4 literal
/// or public DNS name, port 1-65535) and, if present, <c>KBE_PROXY</c>, whose non-blank host and non-zero port
/// replace the 502 baseapp address, as the client does (V, guest_kbe §2.5). Created only by
/// <see cref="Official.RouterReply"/>; only <see cref="KbeGate"/> uses it. The HTTP gate never sees it.
/// </summary>
public sealed class KbeTargets
{
    public KbeEndpoint Loginapp { get; }
    /// <summary>KBE_PROXY host (normalised, public) or null when absent or blank.</summary>
    public string? ProxyHost { get; }
    /// <summary>KBE_PROXY port, 0 when absent.</summary>
    public int ProxyPort { get; }

    internal KbeTargets(KbeEndpoint loginapp, string? proxyHost, int proxyPort)
    {
        Loginapp = loginapp; ProxyHost = proxyHost; ProxyPort = proxyPort;
    }
}
