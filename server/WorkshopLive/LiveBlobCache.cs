using System.Text;
using Cnr.Core;

namespace Cnr.WorkshopLive;

/// <summary>
/// The bounded disk cache of official S3 objects (design §L.3.4): <c>workshop-live/cache/</c> in internal storage. One
/// file per object, named <c>{family}-{type}-{officialId}.bin</c>, with a side record <c>.tag</c> holding the item's
/// md5 (previews, icons, shadow Data) or version (share Data) at fetch time: a different tag later invalidates the
/// entry (md5 is a cache key, §0.1). Total size at most the configured MiB (LRU eviction by last use); one object at
/// most <see cref="MaxDataBytes"/> (Data) or <see cref="MaxImageBytes"/> (previews, icons). A cache hit needs no network
/// and also works when live is off or after the shutdown. Thread-safe; I/O errors are logged and treated as a miss.
/// </summary>
public sealed class LiveBlobCache
{
    public const int MaxDataBytes = 32 << 20, MaxImageBytes = 4 << 20;
    public const int MinMiB = 16, MaxMiB = 1024;

    private readonly string _dir;
    private readonly long _cap;
    private readonly object _lock = new();
    private Dictionary<string, (long Size, long Use)>? _index;
    private long _total, _clock;

    public LiveBlobCache(string dir, int capMiB)
    {
        _dir = dir;
        _cap = (long)Math.Clamp(capMiB, MinMiB, MaxMiB) << 20;
    }

    public long CapBytes => _cap;
    public long TotalBytes { get { lock (_lock) { Index(); return _total; } } }
    public int Count { get { lock (_lock) return Index().Count; } }

    /// <summary>The cached object for <paramref name="key"/>, or null. <paramref name="tag"/> "" (unknown) accepts any
    /// stored tag; a different known tag deletes the entry.</summary>
    public byte[]? Get(string key, string tag)
    {
        lock (_lock)
        {
            var idx = Index();
            if (!idx.TryGetValue(key, out var e)) return null;
            string bin = Bin(key), tagFile = TagPath(key);
            try
            {
                string stored = File.Exists(tagFile) ? File.ReadAllText(tagFile, Encoding.UTF8) : "";
                if (tag.Length > 0 && stored != tag) { Remove(key); return null; }
                var data = File.ReadAllBytes(bin);
                idx[key] = (e.Size, ++_clock);
                return data;
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                Log.Warn("live", $"cache read failed ({x.GetType().Name}); entry dropped");
                Remove(key);
                return null;
            }
        }
    }

    /// <summary>Store an object (atomic write) and evict the least recently used ones past the cap.</summary>
    public void Put(string key, string tag, byte[] data, bool image)
    {
        if (data.Length == 0 || data.Length > (image ? MaxImageBytes : MaxDataBytes) || data.Length > _cap) return;
        lock (_lock)
        {
            var idx = Index();
            try
            {
                if (idx.ContainsKey(key)) Remove(key);
                LiveFiles.WriteAtomic(Bin(key), data);
                LiveFiles.WriteAtomic(TagPath(key), Encoding.UTF8.GetBytes(tag));
                idx[key] = (data.Length, ++_clock);
                _total += data.Length;
            }
            catch (Exception x) when (x is IOException or UnauthorizedAccessException)
            {
                Log.Warn("live", $"cache write failed ({x.GetType().Name}: {x.Message})");
                Remove(key);
                return;
            }
            while (_total > _cap && idx.Count > 0)
            {
                var oldest = idx.MinBy(kv => kv.Value.Use).Key;
                Remove(oldest);
            }
        }
    }

    private void Remove(string key)
    {
        if (_index != null && _index.Remove(key, out var e)) _total -= e.Size;
        try { File.Delete(Bin(key)); File.Delete(TagPath(key)); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }

    private string Bin(string key) => Path.Combine(_dir, key + ".bin");
    private string TagPath(string key) => Path.Combine(_dir, key + ".tag");

    /// <summary>The index, read from the folder once (oldest file first, so the order of last use survives restarts
    /// approximately).</summary>
    private Dictionary<string, (long Size, long Use)> Index()
    {
        if (_index != null) return _index;
        _index = new Dictionary<string, (long, long)>(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(_dir)) return _index;
            foreach (var f in new DirectoryInfo(_dir).GetFiles("*.bin").OrderBy(f => f.LastWriteTimeUtc))
            {
                _index[Path.GetFileNameWithoutExtension(f.Name)] = (f.Length, ++_clock);
                _total += f.Length;
            }
            foreach (var t in new DirectoryInfo(_dir).GetFiles("*.tmp")) { try { t.Delete(); } catch (IOException) { } }
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Log.Warn("live", $"cache folder unreadable: {x.Message}"); }
        while (_total > _cap && _index.Count > 0) Remove(_index.MinBy(kv => kv.Value.Use).Key);
        return _index;
    }
}
