using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Cnr.NavGen;

/// <summary>Read access to the asset files of the player's game copy (names as inside the APK, e.g.
/// "assets/ConfigData/map.zip"). Nothing here ever reads from the repo.</summary>
public interface IGameFiles
{
    IEnumerable<string> Names { get; }
    byte[] Read(string name);
}

/// <summary>Well-known inputs of the generator inside the base APK.</summary>
public static partial class GameAssets
{
    public const string MapZip = "assets/ConfigData/map.zip";
    public const string Metadata = "assets/bin/Data/Managed/Metadata/global-metadata.dat";
    public const string CatalogJson = "assets/aa/catalog.json";
    public const string BundleDir = "assets/aa/Android/";

    [GeneratedRegex(@"^assets/aa/Android/ve_assets_all_[0-9a-f]+\.bundle$")]
    public static partial Regex VeBundle();

    [GeneratedRegex(@"^assets/aa/Android/guide_assets_all_[0-9a-f]+\.bundle$")]
    public static partial Regex GuideBundle();

    public static string Find(this IGameFiles files, Regex pattern) =>
        files.Names.Where(n => pattern.IsMatch(n)).Order(StringComparer.Ordinal).FirstOrDefault()
        ?? throw new FileNotFoundException($"no file matching {pattern} in the game copy");
}

/// <summary>Opens the player's copy: an .xapk, an .apk, a folder holding the .apk files, or an extracted APK folder
/// (one that contains assets/ConfigData/map.zip). The first APK that has a given assets/ entry wins.</summary>
public sealed class GameSource : IGameFiles, IDisposable
{
    private readonly Dictionary<string, Func<byte[]>> _files = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _open = [];

    private GameSource() { }

    public IEnumerable<string> Names => _files.Keys;

    public byte[] Read(string name) =>
        _files.TryGetValue(name, out var f) ? f() : throw new FileNotFoundException($"{name} is not in the game copy");

    public static GameSource Open(string path)
    {
        var g = new GameSource();
        try
        {
            if (Directory.Exists(path) && File.Exists(Path.Combine(path, GameAssets.MapZip)))
            {
                var root = Path.GetFullPath(Path.Combine(path, "assets"));
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(path, f).Replace(Path.DirectorySeparatorChar, '/');
                    g._files.TryAdd(rel, () => File.ReadAllBytes(f));
                }
            }
            else if (Directory.Exists(path))
            {
                foreach (var f in Directory.EnumerateFiles(path, "*.apk").Order(StringComparer.Ordinal)) g.AddApk(File.OpenRead(f));
            }
            else if (path.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)) g.AddApk(File.OpenRead(path));
            else if (File.Exists(path))
            {
                var outer = ZipFile.OpenRead(path);
                g._open.Add(outer);
                foreach (var e in outer.Entries.Where(e => e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) && !e.FullName.Contains('/'))
                                               .OrderBy(e => e.FullName, StringComparer.Ordinal))
                {
                    var ms = new MemoryStream();
                    using (var s = e.Open()) s.CopyTo(ms);
                    ms.Position = 0;
                    g.AddApk(ms);
                }
            }
            else throw new FileNotFoundException($"game copy not found: {path}");
            if (g._files.Count == 0) throw new InvalidDataException($"no APK assets found in {path}");
            return g;
        }
        catch
        {
            g.Dispose();
            throw;
        }
    }

    private void AddApk(Stream s)
    {
        var z = new ZipArchive(s, ZipArchiveMode.Read);
        _open.Add(z);
        foreach (var e in z.Entries)
        {
            if (!e.FullName.StartsWith("assets/", StringComparison.Ordinal) || _files.ContainsKey(e.FullName)) continue;
            var entry = e;
            _files[e.FullName] = () =>
            {
                lock (z)
                {
                    using var es = entry.Open();
                    var buf = new byte[entry.Length];
                    es.ReadExactly(buf);
                    return buf;
                }
            };
        }
    }

    public void Dispose()
    {
        foreach (var d in _open) d.Dispose();
        _open.Clear();
    }
}

/// <summary>In-memory file set (tests, and the patcher handing over entries it already read).</summary>
public sealed class MemoryGameFiles(IReadOnlyDictionary<string, byte[]> files) : IGameFiles
{
    public IEnumerable<string> Names => files.Keys;
    public byte[] Read(string name) => files.TryGetValue(name, out var b) ? b : throw new FileNotFoundException($"{name} is not in the game copy");
}
