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

        Directory.CreateDirectory(options.OutDir);
        var outputs = new List<string>();
        foreach (var (apk, path) in unsigned)
        {
            var final = Path.Combine(options.OutDir, $"cnr-b{BuildInfo.Build:00}-{apk.Name}{(signer is null ? "-unsigned" : "")}.apk");
            if (signer is null) File.Copy(path, final, overwrite: true);
            else
            {
                signer.Sign(path, final);
                Note($"signed {Path.GetFileName(final)}: certificate sha256={signer.Verify(final)}");
            }
            Note($"output {Path.GetFileName(final)}: {new FileInfo(final).Length} bytes sha256={Sha256(final)}");
            outputs.Add(final);
        }

        Note("");
        Note("Install (USB debugging on, original game uninstalled first):");
        Note("  adb install-multiple " + string.Join(' ', outputs.Select(o => "\"" + o + "\"")));
        var reportPath = Path.Combine(options.OutDir, $"patch-report-b{BuildInfo.Build:00}.txt");
        File.WriteAllText(reportPath, report.ToString());
        log($"report written to {reportPath}");
        return outputs;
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

        // Fast-follow asset packs.
        var additions = new List<PackBundle>();
        var packEntry = reader.Find(FastFollowMerger.PackConfigPath);
        if (packEntry is null) Note("asset packs: no pack config in this APK; nothing to merge");
        else
        {
            var packs = FastFollowMerger.ReadConfig(reader.ReadAll(packEntry));
            var wanted = packs.Where(p => p.Bundles.Count > 0).ToList();
            if (wanted.Count == 0) Note("asset packs: pack config lists no bundles; nothing to merge");
            else if (options.SkipAssetPacks || options.FastFollowSource is null)
            {
                if (!options.SkipAssetPacks)
                    throw new PatchFailedException(
                        $"asset packs: the game expects pack(s) {string.Join(", ", wanted.Select(p => p.PackName))} " +
                        $"({wanted.Sum(p => p.Bundles.Count)} bundles) that are not inside the APK. Copy them from your phone and pass " +
                        "--ff-late <folder or zip> (see docs/PLAYER-SETUP.md), or pass --skip-asset-packs to leave them as Play downloads.");
                Note("asset packs: SKIPPED on request; the game will still try to download them from Google Play");
            }
            else
            {
                var found = FastFollowMerger.FindBundles(options.FastFollowSource);
                var keep = new List<FastFollowMerger.PackEntry>();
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
                replacements[FastFollowMerger.PackConfigPath] = FastFollowMerger.WriteConfig(keep);
            }
        }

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
        writer.Finish();
        Note($"base: {reader.Entries.Count - stripped} entries kept, {stripped} signature files removed, {additions.Count} bundles added ({added / (1024 * 1024)} MiB)");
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
            if (r.Find(FastFollowMerger.PackConfigPath) is { } pc && options.FastFollowSource is not null && !options.SkipAssetPacks)
            {
                var packs = FastFollowMerger.ReadConfig(r.ReadAll(pc));
                if (packs.Count != 0) throw new PatchFailedException("verify: pack config still lists packs");
            }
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
