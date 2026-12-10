using Cnr.Core;
using Cnr.Core.Http;

namespace Cnr.Services.Patch;

/// <summary>
/// Serves the game's IFix (Tencent InjectFix) hot-patch files. The client's <c>CodeUpdate</c> fetches a
/// version/config file and then, per that config, <c>CodePatch/Android/v&lt;ver&gt;/Assembly-CSharp.patch.bytes</c>
/// from the RESOURCE host; <c>PatchManager.VirtualMachine</c> loads the bytes (see
/// docs/research/06-integrity.md). The base server answers these GETs with 404, so the game runs its shipped
/// code unpatched.
///
/// This service lets us hand a patch to the player with no PC: drop the files under
/// <c>&lt;DataDir&gt;/patches/</c> mirroring the request path (e.g.
/// <c>patches/CodePatch/Android/v18.6.0/Assembly-CSharp.patch.bytes</c>) and they are served verbatim. With no
/// file present it returns 404 exactly as before, so behaviour is unchanged until a patch is added. It never
/// fabricates a patch or a manifest: authoring a real InjectFix patch needs the InjectFix toolchain against the
/// game's own assembly (or runtime-decoded method bodies), and the exact version/config format is confirmed
/// from a device log -- until then this only transports files we actually have.
///
/// Unreachable today: <c>CodeUpdate::DefineServerUri</c> hard-codes <c>https://</c> on the bare RESOURCE address the
/// router hands out (RouterService.AddressOnlyKeys), so the fetch is refused on port 443 and never reaches this plain-HTTP
/// server; the game keeps its shipped code. Kept for a RESOURCE setup that does reach it.
/// </summary>
public sealed class PatchService
{
    private readonly string _root;

    public PatchService(string patchRoot) => _root = patchRoot;

    /// <summary>A GET/HEAD for an IFix patch or its version/config file (by path shape).</summary>
    public static bool CanHandle(HttpRequest req)
    {
        if (req.Method is not ("GET" or "HEAD")) return false;
        var p = req.Path;
        return p.Contains("CodePatch", StringComparison.OrdinalIgnoreCase)
            || p.Contains("/patches/", StringComparison.OrdinalIgnoreCase)
            || p.EndsWith(".patch.bytes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Serve the mirrored file if we have it; otherwise 404 so the client keeps its cached copy.</summary>
    public HttpResponse Handle(HttpRequest req)
    {
        Stats.Inc("http.patch");
        var rel = SafeRelative(req.Path);
        if (rel is null)
        {
            Log.Warn("patch", $"rejected odd path {req.Path} -> 404");
            return HttpResponse.NotFound();
        }

        var full = Path.Combine(_root, rel);
        if (!File.Exists(full))
        {
            Log.Info("patch", $"no local patch for {req.Path} (looked at {rel}) -> 404; game keeps shipped code");
            return HttpResponse.NotFound();
        }

        byte[] body;
        try { body = File.ReadAllBytes(full); }
        catch (Exception e) { Log.Error("patch", $"read failed for {full}: {e.Message}"); return HttpResponse.Empty(500); }

        Log.Info("patch", $"serving {req.Path} from {rel} ({body.Length} bytes)");
        return HttpResponse.Bytes(body); // HEAD too: Content-Length is the file size, HttpServer leaves the body out
    }

    /// <summary>
    /// Map a request path to a path under the patch root, keyed on the <c>CodePatch/</c> or <c>patches/</c>
    /// segment so a file dropped at <c>&lt;root&gt;/CodePatch/...</c> is found whatever host prefix the game
    /// uses. Returns null if the path escapes the root (a <c>..</c> or rooted segment).
    /// </summary>
    internal static string? SafeRelative(string path)
    {
        var norm = path.Replace('\\', '/').TrimStart('/');
        foreach (var anchor in new[] { "CodePatch/", "codepatch/", "patches/" })
        {
            int i = norm.LastIndexOf(anchor, StringComparison.Ordinal);
            if (i >= 0) { norm = norm[i..]; break; }
        }

        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        foreach (var seg in parts)
            if (seg == ".." || seg == "." || seg.Contains(':')) return null; // no traversal, no drive/scheme
        return string.Join(Path.DirectorySeparatorChar, parts);
    }
}
