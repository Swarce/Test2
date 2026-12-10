using System.Text;

namespace Cnr.WorkshopArchive.Official;

/// <summary>FRONTEND (/api base) and S3 (UGC bytes) of the chosen server group. Created only by
/// <see cref="RouterReply.Parse"/>.</summary>
public sealed class RouterTargets
{
    public ServerTarget Frontend { get; }
    public ServerTarget S3 { get; }
    internal RouterTargets(ServerTarget frontend, ServerTarget s3) { Frontend = frontend; S3 = s3; }
}

/// <summary>One server group as the router listed it (no user data: ids, names, state).</summary>
public sealed record RouterGroup(string Id, string Name, int State);

/// <summary>The parsed router answer and the outcome of group choice and FRONTEND / S3 validation.</summary>
public sealed class RouterResult
{
    public int Code { get; }
    public IReadOnlyList<RouterGroup> Groups { get; }
    public RouterGroup? Chosen { get; }
    public RouterTargets? Targets { get; }
    /// <summary>True when groups exist but none is Normal (state 0).</summary>
    public bool Maintenance { get; }
    /// <summary>Why the answer is unusable (null when <see cref="Targets"/> is set or for maintenance).</summary>
    public string? Failure { get; }

    internal RouterResult(int code, IReadOnlyList<RouterGroup> groups, RouterGroup? chosen, RouterTargets? targets,
        bool maintenance, string? failure)
    {
        Code = code; Groups = groups; Chosen = chosen; Targets = targets; Maintenance = maintenance; Failure = failure;
    }
}

/// <summary>
/// Parse <c>GetServerAddrResponse{1 code, 2 serverGroup[]{1 state, 2 groupId, 3 name, 4 servers
/// map&lt;string, ServerUrl{1 protocol, 2 address, 3 port}&gt;, 5 bulletin}, ...}</c> (V, all.fds;
/// docs/protocol/router.md) and pick FRONTEND and S3 (design §8). Every other key (GATEWAY, STORAGE, UGC, PAY, MSG,
/// PUSH, RESOURCE, KBE, KBE_PROXY) is ignored and never becomes a send target.
/// </summary>
public static class RouterReply
{
    public const int StateCodeSuccess = 1, StateCodeParamError = 2;
    private const int ProtoHttp = 1, ProtoHttps = 2;

