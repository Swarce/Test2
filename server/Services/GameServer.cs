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

    /// <summary>The live official workshop (design §L.3), or null (the desktop host, or no HTTPS bridge on the phone).</summary>
    public IOfficialGallery? OfficialGallery { get; }

    /// <summary>The status page's "check the HTTPS bridge" button (checker C2), set by the embedded host; null elsewhere.
    /// It gets the HTTP port and returns a one-line result.</summary>
    public Func<int, CancellationToken, Task<string>>? BridgeSelfCheck { get; set; }

    /// <summary>The loader's marker switches (diagnostics), shown on the status page when the host set
    /// <see cref="ServerSettings.LoaderFilesDir"/>.</summary>
    public LoaderSwitches Loader { get; }

    /// <param name="officialGallery">Builds the live official workshop; only the embedded host passes one, and only when
    /// the loader handed over its HTTPS bridge. It must not send anything while it is built (design §L.3.7: nothing at
    /// game start).</param>
    public GameServer(ServerSettings settings, IClock? clock = null, Func<OfficialGalleryContext, IOfficialGallery?>? officialGallery = null)
    {
        _settings = settings;
        Clock = clock ?? new SystemClock();
        Directory.CreateDirectory(settings.SaveDir);
        Router = new RouterService(settings);
        Loader = new LoaderSwitches(settings.LoaderFilesDir);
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
        OfficialGallery = TryBuildGallery(officialGallery, new OfficialGalleryContext(settings, Clock));
        UgcApi.Register(Api, Accounts, Online, ugcBlobs, OfficialGallery); // ugc/* (own files, local gallery + live official, rooms)
        BytesStorageApi.Register(Api, Accounts, Online, ugcBlobs); // bytes-storage/* (palette, homeland layout)
        _ugcGet = new UgcGetRouter(Accounts, ugcBlobs, OfficialGallery); // S3 / STORAGE GETs serving those blobs (+ official items)
        LoadEmbeddedEndpointTable();                                                      // base layer, shipped in the assembly
        LoadEndpointTable(Path.Combine(settings.DataDir, "content", "endpoints.json"));   // local additions/overrides
        LoadEndpointTable(Path.Combine(AppContext.BaseDirectory, "content", "endpoints.json"));
        _http = new HttpServer(Handle);
    }

    private static IOfficialGallery? TryBuildGallery(Func<OfficialGalleryContext, IOfficialGallery?>? factory, OfficialGalleryContext ctx)
    {
        if (factory == null) return null;
        try { return factory(ctx); }
        catch (Exception e)
        {
            Log.Warn("live", $"the live workshop could not be set up ({e.GetType().Name}: {e.Message}); the gallery stays local");
            return null;
        }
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
        if (Loader.Available) Log.Info("server", $"loader diagnostics marker {(Loader.DiagOn ? "present: full diagnostics" : "absent: quiet log")} (status page switch)");
    }

    private async Task StatusLoop()
    {
        try
        {
            string? last = null;
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(_settings.StatusIntervalSeconds), _cts.Token);
                if (StatusLineToLog(ref last, Stats.Line()) is { } line) Log.Info("status", line);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The <c>[status]</c> counters line to log, or null when it equals the last one logged (polish tier 1 log
    /// hygiene: an idle server printed the same line every minute, 25 times in one device log).</summary>
    internal static string? StatusLineToLog(ref string? last, string line)
    {
        if (line == last) return null;
        last = line;
        return line;
    }

    public async Task<HttpResponse> Handle(HttpRequest req)
    {
        HttpResponse resp;
        if (req.Path.Equals("/router/ServerCheck", StringComparison.OrdinalIgnoreCase)) resp = Router.ServerCheck(req);
        else if (req.Path.StartsWith("/api/", StringComparison.Ordinal)) resp = await Api.HandleAsync(req).ConfigureAwait(false);
        else if (req.Method == "GET" && (req.Path == "/" || req.Path == "/cnr" || req.Path == "/cnr/status")) resp = StatusPage(null);
        else if (req.Path.StartsWith("/cnr/", StringComparison.Ordinal) && CnrPage(req) is { } page) resp = await page.ConfigureAwait(false);
        else if (PatchService.CanHandle(req)) resp = Patch.Handle(req);
        else resp = await _ugcGet.TryHandleAsync(req).ConfigureAwait(false) ?? Fallback(req); // UGC / STORAGE GETs: 200 or 404, never 500
        return resp;
    }

    /// <summary>
    /// The status page's live-workshop controls (design §L.3.8, checker C2), all on loopback: POST
    /// <c>/cnr/live-workshop/off|on</c> (writes or deletes the internal kill-switch marker), POST
    /// <c>/cnr/diagnostics/on|off</c> and <c>/cnr/navswap/on|off</c> (the loader's markers, from the next start), POST <c>/cnr/bridge-check</c>
    /// (the HTTPS bridge self-check, expected E_IO on the device) and GET <c>/cnr/bridge-echo</c> (the URL that check
    /// names; it logs only the header names). Null for any other path.
    /// </summary>
    private Task<HttpResponse>? CnrPage(HttpRequest req)
    {
        switch (req.Method, req.Path)
        {
            case ("POST", "/cnr/live-workshop/off" or "/cnr/live-workshop/on"):
                bool on = req.Path.EndsWith("/on", StringComparison.Ordinal);
                if (OfficialGallery == null) return Task.FromResult(StatusPage("There is no live workshop in this build."));
                OfficialGallery.SetPlayerSwitch(on);
                return Task.FromResult(StatusPage(on ? "Live workshop switched on." : "Live workshop switched off: nothing is sent any more."));
            case ("POST", "/cnr/diagnostics/on" or "/cnr/diagnostics/off"):
            {
                bool diag = req.Path.EndsWith("/on", StringComparison.Ordinal);
                if (!Loader.Available) return Task.FromResult(StatusPage("There is no loader in this build."));
                return Task.FromResult(StatusPage(!Loader.SetDiag(diag) ? "The diagnostics switch could not be changed (see the log)."
                    : diag ? "Full diagnostics switched on: they start at the next start of the game."
                    : "Diagnostics switched off: the log is quiet from the next start of the game."));
            }
            case ("POST", "/cnr/navswap/on" or "/cnr/navswap/off"):
            {
                bool swap = req.Path.EndsWith("/on", StringComparison.Ordinal);
                if (!Loader.Available) return Task.FromResult(StatusPage("There is no loader in this build."));
                return Task.FromResult(StatusPage(!Loader.SetNavSwap(swap) ? "The bot map swap switch could not be changed (see the log)."
                    : swap ? "Bot map swap switched on: the loader tries it again from the next start of the game."
                    : "Bot map swap switched off: from the next start of the game, one bot map per game run (restart before a team match after Hide and Seek)."));
            }
            case ("POST", "/cnr/bridge-check"):
                return BridgeCheck();
            case ("GET", "/cnr/bridge-echo"):
                Log.Info("http", $"bridge-echo: {req.Method} {req.Path} headers [{string.Join(", ", req.Headers.Keys.Order(StringComparer.OrdinalIgnoreCase))}]");
                return Task.FromResult(HttpResponse.Text("bridge-echo"));
        }
        return null;
    }

    private async Task<HttpResponse> BridgeCheck()
    {
        if (BridgeSelfCheck == null) return StatusPage("There is no HTTPS bridge in this build.");
        string result;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            result = await BridgeSelfCheck(HttpPort, cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) { result = $"the check failed ({e.GetType().Name})"; }
        Log.Info("live", $"bridge self-check: {result}");
        return StatusPage("HTTPS bridge self-check: " + result);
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

    /// <summary>The known limit of real hide-and-seek maps (hide and seek W3, user decision of 2026-12-10) while the loader's
    /// nav-mesh swap is not active: the loader keeps one bot navigation map per game run, so after a Hide and Seek match on
    /// its own map every other mode in the same run plays on the standard map without bots until the game restarts. Shown
    /// on the embedded host's status page (the loader is there); docs/design/hide-and-seek.md has the details.</summary>
    public const string HideAndSeekNote =
        "<h2>Hide and Seek</h2><p>Hide and Seek plays on its own map (map 32) when the bot map bundle is installed. Known limit: "
        + "after a Hide and Seek match, other modes in the same game run play on the standard map without bots. Restart the "
        + "game before a team match (the game keeps one bot navigation map per run).</p>";

    /// <summary>The same section while the loader reports the nav-mesh swap as active (embNAV2: it checked this game build
    /// and installed its hook; that is not yet proof that a removal works): the previous match's bot navigation map should
    /// be removed before the next one loads, so the caveat above should not apply. Worded as expected behaviour until it is
    /// confirmed on a device; a failed removal brings the caveat back.</summary>
    public const string HideAndSeekSwapNote =
        "<h2>Hide and Seek</h2><p>Hide and Seek plays on its own map (map 32) when the bot map bundle is installed. "
        + "Bot map swap: <b>active</b> (the loader checked this game build and installed its hook). The previous match's "
        + "bot navigation map is removed before the next match loads its own, so other modes should keep their bots after "
        + "a Hide and Seek match (expected; not yet confirmed on a device). If a removal fails, this section shows the "
        + "restart caveat again.</p>";

    /// <summary>The Hide and Seek section for the loader's reported swap state: the caveat stays unless the swap is active.</summary>
    public static string HideAndSeekSection(NavSwapState? nav)
    {
        if (nav is { Active: true }) return HideAndSeekSwapNote;
        var state = nav == null ? "not reported by the loader in this run" : nav.State + (nav.Why.Length > 0 ? " (" + nav.Why + ")" : "");
        return HideAndSeekNote + "<p>Bot map swap: <b>" + System.Net.WebUtility.HtmlEncode(state) + "</b>.</p>";
    }

    /// <summary>The status page's bot map swap switch (embNAV2): it writes or deletes the loader's <c>cnr_nav_lock</c>
    /// marker, read at the next start. Off shows who switched it off (the player here, or the loader after a run that
    /// stopped inside a swap).</summary>
    public static string NavSwapSwitch(bool switchedOff, string note)
    {
        var sb = new StringBuilder("<p>Bot map swap switch: <b>");
        sb.Append(switchedOff ? "off" : "on").Append("</b> from the next start of the game");
        if (switchedOff && note.Length > 0) sb.Append(" (").Append(System.Net.WebUtility.HtmlEncode(note)).Append(')');
        sb.Append(".</p>");
        sb.Append(switchedOff
            ? "<form method=\"post\" action=\"/cnr/navswap/on\"><button>Switch the bot map swap back on</button></form>"
            : "<form method=\"post\" action=\"/cnr/navswap/off\"><button>Switch the bot map swap off (one bot map per game run)</button></form>");
        return sb.ToString();
    }

    private HttpResponse StatusPage(string? notice)
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>CNR offline server</title></head><body>");
        sb.Append($"<h1>CNR offline server</h1><p>Build {BuildInfo.Build} ({BuildInfo.Name}) for client {BuildInfo.ClientVersion}</p>");
        sb.Append($"<p>Server time: {Clock.Now:yyyy-MM-dd HH:mm:ss} UTC</p>");
        sb.Append($"<p>HTTP port {HttpPort}, KBE port {KbePort}</p>");
        if (notice != null) sb.Append("<p><b>").Append(System.Net.WebUtility.HtmlEncode(notice)).Append("</b></p>");
        sb.Append("<h2>Official workshop (live, read-only)</h2>");
        if (OfficialGallery == null) sb.Append("<p>Not available in this build: the gallery shows your own shares only.</p>");
        else
        {
            var st = OfficialGallery.Status();
            sb.Append("<p>State: ").Append(System.Net.WebUtility.HtmlEncode(st.State)).Append("</p><ul>");
            foreach (var l in st.Lines) sb.Append("<li>").Append(System.Net.WebUtility.HtmlEncode(l)).Append("</li>");
            sb.Append("</ul>");
            sb.Append("<form method=\"post\" action=\"/cnr/live-workshop/off\"><button>Switch the live workshop off</button></form>");
            sb.Append("<form method=\"post\" action=\"/cnr/live-workshop/on\"><button>Switch it back on</button></form>");
        }
        if (BridgeSelfCheck != null)
            sb.Append("<form method=\"post\" action=\"/cnr/bridge-check\"><button>Check the HTTPS bridge</button></form>");
        if (Loader.Available)
        {
            bool diag = Loader.DiagOn;
            sb.Append("<h2>Diagnostics</h2><p>Full diagnostics (detailed loader traces and game error lines in the log, for bug "
                + "reports): <b>").Append(diag ? "on" : "off").Append("</b> from the next start of the game.</p>");
            sb.Append(diag
                ? "<form method=\"post\" action=\"/cnr/diagnostics/off\"><button>Switch diagnostics off</button></form>"
                : "<form method=\"post\" action=\"/cnr/diagnostics/on\"><button>Switch diagnostics on</button></form>");
        }
        if (Loader.Available)
        {
            sb.Append(HideAndSeekSection(Loader.NavSwap));
            sb.Append(NavSwapSwitch(Loader.NavSwapSwitchedOff, Loader.NavLockNote));
        }
        sb.Append("<h2>Counters</h2><pre>").Append(System.Net.WebUtility.HtmlEncode(Stats.Line())).Append("</pre>");
        sb.Append("</body></html>");
        return HttpResponse.Html(sb.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_statusLoop != null) { try { await _statusLoop; } catch { } }
        await _http.DisposeAsync();
        // the live workshop's held guest game session closes here (cnr_stop / tests; a killed process needs nothing)
        if (OfficialGallery != null) { try { await OfficialGallery.DisposeAsync(); } catch (Exception e) { Log.Warn("live", $"closing the live workshop failed ({e.GetType().Name})"); } }
        await _kbe.DisposeAsync();
        _cts.Dispose();
    }
}
