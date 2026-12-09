using Cnr.NavGen;
using Cnr.Patcher.Zip;

namespace Cnr.Patcher.Steps;

/// <summary>Bot navigation assets for every system map (design docs/design/navmesh.md §5.3): generates navmeshes and
/// NavPoints from the base APK being patched, adds one new uncompressed bundle and appends its keys to
/// assets/aa/catalog.json. All or nothing: if any map 1..64 fails generation or validation, the patch fails. After
/// writing, the bundle and catalog are re-read from the output and checked again.
/// Everything here is derived from the player's own copy at patch time; nothing of it is in the repo.</summary>
public static class NavAssets
{
    public const string BundlePrefix = "cnrnav_assets_all_";
    private const string NoNavHint = " (pass --no-nav to patch without the bot navigation assets)";

    /// <summary>The player's APK entries as generator inputs (read on demand, original bytes).</summary>
    private sealed class ZipGameFiles(ZipReader reader) : IGameFiles
    {
        public IEnumerable<string> Names => reader.Entries.Select(e => e.Name).Where(n => n.StartsWith("assets/", StringComparison.Ordinal));
        public byte[] Read(string name) => reader.ReadAll(reader.Find(name) ?? throw new FileNotFoundException($"{name} is not in the base APK"));
    }

    /// <param name="Marker">assets/cnr/nav_ready.txt: the maps the loader may pick, bound to this bundle and catalog
    /// (<see cref="NavReadyMarker"/>).</param>
    public sealed record Output(NavAssetResult Result, byte[] StockCatalog, byte[] Marker);

    public static Output Run(ZipReader baseApk, PatchOptions options, Action<string> note)
    {
        if (baseApk.Entries.Any(e => e.Name.StartsWith(GameAssets.BundleDir + BundlePrefix, StringComparison.Ordinal)))
            throw new PatchFailedException($"nav: the APK already has a {BundlePrefix}* bundle; is this APK already patched?");
        if (baseApk.Find(NavReadyMarker.Path) is not null)
            throw new PatchFailedException($"nav: the APK already has {NavReadyMarker.Path}; is this APK already patched?");
        var catalogEntry = baseApk.Find(GameAssets.CatalogJson) ?? throw new PatchFailedException($"nav: {GameAssets.CatalogJson} is not in the base APK" + NoNavHint);
        var stockCatalog = baseApk.ReadAll(catalogEntry);
        if (stockCatalog.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(BundlePrefix)) >= 0)
            throw new PatchFailedException("nav: the catalog already lists generated nav assets; is this APK already patched?");
        if (baseApk.Find(GameAssets.MapZip) is null)
            throw new PatchFailedException($"nav: {GameAssets.MapZip} is not in the base APK" + NoNavHint);
        var o = new NavAssetOptions { RegenerateStockMaps = options.NavRegenerateStock, DeliverOnly = options.NavMaps };
        note($"nav: generating navmeshes and NavPoints for system maps 1..{NavInputs.SystemMapMaxIndex} (stock maps {(o.RegenerateStockMaps ? "regenerated" : "kept")}" +
             (o.DeliverOnly is null ? ")" : $", delivering only {NavAssetBuilder.Describe(o.DeliverOnly.Order().ToList())})"));
        try
        {
            var files = new ZipGameFiles(baseApk);
            var inputs = NavInputs.Load(files);
            var result = NavAssetBuilder.Build(inputs, files.Read(files.Find(GameAssets.GuideBundle())), stockCatalog, o, note);
            if (baseApk.Find(result.BundlePath) is not null) throw new PatchFailedException($"nav: {result.BundlePath} already exists in the APK");
            var marker = NavReadyMarker.Write(new NavReadyMarker.Content(result.BundlePath, result.Bundle.Length, GameAssets.CatalogJson,
                Crc32.Compute(result.Catalog), result.Ready, options.NavPools));
            note($"nav: loader marker {NavReadyMarker.Path} written ({result.Ready.Count} maps nav-ready; random map pools " +
                 (options.NavPools ? "ON (--nav-pools))" : "off: bot matches stay on map 33, pass --nav-pools to enable them)"));
            return new Output(result, stockCatalog, marker);
        }
        catch (PatchFailedException e) when (!e.Message.EndsWith(NoNavHint, StringComparison.Ordinal))
        {
            throw new PatchFailedException(e.Message + NoNavHint);
        }
        catch (Exception e) when (e is NavGenException or InvalidDataException or FileNotFoundException or NotSupportedException)
        {
            throw new PatchFailedException((e.Message.StartsWith("nav:", StringComparison.Ordinal) ? e.Message : "nav: " + e.Message) + NoNavHint);
        }
        catch (Exception e) when (e is not PatchFailedException and not OutOfMemoryException)
        {
            // anything else from the generator (a bug): name it, and say how to patch without it
            throw new PatchFailedException($"nav: unexpected {e.GetType().Name}: {e.Message}" + NoNavHint);
        }
    }

    /// <summary>Re-reads the bundle and catalog from the written APK and repeats the structural checks.</summary>
    public static void Verify(ZipReader output, Output nav)
    {
        var r = nav.Result;
        var be = output.Find(r.BundlePath) ?? throw new PatchFailedException($"verify: {r.BundlePath} is missing");
        if (be.Method != (ushort)ZipMethod.Stored) throw new PatchFailedException($"verify: {r.BundlePath} is not stored");
        var bundle = output.ReadAll(be);
        var catalog = output.ReadAll(output.Find(GameAssets.CatalogJson) ?? throw new PatchFailedException("verify: catalog.json is missing"));
        if (!bundle.AsSpan().SequenceEqual(r.Bundle) || !catalog.AsSpan().SequenceEqual(r.Catalog))
            throw new PatchFailedException("verify: the nav bundle or catalog differs from what was generated");
        var errors = NavAssetBuilder.Verify(bundle, catalog, nav.StockCatalog, r.FileName, r.Delivered);
        if (errors.Count > 0) throw new PatchFailedException("verify: nav assets: " + string.Join("; ", errors.Take(5)));
        // the loader's marker: stored, as written, and bound to the bundle and catalog actually in the output
        var me = output.Find(NavReadyMarker.Path) ?? throw new PatchFailedException($"verify: {NavReadyMarker.Path} is missing");
        if (me.Method != (ushort)ZipMethod.Stored) throw new PatchFailedException($"verify: {NavReadyMarker.Path} is not stored");
        var marker = output.ReadAll(me);
        var m = NavReadyMarker.Parse(marker);
        if (!marker.AsSpan().SequenceEqual(nav.Marker) || m is null) throw new PatchFailedException($"verify: {NavReadyMarker.Path} differs from what was generated");
        var ce = output.Find(GameAssets.CatalogJson)!;
        if (m.BundlePath != r.BundlePath || m.BundleSize != be.UncompressedSize || m.CatalogPath != GameAssets.CatalogJson || m.CatalogCrc != ce.Crc)
            throw new PatchFailedException($"verify: {NavReadyMarker.Path} does not match the bundle/catalog in the output");
        var ready = NavAssetBuilder.ReadyMaps(Cnr.NavGen.Unity.ContentCatalog.Parse(catalog));
        if (!ready.SequenceEqual(m.Maps.Order())) throw new PatchFailedException($"verify: {NavReadyMarker.Path} lists maps the catalog does not resolve");
    }
}
