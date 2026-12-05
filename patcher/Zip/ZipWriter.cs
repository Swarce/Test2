using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Cnr.Patcher.Zip;

/// <summary>
/// Writes an APK-friendly zip: no data descriptors, no zip64, and stored entries aligned the way
/// zipalign does it (4 bytes, or 16 KiB for stored native libraries) using the 0xD935 alignment extra.
/// Unchanged entries are copied byte for byte from a <see cref="ZipReader"/>.
/// </summary>
public sealed class ZipWriter : IDisposable
{
    public const ushort DefaultDosTime = 0x0820; // 01:01:00
    public const ushort DefaultDosDate = 0x0221; // 1981-01-01
    private const ushort AlignmentExtraId = 0xD935;
    private const int StoredAlign = 4, SharedLibAlign = 16384;

    private readonly Stream output;
    private readonly List<(ZipEntryInfo Entry, long Offset)> written = [];
    private readonly HashSet<string> names = new(StringComparer.Ordinal);

    public ZipWriter(Stream output) { this.output = output; }

    public IReadOnlyCollection<string> Names => names;

    public void CopyFrom(ZipReader source, ZipEntryInfo e)
    {
        var header = e with { Flags = (ushort)(e.Flags & ~0x0008) }; // sizes are known: no data descriptor
        WriteLocalHeader(header, out var offset);
        source.CopyRaw(e, output);
        written.Add((header, offset));
    }

    public void Add(string name, ReadOnlySpan<byte> data, ZipMethod method, ushort dosTime = DefaultDosTime, ushort dosDate = DefaultDosDate)
    {
        var crc = Crc32.Compute(data);
        byte[] payload;
        if (method == ZipMethod.Stored) payload = data.ToArray();
        else
        {
            using var ms = new MemoryStream();
            using (var deflate = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true)) deflate.Write(data);
            payload = ms.ToArray();
        }
        var e = new ZipEntryInfo(name, 0x0800 /* UTF-8 names */, (ushort)method, dosTime, dosDate, crc,
            payload.Length, data.Length, 0, 0, 0x0314 /* unix, 2.0 */);
        WriteLocalHeader(e, out var offset);
        output.Write(payload);
        written.Add((e, offset));
    }

    private void WriteLocalHeader(ZipEntryInfo e, out long offset)
    {
        if (!names.Add(e.Name)) throw new ZipFormatException($"duplicate entry {e.Name}");
        offset = output.Position;
        if (offset > uint.MaxValue - (1L << 20)) throw new ZipFormatException("output would need zip64, which is not supported");
        var name = Encoding.UTF8.GetBytes(e.Name);
        var extraLen = 0;
        if (e.Method == (ushort)ZipMethod.Stored) // zipalign checks directory entries too
        {
            var align = e.Name.EndsWith(".so", StringComparison.Ordinal) ? SharedLibAlign : StoredAlign;
            var dataStart = offset + 30 + name.Length;
            var pad = (int)((align - dataStart % align) % align);
            extraLen = pad;
            while (extraLen != 0 && extraLen < 6) extraLen += align; // the 0xD935 record needs at least 6 bytes
        }
        Span<byte> h = stackalloc byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x04034b50);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], e.Method == 0 ? (ushort)10 : (ushort)20);
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], e.Flags);
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], e.Method);
        BinaryPrimitives.WriteUInt16LittleEndian(h[10..], e.DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(h[12..], e.DosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], e.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], checked((uint)e.CompressedSize));
        BinaryPrimitives.WriteUInt32LittleEndian(h[22..], checked((uint)e.UncompressedSize));
        BinaryPrimitives.WriteUInt16LittleEndian(h[26..], checked((ushort)name.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(h[28..], checked((ushort)extraLen));
        output.Write(h);
        output.Write(name);
        if (extraLen > 0)
        {
            var extra = new byte[extraLen];
            BinaryPrimitives.WriteUInt16LittleEndian(extra, AlignmentExtraId);
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(2), (ushort)(extraLen - 4));
            var align = e.Name.EndsWith(".so", StringComparison.Ordinal) ? SharedLibAlign : StoredAlign;
            BinaryPrimitives.WriteUInt16LittleEndian(extra.AsSpan(4), (ushort)align);
            output.Write(extra);
        }
    }

    /// <summary>Writes the central directory and end record. The writer must not be used afterwards.</summary>
    public void Finish()
    {
        var cdStart = output.Position;
        Span<byte> c = stackalloc byte[46];
        foreach (var (e, offset) in written)
        {
            var name = Encoding.UTF8.GetBytes(e.Name);
            c.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(c, 0x02014b50);
            BinaryPrimitives.WriteUInt16LittleEndian(c[4..], e.VersionMadeBy == 0 ? (ushort)0x0314 : e.VersionMadeBy);
            BinaryPrimitives.WriteUInt16LittleEndian(c[6..], e.Method == 0 ? (ushort)10 : (ushort)20);
            BinaryPrimitives.WriteUInt16LittleEndian(c[8..], e.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(c[10..], e.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(c[12..], e.DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(c[14..], e.DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(c[16..], e.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(c[20..], checked((uint)e.CompressedSize));
            BinaryPrimitives.WriteUInt32LittleEndian(c[24..], checked((uint)e.UncompressedSize));
            BinaryPrimitives.WriteUInt16LittleEndian(c[28..], checked((ushort)name.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(c[38..], e.ExternalAttributes);
            BinaryPrimitives.WriteUInt32LittleEndian(c[42..], checked((uint)offset));
            output.Write(c);
            output.Write(name);
        }
        var cdSize = output.Position - cdStart;
        if (written.Count >= 0xFFFF || output.Position >= uint.MaxValue)
            throw new ZipFormatException("output would need zip64, which is not supported");
        Span<byte> end = stackalloc byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054b50);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], (ushort)written.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], (ushort)written.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], (uint)cdStart);
        output.Write(end);
        output.Flush();
    }

    public void Dispose() => output.Dispose();
}
