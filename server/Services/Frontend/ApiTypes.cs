namespace Cnr.Services.Frontend;

/// <summary>riovox.frontend.protocol.client.APIResponse.ErrorCode</summary>
public enum ApiErrorCode
{
    Unknown = 0,
    Success = 1,
    ServerError = 2,
    MethodNotFound = 3,
    PermissionDenied = 4,
    InvalidParameter = 5,
    NetworkError = 6,
    ServiceNotFound = 7,
}

/// <summary>One decoded /api/{service}/{method} call.</summary>
public sealed record ApiCall(string Service, string Method, string Token, string RequestType, byte[] Request);

/// <summary>What a handler answers: the response message's full name and its serialized bytes.</summary>
public sealed record ApiResult(ApiErrorCode Code, string ResponseType, byte[] Response)
{
    public static ApiResult Ok(string responseType, byte[] response) => new(ApiErrorCode.Success, responseType, response);
    public static ApiResult Error(ApiErrorCode code) => new(code, "", []);
}

/// <summary>A typed handler for one service method.</summary>
public interface IApiHandler
{
    string Service { get; }
    string Method { get; }
    ApiResult Handle(ApiCall call);
}

/// <summary>Convenience base for handlers defined by a lambda.</summary>
public sealed class ApiHandler(string service, string method, Func<ApiCall, ApiResult> fn) : IApiHandler
{
    public string Service { get; } = service;
    public string Method { get; } = method;
    public ApiResult Handle(ApiCall call) => fn(call);
}
