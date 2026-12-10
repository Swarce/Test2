using System.Globalization;
using Cnr.Official.Platform;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cnr.Official.Guest;

/// <summary>guest.json is missing fields, has a wrong format or a bad value. Nothing is sent; the player is told.</summary>
public sealed class GuestFileInvalid(string message) : Exception(message);

/// <summary>Why a stored guest may never log in again (design §6A.4 <c>unusable</c>).</summary>
public sealed record GuestUnusable(string StateCode, DateTimeOffset Utc);

/// <summary>
/// The ONE throwaway guest of a guest folder (design §6A.1, §6A.4, §L.3.9; user decisions D4 / D5.1 of 2026-12-10),
/// stored in <c>guest.json</c> inside that folder (the PC tool: <c>&lt;out&gt;/guest/</c>; the phone:
/// <c>&lt;files&gt;/cnr-data/workshop-live/</c>):
/// <list type="bullet">
/// <item>R: 16 random bytes from an <see cref="IRandomSource"/> (the phone: /dev/urandom; the PC: a CSPRNG), as 32
/// lowercase hex characters, never derived from the PC, the player, the phone or the time.
/// R is the visitor account name, its password and the device id, the stock invariant (V);</item>
/// <item>the generic device strings and the Greetings channel, copied in at creation so every rerun sends the same
/// bytes;</item>
/// <item><c>kbeLoginCompleted</c>, the UTC times of the last logins, the last outcome name and, after a lock or ban
/// code, <c>unusable</c>.</item>
/// </list>
/// It is created once and never replaced automatically. It is saved (temp file, flush, rename) BEFORE the first
/// account login, so an official account can never be orphaned by a lost R. <see cref="ToString"/> never prints R.
/// </summary>
public sealed partial class GuestIdentity
{
    public const string FileName = "guest.json";
    public const string Format = "cnr-workshop-guest";
    public const int FormatVersion = 1;

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    internal static partial Regex IdShape();

    /// <summary>R. Internal: only the two request builders and the gates read it.</summary>
    internal string Id { get; }
    /// <summary>The stock Greetings channel (the app's business id, checked against
    /// <see cref="GuestConstants.BusinessIdSha256"/>).</summary>
    internal string BusinessId { get; }
    public string OperatingSystem { get; }
    public string DeviceModel { get; }
    public string GraphicsVendor { get; }
    public string ProcessorType { get; }
    public DateTimeOffset CreatedUtc { get; }
    public bool KbeLoginCompleted { get; private set; }
    public IReadOnlyList<DateTimeOffset> LoginUtc => _logins;
    public string? LastOutcome { get; private set; }
    public GuestUnusable? Unusable { get; private set; }

    private readonly List<DateTimeOffset> _logins;

    private GuestIdentity(string id, string businessId, string os, string model, string vendor, string cpu,
        DateTimeOffset created, bool kbeDone, List<DateTimeOffset> logins, string? lastOutcome, GuestUnusable? unusable)
    {
        Id = id; BusinessId = businessId; OperatingSystem = os; DeviceModel = model; GraphicsVendor = vendor;
        ProcessorType = cpu; CreatedUtc = created; KbeLoginCompleted = kbeDone; _logins = logins;
        LastOutcome = lastOutcome; Unusable = unusable;
    }

    /// <summary>A new guest with a fresh random R (16 bytes from <paramref name="random"/>). Nothing is written until
    /// <see cref="Save"/>.</summary>
    public static GuestIdentity Create(string businessId, DateTimeOffset now, IRandomSource random)
    {
        if (!BusinessIdSource.IsStock(businessId)) throw new ArgumentException("the business id is not the stock value");
        Span<byte> raw = stackalloc byte[16];
        random.Fill(raw);
        // an all-equal buffer means a broken source (a zero-filled or constant stub); never make R from it
        if (raw.IndexOfAnyExcept(raw[0]) < 0) throw new IOException("the random source returned 16 equal bytes; no guest id is made from that");
        string r = Convert.ToHexStringLower(raw);
        return new GuestIdentity(r, businessId, GuestConstants.DefaultOperatingSystem, GuestConstants.DefaultDeviceModel,
            GuestConstants.DefaultGraphicsVendor, GuestConstants.DefaultProcessorType, now, false, new(), null, null);
    }

    /// <summary>Tests and the dry run only: an identity with a given R and no file behind it.</summary>
    internal static GuestIdentity ForTest(string r, string businessId, DateTimeOffset created, bool kbeDone = false)
    {
        if (!IdShape().IsMatch(r)) throw new ArgumentException("R must be 32 lowercase hex characters");
        return new GuestIdentity(r, businessId, GuestConstants.DefaultOperatingSystem, GuestConstants.DefaultDeviceModel,
            GuestConstants.DefaultGraphicsVendor, GuestConstants.DefaultProcessorType, created, kbeDone, new(), null, null);
    }

    /// <summary>guest.json inside the guest folder <paramref name="guestDir"/>.</summary>
    public static string PathIn(string guestDir) => Path.Combine(guestDir, FileName);

