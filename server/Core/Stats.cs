using System.Collections.Concurrent;

namespace Cnr.Core;

/// <summary>Counters for the periodic [status] line.</summary>
public static class Stats
{
    private static readonly ConcurrentDictionary<string, long> Counters = new();

    public static void Inc(string name, long by = 1) => Counters.AddOrUpdate(name, by, (_, v) => v + by);

    public static long Get(string name) => Counters.TryGetValue(name, out var v) ? v : 0;

    public static string Line() =>
        string.Join(' ', Counters.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
}
