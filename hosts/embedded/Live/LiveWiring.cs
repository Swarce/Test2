using Cnr.Core;
using Cnr.Official;
using Cnr.Official.Kbe;
using Cnr.Official.Platform;
using Cnr.Services.Online.Config;
using Cnr.Services.Online.Ugc;
using Cnr.WorkshopLive;

namespace Cnr.Embedded.Live;

/// <summary>
/// Wires the live official workshop into the in-APK server (design §L.3.1, §L.5(c)): only when libcnrboot handed over
/// its HTTPS bridge (an older loader, the desktop host and the tests get none, so the gallery stays exactly local).
/// The gallery gets a factory that wraps the native sender in a <see cref="GatedTransport"/> around the gate it builds,
/// and the game-session connector for the guest login; it never holds a raw sender. Nothing is sent here: the first
/// traffic happens when the player opens the workshop.
/// </summary>
internal static class LiveWiring
{
    /// <summary>The gallery factory for <c>GameServer</c>, or null when there is no native transport.</summary>
    public static Func<OfficialGalleryContext, IOfficialGallery?>? Factory(string? filesDir)
    {
        var fns = NativeTransport.Current;
        if (fns == null) return null;
        return ctx => Create(ctx, fns, filesDir);
    }

    private static IOfficialGallery Create(OfficialGalleryContext ctx, NativeTransportFns fns, string? filesDir)
    {
        var (dir, markers) = LiveOptions.Layout(ctx.Settings.DataDir);
        var options = new LiveOptions
        {
            Dir = dir,
            MarkerPaths = markers,
            Settings = ctx.Settings.Online.LiveWorkshop,
            Now = () => ctx.Clock.Now,
            Random = new UrandomSource(),
            BusinessIdCandidates = () => BusinessIdCandidates(filesDir),
            Presence = WorkshopPresence.Shared,                 // fed by the cnr_game_state export (embLIVE2 F1)
        };
        return new LiveWorkshop(options, (gate, limiter) => NativeHttpsSender.CreateGated(fns, gate, limiter, LiveIo.Shared), new TcpKbeConnector());
    }

    /// <summary>Design §L.1.2: Unity's extracted metadata first, then this package's installed APKs (base.apk first).</summary>
    private static IEnumerable<string> BusinessIdCandidates(string? filesDir)
    {
        if (!string.IsNullOrEmpty(filesDir)) yield return Path.Combine(filesDir, "il2cpp", "Metadata", "global-metadata.dat");
        foreach (var apk in ApkLocator.FindInstalledApks()) yield return apk;
    }

    /// <summary>The status page's bridge self-check (checker C2): one line, no host or Java message.</summary>
    public static Func<int, CancellationToken, Task<string>>? SelfCheck()
    {
        var fns = NativeTransport.Current;
        if (fns == null) return null;
        return async (port, ct) =>
        {
            var rc = await NativeHttpsSender.SelfCheckAsync(fns, port, ct).ConfigureAwait(false);
            return rc == NativeHttpsError.Io
                ? "E_IO as expected (the platform refuses plain http): the bridge, JavaVM and the exception mapping work"
                : $"result {rc} ({(int)rc}); expected E_IO on the device";
        };
    }
}
