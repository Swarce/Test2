using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Cnr.WorkshopArchive.Official;

/// <summary>
/// One request exactly as it would leave the PC: verb, the full URL string, the headers and the body bytes. The
/// <see cref="SendGate"/> checks these final values, never the builder's intent. <see cref="Label"/> is for logs
/// only; the gate does not trust it.
/// </summary>
public sealed record OutboundRequest(
    string Verb, string Url, IReadOnlyList<KeyValuePair<string, string>> Headers, byte[]? Body, string Label)
{
    public bool IsBlob => Verb == "GET";
}

/// <summary>
/// A send target: scheme, normalised host, port and (S3 only) a path prefix. Instances for FRONTEND and S3 are
/// created only by <see cref="RouterReply"/> from an official router answer; the front is the constant
/// <see cref="Endpoints.FrontDefault"/> (there is no override; <see cref="SendGate"/> refuses any other front).
/// </summary>
public sealed class ServerTarget
{
    public string Scheme { get; }
    public string Host { get; }
    public int Port { get; }
    /// <summary>"" or "/prefix" (no trailing slash). Only S3 addresses carry one.</summary>
    public string PathPrefix { get; }

    internal ServerTarget(string scheme, string host, int port, string pathPrefix)
    {
        Scheme = scheme; Host = host; Port = port; PathPrefix = pathPrefix;
    }

    public int DefaultPort => Scheme == "https" ? 443 : 80;

    /// <summary>scheme://host[:port] with the port omitted when it is the scheme default (the canonical form the
    /// gate requires, which is also what System.Uri prints).</summary>
    public string Origin => Port == DefaultPort ? $"{Scheme}://{Host}" : $"{Scheme}://{Host}:{Port}";

    /// <summary>The S3 base as the client builds it, "{scheme}://{address}/" (V), canonical.</summary>
    public string BaseWithSlash => Origin + PathPrefix + "/";

    public override string ToString() => Origin + PathPrefix;

    /// <summary>The front literal (design §4 row A0), the only front the tool and its gate accept.</summary>
    public static ServerTarget Front { get; } = TryParseFront(Endpoints.FrontDefault, out var t, out _) ? t! : throw new InvalidOperationException();

    /// <summary>Parse an https front URL: https only, a public host, an optional port, no path.</summary>
    public static bool TryParseFront(string url, out ServerTarget? target, out string reason)
    {
        target = null;
        const string pfx = "https://";
        if (!url.StartsWith(pfx, StringComparison.Ordinal)) { reason = "the front must be an https:// URL"; return false; }
        string rest = url[pfx.Length..].TrimEnd('/');
        if (rest.Length == 0 || rest.IndexOfAny(['/', '?', '#', '@', '\\', ' ', '%']) >= 0)
        { reason = "the front must be https://host[:port] with no path, query or user name"; return false; }
        string hostPart = rest; int port = 443;
        int colon = rest.LastIndexOf(':');
        if (colon >= 0)
        {
            hostPart = rest[..colon];
            if (!HostPolicy.TryParsePort(rest[(colon + 1)..], out port)) { reason = "the front port is not valid"; return false; }
        }
        if (!HostPolicy.TryNormaliseHost(hostPart, out var host, out reason)) return false;
        target = new ServerTarget("https", host, port, "");
        return true;
    }
}

/// <summary>
/// Host policy (§5.2): router-advertised hosts must be public DNS names or public IPs. Loopback, private,
/// link-local, CGNAT, documentation, multicast and reserved addresses are refused, for literals and (in
/// <see cref="HttpClientSender"/>) after the tool's own DNS resolution. Stops a hostile or garbled reply from aiming
/// the tool at the player's LAN (I).
/// </summary>
public static class HostPolicy
{
    private static readonly string[] BlockedSuffixes = [".localhost", ".local", ".internal", ".home.arpa", ".lan", ".invalid"];

    public static bool TryParsePort(string s, out int port)
    {
        port = 0;
        if (s.Length is 0 or > 5 || s[0] == '0') return false;
        foreach (char c in s) if (c is < '0' or > '9') return false;
        port = int.Parse(s, CultureInfo.InvariantCulture);
        return port is >= 1 and <= 65535;
    }

    /// <summary>Normalise (IDN to ASCII, lower case, trailing dot stripped) and check a host. A literal IP must be
    /// public; a name must be LDH labels with an alphabetic top label and must not be a local-only name.</summary>
    public static bool TryNormaliseHost(string raw, out string host, out string reason)
    {
        host = "";
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 253) { reason = "empty or too long host"; return false; }
        foreach (char c in raw)
            if (char.IsWhiteSpace(c) || c is '/' or '@' or ':' or '\\' or '%' or '?' or '#' or '[' or ']')
            { reason = "host contains a forbidden character"; return false; }
        string h = raw.EndsWith('.') ? raw[..^1] : raw;
        try { h = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(h); }
        catch (ArgumentException) { reason = "host is not a valid DNS name"; return false; }
        h = h.ToLowerInvariant();
        if (IPAddress.TryParse(h, out var ip))
        {
            if (!IsPublic(ip)) { reason = $"host {h} is not a public address"; return false; }
            if (ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != h)
            { reason = "only plain dotted IPv4 literals are accepted"; return false; }
            host = h; reason = ""; return true;
        }
        var labels = h.Split('.');
        if (labels.Length < 2) { reason = "host must be a fully qualified name"; return false; }
        foreach (var l in labels)
        {
            if (l.Length is 0 or > 63 || l[0] == '-' || l[^1] == '-') { reason = "host has an invalid label"; return false; }
            foreach (char c in l)
                if (!(c is >= 'a' and <= 'z' || c is >= '0' and <= '9' || c == '-')) { reason = "host has an invalid label"; return false; }
        }
        if (labels[^1][0] is < 'a' or > 'z') { reason = "host has a numeric top label"; return false; }
        if (h == "localhost" || BlockedSuffixes.Any(s => h.EndsWith(s, StringComparison.Ordinal)))
        { reason = $"host {h} is a local-only name"; return false; }
        host = h; reason = ""; return true;
    }

    /// <summary>True for globally routable unicast addresses only.</summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224
                     || (b[0] == 100 && (b[1] & 0xC0) == 64)          // 100.64/10 CGNAT
                     || (b[0] == 169 && b[1] == 254)                  // link-local
                     || (b[0] == 172 && (b[1] & 0xF0) == 16)          // 172.16/12
                     || (b[0] == 192 && b[1] == 168)                  // 192.168/16
                     || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)  // 192.0.0/24, 192.0.2/24
                     || (b[0] == 198 && (b[1] & 0xFE) == 18)          // 198.18/15 benchmarking
                     || (b[0] == 198 && b[1] == 51 && b[2] == 100)    // documentation
                     || (b[0] == 203 && b[1] == 0 && b[2] == 113));   // documentation
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            if (ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6Loopback)) return false;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast) return false;
            if ((b[0] & 0xFE) == 0xFC) return false;                                  // fc00::/7 unique local
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false; // NAT64
            if (b.Take(12).All(x => x == 0)) return false;                           // IPv4-compatible / unspecified
            return (b[0] & 0xE0) == 0x20;                                             // 2000::/3 global unicast
        }
        return false;
    }
}
