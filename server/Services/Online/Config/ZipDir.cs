using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Cnr.Services.Online.Config;

/// <summary>One central-directory entry: name, method (0 stored, 8 deflate), sizes and the local header offset
/// (relative to the start of the archive view).</summary>
internal sealed record ZipEntry(string Name, ushort Method, long CompressedSize, long Size, long LocalHeaderOffset);

/// <summary>
/// A small read-only ZIP reader for the game-config reader: the central directory of an archive that may sit inside
/// another file (an APK stored inside an .xapk is read in place, at its offset, without extracting it), and entry
/// data for the stored and deflate methods. No ZIP64 (APKs are far below 4 GiB). Malformed archives throw
/// <see cref="InvalidDataException"/>. The stream is borrowed, not owned.
/// </summary>
internal sealed class ZipDir
{
    private const uint EocdSig = 0x06054b50, CentralSig = 0x02014b50, LocalSig = 0x04034b50;
    private readonly Stream _s;
    private readonly long _base;
    private readonly long _length;

    public IReadOnlyList<ZipEntry> Entries { get; }

    private ZipDir(Stream s, long baseOffset, long length, List<ZipEntry> entries)
    {
        _s = s; _base = baseOffset; _length = length; Entries = entries;
    }

    /// <summary>Reads the central directory of the archive occupying <paramref name="length"/> bytes at
    /// <paramref name="baseOffset"/> of a seekable stream (pass 0 and the stream length for a plain file).</summary>
    public static ZipDir Open(Stream s, long baseOffset = 0, long length = -1)
    {
        if (length < 0) length = s.Length - baseOffset;
        if (baseOffset < 0 || length < 22 || baseOffset + length > s.Length) throw new InvalidDataException("not a zip archive (too short)");
        // end of central directory: the last 22..(22 + 65535) bytes
        var tailLen = (int)Math.Min(length, 22 + 0xFFFF);
        var tail = ReadAt(s, baseOffset + length - tailLen, tailLen);
        var eocd = -1;
        for (var i = tailLen - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EocdSig) { eocd = i; break; }
        if (eocd < 0) throw new InvalidDataException("not a zip archive (no end of central directory)");
        var count = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 10));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 12));
        long cdOff = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocd + 16));
        if (count == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF) throw new InvalidDataException("ZIP64 archives are not supported");
        if (cdOff + cdSize > length) throw new InvalidDataException("central directory out of range");
        var cd = ReadAt(s, baseOffset + cdOff, (int)cdSize);
        var entries = new List<ZipEntry>(count);
        var p = 0;
        for (var i = 0; i < count; i++)
        {
            if (p + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p)) != CentralSig)
                throw new InvalidDataException("bad central directory entry");
            var method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 10));
            long csize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 20));
            long usize = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24));
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28));
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30));
            int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32));
            long local = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 42));
            if (p + 46 + nameLen + extraLen + commentLen > cd.Length) throw new InvalidDataException("central directory entry out of range");
            var name = Encoding.UTF8.GetString(cd, p + 46, nameLen);
            entries.Add(new ZipEntry(name, method, csize, usize, local));
            p += 46 + nameLen + extraLen + commentLen;
        }
        return new ZipDir(s, baseOffset, length, entries);
    }

    /// <summary>The first entry whose name starts with <paramref name="prefix"/> and ends with <paramref name="suffix"/>.</summary>
    public ZipEntry? Find(string prefix, string suffix = "") =>
        Entries.FirstOrDefault(e => e.Name.StartsWith(prefix, StringComparison.Ordinal) && e.Name.EndsWith(suffix, StringComparison.Ordinal));

    /// <summary>Offset of the entry's data, relative to the start of the stream (not the view).</summary>
    public long DataOffset(ZipEntry e)
    {
        if (e.LocalHeaderOffset + 30 > _length) throw new InvalidDataException($"{e.Name}: local header out of range");
        var h = ReadAt(_s, _base + e.LocalHeaderOffset, 30);
        if (BinaryPrimitives.ReadUInt32LittleEndian(h) != LocalSig) throw new InvalidDataException($"{e.Name}: bad local header");
        var off = e.LocalHeaderOffset + 30 + BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(26)) + BinaryPrimitives.ReadUInt16LittleEndian(h.AsSpan(28));
        if (off + e.CompressedSize > _length) throw new InvalidDataException($"{e.Name}: data out of range");
        return _base + off;
    }

    /// <summary>The entry's uncompressed bytes (stored or deflate; at most <paramref name="maxSize"/> bytes).</summary>
    public byte[] Read(ZipEntry e, long maxSize = 64L << 20)
    {
        if (e.Size > maxSize || e.CompressedSize > maxSize) throw new InvalidDataException($"{e.Name}: entry too large ({e.Size} bytes)");
        var off = DataOffset(e);
        var raw = ReadAt(_s, off, (int)e.CompressedSize);
        switch (e.Method)
        {
            case 0:
                if (e.CompressedSize != e.Size) throw new InvalidDataException($"{e.Name}: stored entry size mismatch");
                return raw;
            case 8:
            {
                var outBuf = new byte[e.Size];
                using var z = new DeflateStream(new MemoryStream(raw), CompressionMode.Decompress);
                var n = 0;
                while (n < outBuf.Length)
                {
                    var k = z.Read(outBuf, n, outBuf.Length - n);
                    if (k == 0) throw new InvalidDataException($"{e.Name}: deflate data truncated");
                    n += k;
                }
                return outBuf;
            }
            default: throw new InvalidDataException($"{e.Name}: unsupported zip method {e.Method}");
        }
    }

    /// <summary>Copies a deflated entry, decompressed, into <paramref name="dest"/> (used for an inner APK that an
    /// .xapk stores compressed; a stored one is read in place instead).</summary>
    public void CopyTo(ZipEntry e, Stream dest)
    {
        var off = DataOffset(e);
        _s.Position = off;
        var window = new SubStream(_s, e.CompressedSize);
        if (e.Method == 0) window.CopyTo(dest);
        else if (e.Method == 8) { using var z = new DeflateStream(window, CompressionMode.Decompress, leaveOpen: true); z.CopyTo(dest); }
        else throw new InvalidDataException($"{e.Name}: unsupported zip method {e.Method}");
    }

    private static byte[] ReadAt(Stream s, long offset, int count)
    {
        var buf = new byte[count];
        s.Position = offset;
        s.ReadExactly(buf);
        return buf;
    }

    /// <summary>A forward-only window of <c>length</c> bytes from the stream's current position.</summary>
    private sealed class SubStream(Stream inner, long length) : Stream
    {
        private long _left = length;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_left <= 0) return 0;
            var n = inner.Read(buffer, offset, (int)Math.Min(count, _left));
            if (n == 0) throw new InvalidDataException("zip entry truncated");
            _left -= n;
            return n;
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
