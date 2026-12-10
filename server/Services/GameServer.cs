using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cnr.Core;
using Cnr.Core.Http;
using Cnr.Core.Wire;
using Cnr.Services.Account;
using Cnr.Services.Frontend;
using Cnr.Services.Kbe;
using Cnr.Services.Online.BattlePass;
using Cnr.Services.Online.Benefit;
using Cnr.Services.Online.Common;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Mail;
using Cnr.Services.Online.Social;
using Cnr.Services.Online.Ugc;
using Cnr.Services.Patch;
using Cnr.Services.Profile;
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
    private readonly UgcGetRouter _ugcGet;
    private readonly CancellationTokenSource _cts = new();
    private Task? _statusLoop;

    public IClock Clock { get; }
    public RouterService Router { get; }
    public FrontendService Api { get; } = new();
    public AccountStore Accounts { get; }
    public OnlineServices Online { get; }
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
        // Online/avatar features: settings (optional <data>/online.json over ServerSettings.Online) and the game config,
        // read lazily from the player's own APK (or GameConfigDir / GameApk); no source -> every table empty, every
        // consumer on its fallback.
        settings.Online = OnlineSettingsFile.LoadOrDefault(settings.DataDir, settings.Online);
        Accounts.OnlineSettings = settings.Online;
        Online = OnlineServices.Create(new GameConfig(ApkLocator.Resolve(settings)), settings.Online);
        if (Online.Config.HasSource) WarmUpConfig(Online.Config);
        _kbe = new KbeListener(Accounts, Online);
        Patch = new PatchService(settings.PatchDir);
        AccountHandlers.Register(Api, Accounts);
        ProfileApiHandlers.Register(Api, Accounts, _kbe, Clock, Online);                 // profile / rank / record screens
        BenefitApi.Register(Api, Accounts, _kbe, Online);         // benefit/* (weekly retain, codes)
        RecallApi.Register(Api);                                   // recall/* (typed refusals)
        BattlePassApi.Register(Api, Accounts, _kbe, Online);      // battle-pass/* (season, tiers, extra gifts)
        SocialApi.Register(Api, Accounts, _kbe, Online);          // social/* friends + guilds, push/UploadDeviceToken
        MessageApi.Register(Api, Accounts, _kbe, Online);         // message/* (mailbox, welcome mail)
        var ugcBlobs = new UgcStore(settings.SaveDir);            // UGC / bytes-storage blobs on disk
        UgcApi.Register(Api, Accounts, Online, ugcBlobs);         // ugc/* (own files, local gallery, rooms)
        BytesStorageApi.Register(Api, Accounts, Online, ugcBlobs); // bytes-storage/* (palette, homeland layout)
        _ugcGet = new UgcGetRouter(Accounts, ugcBlobs);           // S3 / STORAGE GETs serving those blobs
        LoadEmbeddedEndpointTable();                                                      // base layer, shipped in the assembly
        LoadEndpointTable(Path.Combine(settings.DataDir, "content", "endpoints.json"));   // local additions/overrides
        LoadEndpointTable(Path.Combine(AppContext.BaseDirectory, "content", "endpoints.json"));
        _http = new HttpServer(Handle);
    }

    /// <summary>Read the game config in the background (GameConfig.WarmUp: one summary line, a FALLBACK warning for
    /// empty tables), so the bundle is parsed before the first login instead of during it. Never throws.</summary>
    private static void WarmUpConfig(GameConfig config) => _ = Task.Run(() =>
    {
        try { config.WarmUp(); }
        catch (Exception e) { Log.Warn("config", $"warm-up failed ({e.GetType().Name}: {e.Message}); tables load on first use"); }
    });

    // The generated endpoint table also ships INSIDE the server assembly (EmbeddedResource "endpoints.json", added
    // by Cnr.Services.csproj when the research output exists at build time). The in-APK server has no content
    // directory on the device, so without this the table was empty there and every /api reply depended on the
    // runtime naming convention alone. Loaded first as the base layer; the two files below can still add/override.
    private void LoadEmbeddedEndpointTable()
    {
        try
        {
            using var s = typeof(GameServer).Assembly.GetManifestResourceStream("endpoints.json");
            if (s == null) return;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            LoadEndpointEntries(ms.ToArray(), "embedded resource");
        }
        catch (Exception e) { Log.Warn("content", $"cannot read embedded endpoint table: {e.Message}"); }
    }

    private void LoadEndpointTable(string path)
    {
        if (!File.Exists(path)) return;
        try { LoadEndpointEntries(File.ReadAllBytes(path), path); }
        catch (Exception e) { Log.Warn("content", $"cannot read {path}: {e.Message}"); }
    }

    private void LoadEndpointEntries(byte[] json, string source)
    {
        var list = JsonSerializer.Deserialize(json, EndpointJson.Default.ListEndpointEntry) ?? [];
        foreach (var e in list.Where(e => e.Response.Length > 0)) Api.Names.Add(e.Service, e.Method, e.Response);
        Log.Info("content", $"endpoint table: {list.Count} entries from {source}");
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
        else resp = _ugcGet.TryHandle(req) ?? Fallback(req);    // UGC / STORAGE GETs: 200 or 404, never 500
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
