using System.IO.Compression;
using Cnr.Patcher.Zip;

namespace Cnr.Tests;

public class ZipTests
{
    [Fact]
    public void Crc32_matches_known_vector() => Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8));

    [Fact]
    public void Written_zip_reads_back_with_our_reader_and_the_framework()
    {
        var dir = TestData.TempDir();
        var path = Path.Combine(dir, "a.zip");
        var big = Enumerable.Range(0, 100_000).Select(i => (byte)(i % 7)).ToArray();
        TestData.WriteZip(path, [("x/stored.bin", [1, 2, 3], ZipMethod.Stored), ("y/deflated.bin", big, ZipMethod.Deflated), ("lib/a.so", new byte[10], ZipMethod.Stored)]);

        using (var r = ZipReader.Open(path))
        {
            Assert.Equal(3, r.Entries.Count);
            Assert.Equal(new byte[] { 1, 2, 3 }, r.ReadAll(r.Find("x/stored.bin")!));
            Assert.Equal(big, r.ReadAll(r.Find("y/deflated.bin")!));
            Assert.True(r.Find("y/deflated.bin")!.CompressedSize < big.Length);
            foreach (var e in r.Entries) r.Verify(e);
            Assert.Equal(0, r.Find("x/stored.bin")!.DataOffset % 4);
            Assert.Equal(0, r.Find("lib/a.so")!.DataOffset % 16384);
        }
        using var z = ZipFile.OpenRead(path);
        using var s = z.GetEntry("y/deflated.bin")!.Open();
        var ms = new MemoryStream();
        s.CopyTo(ms);
        Assert.Equal(big, ms.ToArray());
    }

    [Fact]
    public void Raw_copy_preserves_bytes_and_methods_and_aligns_stored_entries()
    {
        var dir = TestData.TempDir();
        var src = Path.Combine(dir, "src.zip");
        // Entry names of different lengths push the following stored entries off alignment in the copy.
        TestData.WriteZip(src, [("a", [9], ZipMethod.Stored), ("bb/stored.bin", new byte[33], ZipMethod.Stored), ("ccc/d.txt", new byte[500], ZipMethod.Deflated)]);
        var dst = Path.Combine(dir, "dst.zip");
        using (var r = ZipReader.Open(src))
        using (var w = new ZipWriter(File.Create(dst)))
        {
            w.Add("prefix-with-odd-length.txt", [1], ZipMethod.Stored);
            foreach (var e in r.Entries) w.CopyFrom(r, e);
            w.Finish();
        }
        using var a = ZipReader.Open(src);
        using var b = ZipReader.Open(dst);
        foreach (var e in a.Entries)
        {
            var c = b.Find(e.Name)!;
            Assert.Equal(e.Method, c.Method);
            Assert.Equal(e.Crc, c.Crc);
            Assert.Equal(a.ReadAll(e), b.ReadAll(c));
            if (c.Method == 0) Assert.Equal(0, c.DataOffset % 4);
        }
    }

    [Fact]
    public void Corrupted_data_is_detected()
    {
        var dir = TestData.TempDir();
        var path = Path.Combine(dir, "c.zip");
        TestData.WriteZip(path, [("s.bin", [10, 20, 30, 40], ZipMethod.Stored)]);
        long off;
        using (var r = ZipReader.Open(path)) off = r.Entries[0].DataOffset;
        var bytes = File.ReadAllBytes(path);
        bytes[off] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        using var r2 = ZipReader.Open(path);
        Assert.Throws<ZipFormatException>(() => r2.Verify(r2.Entries[0]));
        Assert.Throws<ZipFormatException>(() => r2.ReadAll(r2.Entries[0]));
    }

    [Fact]
    public void Duplicate_names_are_refused()
    {
        using var w = new ZipWriter(new MemoryStream());
        w.Add("a", [1], ZipMethod.Stored);
        Assert.Throws<ZipFormatException>(() => w.Add("a", [2], ZipMethod.Stored));
    }

    [Fact]
    public void Not_a_zip_is_refused()
    {
        var path = Path.Combine(TestData.TempDir(), "n.zip");
        File.WriteAllBytes(path, new byte[100]);
        Assert.Throws<ZipFormatException>(() => ZipReader.Open(path));
    }
}