    public static RouterResult Parse(byte[] body)
    {
        int code;
        var groups = new List<(RouterGroup G, Dictionary<string, (int Proto, string Address, uint Port)> Servers)>();
        try
        {
            var top = StrictProto.ReadLenient(body);
            code = (int)top.Where(f => f.Number == 1 && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
            foreach (var gf in top.Where(f => f.Number == 2 && f.Wire == 2))
            {
                var g = StrictProto.ReadLenient(gf.Bytes!);
                int state = (int)g.Where(f => f.Number == 1 && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
                string id = Str(g, 2), name = Str(g, 3);
                var servers = new Dictionary<string, (int, string, uint)>(StringComparer.Ordinal);
                foreach (var ef in g.Where(f => f.Number == 4 && f.Wire == 2))
                {
                    var e = StrictProto.ReadLenient(ef.Bytes!);
                    string key = Str(e, 1);
                    var vb = e.Where(f => f.Number == 2 && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
                    if (vb == null) { servers[key] = (0, "", 0); continue; }
                    var u = StrictProto.ReadLenient(vb);
                    int proto = (int)u.Where(f => f.Number == 1 && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
                    uint port = (uint)u.Where(f => f.Number == 3 && f.Wire == 0).Select(f => f.Varint).LastOrDefault();
                    servers[key] = (proto, Str(u, 2), port);
                }
                groups.Add((new RouterGroup(id, name, state), servers));
            }
        }
        catch (Exception e) when (e is FormatException or OverflowException or ArgumentException or OutOfMemoryException)
        {
            return new RouterResult(0, [], null, null, false, "the router answer is not a valid GetServerAddrResponse: " + e.Message);
        }

        var list = groups.Select(g => g.G).ToList();
        if (code != StateCodeSuccess)
            return new RouterResult(code, list, null, null, false, $"router code {code} ({CodeName(code)}), not Success");
        if (groups.Count == 0) return new RouterResult(code, list, null, null, false, "the router listed no server group");

        // Group choice (I; the stock selection was not traced): the first Normal group whose name starts with 'p'
        // (Product), else the first Normal group.
        var normal = groups.Where(g => g.G.State == 0).ToList();
        if (normal.Count == 0) return new RouterResult(code, list, groups[0].G, null, true, null);
        var chosen = normal.FirstOrDefault(g => g.G.Name.StartsWith('p') || g.G.Name.StartsWith('P'));
        if (chosen.G == null) chosen = normal[0];

        if (!chosen.Servers.TryGetValue("FRONTEND", out var fe))
            return new RouterResult(code, list, chosen.G, null, false, "the chosen group has no FRONTEND");
        if (!chosen.Servers.TryGetValue("S3", out var s3))
            return new RouterResult(code, list, chosen.G, null, false, "the chosen group has no S3");
        if (!TryFrontend(fe, out var frontend, out var why))
            return new RouterResult(code, list, chosen.G, null, false, "FRONTEND is unusable: " + why);
        if (!TryS3(s3, out var s3t, out why))
            return new RouterResult(code, list, chosen.G, null, false, "S3 is unusable: " + why);
        return new RouterResult(code, list, chosen.G, new RouterTargets(frontend!, s3t!), false, null);
    }

    public static string CodeName(int code) => code switch
    {
        0 => "SC_Empty", 1 => "Success", 2 => "Param_Error", 4 => "Server_Error", 6 => "GameVersion_Old",
        7 => "Network_Error", 16 => "No_Service_Available", _ => "code " + code,
    };

    private static bool TryScheme(int proto, out string scheme)
    {
        scheme = proto switch { ProtoHttps => "https", ProtoHttp => "http", _ => "" };
        return scheme.Length > 0;
    }

    /// <summary>FRONTEND = "{scheme}://{address}:{port}" (V consumer format). The address must be a bare host.</summary>
    private static bool TryFrontend((int Proto, string Address, uint Port) u, out ServerTarget? t, out string why)
    {
        t = null;
        if (!TryScheme(u.Proto, out var scheme)) { why = $"protocol {u.Proto} is not Http or Https"; return false; }
        if (u.Port is < 1 or > 65535) { why = $"port {u.Port} is not valid"; return false; }
        if (!HostPolicy.TryNormaliseHost(u.Address, out var host, out why)) return false;
        t = new ServerTarget(scheme, host, (int)u.Port, "");
        return true;
    }

    /// <summary>S3 = "{scheme}://{address}/" (V, address only): host[:port][/prefix]; the ServerUrl port is ignored,
    /// as the client ignores it.</summary>
    private static bool TryS3((int Proto, string Address, uint Port) u, out ServerTarget? t, out string why)
    {
        t = null;
        if (!TryScheme(u.Proto, out var scheme)) { why = $"protocol {u.Proto} is not Http or Https"; return false; }
        string a = u.Address;
        int slash = a.IndexOf('/');
        string hostPort = slash < 0 ? a : a[..slash];
        string prefix = slash < 0 ? "" : a[slash..].TrimEnd('/');
        foreach (char c in prefix)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '~' or '/' or '-')) { why = "the path prefix has a forbidden character"; return false; }
        if (prefix.Contains("//") || prefix.Split('/').Any(s => s is "." or "..")) { why = "the path prefix has '//', '.' or '..'"; return false; }
        int port = scheme == "https" ? 443 : 80;
        string hostRaw = hostPort;
        int colon = hostPort.IndexOf(':');
        if (colon >= 0)
        {
            hostRaw = hostPort[..colon];
            if (!HostPolicy.TryParsePort(hostPort[(colon + 1)..], out port)) { why = "the address port is not valid"; return false; }
        }
        if (!HostPolicy.TryNormaliseHost(hostRaw, out var host, out why)) return false;
        t = new ServerTarget(scheme, host, port, prefix);
        return true;
    }

    private static string Str(List<Field> fs, int n)
    {
        var b = fs.Where(f => f.Number == n && f.Wire == 2).Select(f => f.Bytes!).LastOrDefault();
        return b == null ? "" : Encoding.UTF8.GetString(b);
    }
}
