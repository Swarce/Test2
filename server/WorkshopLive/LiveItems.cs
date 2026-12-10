namespace Cnr.WorkshopLive;

/// <summary>A small thread-safe LRU map (the live item cache and list table are bounded, design §L.3.3).</summary>
internal sealed class Lru<TKey, TValue>(int capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = new();
    private readonly LinkedList<(TKey Key, TValue Value)> _order = new();
    private readonly object _lock = new();

    public int Count { get { lock (_lock) return _map.Count; } }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                value = node.Value.Value;
                return true;
            }
        }
        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var old)) _order.Remove(old);
            var node = _order.AddFirst((key, value));
            _map[key] = node;
            while (_map.Count > capacity && _order.Last is { } last)
            {
                _order.RemoveLast();
                _map.Remove(last.Value.Key);
            }
        }
    }

    public TValue GetOrAdd(TKey key, Func<TValue> make)
    {
        lock (_lock)
        {
            if (TryGet(key, out var v)) return v;
            v = make();
            Set(key, v);
            return v;
        }
    }

    public List<TValue> Values() { lock (_lock) return _order.Select(n => n.Value).ToList(); }
}

/// <summary>
/// The in-memory item cache (design §L.3.3 <c>LiveItems</c>): every official ShareFileData / ShadowFileData /
/// UserInfoData seen, keyed by OFFICIAL id, raw as served (never changed; the rewrite happens on serve), LRU
/// <see cref="Capacity"/> per kind. The creator of a listed share is cached too, so creator names need no extra read.
/// </summary>
internal sealed class LiveItems
{
    public const int Capacity = 5000;
    public Lru<ulong, byte[]> Shares { get; } = new(Capacity);
    public Lru<ulong, byte[]> Shadows { get; } = new(Capacity);
    public Lru<ulong, byte[]> Users { get; } = new(Capacity);
}

/// <summary>
/// One live list (design §L.3.3): the official items fetched so far, deduplicated by id (official boards shift while
/// paging), the next official position (the cursor + magicNumbers of A1/A2, the u64 cursor of A9, or start for
/// A3-A5), whether the official list ended (a short page, or no further cursor) and when page 1 was fetched (TTL).
/// Only the list's own lock guards it.
/// </summary>
internal sealed class LiveList
{
    public const int MaxItems = 600;
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    /// <summary>A list past its TTL whose refresh is not possible now (no login permitted: the spacing, the settle window,
    /// a "still held" backoff, the caps) is served as it is, stale, up to this age; older, it is dropped and the request
    /// is answered local-only (embLIVE2 F3; I).</summary>
    public static readonly TimeSpan StaleMax = TimeSpan.FromMinutes(60);

    public SemaphoreSlim Lock { get; } = new(1, 1);
    public List<byte[]> Items { get; } = new();
    public HashSet<ulong> Ids { get; } = new();
    public int Cursor { get; set; }
    public IReadOnlyList<ulong> Magic { get; set; } = [];
    public ulong Cursor64 { get; set; }
    public int Start { get; set; }
    public bool Exhausted { get; set; }
    public DateTimeOffset FetchedUtc { get; set; } = DateTimeOffset.MinValue;

    /// <summary>Everything <see cref="Reset"/> clears, to put back when a refresh brought nothing.</summary>
    public sealed record Saved(List<byte[]> Items, HashSet<ulong> Ids, int Cursor, IReadOnlyList<ulong> Magic, ulong Cursor64,
        int Start, bool Exhausted, DateTimeOffset FetchedUtc);

    public Saved Save() => new(Items.ToList(), Ids.ToHashSet(), Cursor, Magic, Cursor64, Start, Exhausted, FetchedUtc);

    public void Restore(Saved s)
    {
        Items.Clear(); Items.AddRange(s.Items);
        Ids.Clear(); Ids.UnionWith(s.Ids);
        Cursor = s.Cursor; Magic = s.Magic; Cursor64 = s.Cursor64; Start = s.Start; Exhausted = s.Exhausted; FetchedUtc = s.FetchedUtc;
    }

    public void Reset()
    {
        Items.Clear(); Ids.Clear(); Cursor = 0; Magic = []; Cursor64 = 0; Start = 0; Exhausted = false;
        FetchedUtc = DateTimeOffset.MinValue;
    }
}
