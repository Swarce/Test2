using System.Collections.Concurrent;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;

namespace Cnr.Services.Frontend;

/// <summary>
/// POST /api/{service}/{method}. Body: APIRequest{token=1, content=2 (Any of the request)}.
/// Reply: APIResponse{errorCode=1, content=2 (Any of the response)}.
/// Calls without a typed handler get an empty response of the right type (all defaults) and a
/// WARN line naming the endpoint, so the next build knows what to implement.
/// </summary>
public sealed class FrontendService
{
    private readonly Dictionary<string, IApiHandler> _handlers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _warnedFallbacks = new();

    public ResponseNames Names { get; } = new();

    /// <summary>Services whose request bodies are logged as field numbers and sizes only (values at Debug level).</summary>
    public static readonly HashSet<string> SensitiveServices = new(StringComparer.Ordinal) { "account", "third-party", "pay", "dun-163" };

    public void Register(IApiHandler h) => _handlers[$"{h.Service}/{h.Method}"] = h;

    public IReadOnlyCollection<string> Registered => _handlers.Keys;

    /// <summary>Synchronous form of <see cref="HandleAsync"/> (tests; never used by the HTTP server).</summary>
    public HttpResponse Handle(HttpRequest req) => HandleAsync(req).GetAwaiter().GetResult();

    public async Task<HttpResponse> HandleAsync(HttpRequest req)
    {
        // "/api/{service}/{method}"
        var parts = req.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3) return Reply(ApiResult.Error(ApiErrorCode.MethodNotFound));
        var (service, method) = (parts[1], parts[2]);

        string token, reqType; byte[] reqBytes;
        try
        {
            var env = WireMessage.Parse(req.Body);
            token = env.String(1);
            (reqType, reqBytes) = AnyWire.Unpack(env.Bytes(2));
        }
        catch (Exception e)
        {
            Log.Warn("api", $"{service}/{method}: undecodable envelope ({e.Message})");
            return Reply(ApiResult.Error(ApiErrorCode.InvalidParameter));
        }

        var call = new ApiCall(service, method, token, reqType, reqBytes);
        if (SensitiveServices.Contains(service))
        {
            // Login and payment bodies can hold passwords, third-party tokens and device ids: log their shape only.
            Log.Info("api", $"{service}/{method} {reqType} {WireMessage.Outline(reqBytes)}");
            Log.Debug("api", $"{service}/{method} body {WireMessage.Describe(reqBytes, 300)}");
        }
        else Log.Info("api", $"{service}/{method} {reqType} {WireMessage.Describe(reqBytes, 300)}");
        Stats.Inc("api.call");
        return Reply(await DispatchAsync(call).ConfigureAwait(false));
    }

    /// <summary>Synchronous form of <see cref="DispatchAsync"/> (tests and in-process callers).</summary>
    public ApiResult Dispatch(ApiCall call) => DispatchAsync(call).GetAwaiter().GetResult();

    public async Task<ApiResult> DispatchAsync(ApiCall call)
    {
        if (_handlers.TryGetValue($"{call.Service}/{call.Method}", out var h))
        {
            try { return h is IAsyncApiHandler a ? await a.HandleAsync(call).ConfigureAwait(false) : h.Handle(call); }
            catch (Exception e)
            {
                Log.Error("api", $"{call.Service}/{call.Method} handler failed", e);
                Stats.Inc("api.error");
                return ApiResult.Error(ApiErrorCode.ServerError);
            }
        }
        var resp = Names.Resolve(call.Service, call.Method, call.RequestType);
        Stats.Inc("api.fallback");
        if (resp == null)
        {
            Log.Warn("api", $"UNMAPPED {call.Service}/{call.Method} ({call.RequestType}): no response type known");
            return ApiResult.Error(ApiErrorCode.MethodNotFound);
        }
        if (_warnedFallbacks.TryAdd($"{call.Service}/{call.Method}", 0))
            Log.Warn("api", $"FALLBACK {call.Service}/{call.Method} -> empty {resp}");
        return ApiResult.Ok(resp, []);
    }

    private static HttpResponse Reply(ApiResult r)
    {
        var w = new WireWriter().Enum(1, (int)r.Code);
        if (r.Code == ApiErrorCode.Success) w.Bytes(2, AnyWire.Pack(r.ResponseType, r.Response), always: true);
        return HttpResponse.Bytes(w.ToArray());
    }
}
