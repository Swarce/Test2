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

                var settings = new ServerSettings
                {
                    DataDir = string.IsNullOrEmpty(dataDir)
                        ? Path.Combine(AppContext.BaseDirectory, "cnr-data")
                        : Path.Combine(dataDir, "cnr-data"),
                };
                if (httpPort > 0) settings.HttpPort = httpPort;
                if (kbePort > 0) settings.KbePort = kbePort;

                Directory.CreateDirectory(settings.DataDir);
                Log.Open(settings.LogDir);
                Log.Info("embedded", $"in-APK server starting; data={settings.DataDir}");

                var server = new GameServer(settings);
                server.Start();
                _server = server;
                Log.Info("embedded", $"ready: http={settings.HttpPort} kbe={settings.KbePort}");
            }
            return 0;
        }
        catch (Exception e)
        {
            try { Log.Error("embedded", $"start failed: {e.Message}"); } catch { /* logging must never crash the host */ }
            return 1;
        }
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
}
