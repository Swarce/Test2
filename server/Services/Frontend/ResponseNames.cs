namespace Cnr.Services.Frontend;

/// <summary>
/// Maps a request message's full name to its response message's full name, for the fallback path.
/// The client unpacks the response Any as one specific type, so the name must be exact.
/// Order: explicit endpoint table (generated from the client by tools/research), then the
/// client's two naming conventions: XxxRequest -> XxxResponse (266 of 270 requests) and XxxReq -> XxxRes (account).
/// </summary>
public sealed class ResponseNames
{
    private readonly Dictionary<string, string> _byEndpoint = new(StringComparer.Ordinal);

    /// <summary>Register "service/method" -> response full name (from the generated endpoint table).</summary>
    public void Add(string service, string method, string responseType) => _byEndpoint[$"{service}/{method}"] = responseType;

    public int Count => _byEndpoint.Count;

    public string? Resolve(string service, string method, string requestType)
    {
        if (_byEndpoint.TryGetValue($"{service}/{method}", out var t)) return t;
        if (requestType.EndsWith("Request", StringComparison.Ordinal)) return requestType[..^"Request".Length] + "Response";
        if (requestType.EndsWith("Req", StringComparison.Ordinal)) return requestType[..^"Req".Length] + "Res";
        return null;
    }
}
