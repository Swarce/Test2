using System.IO.Compression;

namespace Cnr.Patcher.Steps;

public sealed record InputApk(string Path, string Name, bool IsBase);

/// <summary>
/// Turns what the player gives us (an .xapk/.apks bundle, a folder of APKs pulled with <c>adb pull</c>, or
/// APK files) into one base APK plus its config splits. The base is the APK that holds the IL2CPP metadata.
/// </summary>
public static class ApkSet
{
    public static List<InputApk> Resolve(IReadOnlyList<string> inputs, string workDir)
    {
        var apks = new List<string>();
        foreach (var input in inputs)
        {
            if (Directory.Exists(input))
                apks.AddRange(Directory.EnumerateFiles(input, "*.apk").Order(StringComparer.Ordinal));
            else if (!File.Exists(input))
                throw new FileNotFoundException($"input not found: {input}");
            else if (input.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                apks.Add(input);
            else
            {
                // .xapk / .apks / .zip: a zip that contains APKs.
                var dir = Path.Combine(workDir, "input", Path.GetFileNameWithoutExtension(input));
                Directory.CreateDirectory(dir);
                // APKs at the top level (.xapk, SAI .apks) or under splits/ (bundletool .apks; its standalones/ are skipped).
                using var zip = ZipFile.OpenRead(input);
                var found = 0;
                foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)
                                                         && (!e.FullName.Contains('/') || e.FullName.StartsWith("splits/", StringComparison.Ordinal))))
                {
                    var dest = Path.Combine(dir, e.Name);
                    if (File.Exists(dest)) throw new InvalidDataException($"{input} holds two APKs named {e.Name}");
                    e.ExtractToFile(dest);
                    apks.Add(dest);
                    found++;
                }
                if (found == 0) throw new InvalidDataException($"{input} contains no APK files");
            }
        }

        var result = new List<InputApk>();
        foreach (var apk in apks.Distinct())
        {
            using var r = Zip.ZipReader.Open(apk);
            var isBase = r.Find(MetadataPatcher.MetadataPath) is not null;
            result.Add(new InputApk(apk, isBase ? "base" : SplitName(apk), isBase));
        }
        var bases = result.Count(a => a.IsBase);
        if (bases != 1)
            throw new InvalidDataException(bases == 0
                ? "no base APK found (none of the inputs contains the game's IL2CPP metadata)"
                : "more than one base APK given; pass one copy of the game");
        var dup = result.GroupBy(a => a.Name).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new InvalidDataException($"split '{dup.Key}' was given more than once");
        return result.OrderByDescending(a => a.IsBase).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary><c>split_config.arm64_v8a.apk</c> and <c>config.arm64_v8a.apk</c> both become <c>config.arm64_v8a</c>.</summary>
    public static string SplitName(string path)
    {
        var n = Path.GetFileNameWithoutExtension(path);
        return n.StartsWith("split_", StringComparison.Ordinal) ? n["split_".Length..] : n;
    }

    /// <summary>True for v1 signature files and the source stamp, which are rebuilt when the APK is re-signed.</summary>
    public static bool IsSignatureFile(string name)
    {
        if (name == "stamp-cert-sha256") return true;
        if (!name.StartsWith("META-INF/", StringComparison.Ordinal) || name.IndexOf('/', 9) >= 0) return false;
        var upper = name.ToUpperInvariant();
        return upper == "META-INF/MANIFEST.MF" || upper.EndsWith(".SF", StringComparison.Ordinal) || upper.EndsWith(".RSA", StringComparison.Ordinal)
               || upper.EndsWith(".DSA", StringComparison.Ordinal) || upper.EndsWith(".EC", StringComparison.Ordinal);
    }
}
