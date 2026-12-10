using Cnr.Core;

namespace Cnr.Services.Storage;

/// <summary>
/// Crash-safe file writes: write to a temp file, flush to disk, keep rotating backups, then rename
/// over the target. The temp file is removed whatever fails. Write itself reads nothing: refusing to overwrite a
/// save that cannot be read back is the caller's job (AccountStore's constructor does it). The rename is not followed
/// by a directory fsync (not exposed by .NET), so after a power cut the previous version may be the one found; the
/// backups cover that.
/// </summary>
public static class AtomicFile
{
    public const int Backups = 5;

    /// <summary>Tests only: called with the temp path after the data is written and before the flush; throwing from it
    /// stands in for a failed write (a full disk).</summary>
    internal static Action<string>? BeforeFlushForTests;

    public static void Write(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = $"{path}.{Environment.ProcessId}-{Guid.NewGuid():N}.tmp"; // unique: two writers never share a temp file
        try
        {
            // Inside the try: a failed write or flush (disk full) must not leave the partial temp file behind.
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                BeforeFlushForTests?.Invoke(tmp);
                fs.Flush(flushToDisk: true);
            }
            if (File.Exists(path)) Rotate(path);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    private static void Rotate(string path)
    {
        for (var i = Backups - 1; i >= 1; i--)
        {
            var from = $"{path}.bak{i}";
            if (File.Exists(from)) File.Move(from, $"{path}.bak{i + 1}", overwrite: true);
        }
        File.Copy(path, path + ".bak1", overwrite: true);
    }

    /// <summary>Read the file, falling back to the newest readable backup. Null when nothing exists.</summary>
    public static byte[]? Read(string path, Func<byte[], bool>? validate = null)
    {
        foreach (var candidate in new[] { path }.Concat(Enumerable.Range(1, Backups).Select(i => $"{path}.bak{i}")))
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                var data = File.ReadAllBytes(candidate);
                if (validate == null || validate(data))
                {
                    if (candidate != path) Log.Warn("storage", $"{Path.GetFileName(path)} unreadable; recovered from {Path.GetFileName(candidate)}");
                    return data;
                }
                Log.Warn("storage", $"{Path.GetFileName(candidate)} failed validation");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warn("storage", $"cannot read {candidate}: {e.Message}");
            }
        }
        return null;
    }
}