    /// <summary>The stored guest of the guest folder <paramref name="guestDir"/>, or null when there is none yet. Throws
    /// <see cref="GuestFileInvalid"/> for a file that exists but cannot be used (it is never replaced).</summary>
    public static GuestIdentity? Load(string guestDir)
    {
        var path = PathIn(guestDir);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            var e = doc.RootElement;
            if (Str(e, "format") != Format || !e.TryGetProperty("formatVersion", out var fv) || fv.GetInt32() != FormatVersion)
                throw new GuestFileInvalid("guest.json has an unknown format or version");
            string id = Str(e, "deviceId") ?? "";
            if (!IdShape().IsMatch(id)) throw new GuestFileInvalid("guest.json: the guest id is not 32 lowercase hex characters");
            string biz = Str(e, "greetingsChannel") ?? "";
            if (!BusinessIdSource.IsStock(biz)) throw new GuestFileInvalid("guest.json: the Greetings channel is not the stock value");
            string os = Need(e, "operatingSystem"), model = Need(e, "deviceModel"), vendor = Need(e, "graphicsVendor"), cpu = Need(e, "processorType");
            foreach (var s in new[] { os, model, vendor, cpu })
                if (s.Length is 0 or > 128 || s.Any(c => c is < ' ' or > '~')) throw new GuestFileInvalid("guest.json: a device string is not printable ASCII");
            var created = Time(Need(e, "createdUtc"));
            bool kbe = e.TryGetProperty("kbeLoginCompleted", out var k) && k.ValueKind == JsonValueKind.True;
            var logins = new List<DateTimeOffset>();
            if (e.TryGetProperty("loginUtc", out var lu) && lu.ValueKind == JsonValueKind.Array)
                foreach (var x in lu.EnumerateArray()) logins.Add(Time(x.GetString() ?? ""));
            string? last = Str(e, "lastOutcome");
            GuestUnusable? un = null;
            if (e.TryGetProperty("unusable", out var u) && u.ValueKind == JsonValueKind.Object)
                un = new GuestUnusable(Need(u, "stateCode"), Time(Need(u, "utc")));
            return new GuestIdentity(id, biz, os, model, vendor, cpu, created, kbe, logins, last, un);
        }
        catch (Exception x) when (x is JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            throw new GuestFileInvalid("guest.json cannot be read: " + x.Message);
        }
    }

    /// <summary>Atomic save: a temp file in the same folder, flushed to disk, then renamed over guest.json.</summary>
    public void Save(string guestDir)
    {
        var path = PathIn(guestDir);
        Directory.CreateDirectory(guestDir);
        AtomicFile.Write(path, ToJson());
    }

    /// <summary>Logins whose time lies in the 24 hours before <paramref name="now"/>.</summary>
    public int LoginsInLast24h(DateTimeOffset now) => _logins.Count(t => t <= now && now - t < TimeSpan.FromHours(24));

    internal void RecordLogin(DateTimeOffset now)
    {
        _logins.Add(now);
        while (_logins.Count > GuestConstants.LoginHistory) _logins.RemoveAt(0);
    }

    internal void MarkKbeLoginCompleted() => KbeLoginCompleted = true;
    internal void SetLastOutcome(string outcome) => LastOutcome = outcome;
    internal void MarkUnusable(string stateCode, DateTimeOffset now) => Unusable ??= new GuestUnusable(stateCode, now);

    public override string ToString() => $"guest (id hidden; created {Iso(CreatedUtc)}; kbeLoginCompleted {KbeLoginCompleted})";

    internal byte[] ToJson()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", Format);
            w.WriteNumber("formatVersion", FormatVersion);
            w.WriteString("note", "The throwaway workshop guest of this install or folder (random id, generic device strings). " +
                                  "Not your account and nothing about you, but do not post this file.");
            w.WriteString("deviceId", Id);
            w.WriteString("greetingsChannel", BusinessId);
            w.WriteString("operatingSystem", OperatingSystem);
            w.WriteString("deviceModel", DeviceModel);
            w.WriteString("graphicsVendor", GraphicsVendor);
            w.WriteString("processorType", ProcessorType);
            w.WriteString("createdUtc", Iso(CreatedUtc));
            w.WriteBoolean("kbeLoginCompleted", KbeLoginCompleted);
            w.WriteStartArray("loginUtc");
            foreach (var t in _logins) w.WriteStringValue(Iso(t));
            w.WriteEndArray();
            if (LastOutcome != null) w.WriteString("lastOutcome", LastOutcome);
            if (Unusable != null)
            {
                w.WriteStartObject("unusable");
                w.WriteString("stateCode", Unusable.StateCode);
                w.WriteString("utc", Iso(Unusable.Utc));
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    internal static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    internal static DateTimeOffset Time(string s) =>
        DateTimeOffset.ParseExact(s, "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Need(JsonElement e, string name) => Str(e, name) ?? throw new GuestFileInvalid($"guest.json: \"{name}\" is missing");
}

/// <summary>Write a file atomically: temp file in the same folder, flushed to disk, renamed over the target.</summary>
internal static class AtomicFile
{
    public static void Write(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}
