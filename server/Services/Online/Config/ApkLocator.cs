using Cnr.Core;

namespace Cnr.Services.Online.Config;

/// <summary>
/// Finds the game config for this process (design §1.6), in this order:
/// <list type="number">
/// <item><see cref="ServerSettings.GameConfigDir"/>: a folder of raw TextAssets (tests and dev runs);</item>
/// <item><see cref="ServerSettings.GameApk"/>: the player's own .apk or .xapk (the standalone host fills it from
/// <c>CNR_XAPK</c>, see <see cref="FromEnvironment"/>);</item>
/// <item>the embedded host: the game's own <c>base.apk</c>, found in <c>/proc/self/maps</c> inside this package's
/// install folder (the rule the native map selector uses).</item>
/// </list>
/// Nothing is read until the first table is used, and nothing leaves the process.
/// </summary>
public static class ApkLocator
{
    public const string Package = "com.joydo.minestrikenew";
    /// <summary>The config bundle inside the APK (the hash suffix changes per release, so a prefix match).</summary>
    public const string BundlePrefix = "assets/aa/Android/configs_assets_all_";
    public const string EnvXapk = "CNR_XAPK";

    /// <summary>The config source for these settings, or null when there is none (every table then empty).</summary>
    public static IConfigSource? Resolve(ServerSettings s)
    {
        if (!string.IsNullOrEmpty(s.GameConfigDir))
        {
            Log.Info("config", $"game config from the folder {s.GameConfigDir}");
            return new DirectoryConfigSource(s.GameConfigDir);
        }
        if (!string.IsNullOrEmpty(s.GameApk))
        {
            Log.Info("config", "game config from the configured game package (read on first use)");
            return ForPackage(s.GameApk);
        }
        var installed = FindInstalledApk();
        if (installed != null)
        {
            Log.Info("config", "game config from the installed game APK (read on first use)");
            return ForPackage(installed);
        }
        Log.Info("config", "no game config source: online features use their fallbacks");
        return null;
    }

    /// <summary><c>CNR_XAPK</c> when it names an existing file, else null (for hosts that run outside the game).</summary>
    public static string? FromEnvironment()
    {
        var v = Environment.GetEnvironmentVariable(EnvXapk);
        return !string.IsNullOrEmpty(v) && File.Exists(v) ? v : null;
    }

    /// <summary>A lazy source over an .apk or .xapk file.</summary>
    public static BundleConfigSource ForPackage(string path) => new(() => ReadConfigBundle(path));

    /// <summary>This package's base.apk from <c>/proc/self/maps</c>, or null (not on Android, or not readable).</summary>
    public static string? FindInstalledApk()
    {
        try
        {
            const string maps = "/proc/self/maps";
            return File.Exists(maps) ? FindInstalledApk(File.ReadLines(maps)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The first mapped path that ends in <c>/base.apk</c> and whose folder is this package's install folder
    /// (<c>.../&lt;package&gt;-&lt;suffix&gt;/base.apk</c>). Other packages' APKs (WebView, Play services) are ignored.</summary>
    public static string? FindInstalledApk(IEnumerable<string> mapsLines)
    {
        foreach (var line in mapsLines)
        {
            var slash = line.IndexOf('/');
            if (slash < 0) continue;
            var path = line[slash..].TrimEnd();
            if (!path.EndsWith("/base.apk", StringComparison.Ordinal)) continue;
            var dirEnd = path.Length - "/base.apk".Length;
            var dirStart = path.LastIndexOf('/', dirEnd - 1) + 1;
            var folder = path[dirStart..dirEnd];
            if (folder.Length > Package.Length + 1 && folder.StartsWith(Package + "-", StringComparison.Ordinal)) return path;
        }
        return null;
    }

    /// <summary>The config bundle's bytes from an .apk, or from the base APK inside an .xapk/.apks (read in place when
    /// stored, the usual case; inflated to a temporary file otherwise). Throws when it cannot be found.</summary>
    public static byte[] ReadConfigBundle(string packagePath)
    {
        using var fs = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var zip = ZipDir.Open(fs);
        var hit = zip.Find(BundlePrefix, ".bundle");
        if (hit != null) return zip.Read(hit);
        // .xapk / .apks: the bundle lives in one of the inner APKs (the base one)
        foreach (var inner in zip.Entries.Where(e => e.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(e => e.Name.Contains("config.", StringComparison.Ordinal) ? 1 : 0))
        {
            if (inner.Method == 0)
            {
                var innerZip = ZipDir.Open(fs, zip.DataOffset(inner), inner.Size);
                var b = innerZip.Find(BundlePrefix, ".bundle");
                if (b != null) return innerZip.Read(b);
                continue;
            }
            var tmp = Path.Combine(Path.GetTempPath(), $"cnr-cfg-{Guid.NewGuid():N}.apk");
            try
            {
                using var t = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
                zip.CopyTo(inner, t);
                var innerZip = ZipDir.Open(t);
                var b = innerZip.Find(BundlePrefix, ".bundle");
                if (b != null) return innerZip.Read(b);
            }
            finally { try { File.Delete(tmp); } catch (IOException) { } }
        }
        throw new FileNotFoundException("no config bundle in the game package");
    }
}

/// <summary>A folder of raw TextAssets named after the asset (with or without a <c>.bytes</c> suffix).</summary>
public sealed class DirectoryConfigSource(string dir) : IConfigSource
{
    public byte[]? Read(string textAssetName)
    {
        if (textAssetName.Length == 0 || textAssetName.IndexOfAny(['/', '\\']) >= 0 || textAssetName.Contains("..", StringComparison.Ordinal)) return null;
        foreach (var name in new[] { textAssetName, textAssetName + ".bytes" })
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return File.ReadAllBytes(p);
        }
        return null;
    }
}

/// <summary>
/// The TextAssets of the game's config bundle, loaded once on first use: bundle bytes -> UnityFS -> every
/// SerializedFile node -> TextAssets by name. If loading fails, one warning is logged and the source behaves as empty
/// (each table then logs its own fallback warning in <see cref="GameConfig"/>).
/// </summary>
public sealed class BundleConfigSource(Func<byte[]> loadBundle) : IConfigSource
{
    private readonly object _gate = new();
    private Dictionary<string, byte[]>? _assets;

    /// <summary>A source over bundle bytes already in memory (tests).</summary>
    public static BundleConfigSource FromBytes(byte[] bundle) => new(() => bundle);

    /// <summary>The names of all TextAssets of the bundle (loads it); empty when it could not be read.</summary>
    public IReadOnlyCollection<string> Names { get { Ensure(); return _assets!.Keys; } }

    public byte[]? Read(string textAssetName)
    {
        Ensure();
        return _assets!.TryGetValue(textAssetName, out var b) ? b : null;
    }

    private void Ensure()
    {
        lock (_gate)
        {
            if (_assets != null) return;
            try
            {
                _assets = Parse(loadBundle());
                Log.Info("config", $"game config bundle read: {_assets.Count} TextAssets");
            }
            catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or ArgumentException)
            {
                Log.Warn("config", $"game config bundle cannot be read ({e.Message}); online features use their fallbacks");
                _assets = new Dictionary<string, byte[]>();
            }
        }
    }

    /// <summary>TextAssets of a UnityFS bundle by m_Name (the first of a duplicated name wins).</summary>
    public static Dictionary<string, byte[]> Parse(byte[] bundle)
    {
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var node in UnityFs.Read(bundle))
        {
            if (!node.IsSerializedFile) continue;
            foreach (var (name, script) in SerializedFile.TextAssets(node.Data)) assets.TryAdd(name, script);
        }
        return assets;
    }
}
