using System.Globalization;
using System.Text;

namespace Cnr.NavGen;

/// <summary>
/// The nav-ready marker the patcher writes next to the nav bundle (<c>assets/cnr/nav_ready.txt</c>, Stored), so the
/// loader (libcnrboot, hosts/embedded/native/mapsel_pure.h) knows which maps it may pick. It cannot ask the Addressables
/// catalog from C, so it reads this file from the installed base.apk and trusts it only if the bundle entry still has
/// the recorded size and the catalog entry the recorded CRC-32. Without a valid marker the loader keeps the stock map.
/// Format (ASCII, '\n' lines; the C parser is strict and ignores unknown keys):
/// <code>
/// cnrnav-ready 1
/// bundle &lt;apk entry&gt; &lt;size&gt;
/// catalog &lt;apk entry&gt; &lt;crc32, 8 lowercase hex digits&gt;
/// maps &lt;comma-separated ids&gt;
/// pools 1                       (cnr-patch's default; not with --no-nav-pools: the loader may pick the maps at random)
/// </code>
/// Without "pools 1" the maps are loadable (forced device tests, the loader's guard) but every bot match stays on 33.
/// Contains only our own file names, a size, a checksum of the patched catalog and map ids: nothing of the game.
/// </summary>
public static class NavReadyMarker
{
    public const string Path = "assets/cnr/nav_ready.txt";
    public const int MaxBytes = 2048;   // MS_MARKER_MAX in mapsel_pure.h

    public sealed record Content(string BundlePath, long BundleSize, string CatalogPath, uint CatalogCrc, IReadOnlyList<int> Maps, bool Pools = false);

    public static byte[] Write(Content c)
    {
        CheckPath(c.BundlePath);
        CheckPath(c.CatalogPath);
        if (c.BundleSize <= 0) throw new ArgumentException("bundle size must be positive", nameof(c));
        if (c.Maps.Count == 0) throw new ArgumentException("no nav-ready map", nameof(c));
        if (c.Maps.Any(m => m < 1 || m > NavInputs.SystemMapMaxIndex) || c.Maps.Distinct().Count() != c.Maps.Count)
            throw new ArgumentException("map ids must be distinct system maps 1..64", nameof(c));
        var ci = CultureInfo.InvariantCulture;
        var s = new StringBuilder()
            .Append("cnrnav-ready 1\n")
            .Append(ci, $"bundle {c.BundlePath} {c.BundleSize}\n")
            .Append(ci, $"catalog {c.CatalogPath} {c.CatalogCrc:x8}\n")
            .Append("maps ").Append(string.Join(",", c.Maps.Order().Select(m => m.ToString(ci)))).Append('\n')
            .Append(c.Pools ? "pools 1\n" : "")
            .ToString();
        var bytes = Encoding.ASCII.GetBytes(s);
        if (bytes.Length > MaxBytes) throw new InvalidOperationException("nav-ready marker too long");
        return bytes;
    }

    /// <summary>Parses a marker with the C loader's rules (used by the patcher's re-read verification and tests).</summary>
    public static Content? Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0 || data.Length > MaxBytes) return null;
        foreach (var b in data) if (b >= 0x80) return null;
        string? bundle = null, catalog = null;
        long size = 0;
        uint crc = 0;
        List<int>? maps = null;
        bool? pools = null;
        var header = false;
        foreach (var raw in Encoding.ASCII.GetString(data).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var t = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            switch (t[0])
            {
                case "cnrnav-ready":
                    if (header || t.Length < 2 || t[1] != "1") return null;
                    header = true;
                    break;
                case "bundle":
                    if (bundle is not null || t.Length < 3 || !PathOk(t[1]) || !long.TryParse(t[2], NumberStyles.None, CultureInfo.InvariantCulture, out size) || size <= 0) return null;
                    bundle = t[1];
                    break;
                case "catalog":
                    if (catalog is not null || t.Length < 3 || !PathOk(t[1]) || t[2].Length != 8 ||
                        !uint.TryParse(t[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out crc)) return null;
                    catalog = t[1];
                    break;
                case "maps":
                    if (maps is not null || t.Length != 2) return null;
                    maps = [];
                    foreach (var p in t[1].Split(','))
                    {
                        if (!int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || m < 1 || m > NavInputs.SystemMapMaxIndex || maps.Contains(m)) return null;
                        maps.Add(m);
                    }
                    break;
                case "pools":
                    if (pools is not null || t.Length < 2 || (t[1] != "0" && t[1] != "1")) return null;
                    pools = t[1] == "1";
                    break;
            }
        }
        return header && bundle is not null && catalog is not null && maps is { Count: > 0 } ? new Content(bundle, size, catalog, crc, maps, pools ?? false) : null;
    }

    private static bool PathOk(string p) => p.StartsWith("assets/", StringComparison.Ordinal) && p.Length < 160 && p.All(ch => ch > 0x20 && ch < 0x7f && ch != '\\');

    private static void CheckPath(string p)
    {
        if (!PathOk(p)) throw new ArgumentException($"marker path {p} must be a printable ASCII entry under assets/ (< 160 chars)");
    }
}
