namespace Cnr.Core;

/// <summary>Runtime settings shared by both hosts. Hosts fill these from args, files or defaults.</summary>
public sealed class ServerSettings
{
    /// <summary>Address the HTTP server binds to. Loopback only: the server is never reachable from the network.</summary>
    public string BindAddress { get; set; } = "127.0.0.1";

    /// <summary>Primary HTTP port. Must match the port the patcher wrote into the client's router URL.</summary>
    public int HttpPort { get; set; } = 15030;

    /// <summary>Fallback ports tried in order when the primary is taken. None by default: the patched game only knows the primary port.</summary>
    public int[] HttpFallbackPorts { get; set; } = [];

    /// <summary>Port for the KBEngine (KBE) TCP listener; handed to the client by the router.</summary>
    public int KbePort { get; set; } = 20013;

    /// <summary>Address the router tells the client to use for every service (normally the bind address).</summary>
    public string AdvertisedAddress { get; set; } = "127.0.0.1";

    /// <summary>Root folder for saves, logs and content overrides.</summary>
    public string DataDir { get; set; } = Path.Combine(AppContext.BaseDirectory, "data");

    /// <summary>Seconds between [status] lines.</summary>
    public int StatusIntervalSeconds { get; set; } = 60;

    /// <summary>Offline online/avatar feature switches and starting balances.</summary>
    public OnlineSettings Online { get; set; } = new();

    /// <summary>Folder of raw config TextAssets (name = TextAsset name) for tests and dev runs; when set, the game-config
    /// reader uses it instead of the player's APK.</summary>
    public string? GameConfigDir { get; set; }

    /// <summary>The player's own game package (.apk or .xapk) for the standalone/dev host; the embedded host finds the
    /// installed APK itself. Read at runtime only, never copied.</summary>
    public string? GameApk { get; set; }

    /// <summary>The app's files dir where libcnrboot looks for its marker files (the embedded host sets it; null on the
    /// desktop, which then shows no loader switches). The status page's diagnostics switch writes or deletes
    /// <c>cnr_diag</c> there; the loader reads it once at the next start.</summary>
    public string? LoaderFilesDir { get; set; }

    public string LogDir => Path.Combine(DataDir, "logs");
    public string SaveDir => Path.Combine(DataDir, "saves");

    /// <summary>Root for IFix hot-patch files the game fetches (CodePatch/...). Empty until a patch is dropped in.</summary>
    public string PatchDir => Path.Combine(DataDir, "patches");
}
