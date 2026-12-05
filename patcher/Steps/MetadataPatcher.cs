using System.Buffers.Binary;
using System.Text;

namespace Cnr.Patcher.Steps;

public sealed record LiteralRewrite(int Index, string Original, string Replacement);

public sealed class MetadataPatchException(string message) : Exception(message);

/// <summary>
/// Rewrites string literals in IL2CPP <c>global-metadata.dat</c>. The literal table is an array of
/// <c>{uint32 length, int32 dataIndex}</c> pairs pointing into the literal data blob. A replacement that is
/// no longer than the original is written over the original bytes and the entry's length is shortened, so
/// nothing else in the file moves. Only exact, unique, non-overlapping matches are rewritten.
/// </summary>
public static class MetadataPatcher
{
    public const uint Sanity = 0xFAB11BAF;
    public const string MetadataPath = "assets/bin/Data/Managed/Metadata/global-metadata.dat";

    /// <summary>The front-service ("router") URLs compiled into 18.6.0. See docs/research/02-boot-and-router.md.</summary>
    public static readonly string[] RouterUrls =
    [
        "https://proxy.riovox.com:15030",
        "https://cnrfps-ga.jdgames.us:15030",
        "https://cnrfps.riovox.com:15030",
    ];

    /// <summary>SHA-256 of the unmodified metadata of 18.6.0 (versionCode 1362), the build this project targets.</summary>
    public const string KnownSha256 = "58ff870e15cf4f091ae377e2eca2ab2a044c16210cd0c3660071640e5f2f95dc";

    public static int Version(ReadOnlySpan<byte> metadata) =>
        metadata.Length >= 8 ? BinaryPrimitives.ReadInt32LittleEndian(metadata[4..]) : -1;

    /// <summary>Rewrites every literal in <paramref name="originals"/> to <paramref name="replacement"/> in place.</summary>
    public static List<LiteralRewrite> Rewrite(byte[] metadata, IReadOnlyList<string> originals, string replacement)
    {
        if (metadata.Length < 64 || BinaryPrimitives.ReadUInt32LittleEndian(metadata) != Sanity)
            throw new MetadataPatchException("not an IL2CPP global-metadata.dat (bad magic)");
        var version = Version(metadata);
        if (version < 24 || version > 31)
            throw new MetadataPatchException($"metadata version {version} is not supported (expected 24..31)");

        var tableOffset = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(8));
        var tableSize = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(12));
        var dataOffset = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(16));
        var dataSize = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(20));
        if (tableOffset < 0 || tableSize < 0 || tableSize % 8 != 0 || (long)tableOffset + tableSize > metadata.Length
            || dataOffset < 0 || dataSize < 0 || (long)dataOffset + dataSize > metadata.Length)
            throw new MetadataPatchException("string literal tables are out of range");

        var count = tableSize / 8;
        var lengths = new uint[count];
        var indices = new int[count];
        for (var i = 0; i < count; i++)
        {
            lengths[i] = BinaryPrimitives.ReadUInt32LittleEndian(metadata.AsSpan(tableOffset + i * 8));
            indices[i] = BinaryPrimitives.ReadInt32LittleEndian(metadata.AsSpan(tableOffset + i * 8 + 4));
            if (indices[i] < 0 || indices[i] + (long)lengths[i] > dataSize)
                throw new MetadataPatchException($"string literal #{i} is out of range");
        }

        var newBytes = Encoding.UTF8.GetBytes(replacement);
        var results = new List<LiteralRewrite>();
        foreach (var original in originals)
        {
            var want = Encoding.UTF8.GetBytes(original);
            if (newBytes.Length > want.Length)
                throw new MetadataPatchException($"replacement '{replacement}' is longer than '{original}'");
            var hits = new List<int>();
            for (var i = 0; i < count; i++)
                if (lengths[i] == want.Length && metadata.AsSpan(dataOffset + indices[i], want.Length).SequenceEqual(want))
                    hits.Add(i);
            if (hits.Count != 1)
                throw new MetadataPatchException(hits.Count == 0
                    ? $"literal '{original}' not found: this is not the expected game build, or it is already patched"
                    : $"literal '{original}' appears {hits.Count} times; refusing an ambiguous rewrite");
            var idx = hits[0];
            long start = indices[idx], end = start + want.Length;
            for (var j = 0; j < count; j++)
                if (j != idx && lengths[j] != 0 && indices[j] < end && indices[j] + (long)lengths[j] > start)
                    throw new MetadataPatchException($"literal '{original}' shares bytes with literal #{j}; refusing");

            var at = dataOffset + indices[idx];
            newBytes.CopyTo(metadata, at);
            metadata.AsSpan(at + newBytes.Length, want.Length - newBytes.Length).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(metadata.AsSpan(tableOffset + idx * 8), (uint)newBytes.Length);
            lengths[idx] = (uint)newBytes.Length;
            results.Add(new LiteralRewrite(idx, original, replacement));
        }
        return results;
    }

    /// <summary>Reads literal <paramref name="index"/> (for verification).</summary>
    public static string ReadLiteral(ReadOnlySpan<byte> metadata, int index)
    {
        var tableOffset = BinaryPrimitives.ReadInt32LittleEndian(metadata[8..]);
        var dataOffset = BinaryPrimitives.ReadInt32LittleEndian(metadata[16..]);
        var len = BinaryPrimitives.ReadUInt32LittleEndian(metadata[(tableOffset + index * 8)..]);
        var di = BinaryPrimitives.ReadInt32LittleEndian(metadata[(tableOffset + index * 8 + 4)..]);
        return Encoding.UTF8.GetString(metadata.Slice(dataOffset + di, (int)len));
    }
}
