using System.Runtime.InteropServices;
using Cnr.Core;
using Cnr.Services;

namespace Cnr.Embedded;

/// <summary>
/// Native entry points for the in-APK server (<c>libcnrsrv.so</c>). The injected loader (see
/// docs/design/embedded-server.md) calls <c>cnr_start</c> once, early in process start-up, passing the
/// app's writable files directory. The server binds loopback exactly like the standalone host, so the
/// patched client reaches it at <c>http://127.0.0.1:15030</c> with no PC and no <c>adb reverse</c>.
///
/// The call returns as soon as the listeners are bound; the server runs on background threads and never
/// blocks a game thread. It is safe to call more than once — later calls are ignored — because the loader
/// cannot always guarantee a single invocation.
/// </summary>
public static class NativeEntry
{
    private static readonly object Gate = new();
    private static GameServer? _server;

    /// <summary>
    /// Start the server. <paramref name="dataDirUtf8"/> is a NUL-terminated UTF-8 path to a writable
    /// directory (the app's files dir on Android); pass <c>0</c> to use a default next to the library.
    /// <paramref name="httpPort"/>/<paramref name="kbePort"/> override the defaults when &gt; 0.
    /// Returns 0 on success (or if already running), 1 on failure. Never throws across the native boundary.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "cnr_start")]
    public static int Start(nint dataDirUtf8, int httpPort, int kbePort)
        => StartCore(dataDirUtf8 != 0 ? Marshal.PtrToStringUTF8(dataDirUtf8) : null, httpPort, kbePort);

    private static int StartCore(string? dataDir, int httpPort, int kbePort)
    {
        try
        {
            lock (Gate)
            {
                if (_server is not null) return 0;
                InstallLogcatSink();

                var settings = new ServerSettings
                {
                    DataDir = string.IsNullOrEmpty(dataDir)
                        ? Path.Combine(AppContext.BaseDirectory, "cnr-data")
                        : Path.Combine(dataDir, "cnr-data"),
                };
                if (!string.IsNullOrEmpty(dataDir)) settings.LoaderFilesDir = dataDir;   // libcnrboot's marker files (cnr_diag)
                if (httpPort > 0) settings.HttpPort = httpPort;
                if (kbePort > 0) settings.KbePort = kbePort;

                Directory.CreateDirectory(settings.DataDir);
                var mirror = PickExternalLogDir(dataDir);
                Log.Open(settings.LogDir, mirror);
                Log.Info("embedded", $"in-APK server starting; data={settings.DataDir}");
                Log.Info("embedded", mirror is null
                    ? "no external log mirror (sandboxed); logs in logcat tag CNR and app files dir"
                    : $"log mirror for the player: {mirror}");
                Log.Info("embedded", Live.NativeTransport.Current is { } t
                    ? $"https bridge: table from the loader (state {t.BridgeState()}: 0 = not tried yet)"
                    : "https bridge: none handed over (no live workshop)");

                // The live official workshop (design §L.3): only with the loader's HTTPS bridge; nothing is sent at start.
                var server = new GameServer(settings, null, Live.LiveWiring.Factory(dataDir));
                server.BridgeSelfCheck = Live.LiveWiring.SelfCheck();
                Log.Info("embedded", server.OfficialGallery is { } g
                    ? $"live workshop: {g.Status().State}"
                    : "live workshop: not available (no HTTPS bridge); the gallery shows own shares only");
                server.Start(); // logs the "ready" line with the bound ports
                _server = server;
            }
            return 0;
        }
        catch (Exception e)
        {
            try { Log.Error("embedded", $"start failed: {e.Message}"); } catch { /* logging must never crash the host */ }
            return 1;
        }
    }

    /// <summary>
    /// The HTTPS bridge hand-over (design §L.2.4, checker C1). libcnrboot's server thread calls this export with its
    /// <c>cnr_native_transport_v1</c> table after <c>dlopen("libcnrsrv.so")</c> and BEFORE <c>cnr_start</c>, so the
    /// server never needs a DllImport of libcnrboot. Only the three function pointers are copied; nothing is called
    /// here (the JavaVM is looked up by the bridge on its first request, when the player opens the workshop). Returns
    /// 0 when accepted, a negative code when refused (wrong ABI, short table, a null function). Never throws across
    /// the native boundary.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "cnr_set_native_transport")]
    public static int SetNativeTransport(nint table) => SetNativeTransportCore(table);

