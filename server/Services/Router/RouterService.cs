using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;

namespace Cnr.Services.Router;

/// <summary>
/// POST /router/ServerCheck. The client sends GetServerAddrRequest and expects GetServerAddrResponse
/// listing every backend service as protocol/address/port. We point all of them at ourselves.
/// See docs/protocol/router.md.
/// </summary>
public sealed class RouterService(ServerSettings settings)
{
    // riovox.protocol.common.enum values (from the client's descriptors)
    private const int StateCodeSuccess = 1;
    private const int ProtocolHttp = 1;
    private const int ProtocolTcp = 3;
    private const int ServerGroupStateNormal = 0;

    /// <summary>Service keys the client looks up in the server group (AccountServiceKit / NetworkV2.Client).</summary>
    public static readonly string[] HttpServiceKeys = ["FRONTEND", "GATEWAY", "UGC", "PAY", "MSG", "PUSH", "RESOURCE", "S3", "STORAGE"];
    public static readonly string[] TcpServiceKeys = ["KBE", "KBE_PROXY"];

    /// <summary>
    /// HTTP keys whose consumers build the base URL from <c>ServerUrl.address</c> alone and never read <c>port</c>:
    /// <c>UgcService::Init</c> 0x3E0210C (<c>"{0}://{1}/"</c> and the mod base <c>"{0}://{1}"</c> for S3) and
    /// <c>BytesStorageService.&lt;Initialize&gt;d__35::MoveNext</c> 0x3DB97E8 (<c>protocol + "://" + address</c> for STORAGE).
    /// With a bare address their GETs went to port 80 (device log: <c>download [http://127.0.0.1/palette/summary/…]
    /// error: Cannot connect to destination host</c>), so for these keys the address carries <c>host:port</c>; the port
    /// field is still sent. FRONTEND, GATEWAY, KBE and KBE_PROXY append the port themselves (<c>"{0}://{1}:{2}"</c>,
    /// <c>"{0}:{1}"</c>), so a <c>host:port</c> address would break them. RESOURCE also ignores the port, but its only
    /// traced consumer (<c>CodeUpdate::DefineServerUri</c> 0x3E6AF9C) hard-codes <c>https://</c>, which this plain-HTTP
    /// server cannot answer; it keeps the bare address (connection refused at once instead of a TLS hello on our port).
    /// Expected; to be confirmed on a device.
    /// </summary>
    public static readonly string[] AddressOnlyKeys = ["S3", "STORAGE"];

    public int HttpPort { get; set; } = settings.HttpPort;

    public HttpResponse ServerCheck(HttpRequest req)
    {
        var r = WireMessage.TryParse(req.Body, out var m) ? m : null;
        var lastAgreement = r?.String(4) is { Length: > 0 } v ? v : "v0.0.0";
        Log.Info("router", $"ServerCheck lang={r?.Varint(1)} platform={r?.String(2)} version={r?.String(3)} agreement={r?.String(4)} channel={r?.String(5)}");
        if (r != null && r.String(3) is { Length: > 0 } ver && ver.TrimStart('v') != BuildInfo.ClientVersion)
            Log.Warn("router", $"client reports {ver}; this server was built for {BuildInfo.ClientVersion}");
        Stats.Inc("router.check");
        return HttpResponse.Bytes(BuildResponse(lastAgreement));
    }

    /// <summary>The <c>address</c> advertised for an HTTP service key: <c>host:port</c> for <see cref="AddressOnlyKeys"/>
    /// (the server's real port, after a fallback-port bind too), the bare host otherwise.</summary>
    public string HttpAddress(string key) =>
        Array.IndexOf(AddressOnlyKeys, key) >= 0 ? $"{settings.AdvertisedAddress}:{HttpPort}" : settings.AdvertisedAddress;

    public byte[] BuildResponse(string agreementVersion)
    {
        var w = new WireWriter()
            .Enum(1, StateCodeSuccess)
            .Message(2, g =>
            {
                g.Enum(1, ServerGroupStateNormal).String(2, "1").String(3, "product");
                foreach (var key in HttpServiceKeys)
                    g.MapEntry(4, key, u => u.Enum(1, ProtocolHttp).String(2, HttpAddress(key)).Varint(3, (ulong)HttpPort));
                foreach (var key in TcpServiceKeys)
                    g.MapEntry(4, key, u => u.Enum(1, ProtocolTcp).String(2, settings.AdvertisedAddress).Varint(3, (ulong)settings.KbePort));
            })
            // Echo the client's agreement version so it never forces the agreement popup.
            .Message(4, a => a.String(5, agreementVersion))
            .Bool(5, false);
        return w.ToArray();
    }
}
