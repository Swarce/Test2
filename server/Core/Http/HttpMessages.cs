using System.Text;

namespace Cnr.Core.Http;

public sealed class HttpRequest
{
    public required string Method { get; init; }
    /// <summary>Path without the query string, e.g. "/api/account/ReqLogin".</summary>
    public required string Path { get; init; }
    public string Query { get; init; } = "";
    /// <summary>"HTTP/1.1" or "HTTP/1.0".</summary>
    public string Version { get; init; } = "HTTP/1.1";
    public required Dictionary<string, string> Headers { get; init; }
    public byte[] Body { get; init; } = [];

    public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;
}

public sealed class HttpResponse
{
    public int Status { get; init; } = 200;
    public string ContentType { get; init; } = "application/octet-stream";
    public byte[] Body { get; init; } = [];
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What the handler served, appended to the one <c>[req]</c> line the server logs per request (polish tier 1
    /// log hygiene: a GET used to log a second line of its own). Null for nothing extra.</summary>
    public string? LogNote { get; set; }

    /// <summary>Log the <c>[req]</c> line at Debug (expected, uninteresting answers such as a missing default icon).</summary>
    public bool Quiet { get; set; }

    public static HttpResponse Bytes(byte[] body, string contentType = "application/octet-stream") => new() { Body = body, ContentType = contentType };
    public static HttpResponse Text(string text, int status = 200) => new() { Status = status, Body = Encoding.UTF8.GetBytes(text), ContentType = "text/plain; charset=utf-8" };
    public static HttpResponse Html(string html) => new() { Body = Encoding.UTF8.GetBytes(html), ContentType = "text/html; charset=utf-8" };
    public static HttpResponse Json(string json, int status = 200) => new() { Status = status, Body = Encoding.UTF8.GetBytes(json), ContentType = "application/json" };
    public static HttpResponse Empty(int status = 200) => new() { Status = status };
    public static HttpResponse NotFound() => Text("not found", 404);

    public static string Reason(int status) => status switch
    {
        200 => "OK",
        204 => "No Content",
        400 => "Bad Request",
        404 => "Not Found",
        405 => "Method Not Allowed",
        413 => "Payload Too Large",
        500 => "Internal Server Error",
        _ => "Status",
    };
}