    internal static int SetNativeTransportCore(nint table)
    {
        try { return Live.NativeTransport.Install(table); }
        catch { return -5; }
    }

    /// <summary>
    /// The game's scene changed (embLIVE2 F1): libcnrboot's per-hit handler on <c>GameStateManager::ChangeGameStateTo</c>
    /// passes the new <c>GameStateType</c> here, on the game's main thread. It only records whether the player is in the
    /// workshop (<see cref="WorkshopLive.WorkshopPresence"/>): no I/O, no logging, nothing sent. Looked up with dlsym next
    /// to cnr_start; an older loader never calls it (then only workshop requests count as activity). Never throws across
    /// the native boundary.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "cnr_game_state")]
    public static void GameState(int state) => GameStateCore(state);

    internal static void GameStateCore(int state)
    {
        try { WorkshopLive.WorkshopPresence.Shared.Set(state); }
        catch { /* never across the native boundary */ }
    }

    /// <summary>Stop the server if it is running. Returns 0 always. Mainly for tests and clean shutdown.</summary>
    [UnmanagedCallersOnly(EntryPoint = "cnr_stop")]
    public static int Stop() => StopCore();

    private static int StopCore()
    {
        GameServer? toStop;
        lock (Gate) { toStop = _server; _server = null; }
        try { toStop?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
        return 0;
    }

    /// <summary>Managed test hook (not exported): start with a data dir, exercising the same code path.</summary>
    internal static int StartForTest(string dataDir, int httpPort, int kbePort) => StartCore(dataDir, httpPort, kbePort);

    /// <summary>Managed test hook (not exported): stop, exercising the same code path as the export.</summary>
    internal static int StopForTest() => StopCore();

    /// <summary>Managed test hook (not exported): the bound HTTP port, or -1 if not running.</summary>
    internal static int HttpPortForTest { get { lock (Gate) return _server?.HttpPort ?? -1; } }

    // ---- player-reachable log mirror ----------------------------------------
    // The player has no PC/adb, so mirror the full server log to a folder they can open in a file
    // manager. The app-specific external dir needs no permission; public Download is tried too in case
    // a file manager hides Android/data. Returns the first writable candidate, or null if none.
    private static string? PickExternalLogDir(string? internalDataDir)
    {
        string pkg = Cnr.Services.Online.Config.ApkLocator.Package;
        try
        {
            // internalDataDir is like /data/data/<pkg>/files or /data/user/0/<pkg>/files
            var parent = Path.GetDirectoryName(internalDataDir);           // /data/data/<pkg>
            var name = parent is null ? null : Path.GetFileName(parent);   // <pkg>
            if (!string.IsNullOrEmpty(name) && name.Contains('.')) pkg = name!;
        }
        catch { /* keep default pkg */ }

        string[] candidates =
        {
            $"/storage/emulated/0/Android/data/{pkg}/files/cnr-logs",
            $"/sdcard/Android/data/{pkg}/files/cnr-logs",
            "/storage/emulated/0/Download/cnr-logs",
            "/sdcard/Download/cnr-logs",
        };
        foreach (var dir in candidates)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var probe = Path.Combine(dir, ".cnr-write-test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return dir;
            }
            catch { /* not writable here; try the next */ }
        }
        return null;
    }

    // ---- Android logcat sink -------------------------------------------------
    // Route the server's log to logcat (tag "CNR") so a device capture shows what the in-APK server
    // sees: the listen line, every request, login, errors. The player has no PC/adb to pull the log file,
    // so logcat is our only window. Harmless off Android: the first failed call disables the sink.
    [System.Runtime.InteropServices.DllImport("liblog.so", EntryPoint = "__android_log_write", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
    private static extern int AndroidLogWrite(int prio, string tag, string text);

    private static bool _logcatOff;

    private static void InstallLogcatSink()
    {
        Log.Sink = static (level, tag, msg) =>
        {
            if (_logcatOff) return;
            int prio = level switch { LogLevel.Debug => 3, LogLevel.Warn => 5, LogLevel.Error => 6, _ => 4 };
            try { AndroidLogWrite(prio, "CNR", $"[{tag}] {msg}"); }
            catch { _logcatOff = true; } // not Android (e.g. tests), or liblog unavailable: stop trying
        };
    }
}
