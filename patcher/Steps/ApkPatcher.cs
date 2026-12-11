using System.Security.Cryptography;
using System.Text;
using Cnr.Core;
using Cnr.Patcher.Zip;

namespace Cnr.Patcher.Steps;

public sealed class PatchOptions
{
    public List<string> Inputs { get; } = [];
    public string? FastFollowSource { get; set; }
    public bool SkipAssetPacks { get; set; }
    public string ServerUrl { get; set; } = "http://127.0.0.1:15030";
    public string OutDir { get; set; } = "deliver";
    public string KeyDir { get; set; } = Signer.DefaultKeyDir();
    public bool Sign { get; set; } = true;
    /// <summary>Generate and add the bot navigation assets for every system map (off: <c>--no-nav</c>).</summary>
    public bool NavAssets { get; set; } = true;
    /// <summary>Re-point the stock nav keys (maps 1, 33) to the generated assets (<c>--nav-regen-stock</c>).</summary>
    public bool NavRegenerateStock { get; set; }
    /// <summary>Let the loader pick random maps from the per-mode pools (written to the nav-ready marker). On by default,
    /// as in the delivered builds since embNAV1; <c>--no-nav-pools</c> keeps every bot match on map 33.</summary>
    public bool NavPools { get; set; } = true;
    /// <summary>Device-test option: deliver only these maps (all are still generated and validated).</summary>
    public IReadOnlySet<int>? NavMaps { get; set; }
}

public sealed class PatchFailedException(string message) : Exception(message);

/// <summary>Runs every patch step and writes the patched, re-signed APKs plus a report.</summary>
public sealed class ApkPatcher(PatchOptions options, Action<string> log)
{
    public const string AppGuidPath = "assets/bin/Data/unity_app_guid";

    /// <summary>A GUID-formatted id derived from the patched metadata, so it changes exactly when the metadata does.</summary>
    public static string AppGuidFor(ReadOnlySpan<byte> patchedMetadata)
    {
        var h = SHA256.HashData(patchedMetadata);
        var hex = Convert.ToHexString(h.AsSpan(0, 16)).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }

    private readonly StringBuilder report = new();
    /// <summary>Bundles the base's pack config listed that must be inside the output (none with --skip-asset-packs).</summary>
    private List<string> packBundles = [];
    private NavAssets.Output? nav;

    private void Note(string line)
    {
        log(line);
        report.AppendLine(line);
    }

