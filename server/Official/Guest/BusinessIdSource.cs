using System.IO.Compression;
using System.Text;
using Cnr.Official.Platform;

namespace Cnr.Official.Guest;

/// <summary>
/// Where the stock Greetings channel (the app's public 32-character business id, guest_account §2.4) comes from.
/// The value is a constant of the game binary and is NOT in the repository (design §21 O1b is an open user
/// decision). It is read at run time from the player's own copy: on the PC the player types it (<c>--business-id</c>)
/// or points the tool at their own game file; on the phone (design §L.1.2) the embedded server passes its candidate
/// files (Unity's extracted <c>files/il2cpp/Metadata/global-metadata.dat</c>, then the installed base.apk). A file is
/// scanned for a 32-character lowercase hex run whose SHA-256 (managed, <see cref="Sha256"/>) is
/// <see cref="GuestConstants.BusinessIdSha256"/>. Only the exact stock value is accepted, never a guess. It is needed
/// once, when the guest is created; guest.json keeps it.
/// </summary>
public static class BusinessIdSource
{
    private const string MetadataSuffix = "global-metadata.dat";

    /// <summary>The hash the value must have. Always <see cref="GuestConstants.BusinessIdSha256"/> in the program;
    /// the test assembly sets it once, at load, to the hash of a synthetic value (the real value is not in the
    /// repository, so no test can contain it).</summary>
    internal static string ExpectedSha256 = GuestConstants.BusinessIdSha256;

    /// <summary>True for exactly the stock value.</summary>
    public static bool IsStock(string? value) =>
        value is { Length: 32 } && GuestIdentity.IdShape().IsMatch(value)
        && Sha256.HexLower(Encoding.ASCII.GetBytes(value)) == ExpectedSha256;

    /// <summary>The first candidate file (in order) that holds the stock value; missing or unreadable files are
    /// skipped. Null when none has it (the caller then reports NO_BUSINESS_ID and logs in with nothing).</summary>
    public static string? FromCandidates(IEnumerable<string> paths)
    {
        foreach (var p in paths)
        {
            if (string.IsNullOrEmpty(p) || !File.Exists(p)) continue;
            try
            {
                var v = FromGameFile(p);
                if (v != null) return v;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return null;
    }

    /// <summary>Find the value in a game file (.xapk / .apk / global-metadata.dat). Returns null when absent.</summary>
    public static string? FromGameFile(string path) => FromGameFile(path, ExpectedSha256);

    internal static string? FromGameFile(string path, string sha256)
    {
        using var fs = File.OpenRead(path);
        return FromStream(fs, Path.GetFileName(path), depth: 0, sha256);
    }

    private static string? FromStream(Stream s, string name, int depth, string sha256)
    {
        if (name.EndsWith(MetadataSuffix, StringComparison.OrdinalIgnoreCase)) return Scan(s, sha256);
        if (depth > 1) return null;
        // a zip (.xapk holds .apk files; an .apk holds the metadata)
        Stream seekable = s;
        string? tmp = null;
        try
        {
            if (!s.CanSeek)
            {
                tmp = Path.GetTempFileName();
                using (var t = File.Create(tmp)) s.CopyTo(t);
                seekable = File.OpenRead(tmp);
            }
            ZipArchive zip;
            try { zip = new ZipArchive(seekable, ZipArchiveMode.Read, leaveOpen: true); }
            catch (InvalidDataException) { return null; }
            using (zip)
            {
                var meta = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith("Metadata/" + MetadataSuffix, StringComparison.Ordinal));
                if (meta != null) { using var ms = meta.Open(); return Scan(ms, sha256); }
                // .xapk: the base APK first (the largest .apk), then the others
                foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".apk", StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.Length))
                {
                    using var es = e.Open();
                    var found = FromStream(es, e.FullName, depth + 1, sha256);
                    if (found != null) return found;
                }
            }
            return null;
        }
        finally
        {
            if (!ReferenceEquals(seekable, s)) seekable.Dispose();
            if (tmp != null) try { File.Delete(tmp); } catch (IOException) { }
        }
    }

    /// <summary>Stream scan: every 32-byte window inside a run of lowercase hex characters is hashed.</summary>
    internal static string? Scan(Stream s, string sha256)
    {
        var buf = new byte[1 << 16];
        var window = new byte[32];
        int run = 0; // length of the current lowercase-hex run, capped at 32 (window holds its last 32 bytes)
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < n; i++)
            {
                byte b = buf[i];
                if (b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'f'))
                {
                    if (run < 32) window[run++] = b;
                    else { Buffer.BlockCopy(window, 1, window, 0, 31); window[31] = b; }
                    if (run == 32 && Sha256.HexLower(window) == sha256)
                        return Encoding.ASCII.GetString(window);
                }
                else run = 0;
            }
        }
        return null;
    }
}
