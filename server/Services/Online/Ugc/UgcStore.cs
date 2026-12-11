using System.Text.RegularExpressions;
using Cnr.Core;

namespace Cnr.Services.Online.Ugc;

/// <summary>
/// The UGC blob store on disk (online-full.md §3.9), never inside the account JSON:
/// <code>
/// &lt;SaveDir&gt;/ugc/&lt;avatarId&gt;/files/&lt;type&gt;/&lt;index&gt;.gz    content exactly as uploaded (gzip of the UGCxxxFile)
/// &lt;SaveDir&gt;/ugc/&lt;avatarId&gt;/share/&lt;shareId&gt;.gz           share snapshot (Share/Data)
/// &lt;SaveDir&gt;/ugc/&lt;avatarId&gt;/share/&lt;shareId&gt;.preview      AddOrUpdateShareFile.screenShot (Share/Preview)
/// &lt;SaveDir&gt;/ugc/&lt;avatarId&gt;/shadow/&lt;shadowId&gt;.gz         AddShadowFile snapshot (Shadow/Data)
/// &lt;SaveDir&gt;/storage/&lt;avatarId&gt;/keys/&lt;key&gt;/&lt;index&gt;.bin  bytes-storage keyed content (palette), as received
/// &lt;SaveDir&gt;/storage/&lt;avatarId&gt;/paths/&lt;sha1(path)&gt;.bin   bytes-storage path content (homeland layout), as received
/// </code>
/// Every path component is validated (letters, digits, '_', '-', '.'; never "." or ".."), so nothing a client sends can
/// leave the tree. Writes are atomic (temp file, flush, rename; no backups: a blob is replaced by the next upload) and
/// capped at <see cref="MaxBlobBytes"/>. Failures are logged and reported as false / null; callers keep answering
/// ("never block the game"). Thread-safe: each write goes through its own temp file and a rename.
/// </summary>
public sealed partial class UgcStore
{
    /// <summary>The embedded HTTP server's body cap: a larger blob cannot arrive anyway.</summary>
    public const int MaxBlobBytes = Cnr.Core.Http.HttpServer.MaxBodyBytes;

    private readonly string _root;

    public UgcStore(string saveDir)
    {
        _root = Path.GetFullPath(saveDir);
        DeleteStaleTempFiles();
    }

    /// <summary>Remove the temp files a process killed mid-write left behind (<see cref="Write"/> names them
    /// &lt;blob&gt;.&lt;pid&gt;-&lt;guid&gt;.tmp; each can be up to <see cref="MaxBlobBytes"/>). One store owns the tree and
    /// it is built before any request, so none of them is in use.</summary>
    private void DeleteStaleTempFiles()
    {
        foreach (var top in new[] { "ugc", "storage" })
        {
            var dir = Path.Combine(_root, top);
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var tmp in Directory.EnumerateFiles(dir, "*.tmp", SearchOption.AllDirectories))
                {
                    try { File.Delete(tmp); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("ugc", $"cannot delete stale {Path.GetFileName(tmp)}: {e.Message}"); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Warn("ugc", $"cannot sweep {top}/ for stale temp files: {e.Message}"); }
        }
    }

    public string Root => _root;

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,128}$")]
    private static partial Regex SafeComponent();

    /// <summary>True for a path component that stays inside its directory.</summary>
    public static bool IsSafe(string part) => part is not ("." or "..") && SafeComponent().IsMatch(part);

    // ---- locations ---------------------------------------------------------------------------------------------------

    public static string[] FilePath(ulong avatarId, uint type, uint index) => ["ugc", $"{avatarId}", "files", $"{type}", $"{index}.gz"];
    public static string[] SharePath(ulong avatarId, ulong shareId) => ["ugc", $"{avatarId}", "share", $"{shareId}.gz"];
    public static string[] PreviewPath(ulong avatarId, ulong shareId) => ["ugc", $"{avatarId}", "share", $"{shareId}.preview"];
    public static string[] ShadowPath(ulong avatarId, ulong shadowId) => ["ugc", $"{avatarId}", "shadow", $"{shadowId}.gz"];
    public static string[] KeyedPath(ulong avatarId, string key, uint index) => ["storage", $"{avatarId}", "keys", key, $"{index}.bin"];
    public static string[] PathContent(ulong avatarId, string path) => ["storage", $"{avatarId}", "paths", UgcHash.Sha1Hex(System.Text.Encoding.UTF8.GetBytes(path)) + ".bin"];

    /// <summary>The full path of a location, or null when a component is unsafe.</summary>
    public string? Resolve(string[] parts)
    {
        if (parts.Length == 0 || !parts.All(IsSafe)) return null;
        var full = Path.GetFullPath(Path.Combine([_root, .. parts]));
        return full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    // ---- blobs -------------------------------------------------------------------------------------------------------

    public bool Write(string[] parts, byte[] data)
    {
        var path = Resolve(parts);
        if (path == null) { Log.Warn("ugc", $"refused blob path {string.Join('/', parts)}"); return false; }
        if (data.Length > MaxBlobBytes) { Log.Warn("ugc", $"blob {string.Join('/', parts)} over {MaxBlobBytes} B not stored"); return false; }
        var tmp = $"{path}.{Environment.ProcessId}-{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("ugc", $"cannot write {string.Join('/', parts)}: {e.Message}; the answer still goes out");
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public byte[]? Read(string[] parts)
    {
        var path = Resolve(parts);
        if (path == null || !File.Exists(path)) return null;
        try { return File.ReadAllBytes(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("ugc", $"cannot read {string.Join('/', parts)}: {e.Message}");
            return null;
        }
    }

    public bool Exists(string[] parts) => Resolve(parts) is { } p && File.Exists(p);

    public void Delete(string[] parts)
    {
        var path = Resolve(parts);
        if (path == null) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warn("ugc", $"cannot delete {string.Join('/', parts)}: {e.Message}");
        }
    }

    /// <summary>Copy one blob to another location (share / shadow snapshots, copies). False when the source is absent.</summary>
    public bool Copy(string[] from, string[] to) => Read(from) is { } b && Write(to, b);
}
