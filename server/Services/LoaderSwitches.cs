using Cnr.Core;

namespace Cnr.Services;

/// <summary>
/// The status page's switches for the native loader (libcnrboot). The loader reads its marker files once, at boot,
/// from the app's files dir, which a player cannot reach without adb (checker K1.2). The server runs in the same
/// process with the same rights, so it writes or deletes the marker itself; the change takes effect at the next start
/// of the game.
/// <para><c>cnr_diag</c> (polish tier 1, A13/A14): present = full diagnostics (the 42 diagnostic entry-trace hooks, the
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

    /// <summary>The loader's nav-swap state file (embNAV2, hosts/embedded/native/mapsel_nav.c): <c>pid N</c>, <c>state
    /// ready|off|failed|unknown</c>, <c>why ...</c>, rewritten by the loader at every start and when a removal fails.</summary>
    public const string NavStateFile = "cnr_nav_state";

    /// <summary>What the loader reported about the per-battle nav-mesh swap in THIS run of the game (a file left by an
    /// earlier run, with another pid, counts as not reported); null on the desktop host or when nothing was reported.</summary>
    public NavSwapState? NavSwap => Available ? NavSwapState.Read(Path.Combine(filesDir!, NavStateFile), Environment.ProcessId) : null;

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

/// <summary>The loader's per-battle nav-mesh swap state (embNAV2). <see cref="Active"/>: the previous match's bot
/// navigation map is removed before the next one loads, so there is no one-map-per-run rule.</summary>
public sealed record NavSwapState(string State, string Why)
{
    public bool Active => State == "ready";

    /// <summary>Parse the state file; null when it is missing, unreadable, malformed or written by another process.</summary>
    public static NavSwapState? Read(string path, int pid)
    {
        string text;
        try
        {
            if (!File.Exists(path)) return null;
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return Parse(text, pid);
    }

    public static NavSwapState? Parse(string text, int pid)
    {
        int? filePid = null;
        string? state = null, why = "";
        foreach (var line in text.Split('\n'))
        {
            var sp = line.IndexOf(' ');
            if (sp <= 0) continue;
            var (k, v) = (line[..sp], line[(sp + 1)..].TrimEnd('\r'));
            if (k == "pid" && int.TryParse(v, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var p)) filePid = p;
            else if (k == "state" && v is "ready" or "off" or "failed" or "unknown") state = v;
            else if (k == "why") why = v.Length > 200 ? v[..200] : v;
        }
        return filePid == pid && state != null ? new NavSwapState(state, why) : null;
    }
}
