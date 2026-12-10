using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Cnr.Patcher.Steps;

public sealed class AssetPackException(string message) : Exception(message);

/// <summary>A bundle file found in the player's fast-follow pack copy.</summary>
public sealed record PackBundle(string Name, string Origin, Func<byte[]> Load);

/// <summary>
/// Moves the fast-follow asset pack ("ff_late") into the APK. Addressables looks for every bundle at
/// <c>{RuntimePath}/Android/&lt;name&gt;.bundle</c>; the bundles are added there, stored, like the bundles already in the
/// APK. <c>assets/CustomAssetPacksData.json</c> is then emptied and the PAD init removed from settings.json
/// (<see cref="PadOff"/>), so the Play-Asset-Delivery runtime is not mounted and the bundles load from the APK.
/// History (research/05): emptying only the pack list with the PAD init still on made the runtime request the pack from
/// Play (-15 off-store, 2026-12-05); relabelling the pack InstallTime with the PAD init on resolved the bundles to
/// <c>files/pad_pack_not_ready/...</c> (device log 10_12-07-56). Expected; to be confirmed on a device.
/// </summary>
public static class FastFollowMerger
{
    public const string PackConfigPath = "assets/CustomAssetPacksData.json";
    public const string BundleDir = "assets/aa/Android/";
    public static readonly byte[] UnityFsMagic = "UnityFS\0"u8.ToArray();

    public sealed record PackEntry(string PackName, int DeliveryType, IReadOnlyList<string> Bundles);

    public static List<PackEntry> ReadConfig(byte[] json)
    {
        try { return ParseConfig(json); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new AssetPackException($"{PackConfigPath} is not in the expected format ({e.Message})");
        }
    }

    private static List<PackEntry> ParseConfig(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var list = new List<PackEntry>();
        if (!doc.RootElement.TryGetProperty("Entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new AssetPackException($"{PackConfigPath} has no Entries array");
        foreach (var e in entries.EnumerateArray())
        {
            var name = e.GetProperty("AssetPackName").GetString() ?? "";
            var type = e.TryGetProperty("DeliveryType", out var t) ? t.GetInt32() : 0;
            var bundles = e.GetProperty("AssetBundles").EnumerateArray().Select(b => b.GetString() ?? "").ToList();
            list.Add(new PackEntry(name, type, bundles));
        }
        return list;
    }

    /// <summary>Writes a pack config listing <paramref name="keep"/> (tests build synthetic configs with it).</summary>
    public static byte[] WriteConfig(IEnumerable<PackEntry> keep)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteStartArray("Entries");
            foreach (var p in keep)
            {
                w.WriteStartObject();
                w.WriteString("AssetPackName", p.PackName);
                w.WriteNumber("DeliveryType", p.DeliveryType);
                w.WriteStartArray("AssetBundles");
                foreach (var b in p.Bundles) w.WriteStringValue(b);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Finds <c>*.bundle</c> files in a folder or zip copied from the device
    /// (<c>files/assetpacks/ff_late/&lt;ver&gt;/&lt;ver&gt;/assets/</c>), at any depth.
    /// </summary>
    public static Dictionary<string, PackBundle> FindBundles(string source)
    {
        var found = new Dictionary<string, PackBundle>(StringComparer.Ordinal);
        void AddOne(string name, string origin, Func<byte[]> load)
        {
            if (found.ContainsKey(name))
                throw new AssetPackException($"bundle {name} appears more than once in {source}");
            found[name] = new PackBundle(name, origin, load);
        }
        if (Directory.Exists(source))
        {
            foreach (var f in Directory.EnumerateFiles(source, "*.bundle", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                AddOne(Path.GetFileNameWithoutExtension(f), f, () => File.ReadAllBytes(f));
        }
        else if (File.Exists(source))
        {
            using var zip = ZipFile.OpenRead(source);
            foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".bundle", StringComparison.Ordinal)).OrderBy(e => e.FullName, StringComparer.Ordinal))
            {
                var entryName = e.FullName;
                AddOne(Path.GetFileNameWithoutExtension(entryName), $"{source}!{entryName}", () =>
                {
                    using var z = ZipFile.OpenRead(source);
                    var entry = z.GetEntry(entryName) ?? throw new AssetPackException($"{entryName} vanished from {source}");
                    using var s = entry.Open();
                    var buf = new byte[entry.Length];
                    s.ReadExactly(buf);
                    return buf;
                });
            }
        }
        else throw new AssetPackException($"fast-follow pack source not found: {source}");
        return found;
    }

    public static void CheckBundle(string name, ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || !data[..UnityFsMagic.Length].SequenceEqual(UnityFsMagic))
            throw new AssetPackException($"{name}.bundle is not a Unity asset bundle (no UnityFS header)");
    }

    public static string Describe(IReadOnlyCollection<string> names, int max = 5) =>
        new StringBuilder().AppendJoin(", ", names.Take(max)).Append(names.Count > max ? $" (+{names.Count - max} more)" : "").ToString();
}
