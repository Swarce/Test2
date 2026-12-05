namespace Cnr.Patcher.Zip;

public enum ZipMethod : ushort { Stored = 0, Deflated = 8 }

/// <summary>One entry as described by the central directory of an existing archive.</summary>
public sealed record ZipEntryInfo(
    string Name,
    ushort Flags,
    ushort Method,
    ushort DosTime,
    ushort DosDate,
    uint Crc,
    long CompressedSize,
    long UncompressedSize,
    long LocalHeaderOffset,
    uint ExternalAttributes,
    ushort VersionMadeBy)
{
    /// <summary>Offset of the entry's (compressed) data; filled in when the local header is read.</summary>
    public long DataOffset { get; init; } = -1;

    public bool IsDirectory => Name.EndsWith('/');
}

public sealed class ZipFormatException(string message) : Exception(message);