    public IReadOnlyList<string> Run()
    {
        if (!options.ServerUrl.StartsWith("http://", StringComparison.Ordinal) && !options.ServerUrl.StartsWith("https://", StringComparison.Ordinal))
            throw new PatchFailedException("--server must start with http:// or https://");
        var work = Path.Combine(Path.GetTempPath(), $"cnr-patch-{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(work);
        try { return RunIn(work); }
        finally { try { Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private IReadOnlyList<string> RunIn(string work)
    {
        Note($"cnr-patch build {BuildInfo.Build:00} ({BuildInfo.Name}) for Cops N Robbers {BuildInfo.ClientVersion} ({BuildInfo.ClientVersionCode})");
        Note($"date (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        var apks = ApkSet.Resolve(options.Inputs, work);
        foreach (var a in apks) Note($"input {a.Name}: {Path.GetFileName(a.Path)} sha256={Sha256(a.Path)}");
        if (!apks.Any(a => HasEntry(a.Path, "lib/arm64-v8a/libil2cpp.so")))
            throw new PatchFailedException("no arm64-v8a game library found: include the config.arm64_v8a split with the base APK");

        Signer? signer = null;
        if (options.Sign) signer = Signer.Open(options.KeyDir, Note); // fail early, before the slow steps

        var unsigned = new List<(InputApk Apk, string Path)>();
        foreach (var apk in apks)
        {
            var dest = Path.Combine(work, $"{apk.Name}-unsigned.apk");
            if (apk.IsBase) PatchBase(apk.Path, dest);
            else CopySplit(apk.Path, dest);
            Verify(apk, dest);
            unsigned.Add((apk, dest));
        }

        // Sign and verify everything in a staging folder inside the output folder, then move the finished set
        // into place, so a failure never leaves a mix of new and old files behind.
        Directory.CreateDirectory(options.OutDir);
        var staging = Path.Combine(options.OutDir, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var staged = new List<(string Staged, string Final)>();
            string? certificate = null;
            foreach (var (apk, path) in unsigned)
            {
                var name = $"cnr-b{BuildInfo.Build:00}-{apk.Name}{(signer is null ? "-unsigned" : "")}.apk";
                var tmp = Path.Combine(staging, name);
                if (signer is null) File.Copy(path, tmp);
                else
                {
                    signer.Sign(path, tmp);
                    certificate = signer.Verify(tmp);
                    Note($"signed {name}: certificate sha256={certificate}");
                }
                Note($"output {name}: {new FileInfo(tmp).Length} bytes sha256={Sha256(tmp)}");
                staged.Add((tmp, Path.Combine(options.OutDir, name)));
            }
            if (certificate is not null) WarnIfKeyChanged(options.OutDir, certificate, Note);

            Note("");
            Note("Install (USB debugging on; the first time, the Play version must be uninstalled first):");
            Note("  adb install-multiple " + string.Join(' ', staged.Select(o => "\"" + o.Final + "\"")));
            var reportName = $"patch-report-b{BuildInfo.Build:00}.txt";
            File.WriteAllText(Path.Combine(staging, reportName), report.ToString());

            // Remove this build's earlier outputs (an old split that is no longer produced must not be installed).
            foreach (var old in Directory.EnumerateFiles(options.OutDir, $"cnr-b{BuildInfo.Build:00}-*.apk")) File.Delete(old);
            foreach (var (tmp, final) in staged) File.Move(tmp, final, overwrite: true);
            File.Move(Path.Combine(staging, reportName), Path.Combine(options.OutDir, reportName), overwrite: true);
            log($"report written to {Path.Combine(options.OutDir, reportName)}");
            return staged.Select(x => x.Final).ToList();
        }
        finally
        {
            try { Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Warns loudly when earlier reports in the output folder name a different signing certificate. A report
    /// value of any length (an edited or truncated report) is only quoted, never trusted to be a full digest.</summary>
    internal static void WarnIfKeyChanged(string outDir, string certificate, Action<string> note)
    {
        foreach (var report in Directory.EnumerateFiles(outDir, "patch-report-b*.txt"))
        {
            var line = File.ReadLines(report).FirstOrDefault(l => l.Contains("certificate sha256=", StringComparison.Ordinal));
            var previous = line?.Split("certificate sha256=", 2)[1].Trim();
            if (previous is null || previous == certificate) continue;
            note($"WARNING: {Path.GetFileName(report)} was signed with a different key ({previous[..Math.Min(16, previous.Length)]}…).");
            note("WARNING: this build will NOT install over that one. Do not uninstall the game to get around it (that");
            note("WARNING: deletes its data). Restore your original key folder (see --key-dir) and patch again.");
            return;
        }
    }

    private void PatchBase(string input, string output)
    {
        using var reader = ZipReader.Open(input);
        var metaEntry = reader.Find(MetadataPatcher.MetadataPath)!;
        var metadata = reader.ReadAll(metaEntry);
        var hash = Convert.ToHexString(SHA256.HashData(metadata)).ToLowerInvariant();
        Note(hash == MetadataPatcher.KnownSha256
            ? $"metadata: v{MetadataPatcher.Version(metadata)}, known build ({hash[..16]}…)"
            : $"metadata: v{MetadataPatcher.Version(metadata)}, UNRECOGNISED build {hash[..16]}… (continuing only if the router literals match exactly)");
        try
        {
            foreach (var r in MetadataPatcher.Rewrite(metadata, MetadataPatcher.RouterUrls, options.ServerUrl))
                Note($"router literal #{r.Index}: {r.Original} -> {r.Replacement}");
        }
        catch (MetadataPatchException ex) { throw new PatchFailedException("metadata: " + ex.Message); }

        var replacements = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [MetadataPatcher.MetadataPath] = metadata };

        // Unity copies the metadata to files/il2cpp/ on first start and reuses that copy while files/il2cpp/unity.ver
        // equals assets/bin/Data/unity_app_guid. A new guid tied to the patched metadata makes an install-over
        // update re-copy it, so a changed metadata always takes effect.
        if (reader.Find(AppGuidPath) is { } guidEntry)
        {
            var oldGuid = Encoding.ASCII.GetString(reader.ReadAll(guidEntry)).Trim();
            var newGuid = AppGuidFor(metadata);
            replacements[AppGuidPath] = Encoding.ASCII.GetBytes(newGuid);
            Note($"unity_app_guid: {oldGuid} -> {newGuid} (forces Unity to re-extract the patched metadata)");
        }

        // Fast-follow asset packs: their bundles go into the APK, then Play Asset Delivery is turned off (PadOff).
        var additions = new List<PackBundle>();
        var packEntry = reader.Find(FastFollowMerger.PackConfigPath);
        if (packEntry is null) Note("asset packs: no pack config in this APK; nothing to merge");
        else
        {
            var packs = FastFollowMerger.ReadConfig(reader.ReadAll(packEntry));
            var wanted = packs.Where(p => p.Bundles.Count > 0).ToList();
            var listed = wanted.SelectMany(p => p.Bundles).Distinct(StringComparer.Ordinal).ToList();
            var inApk = listed.Count(b => reader.Find(FastFollowMerger.BundleDir + b + ".bundle") is not null);
            if (wanted.Count == 0) Note("asset packs: pack config lists no bundles; nothing to merge");
            else if (inApk == listed.Count)
            {
                Note($"asset packs: all {listed.Count} bundles of {string.Join(", ", wanted.Select(p => p.PackName))} are already inside the APK; nothing to merge" +
                     (options.FastFollowSource is null ? "" : " (--ff-late not needed)"));
                packBundles = listed;
            }
            else if (options.SkipAssetPacks || options.FastFollowSource is null)
            {
                if (!options.SkipAssetPacks)
                    throw new PatchFailedException(
                        $"asset packs: the game expects pack(s) {string.Join(", ", wanted.Select(p => p.PackName))} " +
                        $"({listed.Count} bundles) that are not inside the APK. Copy them from your phone and pass " +
                        "--ff-late <folder or zip> (see docs/PLAYER-SETUP.md), or pass --skip-asset-packs to patch without them.");
                Note($"asset packs: SKIPPED on request; the {listed.Count - inApk} bundles not inside the APK stay missing " +
                     "(a sideloaded app cannot get them from Google Play), so the content that needs them is expected not to load");
            }
            else
            {
                var found = FastFollowMerger.FindBundles(options.FastFollowSource);
                foreach (var p in packs)
                {
                    var missing = p.Bundles.Where(b => !found.ContainsKey(b)).ToList();
                    if (missing.Count == p.Bundles.Count && p.Bundles.Count > 0)
                        throw new PatchFailedException($"asset packs: none of the {p.Bundles.Count} bundles of '{p.PackName}' were found in {options.FastFollowSource}");
                    if (missing.Count > 0)
                        throw new PatchFailedException($"asset packs: '{p.PackName}' is incomplete in {options.FastFollowSource}; missing {missing.Count}: {FastFollowMerger.Describe(missing)}. " +
                                                       "Open the game once with a connection so Play finishes the download, then copy the folder again.");
                    foreach (var b in p.Bundles)
                    {
                        if (reader.Find(FastFollowMerger.BundleDir + b + ".bundle") is not null)
                            throw new PatchFailedException($"asset packs: {b}.bundle is already inside the APK; is this APK already patched?");
                        additions.Add(found[b]);
                    }
                    Note($"asset packs: merging '{p.PackName}' ({p.Bundles.Count} bundles) into {FastFollowMerger.BundleDir}");
                }
                var extra = found.Keys.Except(packs.SelectMany(p => p.Bundles)).ToList();
                if (extra.Count > 0) Note($"asset packs: ignoring {extra.Count} bundle(s) not listed in the pack config: {FastFollowMerger.Describe(extra)}");
                packBundles = listed;
            }
        }

        // Play Asset Delivery off (research/05 "PAD off"): every ff_late bundle then loads from its plain Addressables
        // location inside the APK. Always applied, with or without the pack merge and the nav step.
        if (packEntry is not null && !reader.ReadAll(packEntry).AsSpan().SequenceEqual(PadOff.EmptyPackConfig))
        {
            replacements[FastFollowMerger.PackConfigPath] = PadOff.EmptyPackConfig.ToArray();
            Note($"pad: {FastFollowMerger.PackConfigPath} emptied ({{\"Entries\":[]}})");
        }
        if (reader.Find(PadOff.SettingsPath) is { } settingsEntry)
        {
            var settings = PadOff.StripSettings(reader.ReadAll(settingsEntry), out var removed);
            if (removed > 0)
            {
                replacements[PadOff.SettingsPath] = settings;
                Note($"pad: removed {removed} {PadOff.PadMarker} entry from {PadOff.SettingsPath} {PadOff.ExtraInitProperty}");
            }
        }
        Note("pad: Play Asset Delivery runtime off; pack bundles load from the APK (expected; to be confirmed on a device)");

        // Bot navigation assets for every system map (all or nothing).
        if (options.NavAssets)
        {
            nav = NavAssets.Run(reader, options, Note);
            replacements[Cnr.NavGen.GameAssets.CatalogJson] = nav.Result.Catalog;
        }
        else Note("nav: SKIPPED on request (--no-nav); bots stay limited to the stock maps 1 and 33");

        using var writer = new ZipWriter(new FileStream(output, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16));
        var stripped = 0;
        foreach (var e in reader.Entries)
        {
            if (ApkSet.IsSignatureFile(e.Name)) { stripped++; continue; }
            if (replacements.TryGetValue(e.Name, out var data))
                writer.Add(e.Name, data, (ZipMethod)e.Method, e.DosTime, e.DosDate);
            else writer.CopyFrom(reader, e);
        }
        long added = 0;
        foreach (var b in additions)
        {
            var data = b.Load();
            FastFollowMerger.CheckBundle(b.Name, data);
            writer.Add(FastFollowMerger.BundleDir + b.Name + ".bundle", data, ZipMethod.Stored);
            added += data.Length;
        }
        if (nav is not null)
        {
            FastFollowMerger.CheckBundle(nav.Result.FileName, nav.Result.Bundle);
            writer.Add(nav.Result.BundlePath, nav.Result.Bundle, ZipMethod.Stored);
            writer.Add(Cnr.NavGen.NavReadyMarker.Path, nav.Marker, ZipMethod.Stored);
        }
        writer.Finish();
        Note($"base: {reader.Entries.Count - stripped} entries kept, {stripped} signature files removed, {additions.Count} bundles added ({added / (1024 * 1024)} MiB)" +
             (nav is null ? "" : $", nav bundle added ({nav.Result.Bundle.Length / 1024} KiB)"));
    }

    private void CopySplit(string input, string output)
    {
        using var reader = ZipReader.Open(input);
        using var writer = new ZipWriter(new FileStream(output, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16));
        var stripped = 0;
        foreach (var e in reader.Entries)
        {
            if (ApkSet.IsSignatureFile(e.Name)) { stripped++; continue; }
            writer.CopyFrom(reader, e);
        }
        writer.Finish();
        Note($"{ApkSet.SplitName(input)}: {reader.Entries.Count - stripped} entries kept, {stripped} signature files removed");
    }

    /// <summary>Re-reads an output and checks every entry plus the patch itself.</summary>
    private void Verify(InputApk apk, string path)
    {
        using var r = ZipReader.Open(path);
        foreach (var e in r.Entries) r.Verify(e);
        if (r.Entries.Any(e => ApkSet.IsSignatureFile(e.Name))) throw new PatchFailedException($"{apk.Name}: signature files survived");
        if (apk.IsBase)
        {
            var meta = r.ReadAll(r.Find(MetadataPatcher.MetadataPath)!);
            var text = Encoding.UTF8.GetString(meta);
            foreach (var u in MetadataPatcher.RouterUrls)
                if (text.Contains(u, StringComparison.Ordinal)) throw new PatchFailedException($"verify: {u} is still present");
            if (r.Find(AppGuidPath) is { } g && Encoding.ASCII.GetString(r.ReadAll(g)) != AppGuidFor(meta))
                throw new PatchFailedException("verify: unity_app_guid does not match the patched metadata");
            if (nav is not null) NavAssets.Verify(r, nav);
            // PAD must be off in every patched base, whatever the other steps did (the nav catalog append included)
            var pad = PadOff.Problems(r);
            if (pad.Count > 0)
                throw new PatchFailedException("verify: Play Asset Delivery is still on (" + string.Join("; ", pad) + "); " +
                                               "pack bundles would resolve to files/pad_pack_not_ready/ and never load");
            var absent = packBundles.Where(b => r.Find(FastFollowMerger.BundleDir + b + ".bundle") is null).ToList();
            if (absent.Count > 0)
                throw new PatchFailedException($"verify: {absent.Count} pack bundle(s) are not inside the APK: {FastFollowMerger.Describe(absent)}");
        }
        Note($"verified {apk.Name}: {r.Entries.Count} entries, all CRCs match");
    }

    private static bool HasEntry(string apk, string name)
    {
        using var r = ZipReader.Open(apk);
        return r.Find(name) is not null;
    }

    private static string Sha256(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }
}
