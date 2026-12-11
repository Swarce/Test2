using Cnr.Core;

namespace Cnr.Services;

/// <summary>
/// The status page's switches for the native loader (libcnrboot). The loader reads its marker files once, at boot,
/// from the app's files dir, which a player cannot reach without adb (checker K1.2). The server runs in the same
/// process with the same rights, so it writes or deletes the marker itself; the change takes effect at the next start
/// of the game.
/// <para><c>cnr_diag</c> (polish tier 1, A13/A14): present = full diagnostics (the 41 diagnostic entry-trace hooks, the
/// per-hit lines of the functional hooks, and the two Unity logger words that keep managed exceptions and LogError lines
/// in the log); absent = a quiet log, the default for players. Test runs create it (docs/DEV-LOOP.md).</para>
/// </summary>
public sealed class LoaderSwitches(string? filesDir)
{
    public const string DiagMarker = "cnr_diag";

    /// <summary>False on the desktop host (no loader, no files dir).</summary>
    public bool Available => !string.IsNullOrEmpty(filesDir);

    public string? DiagPath => Available ? Path.Combine(filesDir!, DiagMarker) : null;

    /// <summary>True when the marker is present now (the loader uses it from the next start).</summary>
    public bool DiagOn
    {
        get
        {
            try { return DiagPath is { } p && File.Exists(p); }
            catch (Exception) { return false; }
        }
    }

    /// <summary>Write (on) or delete (off) the marker. Returns false (and logs) when that failed or there is no files dir.</summary>
    public bool SetDiag(bool on)
    {
        if (DiagPath is not { } p) return false;
        try
        {
            if (on)
            {
                Directory.CreateDirectory(filesDir!);
                File.WriteAllText(p, "Full loader diagnostics, switched on from the status page; read at the next start.\n");
            }
            else if (File.Exists(p)) File.Delete(p);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("server", $"cannot {(on ? "write" : "delete")} the diagnostics marker: {e.Message}");
            return false;
        }
        Log.Info("server", on ? "diagnostics switched on (from the next start)" : "diagnostics switched off (from the next start)");
        return true;
    }
}
