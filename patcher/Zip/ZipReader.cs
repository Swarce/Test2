using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Cnr.Patcher.Zip;

/// <summary>
/// Minimal read-only zip reader for APKs. It exposes each entry's raw (still compressed) bytes, so a
/// writer can copy unchanged entries without recompressing them. Zip64 and encrypted archives are refused.
/// </summary>
public sealed class ZipReader : IDisposable
{
    private const uint EocdSig = 0x06054b50, CdSig = 0x02014b50, LocalSig = 0x04034b50, Zip64LocatorSig = 0x07064b50;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly Stream stream;
    private readonly bool ownsStream;

    public IReadOnlyList<ZipEntryInfo> Entries { get; }
    public string Source { get; }

    public static ZipReader Open(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), true, path);

    public ZipReader(Stream stream, bool ownsStream, string source = "<stream>")
    {
        this.stream = stream;
        this.ownsStream = ownsStream;
        Source = source;
        Entries = ReadCentralDirectory();
    }

    public ZipEntryInfo? Find(string name) => Entries.FirstOrDefault(e => e.Name == name);

    private List<ZipEntryInfo> ReadCentralDirectory()
    {
        var len = stream.Length;
        if (len < 22) throw new ZipFormatException($"{Source}: too small to be a zip file");
        var tailLen = (int)Math.Min(len, 22 + 0xFFFF);
        var tail = ReadAt(len - tailLen, tailLen);
        var eocd = -1;
        for (var i = tail.Length - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EocdSig) { eocd = i; break; }
        if (eocd < 0) throw new ZipFormatException($"{Source}: end of central directory not found");
        if (eocd >= 20 && BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd - 20)) == Zip64LocatorSig)
            throw new ZipFormatException($"{Source}: zip64 archives are not supported");

        var e = tail.AsSpan(eocd);
        var diskNo = BinaryPrimitives.ReadUInt16LittleEndian(e[4..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(e[10..]);
        var cdSize = BinaryPrimitives.ReadUInt32LittleEndian(e[12..]);
        var cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(e[16..]);
        if (diskNo != 0) throw new ZipFormatException($"{Source}: multi-disk archives are not supported");
        if (count == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF)
            throw new ZipFormatException($"{Source}: zip64 archives are not supported");
        if (cdOffset + (long)cdSize > len) throw new ZipFormatException($"{Source}: central directory out of range");

        var cd = ReadAt(cdOffset, (int)cdSize);
        var list = new List<ZipEntryInfo>(count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var p = 0;
        for (var i = 0; i < count; i++)
        {
            if (p + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p)) != CdSig)
                throw new ZipFormatException($"{Source}: bad central directory entry #{i}");
            var s = cd.AsSpan(p);
            var madeBy = BinaryPrimitives.ReadUInt16LittleEndian(s[4..]);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(s[8..]);
            var method = BinaryPrimitives.ReadUInt16LittleEndian(s[10..]);
            var time = BinaryPrimitives.ReadUInt16LittleEndian(s[12..]);
            var date = BinaryPrimitives.ReadUInt16LittleEndian(s[14..]);
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
            var csize = BinaryPrimitives.ReadUInt32LittleEndian(s[20..]);
            var usize = BinaryPrimitives.ReadUInt32LittleEndian(s[24..]);
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(s[28..]);
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(s[30..]);
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(s[32..]);
            var extAttr = BinaryPrimitives.ReadUInt32LittleEndian(s[38..]);
            var localOff = BinaryPrimitives.ReadUInt32LittleEndian(s[42..]);
            if (p + 46 + nameLen + extraLen + commentLen > cd.Length)
                throw new ZipFormatException($"{Source}: truncated central directory entry #{i}");
            string name;
            try { name = StrictUtf8.GetString(s.Slice(46, nameLen)); }
            catch (DecoderFallbackException) { throw new ZipFormatException($"{Source}: entry #{i} has a name that is not UTF-8; refusing to rename it"); }
            if ((flags & 1) != 0) throw new ZipFormatException($"{Source}: encrypted entry {name}");
            if (csize == 0xFFFFFFFF || usize == 0xFFFFFFFF || localOff == 0xFFFFFFFF)
                throw new ZipFormatException($"{Source}: zip64 entry {name} is not supported");
            if (method != 0 && method != 8) throw new ZipFormatException($"{Source}: unsupported method {method} for {name}");
            if (!names.Add(name)) throw new ZipFormatException($"{Source}: duplicate entry {name}");
            var info = new ZipEntryInfo(name, flags, method, time, date, crc, csize, usize, localOff, extAttr, madeBy);
            list.Add(info with { DataOffset = LocateData(info) });
            p += 46 + nameLen + extraLen + commentLen;
        }
        return list;
    }

    private long LocateData(ZipEntryInfo e)
    {
        var h = ReadAt(e.LocalHeaderOffset, 30);
        if (BinaryPrimitives.ReadUInt32LittleEndian(h) != LocalSig)
            throw new ZipFormatException($"{Source}: bad local header for {e.Name}");
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(26));
        var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(28));
        var data = e.LocalHeaderOffset + 30 + nameLen + extraLen;
        if (data + e.CompressedSize > stream.Length)
            throw new ZipFormatException($"{Source}: data for {e.Name} runs past the end of the file");
        return data;
    }

    private byte[] ReadAt(long offset, int count)
    {
        var buf = new byte[count];
        stream.Position = offset;
        stream.ReadExactly(buf);
        return buf;
    }

    /// <summary>Copies the entry's raw compressed bytes to <paramref name="dest"/>.</summary>
    public void CopyRaw(ZipEntryInfo e, Stream dest)
    {
        stream.Position = e.DataOffset;
        var remaining = e.CompressedSize;
        var buf = new byte[1 << 16];
        while (remaining > 0)
        {
            var n = stream.Read(buf, 0, (int)Math.Min(buf.Length, remaining));
            if (n <= 0) throw new ZipFormatException($"{Source}: unexpected end of data in {e.Name}");
            dest.Write(buf, 0, n);
            remaining -= n;
        }
    }

    /// <summary>Returns the entry's uncompressed bytes, checking size and CRC.</summary>
    public byte[] ReadAll(ZipEntryInfo e)
    {
        if (e.UncompressedSize > int.MaxValue) throw new ZipFormatException($"{e.Name} is too large to load");
        var raw = ReadAt(e.DataOffset, checked((int)e.CompressedSize));
        byte[] data;
        if (e.Method == (ushort)ZipMethod.Stored) data = raw;
        else
        {
            data = new byte[e.UncompressedSize];
            using var inflate = new DeflateStream(new MemoryStream(raw), CompressionMode.Decompress);
            inflate.ReadExactly(data);
        }
        if (data.Length != e.UncompressedSize) throw new ZipFormatException($"{Source}: size mismatch in {e.Name}");
        if (Crc32.Compute(data) != e.Crc) throw new ZipFormatException($"{Source}: CRC mismatch in {e.Name}");
        return data;
    }

    /// <summary>Decompresses the entry in a streaming way and checks size and CRC without keeping the data.</summary>
    public void Verify(ZipEntryInfo e)
    {
        stream.Position = e.DataOffset;
        using var bounded = new BoundedStream(stream, e.CompressedSize);
        using Stream src = e.Method == (ushort)ZipMethod.Stored
            ? bounded : new DeflateStream(bounded, CompressionMode.Decompress, leaveOpen: true);
        var buf = new byte[1 << 16];
        uint crc = 0;
        long total = 0;
        int n;
        while ((n = src.Read(buf, 0, buf.Length)) > 0) { crc = Crc32.Append(crc, buf.AsSpan(0, n)); total += n; }
        if (total != e.UncompressedSize) throw new ZipFormatException($"{Source}: size mismatch in {e.Name}");
        if (crc != e.Crc) throw new ZipFormatException($"{Source}: CRC mismatch in {e.Name}");
    }

    public void Dispose()
    {
        if (ownsStream) stream.Dispose();
    }

    private sealed class BoundedStream(Stream inner, long size) : Stream
    {
        private readonly long length = size;
        private long left = size;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => length - left; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (left <= 0) return 0;
            var n = inner.Read(buffer, offset, (int)Math.Min(count, left));
            left -= n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { }
    }
}
