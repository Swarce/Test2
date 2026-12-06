using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Patch;
using Cnr.Services.Router;

namespace Cnr.Services;

public sealed class EndpointEntry
{
    public string Service { get; set; } = "";
    public string Method { get; set; } = "";
    public string Request { get; set; } = "";
    public string Response { get; set; } = "";
}

[JsonSerializable(typeof(List<EndpointEntry>))]
internal sealed partial class EndpointJson : JsonSerializerContext;

/// <summary>
/// The whole server, independent of host. Both the standalone host (PC dev loop) and the embedded
/// host (inside the game process) construct one of these and call Start.
/// </summary>
public sealed class GameServer : IAsyncDisposable
{
    private readonly ServerSettings _settings;
    private readonly HttpServer _http;
    private readonly KbeListener _kbe;
    private readonly CancellationTokenSource _cts = new();
    private Task? _statusLoop;

    public IClock Clock { get; }
    public RouterService Router { get; }
    public FrontendService Api { get; } = new();
    public AccountStore Accounts { get; }
    public PatchService Patch { get; }
    public int HttpPort => _http.Port;
    public int KbePort => _kbe.Port;

    public GameServer(ServerSettings settings, IClock? clock = null)
    {
        _settings = settings;
        Clock = clock ?? new SystemClock();
        Directory.CreateDirectory(settings.SaveDir);
        Router = new RouterService(settings);
        Accounts = new AccountStore(settings.SaveDir, Clock);
        _kbe = new KbeListener(Accounts);
        Patch = new PatchService(settings.PatchDir);
        AccountHandlers.Register(Api, Accounts);
        LoadEndpointTable(Path.Combine(settings.DataDir, "content", "endpoints.json"));
        LoadEndpointTable(Path.Combine(AppContext.BaseDirectory, "content", "endpoints.json"));
        _http = new HttpServer(Handle);
    }

    private void LoadEndpointTable(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            var list = JsonSerializer.Deserialize(File.ReadAllBytes(path), EndpointJson.Default.ListEndpointEntry) ?? [];
            foreach (var e in list.Where(e => e.Response.Length > 0)) Api.Names.Add(e.Service, e.Method, e.Response);
            Log.Info("content", $"endpoint table: {list.Count} entries from {path}");
        }
        catch (Exception e) { Log.Warn("content", $"cannot read {path}: {e.Message}"); }
    }

    public void Start()
    {
        var ports = new[] { _settings.HttpPort }.Concat(_settings.HttpFallbackPorts);
        var port = _http.Start(_settings.BindAddress, ports);
        Router.HttpPort = port;
        if (port != _settings.HttpPort)
            Log.Warn("server", $"primary port {_settings.HttpPort} was taken; the patched client only knows {_settings.HttpPort}, so it will not reach this server");
        _kbe.Start(_settings.BindAddress, _settings.KbePort); // throws if taken: a server the game cannot reach is worse than none
        _statusLoop = Task.Run(StatusLoop);
        Log.Info("server", $"ready: http={port} kbe={_kbe.Port} data={_settings.DataDir} handlers={Api.Registered.Count}");
    }

    private async Task StatusLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(_settings.StatusIntervalSeconds), _cts.Token);
                Log.Info("status", Stats.Line());
            }
        }
        catch (OperationCanceledException) { }
    }

    public Task<HttpResponse> Handle(HttpRequest req)
    {
        HttpResponse resp;
        if (req.Path.Equals("/router/ServerCheck", StringComparison.OrdinalIgnoreCase)) resp = Router.ServerCheck(req);
        else if (req.Path.StartsWith("/api/", StringComparison.Ordinal)) resp = Api.Handle(req);
        else if (req.Method == "GET" && (req.Path == "/" || req.Path == "/cnr" || req.Path == "/cnr/status")) resp = StatusPage();
        else if (PatchService.CanHandle(req)) resp = Patch.Handle(req);
        else resp = Fallback(req);
        return Task.FromResult(resp);
    }

    /// <summary>
    /// Anything else: NetworkV2 gateway calls (POST {gateway}/{path}, raw protobuf, 'authorization' header),
    /// resource/patch fetches, storage. An empty 200 body parses as an all-defaults message for V2 calls.
    /// GETs for files we do not have get 404 so the client keeps its cached copy.
    /// </summary>
    private HttpResponse Fallback(HttpRequest req)
    {
        Stats.Inc("http.fallback");
        if (req.Method is "GET" or "HEAD")
        {
            Log.Warn("http", $"UNHANDLED {req.Method} {req.Path}{RedactQuery(req.Query)} -> 404");
            return HttpResponse.NotFound();
        }
        Log.Warn("http", $"UNHANDLED {req.Method} {req.Path} auth={(req.Header("authorization") != null ? "yes" : "no")} body={WireMessage.Describe(req.Body, 300)} -> empty 200");
        return HttpResponse.Empty();
    }

    /// <summary>Query strings can carry tokens: keep the parameter names, drop the values.</summary>
    public static string RedactQuery(string query) =>
        query.Length == 0 ? "" : "?" + string.Join('&', query.Split('&').Select(p => p.Split('=', 2)[0] + (p.Contains('=') ? "=…" : "")));

    private HttpResponse StatusPage()
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>CNR offline server</title></head><body>");
        sb.Append($"<h1>CNR offline server</h1><p>Build {BuildInfo.Build} ({BuildInfo.Name}) for client {BuildInfo.ClientVersion}</p>");
        sb.Append($"<p>Server time: {Clock.Now:yyyy-MM-dd HH:mm:ss} UTC</p>");
        sb.Append($"<p>HTTP port {HttpPort}, KBE port {KbePort}</p>");
        sb.Append("<h2>Counters</h2><pre>").Append(System.Net.WebUtility.HtmlEncode(Stats.Line())).Append("</pre>");
        sb.Append("</body></html>");
        return HttpResponse.Html(sb.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_statusLoop != null) { try { await _statusLoop; } catch { } }
        await _http.DisposeAsync();
        await _kbe.DisposeAsync();
        _cts.Dispose();
    }
}
